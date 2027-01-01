using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using Godot;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

/// <summary>
/// Auto mode: an in-game button lends the run to a waiting Claude and takes it back at once.
/// Only the button switches it on. Each switch-on gives a new ticket; a request carrying a ticket
/// runs only while the button is on and that ticket is the current one. Two Claudes never play at
/// once: requests without a ticket (a normal play session) are refused while the auto session has the
/// controls, and the button is hidden while a normal session is playing.
/// </summary>
public static partial class McpMod
{
    private const string AutoOffMessage =
        "Auto mode is off: the player has the controls. Play nothing, call auto_wait to stand by again.";
    private const string AutoElsewhereMessage =
        "The player lent this run to another Claude session with the in-game button. Play nothing and tell the player; clicking the button gives the controls back.";
    private const int OtherPlayingMs = 120000; // a normal session counts as playing this long after its last action
    private const int AutoPresentMs = 180000;  // Claude can think this long between two requests
    private const int AutoListeningMs = 3000;
    private const int AutoLoadingMs = 90000;   // longest time a session may take to start, or to sum up

    private static readonly object _autoLock = new();
    private static bool _autoOn;
    private static int _autoTicket;
    private static bool _autoClaimed;
    private static bool _autoActed;
    private static string? _autoNote;
    private static long _otherPlayedAt = -OtherPlayingMs;
    private static long _autoPlayedAt = -AutoPresentMs;
    private static long _autoListenedAt = -AutoListeningMs;
    private static long _autoLoadingAt = -AutoLoadingMs;

    /// <summary>Ticket of the request handled by this thread, 0 when it is not an auto mode request.</summary>
    [ThreadStatic] private static int _requestTicket;

    // ------------------------------------------------------------------ gate

    private static bool AutoAllows(int ticket)
    {
        lock (_autoLock)
            return ticket == 0 ? !(_autoOn && _autoClaimed) : _autoOn && ticket == _autoTicket;
    }

    private static string AutoRefusal(int ticket) => ticket == 0 ? AutoElsewhereMessage : AutoOffMessage;

    private static bool OtherSessionPlays() =>
        System.Environment.TickCount64 - Interlocked.Read(ref _otherPlayedAt) < OtherPlayingMs;

    private static bool AutoRevoked() => !AutoAllows(_requestTicket);

    private static void NoteAutoActivity()
    {
        if (_requestTicket != 0 && AutoAllows(_requestTicket))
            Interlocked.Exchange(ref _autoPlayedAt, System.Environment.TickCount64);
    }

    /// <summary>
    /// Runs a game action on the main thread unless the player took the controls back. The button is
    /// also handled on the main thread, so no action can start after the click.
    /// </summary>
    private static Dictionary<string, object?> RunGameAction(Func<Dictionary<string, object?>> action)
    {
        int ticket = _requestTicket;
        NoteAutoActivity();
        return RunOnMainThread(() =>
        {
            if (!AutoAllows(ticket)) return Error(AutoRefusal(ticket));
            if (ticket != 0) _autoActed = true;
            else Interlocked.Exchange(ref _otherPlayedAt, System.Environment.TickCount64);
            int floor = HistoryFloor();
            var result = action();
            if (!IsErrorResult(result)) NoteClientPlayed(floor);
            return result;
        }).GetAwaiter().GetResult();
    }

    private static void ToggleAuto()
    {
        if (!_autoOn && OtherSessionPlays()) return;
        lock (_autoLock)
        {
            // Claude had the controls: it sums up, then listens again.
            if (_autoOn && _autoClaimed) MarkAutoLoading();
            _autoOn = !_autoOn;
            _autoNote = null;
            _autoClaimed = false;
            _autoActed = false;
            if (_autoOn) _autoTicket++;
        }
        GD.Print($"[STS2 MCP] Auto mode {(_autoOn ? "on" : "off")}");
        RefreshAutoButton();
    }

    // ------------------------------------------------------------------ auto start

    private const string AutoStartFileName = "STS2_MCP.autostart";

