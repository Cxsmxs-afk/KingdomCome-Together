// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace KcdMp.Client;

/// <summary>
/// WO-122 -- shared-world foundations, the agent half (docs/WO-122-findings.md).
///
/// Phase 1 (ships ON, mp_owner_death): on the joiner, an NPC the owner streams
/// dead while this world's copy reads ALIVE is killed here, whatever the local
/// copy says and however it got alive again (a load). The mod reads the local
/// state and asks (npc_owner_dead, throttled); this file applies it through the
/// WO-86 route. One-way: nothing here ever revives anything.
///
/// Phases 2-4 (only with mp_shared_world on -- the default since 0.30.0):
///   * joiner: the named script save lock kcdmp_host_only, held while connected
///     as the joiner, re-asserted after every load and read back every second;
///     released on disconnect so a solo game saves as before;
///   * host: an autosave every mp_autosave_minutes through the engine's own
///     queue (Game.SaveGameViaResting = EnqueueAutoSave, code-verified), and a
///     world save on demand that returns the file it wrote;
///   * host: every save the game writes (any type) is seen landing in the saves
///     folder, verified (WhsSave.Verify) and announced as WorldSaved (0x46).
///
/// Paths in log lines are written as playlineN/file.whs, never the absolute
/// path: the saves folder sits under the account's profile folder.
/// </summary>
public partial class GameBridge
{
    // 0.30.0: the shared world is ON by default (the maintainer's rule for this
    // and every later build). The mod's wo122_cfg mirror overrides it at load.
    public const bool SharedWorldDefault = true;
    public const bool OwnerDeathDefault = true;
    public const int AutosaveMinutesDefault = 5;

    // ---- mirrors of the mod's WO-122 toggles (Lua emits wo122_cfg) ---------
    private volatile bool _sharedWorld = SharedWorldDefault;
    private volatile bool _ownerDeath = OwnerDeathDefault;
    private volatile int _autosaveMinutes = AutosaveMinutesDefault;

    private Stream? _wo122Stream;
    private CancellationToken _wo122Ct;
    private volatile bool _wo122Connected;
    private volatile bool _lockHeld;            // we asked the mod to hold kcdmp_host_only
    private volatile bool _lockSwept;           // this connection has cleared any lock an earlier agent left
    private int _lockAsserts;
    private DateTime _lastWorldSaveUtc = DateTime.MinValue;
    private uint _worldSavedSeq;
    private int _worldSaveBusy;
    private readonly object _saveWaitGate = new();
    private sealed class WorldSaveRequest(HostJoin? join, string why, CancellationToken stop, bool transferSample)
    {
        public readonly HostJoin? Join = join;
        public readonly bool TransferSample = transferSample && why == "join" && join != null;
        public readonly string Phase = why == "join" ? "saving" : "deferred";
        public readonly string? Ticket = join == null ? null : "j1:" + Guid.NewGuid().ToString("N");
        public readonly CancellationToken Stop = stop;
        public readonly TaskCompletionSource<ObservedSave> File = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SaveDispatch? Dispatch;
    }

    internal sealed record HostSaveOrder(Guid Attempt, Guid Agent, uint JoinId, uint World, ulong Generation,
        long PipeRevision, long? LogIncarnation, string Ticket, string Phase, Guid Marker);

    // Callers serialize admission and retirement with _saveWaitGate then _joinGate.
    internal sealed class OpenHostSaveOrders
    {
        private readonly HashSet<HostSaveOrder> _orders = [];
        public bool Any => _orders.Count != 0;
        public bool Admit(HostSaveOrder order) => _orders.Count < 2 && _orders.Add(order);
        public bool Confirmed(HostSaveOrder order) => _orders.Remove(order);
        public bool Refused(HostSaveOrder order) => _orders.Remove(order);
    }

    private sealed class SaveDispatch(HostSaveOrder order)
    {
        public readonly HostSaveOrder Order = order;
        public Action? StopObservation;
        public readonly TaskCompletionSource<(string Path, byte[] Image)> Terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private WorldSaveRequest? _saveWaiter;

