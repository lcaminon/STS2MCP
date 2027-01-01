using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

/// <summary>
/// Fast bridge: stable ids, actions that wait for the game to settle and answer with the new
/// state, a whole turn in one request, a blocking wait, and a compact text state.
/// </summary>
public static partial class McpMod
{
    // ------------------------------------------------------------------ stable ids (main thread)

    private static ConditionalWeakTable<CardModel, string> _cardUids = new();
    private static ConditionalWeakTable<Creature, string> _enemyIds = new();
    private static readonly Dictionary<string, int> _enemyIdCounts = new();
    private static int _nextCardUid;
    private static object? _idScope;

    private static void SyncIdScope()
    {
        object? scope = null;
        try { scope = CombatManager.Instance?.CurrentCombatId; } catch { /* no combat */ }
        if (Equals(scope, _idScope)) return;

        _idScope = scope;
        _cardUids = new ConditionalWeakTable<CardModel, string>();
        _enemyIds = new ConditionalWeakTable<Creature, string>();
        _enemyIdCounts.Clear();
        _nextCardUid = 0;
    }

    /// <summary>Id of a card instance, unchanged for the whole combat ("c12").</summary>
    internal static string StableCardUid(CardModel card)
    {
        SyncIdScope();
        if (!_cardUids.TryGetValue(card, out var uid))
        {
            uid = $"c{++_nextCardUid}";
            _cardUids.Add(card, uid);
        }
        return uid;
    }

    /// <summary>Id of an enemy, unchanged for the whole combat ("JAW_WORM_0"): a death never renumbers the others.</summary>
    internal static string StableEnemyId(Creature creature)
    {
        SyncIdScope();
        if (!_enemyIds.TryGetValue(creature, out var id))
        {
            string baseId = creature.Monster?.Id.Entry ?? "unknown";
            _enemyIdCounts.TryGetValue(baseId, out int count);
            _enemyIdCounts[baseId] = count + 1;
            id = $"{baseId}_{count}";
            _enemyIds.Add(creature, id);
        }
        return id;
    }

    // ------------------------------------------------------------------ settle detection

    private sealed class Probe
    {
        public Dictionary<string, object?> State = new();
        public string Fingerprint = "";
        public bool SoftBusy;
        public bool HardBusy;
        public bool InCombat;
        public bool MyPlay;
        public int Round;
        public string StateType = "unknown";
    }

    private sealed class Settled
    {
        public Probe Probe = new();
        public string Outcome = "ok";
    }

    private static readonly JsonSerializerOptions _fingerprintJson = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const int PollMs = 80;
    private const int StableMs = 200;
    private const int StableWhileBusyMs = 2500;
    private const int QuietMs = 700;
    private const int LeaveScreenMs = 10000;

    private static Probe TakeProbe(Func<Dictionary<string, object?>> buildState)
    {
        var probe = RunOnMainThread(() =>
        {
            var p = new Probe { State = buildState() };
            FillBusy(p);
            return p;
        }).GetAwaiter().GetResult();

        probe.StateType = probe.State.TryGetValue("state_type", out var st) ? st?.ToString() ?? "unknown" : "unknown";
        // Combat room without a running combat: the fight is loading or its rewards are coming.
        // "unknown" is the moment between two acts.
        if (probe.StateType == "unknown" || (IsCombatScreen(probe.StateType) && !probe.State.ContainsKey("battle")))
            probe.HardBusy = true;
        try { probe.Fingerprint = JsonSerializer.Serialize(probe.State, _fingerprintJson); }
        catch { probe.Fingerprint = Guid.NewGuid().ToString(); }
        return probe;
    }

