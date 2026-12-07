// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Globalization;

namespace KcdMp.Client;

// WO-154 Phase 4.2: a joiner's load is given up only on a responsive main menu, never while the game is busy, and a
// placed world file is deleted only when no load can be reading it (docs/WO-154-findings.md).
//
// The field (another tester): the world transfer was perfect, then the joiner's main thread hung 50+ s at the load.
// The agent waited 20 s for kcd.log's "Loading saved game" -- a line the engine wrote late -- gave up, and deleted the
// world file while the game may still have been reading it. Now the agent asks the game where it is (a tokened Lua
// round trip: a load that holds the main thread answers nothing) and waits while it is busy or loading; three answers
// in a row from a menu (or, before the engine took the load, from the player's own world) abort; a world answer after
// the engine took the load is the load's end, its log line late. mp_join_patient on|off (default on; off = 0.44.0).
public partial class GameBridge
{
    private volatile bool _w154JoinPatient = true;
    private long _w154JoinWaits, _w154JoinWaitAborts, _w154JoinWaitWorlds, _w154JoinDeferredRemovals;

    /// <summary>Where the game is now: menu | world | loading, "busy" when the console did not answer in time.</summary>
    private async Task<string> Wo154WhereNowAsync(int timeoutMs = 4000, bool requireActiveLog = false)
    {
        string r = await AskModAsync("KCD2MP_W154Where", timeoutMs, null,
            requireActiveLog ? _joinEngineLifetime : default, requireActiveLog);
        return r is "menu" or "world" or "loading" ? r : r == "timeout" ? "busy" : "unknown";
    }