    private bool JoinSaveCurrent(WorldSaveRequest request) =>
        ReferenceEquals(Volatile.Read(ref _saveWaiter), request) && request.Join is { } join &&
        ReferenceEquals(_hostJoin, join) && join.Phase == request.Phase && join.CancelReason == null &&
        !request.Stop.IsCancellationRequested && Wo137ActionCurrent(join.QuestScope);


    private FileSystemWatcher? _savesWatcher;
    private string? _savesDir;
    private readonly ConcurrentDictionary<string, long> _saveEventAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _saveSettling = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastObservedMd5;

    /// <summary>A verified world save. FullPath stays on this machine (never logged); Seq is its WorldSaved seq once announced.</summary>
    private sealed record ObservedSave(string Display, byte Kind, byte Playline, ushort Idx, byte[] Md5, int Bytes, DateTime AtUtc, string FullPath, uint Seq = 0, byte[]? MarkedImage = null);

    // ------------------------------------------------------------------ lifecycle

    private void Wo122OnConnect(Stream stream, CancellationToken ct)
    {
        _wo122Stream = stream;
        _wo122Ct = ct;
        _wo122Connected = true;
        _lockSwept = false;
        _lastWorldSaveUtc = DateTime.UtcNow;   // the first scheduled save is N minutes into the session
        Wo122EnsureWatcher();
        // The mod emits wo122_cfg at its init and on every toggle; an agent that
        // starts (or restarts) later would keep its defaults. Ask for the current state.
        _ = ExecLuaAsync("if KCD2MP_Wo122CfgEmit then KCD2MP_Wo122CfgEmit() end");
        _ = Wo122LoopAsync(ct);
    }

    /// <summary>
    /// WO-179 0.3: the agent is exiting -- the host-only save lock goes back to the game now (synchronously, at most
    /// 1.5 s). A killed agent cannot do this; the mod's lease (20 s without a renewal) releases it then.
    /// </summary>
    public void ReleaseSaveLockOnExit(string why)
    {
        if (!_lockHeld) return;
        try
        {
            _lockHeld = false;
            Console.WriteLine($"MP-SAVELOCK releasing kcdmp_host_only (why={why}) -- the agent exits; this machine saves as before");
            ExecLuaAsync($"if KCD2MP_HostOnlyLock then KCD2MP_HostOnlyLock(false, \"{why}\") end").Wait(1500);
        }
        catch (Exception ex) { Console.WriteLine($"MP-SAVELOCK exit release failed ({ex.GetType().Name}) -- the mod's lease releases it within 20 s"); }
    }

    private async Task Wo122OnDisconnectAsync()
    {
        _wo122Connected = false;
        _wo122Stream = null;
        // WO-211 A.1: a joiner holding in the host's world for the link keeps the lock (a save now would be a copy of the host's world)
        if (_lockHeld && !LinkHeld && !HostAbsentPause && !_returningFromSharedWorld) await Wo122SetLockAsync(false, "disconnect");
        else if (_lockHeld) Console.WriteLine("MP-SAVELOCK kept through the link hold (WO-211 A.1): this game is still in the host's world");
        await Wo133OnDisconnectAsync();   // WO-133: the old quest layer is back outside a session
    }