    private static void FillBusy(Probe p)
    {
        try
        {
            var run = RunManager.Instance;
            if (run == null || !run.IsInProgress) return;

            var combat = CombatManager.Instance;
            var hand = NCombatRoom.Instance?.Ui?.Hand;
            if (combat is { IsInProgress: true })
            {
                p.InCombat = true;
                p.Round = combat.DebugOnlyGetState()?.RoundNumber ?? 0;
                var me = LocalContext.GetMe(run.DebugOnlyGetState()!);
                if (me != null)
                {
                    p.MyPlay = IsPlayPhase(me);
                    if (!combat.IsOverOrEnding && me.Creature.IsAlive && !p.MyPlay)
                        p.HardBusy = true;
                }
            }

            // The game is waiting for a choice of ours: nothing more will happen by itself.
            bool awaitingChoice =
                (hand != null && hand.CurrentMode is NPlayerHand.Mode.SimpleSelect or NPlayerHand.Mode.UpgradeSelect)
                || (NOverlayStack.Instance?.ScreenCount ?? 0) > 0;
            if (awaitingChoice)
            {
                p.HardBusy = false;
                return;
            }

            p.SoftBusy = run.IsChangingRooms
                || !run.ActionQueueSet.IsEmpty
                || run.ActionExecutor.CurrentlyRunningAction != null
                || (hand?.InCardPlay ?? false)
                || (p.InCombat && combat!.PlayerActionsDisabled);
        }
        catch
        {
            // A probe during a scene change can hit half-built objects: treat as busy, the next poll decides.
            p.SoftBusy = true;
        }
    }

    /// <summary>
    /// Polls until the state has changed from <paramref name="before"/> (or <paramref name="changeMs"/> passed),
    /// <paramref name="until"/> holds, and the game is idle with a steady state.
    /// </summary>
    private static Settled WaitSettled(Func<Dictionary<string, object?>> buildState, string? before,
        int timeoutMs, int changeMs, Func<Probe, bool>? until = null)
    {
        var clock = Stopwatch.StartNew();
        string? last = null;
        long lastChangeAt = 0;
        bool changed = before == null;
        bool everBusy = false;

        while (true)
        {
            var probe = TakeProbe(buildState);
            long now = clock.ElapsedMilliseconds;
            everBusy |= probe.SoftBusy || probe.HardBusy;
            if (probe.Fingerprint != last)
            {
                last = probe.Fingerprint;
                lastChangeAt = now;
            }
            NoteAutoActivity();
            if (AutoRevoked())
                return new Settled { Probe = probe, Outcome = "auto_off" };
            if (!changed && probe.Fingerprint != before) changed = true;

            // Nothing visible changed and the game never got busy: the action had no lasting effect to wait for.
            bool reached = until == null
                ? (changed || now >= changeMs || (!everBusy && now >= QuietMs))
                : until(probe);
            long stableFor = now - lastChangeAt;
            if (reached && !probe.HardBusy)
            {
                if (!probe.SoftBusy && stableFor >= StableMs)
                    return new Settled { Probe = probe, Outcome = changed ? "ok" : "unchanged" };
                if (probe.SoftBusy && stableFor >= StableWhileBusyMs)
                    return new Settled { Probe = probe, Outcome = "steady_but_busy" };
            }

            if (now >= timeoutMs)
                return new Settled { Probe = probe, Outcome = "timeout" };

            Thread.Sleep(PollMs);
        }
    }

    // ------------------------------------------------------------------ request handling

    private static int GetInt(Dictionary<string, JsonElement> data, string key, int fallback)
        => data.TryGetValue(key, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int v) ? v : fallback;

    private static bool GetBool(Dictionary<string, JsonElement> data, string key)
        => data.TryGetValue(key, out var e) && e.ValueKind == JsonValueKind.True;