    /// <summary>
    /// The engine did not show the load's next step in time (<paramref name="stage"/>: "accept" = the load command,
    /// "gameplay" = the end of the load). True: go on (the step came, or the game answers from the new world);
    /// false: abort (a failed load, a responsive menu, or a game that stayed silent for 15 min).
    /// </summary>
    private async Task<bool> Wo154WaitLoadAsync(JoinerJoin j, string stage)
    {
        Interlocked.Increment(ref _w154JoinWaits);
        var watch = new Wo154Rules.JoinLoadWatch();
        var frozen = new Wo154Rules.FrozenWatch();
        var t0 = DateTime.UtcNow;
        string told = "";
        int unrelatedWorldAnswers = 0;
        var gameplayStarted = j.GameplayStarted!;
        bool Done() => (stage == "accept" && j.LoadStarted!.Task.IsCompleted) || gameplayStarted.Task.IsCompleted;
        Console.WriteLine($"MP-JOIN joiner: join 0x{j.JoinId:x8}: no sign of the load's {(stage == "accept" ? "start" : "end")} yet -- asking the game where it is; it is never given up while it is busy (mp_join_patient)");
        while (true)
        {
            if (j.Abandoned.Task.IsCompleted || !ReferenceEquals(_jj, j)) return false;
            if (Done()) return true;
            if (j.LoadFailed!.Task.IsCompleted) return false;
            string w = await Wo154WhereNowAsync();
            if (j.Abandoned.Task.IsCompleted || !ReferenceEquals(_jj, j)) return false;
            if (Done()) return true;
            double waited = (DateTime.UtcNow - t0).TotalSeconds;
            var v = watch.Feed(w, waited, loadAccepted: j.LoadStarted!.Task.IsCompleted);
            if (_w154JoinFrozen && frozen.Feed(w == "busy", waited, GameCpuSeconds()))
            {
                // the game's own freeze at the loading screen (live L7: the render thread inside the video player's decode
                // wait, the main thread waiting for it; the field's hung join the same): it never ends -- the player restarts
                j.Frozen = true;
                Interlocked.Increment(ref _w154JoinFrozenSeen);
                Console.WriteLine(FormattableString.Invariant($"MP-JOIN joiner: join 0x{j.JoinId:x8}: the game is FROZEN -- busy for {frozen.BusyForS:F0} s and it used {frozen.CpuInWindowS:F2} s of CPU in the last {Wo154Rules.FrozenWatch.WindowS:F0} s (a load uses the CPU all the time) -- the player is told to restart the game; its world file stays until no load can read it"));
                SetJoinUi("failed", Wo154Rules.FrozenLoadText, "frozen", false);
                return false;
            }
            if (w != told)
            {
                told = w;
                Console.WriteLine(FormattableString.Invariant($"MP-JOIN joiner: join 0x{j.JoinId:x8}: the game is {(w == "busy" ? "busy (no answer: a load holds it)" : w)} after {waited:F0} s -- {(v == Wo154Rules.JoinLoadWatch.Verdict.Wait ? "waiting" : v.ToString())}"));
                SetJoinUi("loading", w is "busy" or "loading" ? "Loading your host's world (your game is busy, please wait)..." : "Loading your host's world...");
            }
            switch (v)
            {
                case Wo154Rules.JoinLoadWatch.Verdict.InWorld:
                    if (LoadSequenceEnabled)
                    {
                        // A responsive old world can also look loaded during an in-world rejoin.
                        string save = await AskModAsync("KCD2MP_Wo125LastLoaded", 4000);
                        lock (_joinGate)
                        {
                            if (j.Abandoned.Task.IsCompleted || !ReferenceEquals(_jj, j) ||
                                !_worldLoad.IsCurrent(j.LoadGeneration)) return false;
                            if (Done()) return true;
                            if (!save.Equals("last=" + j.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                if (++unrelatedWorldAnswers >= Wo154Rules.JoinLoadWatch.IdleAnswersToAbort) return false;
                                break;
                            }
                            Wo124OnGameplayStartedCore(confirmedByGameQuery: true);
                        }
                    }
                    Interlocked.Increment(ref _w154JoinWaitWorlds);
                    Console.WriteLine($"MP-JOIN joiner: join 0x{j.JoinId:x8}: the game answers from the loaded world -- the load went through (its log line came late or not at all)");
                    if (j.GameplayUtc == default) j.GameplayUtc = DateTime.UtcNow;
                    gameplayStarted.TrySetResult(true);
                    return true;
                case Wo154Rules.JoinLoadWatch.Verdict.Abort:
                    Interlocked.Increment(ref _w154JoinWaitAborts);
                    Console.WriteLine($"MP-JOIN joiner: join 0x{j.JoinId:x8}: the game answers from {(w == "menu" ? "the main menu" : "its own world")}, not loading ({Wo154Rules.JoinLoadWatch.IdleAnswersToAbort} times) -- the load never took");
                    return false;
                case Wo154Rules.JoinLoadWatch.Verdict.GaveUpBusy:
                    Interlocked.Increment(ref _w154JoinWaitAborts);
                    Console.WriteLine(FormattableString.Invariant($"MP-JOIN joiner: join 0x{j.JoinId:x8}: the game gave no usable answer for {Wo154Rules.JoinLoadWatch.MaxWaitS:F0} s -- giving the join up (its world file stays until no load can read it)"));
                    return false;
            }
            await Task.Delay(2000);
        }
    }

    // Phase 4.2: mp_join_frozen on|off (default on) -- a load busy with no CPU is the game's own freeze: the player is told
    private volatile bool _w154JoinFrozen = true;
    private long _w154JoinFrozenSeen;
    // Phase 4.2: mp_join_stopvideo on|off (default on) -- the main menu's video is stopped before a join's load from the menu
    private volatile bool _w154JoinStopVideo = true;
    private long _w154JoinVideoStops;
    private const int W154StopVideoSettleMs = 1500;

    /// <summary>The game process's total CPU seconds (the Modding Tools build's KingdomCome.exe), or null when not readable.</summary>
    private static double? GameCpuSeconds()
    {
        try
        {
            var ps = System.Diagnostics.Process.GetProcessesByName("KingdomCome");
            try
            {
                if (ps.Length != 1) return null;   // none, or two games: no reading (never declares a freeze)
                return ps[0].TotalProcessorTime.TotalSeconds;
            }
            finally { foreach (var p in ps) p.Dispose(); }
        }
        catch { return null; }
    }

    /// <summary>
    /// A placed world file the join is done with. Once a command could cross the console boundary, an actual
    /// loaded or failed engine event of this attempt is needed before removing the file.
    /// </summary>
    private bool Wo154RemovePlacedLater(JoinerJoin j, string path)
    {
        if (!_retainedJoinWorlds.MayRemove(path, j)) return true;
        if (JoinSaveReadEnded(j)) return false;
        if (Interlocked.Exchange(ref j.RemovalScheduled, 1) != 0) return true;
        Interlocked.Increment(ref _w154JoinDeferredRemovals);
        Console.WriteLine($"MP-JOIN joiner: join 0x{j.JoinId:x8}: {SaveDisplay(path)} is kept until no load can be reading it");
        if (j.EngineReceipt is { } receipt) _ = WaitForJoinSaveReleaseAsync(j, path, receipt);
        return true;
    }

    private async Task WaitForJoinSaveReleaseAsync(JoinerJoin join, string path, JoinEngineReceipt receipt)
    {
        try
        {
            if (join.LoadDispatchInFlight) await join.DispatchEnded.Task.WaitAsync(_joinEngineLifetime);
            await WaitForJoinReceiptAsync(receipt.Terminal.Task,
                $"MP-JOIN joiner: join 0x{join.JoinId:x8}: {SaveDisplay(path)} kept -- no engine confirmation that the load has finished");
            if (TryDeletePlacedJoinWorld(join, path))
            {
                if (join.PlacedPath == path) join.PlacedPath = null;
                Console.WriteLine($"MP-JOIN joiner: join 0x{join.JoinId:x8}: removed {SaveDisplay(path)} after the engine reported completion for that file");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Console.WriteLine($"MP-JOIN joiner: keeping {SaveDisplay(path)}: {ex.GetType().Name}");
        }
        finally { receipt.Dispose(); }
    }

    // ---- Phase 4.1: the host's join bar through the engine's hold ----------------------------------------------------
    // The old bar is DrawText rows the mod's 8 ms timer draws; while the engine holds the world no timer runs, and the
    // field's bar was set, updated once and gone for the hold's 77 s. A console call does run during the hold (L1:
    // hud.ShowTutorial pushed then showed and updated 40% -> 70%), so the agent pushes the game's own tutorial panel
    // with the same text (KCD2MP_JoinBarText): on a stage change, at 25% steps of the transfer (3 s apart at most once),
    // and every 15 s while the partner loads; hidden when the join ends. The panel queues and fades on every push
    // (the dice board's lesson): each push flushes the queue first, and pushes stay rare. mp_join_panel on|off.
    private volatile bool _w154JoinPanel = true;
    private string _w154PanelPhase = "";
    private uint? _w154PanelJoinId;
    private int _w154PanelBucket = -1;
    private long _w154PanelAt, _w154PanelPhaseSince, _w154PanelPushes;
    private readonly object _w154PanelGate = new();

    /// <summary>Host: the panel for this join's stage, pushed when it is due (the 1 s tick and every progress step call it).</summary>
    private void Wo154HostJoinPanel(HostJoin? j)
    {
        if (!_w154JoinPanel || j is not { PausedUtc: not null }) return;
        string phase = j.Phase switch { "saving" => "saving", "sending" => "sending", "waiting-ready" => "loading", _ => "" };
        if (phase == "") return;
        long now = Environment.TickCount64;
        int pct = phase == "sending" ? Math.Clamp(j.SentPct, 0, 100) : phase == "loading" ? 100 : 0;
        int bucket = phase == "sending" ? pct / 25 : -1;
        long stageS;
        lock (_w154PanelGate)
        {
            if (!ReferenceEquals(_hostJoin, j)) return;
            bool newPhase = _w154PanelJoinId != j.JoinId || phase != _w154PanelPhase;
            _w154PanelJoinId = j.JoinId;
            if (newPhase) _w154PanelPhaseSince = now;
            bool due = newPhase || (bucket != _w154PanelBucket && now - _w154PanelAt >= 3000) || now - _w154PanelAt >= 15000;
            if (!due) return;
            stageS = (now - _w154PanelPhaseSince) / 1000;
            _w154PanelPhase = phase; _w154PanelBucket = bucket; _w154PanelAt = now;
        }
        Interlocked.Increment(ref _w154PanelPushes);
        _ = ExecLuaAsync(FormattableString.Invariant(
            $"if KCD2MP_W154JoinPanel then KCD2MP_W154JoinPanel(\"{EscapeLua(j.Partner)}\", \"{phase}\", {pct}, {stageS}, \"{j.JoinId:x8}\") end"));
    }

    /// <summary>Host: the player switched the panel off. Join completion hides it inside the matching Lua resume.</summary>
    private void Wo154HostJoinPanelHide(string why)
    {
        lock (_w154PanelGate)
        {
            if (_w154PanelPhase == "") return;
            _w154PanelJoinId = null;
            _w154PanelPhase = ""; _w154PanelBucket = -1;
        }
        _ = ExecLuaAsync($"if KCD2MP_W154JoinPanelHide then KCD2MP_W154JoinPanelHide(\"{EscapeLua(why)}\") end");
    }

    private string Wo154JoinStatsText() => FormattableString.Invariant(
        $"join_patient={(_w154JoinPatient ? "on" : "off")} join_frozen={(_w154JoinFrozen ? "on" : "off")} frozen_seen={Interlocked.Read(ref _w154JoinFrozenSeen)} join_stopvideo={(_w154JoinStopVideo ? "on" : "off")} video_stops={Interlocked.Read(ref _w154JoinVideoStops)} join_waits={_w154JoinWaits} join_wait_aborts={_w154JoinWaitAborts} join_wait_worlds={_w154JoinWaitWorlds} placed_deferred={_w154JoinDeferredRemovals} join_panel={(_w154JoinPanel ? "on" : "off")} panel_pushes={_w154PanelPushes}");
}