    private async Task Wo122LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct); } catch { return; }
            try
            {
                // Phase 2: the joiner's lock. Role unknown (no CombatRole yet) = do nothing:
                // a host must never lock its own saves for the first second of a session.
                bool want = Wo122WantLock();
                if (want) await Wo122SetLockAsync(true, "tick");
                else if (_lockHeld) await Wo122SetLockAsync(false, _sharedWorld ? "not-the-joiner" : "shared-world-off");
                else if (!_lockSwept && _combatRoleApplied)
                {
                    // An agent killed while it held the lock leaves it in the game until the
                    // next load. The first tick of a connection that is not a joiner clears it
                    // (the mod logs only if there was one to remove).
                    _lockSwept = true;
                    await ExecLuaAsync("if KCD2MP_HostOnlyLock then KCD2MP_HostOnlyLock(false, \"agent-start\") end");
                }
                if (want) _lockSwept = true;

                await Wo133TickAsync();   // WO-133: the shared-world quest gate to the mod

                // Phase 3: the host's scheduled world save -- WO-178: only while mp_world_autosave is on (default off: saving is the
                // player's choice; the game's own saves still reach the joiner through the folder watch)
                if (_w178WorldAutosave && _sharedWorld && _combatRoleApplied && _isDamageAuthority && _autosaveMinutes > 0
                    && (DateTime.UtcNow - _lastWorldSaveUtc).TotalMinutes >= _autosaveMinutes
                    && Volatile.Read(ref _worldSaveBusy) == 0
                    && !Wo123HostJoinActive)   // WO-123: never a scheduled save while a join holds the world
                {
                    _ = RequestWorldSaveAsync("schedule");
                }
            }
            catch (Exception ex) { Console.WriteLine($"MP-WO122 tick failed: {ex.Message}"); }
        }
    }

    // WO-124: the session mode is the host's (JoinerSharedEffective), and with a
    // host that announces it the lock is held only while this game's world IS
    // the host's (after a join). Without the announcement (an older host, the
    // WO-122 synthetic runs) it is held as WO-122 shipped it.
    private bool Wo122WantLock() => _returningFromSharedWorld || HostAbsentPause || (_joinedWorld && LinkHeld) ||
        (JoinerSharedEffective && _wo122Connected && _combatRoleApplied && !_isDamageAuthority && (!_hostModeKnown || _joinedWorld));

    private void Wo122OnGameplayStarted()
    {
        // Every load wipes every script lock (WO-112 s3.6, observed). Put it back
        // at once rather than on the next tick.
        if (Wo122WantLock())
        {
            Console.WriteLine("MP-SAVELOCK load finished (Gameplay started) -- re-asserting kcdmp_host_only now");
            _ = Wo122SetLockAsync(true, "after-load");
        }
    }

    private void Wo122OnAutoSaveRefused(string lockName)
    {
        if (lockName != "kcdmp_host_only") return;   // someone else's lock: not ours to explain
        Console.WriteLine("MP-SAVELOCK the engine refused an autosave on this joiner (kcdmp_host_only) -- telling the player");
        _ = ExecLuaAsync("if KCD2MP_SaveRefused then KCD2MP_SaveRefused(\"autosave\") end");
    }

    /// <summary>
    /// The mod adds (or removes) the lock and READS IT BACK: a second add of the
    /// same name must be refused by the engine, which is what "held" means. The
    /// mod logs MP-SAVELOCK on every change and on any failed read-back.
    /// </summary>
    private async Task Wo122SetLockAsync(bool on, string why)
    {
        if (on && !_lockHeld)
        {
            Interlocked.Increment(ref _lockAsserts);
            Console.WriteLine($"MP-SAVELOCK joiner: holding kcdmp_host_only (why={why}) -- only the host saves this world");
        }
        else if (!on && _lockHeld)
            Console.WriteLine($"MP-SAVELOCK releasing kcdmp_host_only (why={why}) -- this machine saves as before");
        _lockHeld = on;
        try { await ExecLuaAsync($"if KCD2MP_HostOnlyLock then KCD2MP_HostOnlyLock({(on ? "true" : "false")}, \"{why}\") end"); }
        catch (Exception ex) { Console.WriteLine($"MP-SAVELOCK could not reach the mod: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ mod events

    /// <summary><c>wo122_cfg shared_world=off owner_death=on autosave_min=5</c>.</summary>
    private void Wo122OnCfgEvent(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg)) return;
        bool wasShared = _sharedWorld;
        foreach (var kv in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            string k = kv[..eq], v = kv[(eq + 1)..];
            switch (k)
            {
                case "shared_world": _sharedWorld = v == "on"; break;
                case "owner_death": _ownerDeath = v == "on"; break;
                case "autosave_min": if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)) _autosaveMinutes = Math.Clamp(m, 0, 120); break;
            }
        }
        Console.WriteLine(FormattableString.Invariant(
            $"MP-WO122 cfg shared_world={On(_sharedWorld)} owner_death={On(_ownerDeath)} autosave_minutes={_autosaveMinutes} role={(!_combatRoleApplied ? "unknown" : _isDamageAuthority ? "host" : "joiner")} connected={On(_wo122Connected)}"));
        if (wasShared != _sharedWorld)
        {
            Wo124OnSharedWorldChanged();   // WO-124: tell the peers the new session mode
            Wo122EnsureWatcher();
            if (_sharedWorld) _lastWorldSaveUtc = DateTime.UtcNow;
        }
    }

    private void Wo122OnEvent(string name, string? arg)
    {
        switch (name)
        {
            case "npc_owner_dead":
            {
                // "<npc> <x> <y> <z> <owner>" -- the mod read this world's copy ALIVE
                // while the owner's stream says dead.
                var p = (arg ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 1 || !NpcNamePattern.IsMatch(p[0]) || p[0].Length > Protocol.MaxNpcNameLen)
                {
                    Console.WriteLine($"MP-OWNERDEATH malformed request '{arg}'");
                    return;
                }
                string npc = p[0];
                byte owner = p.Length > 4 && byte.TryParse(p[4], out var o) ? o : (byte)0xFF;
                string refused = !_ownerDeath ? "mp_owner_death off"
                               : !_npcDeathSyncEnabled ? "mp_npc_deathsync off"
                               : !_wo122Connected ? "no session"
                               : _combatRoleApplied && _isDamageAuthority ? "this machine is the host (its own world is the truth)"
                               : "";
                if (refused != "")
                {
                    Console.WriteLine($"MP-OWNERDEATH npc={npc} owner={owner} not applied: {refused}");
                    return;
                }
                Console.WriteLine($"MP-OWNERDEATH npc={npc} owner={owner} local=alive stream=dead -> applying the owner's death");
                _ = ApplyRemoteNpcDeathAsync(npc, null, owner, "owner-death (local copy alive)", _wo122Ct, bypassDedupe: true);
                return;
            }
            case "world_save_request":
                _ = RequestWorldSaveAsync(string.IsNullOrWhiteSpace(arg) ? "manual" : arg.Trim());
                return;
        }
    }

    // ------------------------------------------------------------------ Phase 3/4: the host's world saves

    /// <summary>
    /// WO-122 Phase 4 (and the Phase 3 schedule): ask the engine for a save of
    /// the host's world and wait for the file. The engine picks the moment
    /// (EnqueueAutoSave fires when CanSave passes: not mid-cutscene, skip or
    /// death); the request is repeated every 5 s for up to a minute in case
    /// the engine discarded it. Returns the verified file, or null.
    /// </summary>
    private async Task<string?> RequestWorldSaveAsync(string why) => (await RequestWorldSaveCoreAsync(why))?.Display;

    /// <summary>The request itself; WO-123's join takes the file (path, md5, WorldSaved seq) from here.</summary>
    private async Task<ObservedSave?> RequestWorldSaveCoreAsync(string why, HostJoin? join = null, CancellationToken ct = default, bool transferSample = false)
    {
        if (!_sharedWorld || !_combatRoleApplied || !_isDamageAuthority)
        {
            string cause = !_sharedWorld ? "mp_shared_world off" : !_combatRoleApplied ? "role unknown (no session)" : "this machine is not the host";
            Console.WriteLine($"MP-WORLDSAVE request why={why} refused: {cause}");
            _ = ExecLuaAsync($"if KCD2MP_WorldSaveDone then KCD2MP_WorldSaveDone(false, \"\", \"{why}\", 0, 0, \"{cause}\") end");
            return null;
        }
        if (Interlocked.CompareExchange(ref _worldSaveBusy, 1, 0) != 0)
        {
            Console.WriteLine($"MP-WORLDSAVE request why={why} skipped: a request is already waiting for its file");
            return null;
        }
        var t0 = DateTime.UtcNow;
        using var stop = join == null ? null : CancellationTokenSource.CreateLinkedTokenSource(
            ct, join.Cts.Token, join.QuestScope.LoadStop, join.QuestScope.RelayStop);
        var token = stop?.Token ?? ct;
        var request = new WorldSaveRequest(join, why, token, transferSample);
        var transferLease = request.TransferSample ? join?.TransferLease : null;
        using var cancelTransfer = transferLease == null ? default : token.Register(transferLease.Revoke);
        lock (_saveWaitGate) Volatile.Write(ref _saveWaiter, request);
        try
        {
            Wo122EnsureWatcher();
            for (int attempt = 1; attempt <= 12; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (join != null && !JoinSaveCurrent(request)) return null;
                string call = join == null
                    ? $"if KCD2MP_HostWorldSave then KCD2MP_HostWorldSave(\"{why}\", {attempt}, \"\") end"
                    : $"if KCD2MP_JoinWorldSaveV1 then KCD2MP_JoinWorldSaveV1(\"{why}\", {attempt}, \"{join.JoinId:x8}\", \"{request.Ticket}\", \"{join.QuestScope.LoadGeneration}\") end";
                await ExecLuaAsync(call, token);
                ObservedSave s;
                try { s = await request.File.Task.WaitAsync(TimeSpan.FromSeconds(5), token); }
                catch (TimeoutException)
                {
                    Console.WriteLine($"MP-WORLDSAVE why={why} attempt={attempt}: no verified file 5 s after the request -- asking again (the engine may be unable to save right now)");
                    continue;
                }
                if (join != null && !JoinSaveCurrent(request)) return null;
                double ms = (s.AtUtc - t0).TotalMilliseconds;
                Console.WriteLine(FormattableString.Invariant(
                    $"MP-WORLDSAVE done why={why} file={s.Display} attempts={attempt} request_to_verified_ms={ms:F0} bytes={s.Bytes} md5={Convert.ToHexString(s.Md5).ToLowerInvariant()} verify=ok"));
                _ = ExecLuaAsync(FormattableString.Invariant(
                    $"if KCD2MP_WorldSaveDone then KCD2MP_WorldSaveDone(true, \"{s.Display}\", \"{why}\", {attempt}, {ms:F0}, \"ok\") end"));
                return s;
            }
            Console.WriteLine($"MP-WORLDSAVE why={why} gave up after 12 requests over 60 s");
            _ = ExecLuaAsync($"if KCD2MP_WorldSaveDone then KCD2MP_WorldSaveDone(false, \"\", \"{why}\", 12, 60000, \"no file\") end");
            return null;
        }
        finally
        {
            transferLease?.Revoke();
            lock (_saveWaitGate) _saveWaiter = null;
            _lastWorldSaveUtc = DateTime.UtcNow;   // a failed request waits a full period too, rather than retrying every second
            Volatile.Write(ref _worldSaveBusy, 0);
        }
    }

    // ------------------------------------------------------------------ the saves folder

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);
    private static readonly Guid FolderIdSavedGames = new("4C5C32FF-BB9D-43b0-B5B4-2D72E54EAAA4");

    /// <summary>&lt;Saved Games&gt;\KingdomCome2\saves (the engine's "User folder" + saves), or null.</summary>
    internal static string? ResolveSavesDir()
    {
        // WO-206 A.2: a test-bench copy uses the folder its own engine names (its user folder, "(1)" and all)
        if (BenchInstance.Id is not null)
        {
            string? bench = Environment.GetEnvironmentVariable("KCDMP_SAVES_DIR") is { Length: > 0 } e ? e : BenchInstance.SavesDirFromLog(KcdLogLocator.Find());
            return bench is not null && Directory.Exists(bench) ? bench : null;
        }
        string? root = null;
        try
        {
            if (SHGetKnownFolderPath(FolderIdSavedGames, 0, IntPtr.Zero, out var p) == 0)
            {
                root = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
            }
        }
        catch (Exception caughtFailure) { Faults.ReportThrottled("saves-known-folder", caughtFailure); }
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
        string dir = Path.Combine(root, "KingdomCome2", "saves");
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>playline1/autosave042.whs -- never the absolute path.</summary>
    public static string SaveDisplay(string path) =>
        $"{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileName(path)}";

    /// <summary>The watcher runs only while mp_shared_world is on: dormant means nothing new happens.</summary>
    private void Wo122EnsureWatcher()
    {
        // WO-124: a joiner in its host's world watches too (its own toggle may be off).
        if (!_sharedWorld && !_joinedWorld)
        {
            if (_savesWatcher is not null)
            {
                _savesWatcher.EnableRaisingEvents = false;
                _savesWatcher.Dispose();
                _savesWatcher = null;
                Console.WriteLine("MP-WORLDSAVE saves-folder watch stopped (mp_shared_world off)");
            }
            return;
        }
        if (_savesWatcher is not null) return;
        _savesDir ??= ResolveSavesDir();
        if (_savesDir is null)
        {
            Console.WriteLine("MP-WORLDSAVE no saves folder found (<Saved Games>/KingdomCome2/saves) -- world saves cannot be seen");
            return;
        }
        try
        {
            var w = new FileSystemWatcher(_savesDir, "*.whs")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Created += (_, e) => OnSaveFileEvent(e.FullPath);
            w.Changed += (_, e) => OnSaveFileEvent(e.FullPath);
            w.Renamed += (_, e) => OnSaveFileEvent(e.FullPath);
            w.EnableRaisingEvents = true;
            _savesWatcher = w;
            Console.WriteLine("MP-WORLDSAVE watching <saves> for world saves (mp_shared_world on)");
        }
        catch (Exception ex) { Console.WriteLine($"MP-WORLDSAVE could not watch the saves folder: {ex.Message}"); }
    }

    internal TimeProvider WorldSaveSettleTime { private get; init; } = TimeProvider.System;

    private long WorldSaveSettleNowMs() =>
        (long)WorldSaveSettleTime.GetElapsedTime(0, WorldSaveSettleTime.GetTimestamp()).TotalMilliseconds;

    private void OnSaveFileEvent(string path)
    {
        if (WorldSaved.ParsePath(path) is null) return;   // not an engine-named save (e.g. a transient mpworld file)
        _saveEventAt[path] = WorldSaveSettleNowMs();
        var request = Volatile.Read(ref _saveWaiter);
        var dispatch = request == null ? null : Volatile.Read(ref request.Dispatch);
        if (request?.Join != null && dispatch == null) request = null;
        if (_saveSettling.TryAdd(path, 0)) _ = SettleSaveAsync(path, request, dispatch);
    }

    /// <summary>Wait for the writer to finish (no event for 600 ms), then verify; the game writes a save in well under a second.</summary>
    private async Task SettleSaveAsync(string path, WorldSaveRequest? request, SaveDispatch? dispatch)
    {
        try
        {
            string display = SaveDisplay(path);
            WhsSave.VerifyResult? last = null;
            const int quietMs = 600, retryMs = 500, timeoutMs = 20_000;
            long started = WorldSaveSettleNowMs(), deadline = started + timeoutMs, nextProbe = started;
            while (true)
            {
                long now = WorldSaveSettleNowMs();
                long lastWrite = _saveEventAt.TryGetValue(path, out var at) ? at : started;
                long due = Math.Max(nextProbe, lastWrite + quietMs);
                if (now > deadline || due > deadline) break;
                if (due > now)
                {
                    // A fresh change can move the quiet deadline. Recheck before reading the file.
                    await Task.Delay(TimeSpan.FromMilliseconds(due - now), WorldSaveSettleTime);
                    continue;
                }
                last = WhsSave.VerifyFile(path);
                if (last.Ok) break;
                nextProbe = WorldSaveSettleNowMs() + retryMs;
            }
            if (last is null || !last.Ok)
            {
                Console.WriteLine($"MP-WORLDSAVE {display} did not verify within 20 s: {last?.Reason ?? "still being written"}");
                return;
            }
            var id = WorldSaved.ParsePath(path)!.Value;
            var md5 = Convert.FromHexString(last.Md5);
            if (_lastObservedMd5 == last.Md5) return;   // the same file seen again (Changed fires more than once)
            _lastObservedMd5 = last.Md5;
            int bytes = (int)new FileInfo(path).Length;
            var obs = new ObservedSave(display, id.Kind, id.Playline, id.Idx, md5, bytes, DateTime.UtcNow, path);
            await OnWorldSaveObservedAsync(obs, request, dispatch);
        }
        catch (Exception ex) { Console.WriteLine($"MP-WORLDSAVE settle failed for {SaveDisplay(path)}: {ex.Message}"); }
        finally { _saveSettling.TryRemove(path, out _); }
    }

    private async Task OnWorldSaveObservedAsync(ObservedSave s, WorldSaveRequest? request, SaveDispatch? dispatch)
    {
        string kind = Protocol.SaveKindName(s.Kind);
        // WO-211 A.2: the final snapshot of a leave after a dropped link is written AFTER the session ended (the field: its quicksave came
        // 1.6 s after the drop, read as "no session" -- the wait never heard of it and cancelled at 15 s): a pending snapshot wait takes it
        bool snapWaiting;
        lock (_snapGate) snapWaiting = _snapWait is not null;
        if (snapWaiting && !_wo122Connected && W211Fix("snapshot_after_drop")
            && Wo125OnJoinerSaveObserved(s.FullPath))
        {
            Interlocked.Increment(ref _w211SnapAfterDrop);
            Console.WriteLine($"MP-WORLDSAVE observed {s.Display} ({kind}, {s.Bytes} B, verify ok) -- the final snapshot of a leave after the link dropped (WO-211 A.2)");
            return;
        }
        if (_combatRoleApplied && _wo122Connected && !_isDamageAuthority)
        {
            // WO-125: the snapshot reader or a retained guest save.
            if (Wo125OnJoinerSaveObserved(s.FullPath)) return;
            // The lock should make this impossible on the joiner (QuickSave passes a
            // script lock, and nothing in the mod calls it). Loud, for the next WO.
            Console.WriteLine($"MP-SAVELOCK LEAK a {kind} was written on this joiner: {s.Display} (lock held={On(_lockHeld)})");
            await ExecLuaAsync($"if KCD2MP_SaveLeak then KCD2MP_SaveLeak(\"{s.Display}\") end");
            return;
        }
        if (!(_combatRoleApplied && _isDamageAuthority && _wo122Stream is Stream stream))
        {
            Console.WriteLine($"MP-WORLDSAVE observed {s.Display} ({kind}, {s.Bytes} B, verify ok) -- no session as the host, not announced");
            return;
        }
        _lastWorldSaveUtc = s.AtUtc;
        Wo192OnHostSaved(s.Display);   // WO-192: any host save starts the next autosave interval
        var ws = new WorldSaved(++_worldSavedSeq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), s.Kind, s.Playline, s.Idx, s.Md5);
        var body = ws.Encode();
        var pkt = new byte[3 + body.Length];
        pkt[0] = Protocol.WorldSavedUp;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(1), (ushort)body.Length);
        body.CopyTo(pkt, 3);
        bool announced = false;
        try
        {
            await WritePacketAsync(stream, pkt, _wo122Ct);
            announced = true;
            int gen = (_transport as LogTailGameTransport)?.LastSaveGenerationMs ?? 0;
            Console.WriteLine($"MP-WORLDSAVE saved {s.Display} ({kind}, {s.Bytes} B, verify ok, engine generation_ms={gen}) -> WorldSaved seq={ws.Seq} md5={Convert.ToHexString(s.Md5)[..8].ToLowerInvariant()}");
        }
        catch (Exception ex) { Console.WriteLine($"MP-WORLDSAVE WorldSaved not sent for {s.Display}: {ex.Message}"); }
        Wo125HostIdentify(s.FullPath, loaded: false, "saved");   // WO-125: the world's identity and the branch, before a join takes the file
        // WO178 requests ManualSave for both scoped join phases. Other kinds remain world notifications.
        if (request?.Join != null && (s.Kind != Protocol.SaveKindManual || dispatch == null || !JoinSaveCurrent(request) ||
            !await dispatch.Accepted.Task.WaitAsync(request.Stop))) return;
        if (request is { TransferSample: true })
        {
            if (!announced || _savesDir is not string root || dispatch == null ||
                _transport is not LogTailGameTransport engine || engine.EngineLogIncarnation != dispatch.Order.LogIncarnation) return;
            var receipt = await dispatch.Terminal.Task.WaitAsync(request.Stop);
            if (!string.Equals(s.FullPath, receipt.Path, H21PathComparison) ||
                !string.Equals(WhsSave.Verify(receipt.Image).Md5, Convert.ToHexString(s.Md5), StringComparison.OrdinalIgnoreCase) ||
                engine.EngineLogIncarnation != dispatch.Order.LogIncarnation) return;
            s = s with { MarkedImage = receipt.Image };
        }
        lock (_saveWaitGate)
        {
            if (request != null && ReferenceEquals(_saveWaiter, request) &&
                (request.Join == null || announced && ReferenceEquals(Volatile.Read(ref request.Dispatch), dispatch) && JoinSaveCurrent(request)))
                request.File.TrySetResult(s with { Seq = ws.Seq });
        }
    }

    internal static byte[]? ReadMarkedJoinImage(string root, string path, Guid nonce, byte[]? md5, int? expectedSize = null)
    {
        try
        {
            if (nonce == Guid.Empty || !Path.IsPathFullyQualified(path) ||
                H21EngineSavePath(root, path) is not string full || !string.Equals(full, path, H21PathComparison) ||
                WorldSaved.ParsePath(full) is not { Kind: Protocol.SaveKindManual } slot ||
                !LocalStartCheckpointStore.SafeDirectory(Path.GetDirectoryName(full)!) ||
                !LocalStartCheckpointStore.SafeFile(full)) return null;
            using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            if ((expectedSize.HasValue && file.Length != expectedSize) || file.Length is <= 72 or > Protocol.WorldMaxBytes) return null;
            Span<byte> prefix = stackalloc byte[8];
            file.ReadExactly(prefix);
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix[4..]);
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(prefix) != uint.MaxValue ||
                length is <= 0 or > (1 << 20) || length + 72L >= file.Length) return null;
            var header = new byte[length];
            file.ReadExactly(header);
            using var input = new MemoryStream(header, writable: false);
            using var xml = System.Xml.XmlReader.Create(input, new System.Xml.XmlReaderSettings
                { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            // WHS uses Cry-XML child names such as wh::S_ModInfo and a trailing NUL.
            // Only the bounded root start tag carries the transfer identity.
            if (xml.MoveToContent() != System.Xml.XmlNodeType.Element || xml.Name != "C_SaveGameDescription" ||
                xml.NamespaceURI.Length != 0 || xml.GetAttribute("SaveType") != "ManualSave" ||
                !ushort.TryParse(xml.GetAttribute("SaveId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id != slot.Idx || xml.GetAttribute("QuestNameOverride") != "kct_jms_" + nonce.ToString("N")) return null;
            var image = new byte[checked((int)file.Length)];
            prefix.CopyTo(image);
            header.CopyTo(image, prefix.Length);
            file.ReadExactly(image.AsSpan(prefix.Length + length));
            var check = WhsSave.Verify(image);
            return check.Ok && (md5 == null || string.Equals(check.Md5, Convert.ToHexString(md5), StringComparison.OrdinalIgnoreCase)) ? image : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>WorldSavedDown (0x47): logged on the receiver (the Henry-snapshot WO pairs with it).</summary>
    private async Task OnWorldSavedInAsync(byte[] payload)
    {
        var ws = WorldSaved.TryDecode(payload, down: true, out byte src);
        if (ws is not WorldSaved w) return;
        if (w.IsBranchEntry) { Wo125OnBranchEntry(w); return; }   // WO-125: the host's branch, replayed before an offer
        Wo184OnHostSaveIn(w, src);                                 // WO-125 / WO-184: a joiner in the world snapshots its Henry (never waits here)
        // WO-129: the host's stamp is on the host's wall clock; remove the
        // measured offset (the first session's joiner ran 8.04 s ahead).
        long age = Wo129.HostStampAgeMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), w.SenderUnixMs, _clockOffsetMs, out bool skewRemoved);
        string md5 = Convert.ToHexString(w.Md5).ToLowerInvariant();
        Console.WriteLine(FormattableString.Invariant(
            $"MP-WORLDSAVED in: host ghost {src} saved playline{w.Playline}/{w.FileName} seq={w.Seq} md5={md5[..8]} sender_ms={w.SenderUnixMs} age_ms={age} skew_removed={(skewRemoved ? "yes" : "no (no clock sample yet)")}"));
        await ExecLuaAsync(FormattableString.Invariant(
            $"if KCD2MP_WorldSavedIn then KCD2MP_WorldSavedIn({src}, {w.Seq}, \"playline{w.Playline}/{w.FileName}\", \"{md5}\", {age}) end"));
    }
}