    private static string? GetString(Dictionary<string, JsonElement> data, string key)
        => data.TryGetValue(key, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static bool IsCombatScreen(string stateType) => stateType is "monster" or "elite" or "boss";

    private static void AttachState(Dictionary<string, object?> result, Settled settled, string format)
    {
        result["settled"] = settled.Outcome;
        if (AutoRevoked()) result["auto_off"] = AutoRefusal(_requestTicket);
        result["state"] = format switch
        {
            "json" => settled.Probe.State,
            "markdown" => FormatAsMarkdown(settled.Probe.State),
            _ => FormatCompact(settled.Probe.State)
        };
    }

    /// <summary>
    /// Handles "wait", "play_turn" and any action sent with "wait": true. Returns false when the
    /// request is a plain action for the regular handlers.
    /// </summary>
    private static bool TryHandleFastAction(string action, Dictionary<string, JsonElement> data,
        HttpListenerResponse response, bool multiplayer)
    {
        bool wait = GetBool(data, "wait");
        if (action != "wait" && action != "play_turn" && !wait)
            return false;

        Func<Dictionary<string, object?>> buildState = multiplayer ? BuildMultiplayerGameState : BuildGameState;
        Func<string, Dictionary<string, JsonElement>, Dictionary<string, object?>> execute = (a, d) =>
            RunGameAction(() => a == "menu_select"
                ? ExecuteMenuSelect(GetString(d, "option") ?? "", GetString(d, "seed"))
                : multiplayer ? ExecuteMultiplayerAction(a, d) : ExecuteAction(a, d));
        string format = GetString(data, "format") ?? "compact";

        try
        {
            Dictionary<string, object?> result = action switch
            {
                "wait" => RunWait(data, buildState, format),
                "play_turn" => RunPlayTurn(data, buildState, execute, format, multiplayer),
                _ => RunActionThenSettle(action, data, buildState, execute, format, multiplayer)
            };
            SendJson(response, result);
        }
        catch (Exception ex)
        {
            SendError(response, 500, $"Action failed: {ex.Message}");
        }
        return true;
    }

    private static bool IsErrorResult(Dictionary<string, object?> result) =>
        result.TryGetValue("status", out var status) && status?.ToString() == "error";

    private static bool IsNotReadyYet(string action, Dictionary<string, object?> result) =>
        IsErrorResult(result) && !AutoRevoked() && (action == "proceed"
            || (action == "choose_event_option"
                && result.GetValueOrDefault("error")?.ToString()?.StartsWith("No event options") == true));

    private static Dictionary<string, object?> RunActionThenSettle(string action, Dictionary<string, JsonElement> data,
        Func<Dictionary<string, object?>> buildState,
        Func<string, Dictionary<string, JsonElement>, Dictionary<string, object?>> execute,
        string format, bool multiplayer)
    {
        var before = TakeProbe(buildState);
        // The shop stays in the background while its reward is open, and ignores a purchase without saying so.
        var result = action == "shop_purchase" && before.StateType is "rewards" or "card_reward" or "card_select"
            ? Error("A reward of the previous purchase is still open: resolve it first.")
            : execute(action, data);
        // The proceed button and the options of an event page appear a moment after the previous step.
        for (int i = 0; i < 20 && IsNotReadyYet(action, result); i++)
        {
            Thread.Sleep(PollMs * 2);
            result = execute(action, data);
        }
        if (IsErrorResult(result))
        {
            AttachState(result, new Settled { Probe = before, Outcome = "not_run" }, format);
            return result;
        }

        // Starting or resuming a run loads a scene while the menu still answers: wait for the menu to go.
        bool leavesMenu = action == "menu_select" && before.StateType == "menu"
            && GetString(data, "option")?.Trim().ToLowerInvariant() is "embark" or "continue";

        // The next act, or the menu, loads behind a screen that still answers: wait for that screen to go.
        bool leavesScreen = !multiplayer && (action == "proceed"
            || (action == "menu_select" && before.StateType == "game_over"));
        var leaving = Stopwatch.StartNew();

        Settled settled = leavesScreen
            ? WaitSettled(buildState, before.Fingerprint, GetInt(data, "timeout_ms", 20000), 4000,
                p => p.StateType != before.StateType || leaving.ElapsedMilliseconds >= LeaveScreenMs)
            : action == "end_turn"
            ? WaitForNextTurn(buildState, before, multiplayer, GetInt(data, "timeout_ms", multiplayer ? 30000 : 90000))
            : leavesMenu && !multiplayer
                ? WaitSettled(buildState, before.Fingerprint, GetInt(data, "timeout_ms", 30000), 4000, p => p.StateType != "menu")
                : WaitSettled(buildState, before.Fingerprint, GetInt(data, "timeout_ms", 20000), 4000);
        AttachState(result, settled, format);
        return result;
    }

    /// <summary>After an end of turn: until our next play phase, a choice to make, or the end of the combat.</summary>
    private static Settled WaitForNextTurn(Func<Dictionary<string, object?>> buildState, Probe before,
        bool multiplayer, int timeoutMs)
    {
        bool leftPlayPhase = false;
        var settled = WaitSettled(buildState, before.Fingerprint, timeoutMs, 4000, p =>
        {
            if (!p.InCombat || !IsCombatScreen(p.StateType)) return true;
            if (!p.MyPlay) leftPlayPhase = true;
            return p.Round != before.Round || (leftPlayPhase && p.MyPlay);
        });
        if (settled.Outcome == "timeout" && multiplayer && settled.Probe.MyPlay)
            settled.Outcome = "waiting_for_teammates";
        return settled;
    }

    private static Dictionary<string, object?> RunWait(Dictionary<string, JsonElement> data,
        Func<Dictionary<string, object?>> buildState, string format)
    {
        string until = GetString(data, "until") ?? "change";
        int timeoutMs = Math.Clamp(GetInt(data, "timeout_ms", 30000), 100, 120000);
        var before = TakeProbe(buildState);

        Func<Probe, bool>? predicate = until switch
        {
            "my_turn" => p => p.MyPlay || !IsCombatScreen(p.StateType),
            "screen" => p => p.StateType != before.StateType,
            "idle" => _ => true,
            _ => null
        };
        var settled = WaitSettled(buildState, until == "idle" ? null : before.Fingerprint, timeoutMs, timeoutMs, predicate);

        var result = new Dictionary<string, object?> { ["status"] = "ok", ["message"] = $"wait until {until}" };
        var events = TeammateEvents(before.State, settled.Probe.State);
        if (events.Count > 0) result["log"] = events;
        AttachState(result, settled, format);
        return result;
    }

    /// <summary>What the teammates did between two states: cards that left or joined their hand, energy, end of turn.</summary>
    private static List<string> TeammateEvents(Dictionary<string, object?> before, Dictionary<string, object?> after)
    {
        var events = new List<string>();
        var then = ListOf(before, "players");
        var now = ListOf(after, "players");
        for (int i = 0; i < now.Count && i < then.Count; i++)
        {
            if (now[i].GetValueOrDefault("is_local") is true) continue;
            string who = now[i].GetValueOrDefault("name") is string playerName && playerName.Length > 0
                ? $"{playerName} ({now[i].GetValueOrDefault("character")})"
                : $"P{i + 1} {now[i].GetValueOrDefault("character")}";

            var left = ListOf(then[i], "hand").Select(c => c.GetValueOrDefault("name")?.ToString() ?? "?").ToList();
            var joined = new List<string>();
            foreach (string name in ListOf(now[i], "hand").Select(c => c.GetValueOrDefault("name")?.ToString() ?? "?"))
            {
                if (!left.Remove(name)) joined.Add(name);
            }
            string energy = Equals(then[i].GetValueOrDefault("energy"), now[i].GetValueOrDefault("energy"))
                ? ""
                : $" (energy {then[i].GetValueOrDefault("energy")} -> {now[i].GetValueOrDefault("energy")})";
            if (left.Count > 0) events.Add($"{who} played or lost: {string.Join(", ", left)}{energy}");
            if (joined.Count > 0) events.Add($"{who} got in hand: {string.Join(", ", joined)}");

            bool wasReady = then[i].GetValueOrDefault("is_ready_to_end_turn") is true;
            bool isReady = now[i].GetValueOrDefault("is_ready_to_end_turn") is true;
            if (isReady && !wasReady) events.Add($"{who} ended their turn");
            if (!isReady && wasReady) events.Add($"{who} took back their end of turn");
        }
        return events;
    }

    private static HashSet<string> HandUids(Probe probe)
    {
        var uids = new HashSet<string>();
        if (probe.State.TryGetValue("player", out var playerObj) && playerObj is Dictionary<string, object?> player
            && player.TryGetValue("hand", out var handObj) && handObj is List<Dictionary<string, object?>> hand)
        {
            foreach (var card in hand)
                if (card.TryGetValue("uid", out var uid) && uid != null)
                    uids.Add(uid.ToString()!);
        }
        return uids;
    }

    /// <summary>
    /// Plays a list of cards/potions one after the other, each once the previous one has resolved,
    /// then optionally ends the turn. Stops at the first surprise so the caller decides on fresh state.
    /// </summary>
    private static Dictionary<string, object?> RunPlayTurn(Dictionary<string, JsonElement> data,
        Func<Dictionary<string, object?>> buildState,
        Func<string, Dictionary<string, JsonElement>, Dictionary<string, object?>> execute,
        string format, bool multiplayer)
    {
        var steps = new List<JsonElement>();
        if (data.TryGetValue("plays", out var playsElem) && playsElem.ValueKind == JsonValueKind.Array)
            steps.AddRange(playsElem.EnumerateArray());
        bool endTurn = GetBool(data, "end_turn");
        bool continueOnDraw = GetBool(data, "continue_on_draw");
        int paceMs = Math.Clamp(GetInt(data, "pace_ms", 0), 0, 5000);

        var log = new List<string>();
        string? stopped = null;
        var probe = TakeProbe(buildState);
        var settled = new Settled { Probe = probe, Outcome = "not_run" };
        var knownUids = HandUids(probe);
        int done = 0;
        bool combatOver = false;

        foreach (var step in steps)
        {
            if (step.ValueKind != JsonValueKind.Object)
            {
                stopped = "a play must be an object like {\"card\": \"c3\", \"target\": \"JAW_WORM_0\"}";
                break;
            }

            var stepData = new Dictionary<string, JsonElement>();
            foreach (var property in step.EnumerateObject())
                stepData[property.Name] = property.Value;
            string stepAction = "play_card";
            if (stepData.TryGetValue("potion", out var potionSlot))
            {
                stepAction = "use_potion";
                stepData["slot"] = potionSlot;
            }

            var stepResult = execute(stepAction, stepData);
            if (stepResult.TryGetValue("status", out var status) && status?.ToString() == "error")
            {
                stopped = $"step {done + 1} refused: {stepResult.GetValueOrDefault("error")}";
                break;
            }
            log.Add(stepResult.GetValueOrDefault("message")?.ToString() ?? stepAction);
            done++;

            settled = WaitSettled(buildState, probe.Fingerprint, 20000, 4000);
            probe = settled.Probe;

            if (!probe.InCombat || !IsCombatScreen(probe.StateType))
            {
                combatOver = !probe.InCombat;
                if (!combatOver || done < steps.Count)
                    stopped = combatOver ? "combat over" : $"screen is now '{probe.StateType}'";
                break;
            }
            if (settled.Outcome == "timeout")
            {
                stopped = "the game did not settle after this step";
                break;
            }

            var uids = HandUids(probe);
            int drawn = uids.Count(uid => !knownUids.Contains(uid));
            knownUids.UnionWith(uids);
            if (drawn > 0 && !continueOnDraw && (done < steps.Count || endTurn))
            {
                stopped = $"{drawn} new card(s) in hand";
                break;
            }

            if (paceMs > 0 && done < steps.Count)
                Thread.Sleep(paceMs);
        }

        bool turnEnded = false;
        if (stopped == null && endTurn && done == steps.Count && probe.InCombat && IsCombatScreen(probe.StateType))
        {
            var endResult = execute("end_turn", new Dictionary<string, JsonElement>());
            if (endResult.TryGetValue("status", out var status) && status?.ToString() == "error")
            {
                stopped = $"end turn refused: {endResult.GetValueOrDefault("error")}";
            }
            else
            {
                turnEnded = true;
                log.Add(endResult.GetValueOrDefault("message")?.ToString() ?? "Ending turn");
                settled = WaitForNextTurn(buildState, probe, multiplayer, GetInt(data, "timeout_ms", multiplayer ? 30000 : 90000));
            }
        }

        var result = new Dictionary<string, object?>
        {
            ["status"] = stopped == null ? "ok" : "stopped",
            ["played"] = done,
            ["of"] = steps.Count,
            ["turn_ended"] = turnEnded,
            ["combat_over"] = combatOver,
            ["log"] = log
        };
        if (stopped != null) result["stopped"] = stopped;
        AttachState(result, settled, format);
        return result;
    }

    // ------------------------------------------------------------------ compact text state

    [ThreadStatic] private static bool _compactFormat;
    [ThreadStatic] private static List<string>? _compactNew;
    private static readonly HashSet<string> _describedOnce = new();

    /// <summary>Short text state: names and numbers every time, a description only the first time it is met.</summary>
    internal static string FormatCompact(Dictionary<string, object?> state)
    {
        _compactFormat = true;
        _compactNew = new List<string>();
        try { return FormatAsMarkdown(state); }
        finally
        {
            _compactFormat = false;
            _compactNew = null;
        }
    }

    /// <summary>Makes the next compact states describe everything again (called when a full state is asked).</summary>
    internal static void ForgetDescribed()
    {
        lock (_describedOnce) _describedOnce.Clear();
    }

    private static void NoteDescription(string kind, object? name, object? description)
    {
        string? text = description?.ToString();
        if (name == null || string.IsNullOrWhiteSpace(text) || _compactNew == null) return;
        bool first;
        lock (_describedOnce) first = _describedOnce.Add($"{kind}:{name}");
        if (first) _compactNew.Add($"- {name}: {text}");
    }

    private static List<Dictionary<string, object?>> ListOf(Dictionary<string, object?> parent, string key)
        => parent.TryGetValue(key, out var obj) && obj is List<Dictionary<string, object?>> list
            ? list
            : new List<Dictionary<string, object?>>();

    private static string CompactStatus(Dictionary<string, object?> owner)
    {
        var parts = new List<string>();
        foreach (var power in ListOf(owner, "status"))
        {
            NoteDescription("power", power.GetValueOrDefault("name"), power.GetValueOrDefault("description"));
            parts.Add($"{power.GetValueOrDefault("name")} {FormatStatusAmount(power.GetValueOrDefault("amount"))}");
        }
        return string.Join(", ", parts);
    }

    private static void AppendCompactRelics(StringBuilder sb, Dictionary<string, object?> player)
    {
        var relics = ListOf(player, "relics");
        if (relics.Count == 0) return;
        var parts = new List<string>();
        foreach (var relic in relics)
        {
            NoteDescription("relic", relic.GetValueOrDefault("name"), relic.GetValueOrDefault("description"));
            string counter = relic.GetValueOrDefault("counter") is { } c ? $" [{c}]" : "";
            parts.Add($"{relic.GetValueOrDefault("name")}{counter}");
        }
        sb.AppendLine($"Relics: {string.Join(", ", parts)}");
    }

    private static void AppendCompactPotions(StringBuilder sb, Dictionary<string, object?> player)
    {
        var potions = ListOf(player, "potions");
        if (potions.Count == 0) return;
        var parts = new List<string>();
        foreach (var potion in potions)
        {
            NoteDescription("potion", potion.GetValueOrDefault("name"), potion.GetValueOrDefault("description"));
            parts.Add($"[{potion.GetValueOrDefault("slot")}] {potion.GetValueOrDefault("name")}");
        }
        sb.AppendLine($"Potions: {string.Join(", ", parts)}");
    }

    private static void AppendCompactPile(StringBuilder sb, Dictionary<string, object?> player, string key, string label)
    {
        var pile = ListOf(player, key);
        if (pile.Count == 0)
        {
            sb.AppendLine($"{label} 0");
            return;
        }
        var names = pile
            .GroupBy(card => card.GetValueOrDefault("name")?.ToString() ?? "?")
            .Select(group => group.Count() > 1 ? $"{group.Key} x{group.Count()}" : group.Key);
        sb.AppendLine($"{label} {pile.Count}: {string.Join(", ", names)}");
    }

    private static void AppendCompactNewDescriptions(StringBuilder sb)
    {
        if (_compactNew == null || _compactNew.Count == 0) return;
        sb.AppendLine("First seen:");
        foreach (string line in _compactNew)
            sb.AppendLine(line);
    }

    private static void FormatBattleCompact(StringBuilder sb, Dictionary<string, object?> battle, Dictionary<string, object?>? player)
    {
        string allReady = battle.TryGetValue("all_players_ready", out var ar) ? $" | all ready: {ar}" : "";
        sb.AppendLine($"Round {battle.GetValueOrDefault("round")} | turn: {battle.GetValueOrDefault("turn")} | play phase: {battle.GetValueOrDefault("is_play_phase")}{allReady}");

        if (player != null)
        {
            string stars = player.GetValueOrDefault("stars") is { } s ? $" | stars {s}" : "";
            sb.AppendLine($"You: HP {player.GetValueOrDefault("hp")}/{player.GetValueOrDefault("max_hp")} | block {player.GetValueOrDefault("block")} | energy {player.GetValueOrDefault("energy")}/{player.GetValueOrDefault("max_energy")}{stars}");
            string status = CompactStatus(player);
            if (status.Length > 0) sb.AppendLine($"Status: {status}");

            foreach (var pet in ListOf(player, "pets"))
            {
                bool alive = pet.GetValueOrDefault("alive") is true;
                string petStatus = alive ? CompactStatus(pet) : "";
                sb.AppendLine(alive
                    ? $"Pet {pet.GetValueOrDefault("name")}: HP {pet.GetValueOrDefault("hp")}/{pet.GetValueOrDefault("max_hp")} | block {pet.GetValueOrDefault("block")}{(petStatus.Length > 0 ? $" | {petStatus}" : "")}"
                    : $"Pet {pet.GetValueOrDefault("name")}: dead");
            }

            var orbs = ListOf(player, "orbs");
            if (orbs.Count > 0)
            {
                foreach (var orb in orbs)
                    NoteDescription("orb", orb.GetValueOrDefault("name"), orb.GetValueOrDefault("description"));
                sb.AppendLine($"Orbs ({orbs.Count}/{player.GetValueOrDefault("orb_slots")}): {string.Join(", ", orbs.Select(o => $"{o.GetValueOrDefault("name")} {o.GetValueOrDefault("passive_val")}/{o.GetValueOrDefault("evoke_val")}"))}");
            }

            AppendCompactPotions(sb, player);
            AppendCompactRelics(sb, player);

            sb.AppendLine("Hand:");
            foreach (var card in ListOf(player, "hand"))
            {
                string starCost = card.GetValueOrDefault("star_cost") is { } sc ? $"+{sc}*" : "";
                string needsTarget = card.GetValueOrDefault("target_type")?.ToString() == "AnyEnemy" ? " >enemy" : "";
                string blocked = card.GetValueOrDefault("can_play") is true ? "" : $" [NO: {card.GetValueOrDefault("unplayable_reason")}]";
                sb.AppendLine($"  {card.GetValueOrDefault("uid")} {card.GetValueOrDefault("name")} ({card.GetValueOrDefault("cost")}{starCost}){needsTarget}{blocked} - {card.GetValueOrDefault("description")}");
            }

            AppendCompactPile(sb, player, "draw_pile", "Draw");
            AppendCompactPile(sb, player, "discard_pile", "Discard");
            AppendCompactPile(sb, player, "exhaust_pile", "Exhaust");
        }

        var enemies = ListOf(battle, "enemies");
        if (enemies.Count > 0)
        {
            sb.AppendLine("Enemies:");
            foreach (var enemy in enemies)
            {
                var intents = ListOf(enemy, "intents").Select(intent =>
                {
                    string label = intent.GetValueOrDefault("label") is string l && l.Length > 0 ? $" {l}" : "";
                    return $"{intent.GetValueOrDefault("type")}{label}";
                });
                string status = CompactStatus(enemy);
                sb.AppendLine($"  {enemy.GetValueOrDefault("entity_id")} {enemy.GetValueOrDefault("name")}: HP {enemy.GetValueOrDefault("hp")}/{enemy.GetValueOrDefault("max_hp")} | block {enemy.GetValueOrDefault("block")} | intent: {string.Join(" + ", intents)}{(status.Length > 0 ? $" | {status}" : "")}");
            }
        }
        sb.AppendLine();
    }
}
