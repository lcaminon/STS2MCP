using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace STS2_MCP;

/// <summary>
/// The choices made so far in the current run, one line per floor, read from the history the game
/// itself keeps for the run. Nothing is stored here but the floors where a client played, in one small file
/// that the next run overwrites, so that they survive "save and quit".
/// </summary>
public static partial class McpMod
{
    private static readonly HashSet<int> _clientFloors = new();
    private static RunState? _clientFloorsRun;
    private const string ClientFloorsFileName = "STS2_MCP.run";  // in the game's user data folder

    private static int HistoryFloor()
    {
        try { return CurrentRunState()?.TotalFloor ?? 0; }
        catch { return 0; }
    }

    /// <summary>Remembers, for this run only, that a client and not the player acted on this floor (main thread).</summary>
    private static void NoteClientPlayed(int floor)
    {
        if (floor <= 0 || CurrentRunState() is not { } run) return;
        SyncClientFloors(run);
        if (_clientFloors.Add(floor)) SaveClientFloors(run);
    }

    private static RunState? CurrentRunState() =>
        RunManager.Instance is { IsInProgress: true } manager ? manager.DebugOnlyGetState() : null;

    /// <summary>A run that is resumed is a new object with the same seed: its floors come back from the file.</summary>
    private static void SyncClientFloors(RunState run)
    {
        if (ReferenceEquals(run, _clientFloorsRun)) return;
        _clientFloorsRun = run;
        _clientFloors.Clear();
        try
        {
            string path = ClientFloorsPath();
            if (!File.Exists(path)) return;
            string[] lines = File.ReadAllLines(path);
            if (lines.Length < 2 || lines[0] != run.Rng.StringSeed) return;
            foreach (string part in lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                // A floor ahead of the run comes from an earlier try on the same seed.
                if (int.TryParse(part, out int floor) && floor <= run.TotalFloor) _clientFloors.Add(floor);
            }
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 MCP] Could not read {ClientFloorsFileName}: {ex.Message}"); }
    }

    private static void SaveClientFloors(RunState run)
    {
        try
        {
            File.WriteAllText(ClientFloorsPath(), $"{run.Rng.StringSeed}\n{string.Join(' ', _clientFloors)}\n");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 MCP] Could not write {ClientFloorsFileName}: {ex.Message}"); }
    }

    private static string ClientFloorsPath() => Path.Combine(OS.GetUserDataDir(), ClientFloorsFileName);

    private static void HandleGetRunHistory(HttpListenerRequest request, HttpListenerResponse response)
    {
        int.TryParse(request.QueryString["from_floor"], out int fromFloor);
        string? text = RunOnMainThread(() => FormatRunHistory(fromFloor)).GetAwaiter().GetResult();
        if (text == null) SendError(response, 409, "No run in progress");
        else SendText(response, text, "text/plain");
    }

    private static string? FormatRunHistory(int fromFloor)
    {
        var run = CurrentRunState();
        var me = run == null ? null : LocalContext.GetMe(run);
        if (run == null || me == null) return null;
        SyncClientFloors(run);

        var sb = new StringBuilder("Choices of this run, \"+\" taken, \"-\" refused. [Claude]: floor where Claude played, not the player's own choices.\n");
        int floor = 0;
        for (int act = 0; act < run.MapPointHistory.Count; act++)
        {
            bool actShown = false;
            foreach (var point in run.MapPointHistory[act])
            {
                floor++;
                if (floor < fromFloor) continue;
                if (!actShown) sb.AppendLine($"Act {act + 1}");
                actShown = true;

                string line;
                try { line = FormatHistoryFloor(point, me.NetId); }
                catch (Exception ex) { line = $"unreadable ({ex.Message})"; }
                sb.AppendLine($"F{floor}{(_clientFloors.Contains(floor) ? " [Claude]" : "")} {line}");
            }
        }
        return sb.ToString();
    }

    private static string FormatHistoryFloor(MapPointHistoryEntry point, ulong playerId)
    {
        var parts = new List<string>();
        void Add(string label, IEnumerable<string> items)
        {
            string text = string.Join(", ", items);
            if (text.Length > 0) parts.Add($"{label}: {text}");
        }
        static string Mark(bool taken, string name) => (taken ? "+" : "-") + name;

        string rooms = string.Join(" > ", point.Rooms.Select(room =>
            room.ModelId == null ? room.RoomType.ToString() : $"{room.RoomType} {HistoryName(room.ModelId)}"));
        string place = point.MapPointType.ToString();
        if (rooms.Length > 0) place = place == "Unknown" ? $"? {rooms}" : rooms;

        var me = point.PlayerStats.FirstOrDefault(p => p.PlayerId == playerId);
        if (me == null) return place;
        parts.Add($"{place}, HP {me.CurrentHp}/{me.MaxHp}, gold {me.CurrentGold}");

        Add("Ancient", me.AncientChoices.Select(c => Mark(c.WasChosen, HistoryText(c.Title))));
        Add("event", me.EventChoices.Select(c => HistoryText(c.Title)));
        Add("cards", me.CardChoices.Select(c => Mark(c.wasPicked, HistoryName(c.Card))));
        Add("relics", me.RelicChoices.Select(c => Mark(c.wasPicked, HistoryName(c.choice))));
        Add("potions", me.PotionChoices.Select(c => Mark(c.wasPicked, HistoryName(c.choice))));
        Add("rest", me.RestSiteChoices);
        Add("upgraded", me.UpgradedCards.Select(HistoryName));
        Add("removed", me.CardsRemoved.Select(HistoryName));
        Add("transformed", me.CardsTransformed.Select(c => $"{HistoryName(c.OriginalCard)} into {HistoryName(c.FinalCard)}"));
        Add("bought", me.BoughtRelics.Concat(me.BoughtPotions).Concat(me.BoughtColorless).Select(HistoryName));
        Add("potions used", me.PotionUsed.Select(HistoryName));
        Add("potions thrown away", me.PotionDiscarded.Select(HistoryName));
        if (me.GoldSpent > 0) parts.Add($"spent {me.GoldSpent} gold");
        return string.Join(" | ", parts);
    }

    private static string HistoryName(SerializableCard card) =>
        card.Id == null ? "?" : HistoryName(card.Id) + (card.CurrentUpgradeLevel > 0 ? "+" : "");

    /// <summary>Name in the game's language, or the raw id when the game has no title for it.</summary>
    private static string HistoryName(ModelId id)
    {
        string table = id.Category.ToLowerInvariant() + "s";
        try
        {
            return LocString.Exists(table, id.Entry + ".title")
                ? new LocString(table, id.Entry + ".title").GetFormattedText()
                : id.Entry;
        }
        catch { return id.Entry; }
    }

    private static string HistoryText(LocString text)
    {
        // An event title can need values only the event had: its raw text still says what was chosen.
        try { return text.GetFormattedText(); }
        catch
        {
            try { return text.GetRawText(); }
            catch { return text.LocEntryKey; }
        }
    }
}