    /// <summary>
    /// Opens Claude when the game starts, only if the player asked for it: scripts/mod.ps1 autostart-on
    /// writes the plugin's folder in mods/STS2_MCP.autostart. The plugin's script does the rest.
    /// </summary>
    private static void StartClaudeIfAsked()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            string folder = Path.GetDirectoryName(OS.GetExecutablePath()) ?? "";
            string file = Path.Combine(folder, "mods", AutoStartFileName);
            if (!File.Exists(file)) return;

            string script = Path.Combine(File.ReadAllText(file).Trim(), "scripts", "auto.ps1");
            if (!File.Exists(script))
            {
                GD.PrintErr($"[STS2 MCP] Auto start: {script} not found");
                return;
            }

            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string argument in new[]
                     {
                         "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-GamePid", System.Environment.ProcessId.ToString()
                     })
                start.ArgumentList.Add(argument);
            System.Diagnostics.Process.Start(start)?.Dispose();
            MarkAutoLoading();
            GD.Print("[STS2 MCP] Auto start: opening Claude");
        }
        catch (Exception ex) { GD.PrintErr($"[STS2 MCP] Auto start failed: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ /api/v1/auto

    private static Dictionary<string, object?> AutoStatus()
    {
        bool multiplayer = IsMultiplayerRun();
        lock (_autoLock)
        {
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["on"] = _autoOn,
                ["ticket"] = _autoOn ? _autoTicket : null,
                ["claude"] = ClaudePresence(),
                ["note"] = _autoNote,
                ["other_session"] = OtherSessionPlays(),
                ["multiplayer"] = multiplayer
            };
        }
    }

    private static void HandleAuto(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (request.HttpMethod == "GET")
        {
            SendJson(response, AutoStatus());
            return;
        }
        if (request.HttpMethod != "POST")
        {
            SendError(response, 405, "Method not allowed");
            return;
        }

        Dictionary<string, JsonElement>? data;
        try
        {
            using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
            data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.ReadToEnd());
        }
        catch (JsonException)
        {
            SendError(response, 400, "Invalid JSON");
            return;
        }

        switch (data == null ? null : GetString(data, "action"))
        {
            case "wait":
                WaitForAutoOn(Math.Clamp(GetInt(data!, "timeout_ms", 10000), 0, 60000));
                SendJson(response, AutoStatus());
                break;
            case "loading":
                MarkAutoLoading();
                SendJson(response, AutoStatus());
                break;
            case "release":
                ReleaseAuto(GetInt(data!, "ticket", 0), GetString(data!, "note"));
                SendJson(response, AutoStatus());
                break;
            default:
                SendError(response, 400, "Unknown action. Use 'loading', 'wait' or 'release'.");
                break;
        }
    }

    private static void MarkAutoLoading() =>
        Interlocked.Exchange(ref _autoLoadingAt, System.Environment.TickCount64);

    private static void WaitForAutoOn(int timeoutMs)
    {
        long end = System.Environment.TickCount64 + timeoutMs;
        Interlocked.Exchange(ref _autoLoadingAt, -AutoLoadingMs);
        while (true)
        {
            long now = System.Environment.TickCount64;
            Interlocked.Exchange(ref _autoListenedAt, now);
            lock (_autoLock)
            {
                if (_autoOn)
                {
                    _autoClaimed = true;
                    Interlocked.Exchange(ref _autoPlayedAt, now);
                    return;
                }
            }
            if (now >= end) return;
            Thread.Sleep(100);
        }
    }

    /// <summary>Claude gives the controls back (run over, stuck). A stale ticket changes nothing.</summary>
    private static void ReleaseAuto(int ticket, string? note)
    {
        lock (_autoLock)
        {
            if (!_autoOn || ticket != _autoTicket) return;
            _autoOn = false;
            _autoClaimed = false;
            _autoNote = note;
            MarkAutoLoading();
        }
    }

    /// <summary>
    /// "playing", "reading" (has the controls, no action yet), "ready" (listening for the button),
    /// "loading" (session starting, or summing up) or "absent".
    /// </summary>
    private static string ClaudePresence()
    {
        long now = System.Environment.TickCount64;
        if (_autoOn && _autoClaimed && now - Interlocked.Read(ref _autoPlayedAt) < AutoPresentMs)
            return _autoActed ? "playing" : "reading";
        if (now - Interlocked.Read(ref _autoLoadingAt) < AutoLoadingMs) return "loading";
        return now - Interlocked.Read(ref _autoListenedAt) < AutoListeningMs ? "ready" : "absent";
    }

    // ------------------------------------------------------------------ button (main thread)

    private static readonly Color AutoAbsentColor = new(0.10f, 0.10f, 0.12f, 0.45f);
    private static readonly Color AutoLoadingColor = new(0.15f, 0.20f, 0.32f, 0.85f);
    private static readonly Color AutoReadyColor = new(0.13f, 0.36f, 0.72f, 0.95f);
    private static readonly Color AutoWaitingColor = new(0.72f, 0.45f, 0.10f, 0.95f);
    private static readonly Color AutoPlayingColor = new(0.13f, 0.50f, 0.27f, 0.95f);

    private static readonly Vector2 AutoButtonSize = new(104f, 56f);

    private enum AutoLook { Absent, Ready, Playing, Waiting }

    private static CanvasLayer? _autoLayer;
    private static Button? _autoButton;
    private static Control? _autoIcon;
    private static StyleBoxFlat? _autoStyle;
    private static AutoLook _autoLook;
    private static long _autoNextRefresh;

    /// <summary>Called every frame: turns the wheel, and four times a second checks the rest.</summary>
    private static void UpdateAutoButton()
    {
        long now = System.Environment.TickCount64;
        try
        {
            if (_autoLook == AutoLook.Waiting && _autoIcon != null && GodotObject.IsInstanceValid(_autoIcon))
                _autoIcon.QueueRedraw();
            if (now < _autoNextRefresh) return;
            _autoNextRefresh = now + 250;
            if (_autoButton == null || !GodotObject.IsInstanceValid(_autoButton)) CreateAutoButton();
            RefreshAutoButton();
        }
        catch (Exception ex)
        {
            _autoNextRefresh = now + 10000;
            GD.PrintErr($"[STS2 MCP] Auto mode button failed: {ex}");
        }
    }

    private static void CreateAutoButton()
    {
        _autoStyle = new StyleBoxFlat { BgColor = AutoAbsentColor, BorderColor = Colors.White };
        _autoStyle.SetCornerRadiusAll(12);

        // No focus: keyboard and controller input must never reach the button by accident.
        _autoButton = new Button
        {
            Name = "ClaudeAutoButton",
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = AutoButtonSize
        };
        foreach (string state in new[] { "normal", "hover", "pressed" })
            _autoButton.AddThemeStyleboxOverride(state, _autoStyle);
        _autoButton.Pressed += ToggleAuto;

        // Drawn by hand: the mod ships no image, and the game's fonts may lack such symbols.
        _autoIcon = new Control { Name = "Icon", MouseFilter = Control.MouseFilterEnum.Ignore, Size = AutoButtonSize };
        _autoIcon.Draw += DrawAutoIcon;
        _autoButton.AddChild(_autoIcon);

        _autoLayer = new CanvasLayer { Name = "ClaudeAutoLayer", Layer = 100 };
        _autoLayer.AddChild(_autoButton);
        ((SceneTree)Engine.GetMainLoop()).Root.AddChild(_autoLayer);
    }

    /// <summary>A robot, then what the button says of it: cross (absent), play, pause or a turning wheel.</summary>
    private static void DrawAutoIcon()
    {
        if (_autoIcon is not { } icon) return;
        Color ink = Colors.White;
        Color hole = _autoStyle?.BgColor ?? AutoAbsentColor;
        hole.A = 1f;

        // Robot, centred on (32, 29)
        icon.DrawLine(new Vector2(32, 12), new Vector2(32, 19), ink, 3f, true);
        icon.DrawCircle(new Vector2(32, 11), 3.5f, ink);
        icon.DrawRect(new Rect2(12, 26, 4, 10), ink);
        icon.DrawRect(new Rect2(48, 26, 4, 10), ink);
        icon.DrawRect(new Rect2(18, 18, 28, 26), ink);
        icon.DrawCircle(new Vector2(26, 28), 3.5f, hole);
        icon.DrawCircle(new Vector2(38, 28), 3.5f, hole);
        icon.DrawRect(new Rect2(25, 36, 14, 3), hole);

        // Symbol, centred on (76, 28)
        var centre = new Vector2(76, 28);
        switch (_autoLook)
        {
            case AutoLook.Absent:
                var cross = new Color(1f, 0.35f, 0.3f);
                icon.DrawLine(centre + new Vector2(-9, -9), centre + new Vector2(9, 9), cross, 5f, true);
                icon.DrawLine(centre + new Vector2(-9, 9), centre + new Vector2(9, -9), cross, 5f, true);
                break;
            case AutoLook.Ready:
                icon.DrawColoredPolygon(
                    new[] { centre + new Vector2(-9, -12), centre + new Vector2(12, 0), centre + new Vector2(-9, 12) }, ink);
                break;
            case AutoLook.Playing:
                icon.DrawRect(new Rect2(centre + new Vector2(-10, -12), new Vector2(7, 24)), ink);
                icon.DrawRect(new Rect2(centre + new Vector2(3, -12), new Vector2(7, 24)), ink);
                break;
            case AutoLook.Waiting:
                float turn = System.Environment.TickCount64 % 1000 / 1000f * Mathf.Tau;
                icon.DrawArc(centre, 11f, 0f, Mathf.Tau, 32, new Color(1f, 1f, 1f, 0.3f), 4f, true);
                icon.DrawArc(centre, 11f, turn, turn + Mathf.Tau * 0.3f, 16, ink, 4f, true);
                break;
        }
    }

    private static void RefreshAutoButton()
    {
        if (_autoButton == null || _autoLayer == null || _autoStyle == null) return;

        bool on;
        string presence;
        string? note;
        lock (_autoLock)
        {
            on = _autoOn;
            presence = ClaudePresence();
            note = _autoNote;
        }

        // Stays visible while on, whatever the screen: the way back must never disappear.
        bool inRun;
        try { inRun = RunManager.Instance?.IsInProgress ?? false; }
        catch { inRun = false; }
        _autoLayer.Visible = on || (inRun && !OtherSessionPlays());
        if (!_autoLayer.Visible) return;

        (_autoLook, string tip, Color color) = (on, presence) switch
        {
            (true, "playing") => (AutoLook.Playing,
                "Claude joue. Cliquer pour l'arrêter tout de suite et reprendre la main.", AutoPlayingColor),
            (true, "reading") => (AutoLook.Waiting,
                "Claude a la main et lit la partie avant de jouer. Cliquer pour la reprendre.", AutoPlayingColor),
            (true, "loading") => (AutoLook.Waiting,
                "Claude démarre et jouera dès qu'il sera prêt. Cliquer pour annuler.", AutoWaitingColor),
            (true, _) => (AutoLook.Waiting,
                "En attente de Claude. Si rien ne vient, lancer /sts2:auto dans Claude Code, ou cliquer pour annuler.", AutoWaitingColor),
            (false, "ready") => (AutoLook.Ready,
                "Claude est prêt. Cliquer pour lui confier la partie.", AutoReadyColor),
            (false, "loading") => (AutoLook.Waiting,
                "Claude se prépare.", AutoLoadingColor),
            _ => (AutoLook.Absent,
                "Claude est absent. Lancer /sts2:auto dans Claude Code pour qu'il réponde à ce bouton.", AutoAbsentColor)
        };
        if (!on && !string.IsNullOrWhiteSpace(note)) tip = $"Claude a rendu la main\u00a0: {note}\n{tip}";

        bool absent = _autoLook == AutoLook.Absent;
        _autoButton.TooltipText = tip;
        _autoStyle.BgColor = color;
        _autoStyle.SetBorderWidthAll(absent ? 0 : 2);
        if (_autoIcon != null)
        {
            _autoIcon.Modulate = new Color(1f, 1f, 1f, absent ? 0.6f : 1f);
            _autoIcon.QueueRedraw();
        }

        // Right edge, under the top bar and above the end turn button.
        Vector2 screen = _autoButton.GetViewport().GetVisibleRect().Size;
        _autoButton.Size = AutoButtonSize;
        _autoButton.Position = new Vector2(screen.X - AutoButtonSize.X - 16, screen.Y * 0.2f);
    }
}
