// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace KcdMp.Client;

/// <summary>
/// WO-123 -- send the world, pause the host: the agent half
/// (docs/WO-123-findings.md; wire in ProtocolWo123.cs; transfer core in
/// WorldTransfer.cs). Dormant: nothing here runs unless mp_shared_world is on.
///
/// Host (the damage authority), on a JoinRequest:
///   1. ask the mod to pause (KCD2MP_JoinTry): it refuses while the host is in
///      combat, a dialogue, a cutscene, a load or dead, and the join is
///      DEFERRED -- the joiner is told "your host is busy" and the agent asks
///      again every 2 s;
///   2. the mod froze the clock (ratio 0, the old ratio kept), paused the NPCs
///      it found awake (the list is kept, and only those are resumed), held
///      the player's input and put up "<partner> is joining";
///   3. a fresh world save through WO-122's on-demand route, verified;
///   4. offer (size, SHA-256, chunk count, the WorldSaved seq and md5), then
///      32 KB chunks, at most 256 KB unacknowledged;
///   5. the joiner's Done (hash + Verify passed), then its Ready (loaded, in
///      the world -- sent by the next WO) resumes the host.
/// The host is never left paused: ready, the joiner's disconnect, an abort
/// either way, a failed save or transfer, mp_join_cancel, a load on the host,
/// the relay connection dropping, and the safety timeout (mp_join_timeout,
/// default 180 s) all resume -- and the mod keeps its own timer too, so an
/// agent that dies mid-join cannot strand the host either.
///
/// Joiner: a JoinRequest (mp_join_request, or the next WO's menu flow), then
/// the offer is received into a staging file in the agent's own data folder
/// (WorldReceiver), checked, and Done is sent; the launcher polls
/// /join-status for "Receiving the world... 62%".
/// </summary>
public partial class GameBridge
{
    public const int JoinTimeoutDefaultS = 180;
    private const int JoinDeferMaxS = 600;         // a host busy for 10 minutes: give the joiner up
    private const int JoinAckTimeoutS = 20;        // no ack progress for this long mid-transfer: abort
    private const int JoinDoneTimeoutS = 30;       // after the last ack, the joiner's hash + verify
    private const int JoinLuaReplyTimeoutMs = 6000;
    /// <summary>After Gameplay started, the agent's post-load work (the clock's reload check, the WO-102 resync) settles first.</summary>
    private const int JoinSettleAfterLoadS = 10;

    private volatile int _joinTimeoutS = JoinTimeoutDefaultS;
    private DateTime _wo123GameplayStartedUtc = DateTime.MinValue;
    private DateTime _wo123LoadStartedUtc = DateTime.MinValue;   // MinValue = no load in progress
    private const int JoinLoadStaleS = 300;                      // a load whose "Gameplay started" the tail missed

    // ---------------------------------------------------------------- host side

    private sealed record JoinResumeCheck(uint Token, TaskCompletionSource<bool> Reply);
    private int _joinResumeToken;
    // A cancelled ManualSave has no file-level ticket. Ordinary save notifications
    // cannot retire this fence. Restart the host game and agent together to recover.
    private OpenHostSaveOrders? _abandonedJoinSaves; // under _joinGate

    private sealed class HostJoin : IAsyncDisposable
    {
        private readonly object _lifetime = new();
        private Task _cancellation = Task.CompletedTask;
        private bool _closed;
        public Guid TransferProbe;
        public QuestWriteLease? TransferLease { get; private set; }
        public bool AttachTransferLease(QuestWriteLease lease)
        {
            lock (_lifetime)
            {
                if (_closed || CancelReason != null || TransferLease != null) return false;
                TransferLease = lease;
                return true;
            }
        }
        public readonly OpenHostSaveOrders OpenManualSaves = new(); // under _saveWaitGate
        public uint JoinId;
        public byte Joiner;
        public string Partner = "";
        public DateTime RequestUtc = DateTime.UtcNow;
        public DateTime? PausedUtc;
        public DateTime Deadline = DateTime.MaxValue;
        public volatile string Phase = "deferred";
        public readonly CancellationTokenSource Cts = new();
        public volatile string? CancelReason;
        public readonly Channel<(byte Type, byte[] Body)> Inbox = Channel.CreateUnbounded<(byte, byte[])>();
        public WorldSender? Sender;
        public Wo137ActionScope QuestScope;
        public uint QuestStart;
        public volatile bool QuestCutClosed, QuestTailPublished;
        public HeldJoinCalendar? Calendar;
        public volatile bool EngineHeld;   // WO-151 3.8: the engine's own hold is on for this join
        public CancellationTokenSource? DeadlineCts;   // WO-204 IV.1: the paused join's deadline, renewed by the joiner's progress
        public long LastJoinerMsgMs = Environment.TickCount64;   // WO-204 IV.1: the joiner's last message of this join (progress, ack, ready)
        public volatile int SentPct;       // WO-154 4.1: the transfer's acknowledged share, for the hold's panel
        public TaskCompletionSource<(string Kind, string Arg)>? LuaReply;
        public volatile JoinResumeCheck? ResumeCheck;
        public void Cancel(string reason)
        {
            lock (_lifetime)
            {
                if (_closed || CancelReason is not null) return;
                TransferLease?.Revoke();
                CancelReason = reason;
                _cancellation = Cts.CancelAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            Task cancellation;
            lock (_lifetime)
            {
                if (_closed) return;
                TransferLease?.Revoke();
                _closed = true;
                cancellation = _cancellation;
            }
            Inbox.Writer.TryComplete();
            try {
                await cancellation;
                if (TransferLease != null) await TransferLease.DisposeAsync();
            }
            finally { Cts.Dispose(); }
        }
    }

    private HostJoin? _hostJoin;
    private readonly object _joinGate = new();

    private bool Wo123HostJoinActive => _hostJoin is not null;

    // ---------------------------------------------------------------- joiner side

    private WorldReceiver? _joinRx;
    private uint _joinOutId;                 // the join this machine asked for
    private volatile string _joinUiState = "idle";
    private volatile string _joinUiMessage = "";
    private volatile string _joinUiReason = "";   // WO-154 4.4: why there is no save to bring (Wo154Rules.NoSaveReason)
    private volatile bool _joinUiCanFresh;        // WO-154 4.4: a new character can join (POST /join-choice?c=fresh)
    private long _joinUiExpiresAtMs;
    private long _joinUiBytes, _joinUiTotal;
    private double _joinUiEtaS;
    private int _joinRxLastDecile = -1;

    // ---------------------------------------------------------------- lifecycle

    /// <summary>An agent start sweeps whatever an earlier agent left in staging (a crash mid-transfer).</summary>
    private static void Wo123SweepAtStart()
    {
        try
        {
            string dir = WorldReceiver.DefaultStagingDir();
            int n = WorldReceiver.SweepStaging(dir);
            if (n > 0) Console.WriteLine($"MP-JOIN swept {n} staging file(s) left by an earlier agent (<data>/join-staging)");
        }
        catch (Exception ex) { Console.WriteLine($"MP-JOIN staging sweep failed: {ex.Message}"); }
    }

    private void Wo123OnConnect(Stream stream, CancellationToken ct)
    {
        Faults.FireAndLog(ExecLuaAsync("if KCD2MP_Wo123CfgEmit then KCD2MP_Wo123CfgEmit() end"), "join-config");
    }

    private async Task Wo123OnDisconnectAsync()
    {
        _hostJoin?.Cancel("relay-lost");
        _jj?.QuestStop.Cancel();
        _joinQuestFloors.Clear();
        lock (_joinGate)
        {
            _joinPreparation = null;
            ClearJoinCharacterRequest();
            ClearJoinCalendarBootstrap();
        }
        if (_joinRx is { } rx)
        {
            rx.Abort();
            _joinRx = null;
            SetJoinUi("aborted", "Lost the connection -- the world transfer stopped.");
            Console.WriteLine($"MP-JOIN joiner: relay connection lost -- staged transfer 0x{rx.JoinId:x8} deleted");
        }
        // WO-206 B2 (a 5 s cut while the host held its world for this request): the host ended the attempt (joiner-gone), but the
        // request id stayed and every later automatic try waited for it -- the joiner never asked again (7 min). Gone with the link.
        if (Wo206Rules.ForgetRequestOnRelayLoss(_joinOutId, Environment.GetEnvironmentVariable("KCDMP_TEST_W206_KEEP_REQUEST")))
        {
            Console.WriteLine($"MP-JOIN joiner: relay connection lost while join 0x{_joinOutId:x8} waited for the host's world -- the host ended it; the next connection asks again");
            _joinOutId = 0;
            SetJoinUi("aborted", "Lost the connection to your host -- asking again when it is back.");
        }
        await Task.CompletedTask;
    }

    private void Wo123OnGameplayStarted()
    {
        _wo123GameplayStartedUtc = DateTime.UtcNow;
        _wo123LoadStartedUtc = DateTime.MinValue;
        // A load on the host rewinds the world under a join: the save being sent
        // is no longer the world. Resume and tell the joiner.
        if (_hostJoin is { PausedUtc: not null } j) j.Cancel("host-reload");
        // A load kills the mod's own safety timer, and a resume sent during the
        // load can meet the post-load REST outage. Ask again once the world is
        // up: idempotent in the mod (a no-op unless it is still paused).
        if (_sharedWorld) _ = Wo123ResumeAfterLoadAsync();
    }

    /// <summary>
    /// A load STARTED. A join waits it out (Wo123AgentBusy). A paused join ends
    /// now, not at "Gameplay started": observed live, a load begun under the
    /// pause did not reach "Gameplay started" until the pause was lifted
    /// 45 s later (the safety timeout).
    /// </summary>
    private void Wo123OnLoadStarted()
    {
        _wo123LoadStartedUtc = DateTime.UtcNow;
        Wo203CamOnLoad();   // WO-203B: a load ends listening (the view first) and this player's own conversation
        if (_hostJoin is { PausedUtc: not null } j)
        {
            Console.WriteLine($"MP-JOIN host: a save load started under join 0x{j.JoinId:x8} -- resuming now (host-reload)");
            j.Cancel("host-reload");
        }
    }

    private async Task Wo123ResumeAfterLoadAsync()
    {
        foreach (int delayS in new[] { 3, 12 })
        {
            await Task.Delay(TimeSpan.FromSeconds(delayS));
            if (_hostJoin is not null) return;   // a new join owns the pause now
            await TryJoinControlAsync(() => ExecLuaAsync("if KCD2MP_JoinResumeStale then KCD2MP_JoinResumeStale(\"host-reload\") end"), "host-join-reload");
        }
    }

    /// <summary>A peer left the relay (0x06).</summary>
    private async Task Wo123OnPeerGoneAsync(byte ghostId)
    {
        if (_hostJoin is { } j && j.Joiner == ghostId) j.Cancel("joiner-gone");
        if (_joinRx is { } rx && rx.Host == ghostId)
        {
            rx.Abort();
            _joinRx = null;
            SetJoinUi("aborted", "Your host left -- the world transfer stopped.");
            Console.WriteLine($"MP-JOIN joiner: the host (ghost {ghostId}) disconnected -- staged transfer 0x{rx.JoinId:x8} deleted");
        }
        lock (_joinGate)
        {
            if (_hostModeKnown && ghostId == _hostModeFrom && _joinOutId != 0)
            {
                _joinOutId = 0;
                SetJoinUi("aborted", "Lost the connection to your host.");
            }
        }
        await Task.CompletedTask;
    }

    // ---------------------------------------------------------------- mod events

    /// <summary><c>wo123_cfg timeout_s=180</c>.</summary>
    private void Wo123OnCfgEvent(string? arg)
    {
        foreach (var kv in (arg ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            if (eq > 0 && kv[..eq] == "timeout_s" && int.TryParse(kv[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t))
                _joinTimeoutS = Math.Clamp(t, 30, 1800);
        }
        Console.WriteLine($"MP-JOIN cfg timeout_s={_joinTimeoutS}");
    }

    private void Wo123OnEvent(string name, string? arg)
    {
        var p = (arg ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        uint id = p.Length > 0 && uint.TryParse(p[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : 0;
        switch (name)
        {
            case "join_try":        // "<joinId> paused <n> ..." | "<joinId> busy <reason>"
                if (_hostJoin is { } j && j.JoinId == id && p.Length >= 2)
                    j.LuaReply?.TrySetResult((p[1], p.Length > 2 ? string.Join(' ', p.Skip(2)) : ""));   // WO-159: "prologue <min>"
                return;
            case "join_resumed":    // "<joinId> <reason>": the mod resumed on its own (mp_join_cancel, its safety timer)
                if (_hostJoin is { } j2 && j2.JoinId == id) j2.Cancel(p.Length > 1 ? p[1] : "mod");
                return;
            case "join_resume_check":
                if (_hostJoin is { } resuming && resuming.JoinId == id && resuming.ResumeCheck is { } check &&
                    p.Length == 3 && uint.TryParse(p[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint token) &&
                    token == check.Token)
                    check.Reply.TrySetResult(p[2] == "running");
                return;
            case "join_cancel":     // mp_join_cancel, on either machine
                if (p.Length != 0)
                {
                    if (p.Length == 1 && id != 0 && _hostJoin is { } held && held.JoinId == id)
                        held.Cancel("cancel");
                    return;
                }
                if (_hostJoin is { } j3) { Console.WriteLine("MP-JOIN host: mp_join_cancel"); j3.Cancel("cancel"); }
                else _ = CancelOutgoingJoinAsync();
                return;
            case "join_request":    // mp_join_request on the joiner
                _ = StartJoinRequestAsync(playerRequested: true);
                return;
            case "join_ready":
                Console.WriteLine("MP-JOIN joiner: ignored the unverified Lua Ready hint");
                return;
        }
    }

    // ---------------------------------------------------------------- inbound frames

    private async Task Wo123OnFrameAsync(int type, byte[] payload, CancellationToken ct, uint receiveWorld = 0, Stream? receivedOn = null)
    {
        if (!SplitJoinDown(payload, out byte src, out uint joinId, out var body)) return;
        switch (type)
        {
            case Protocol.JoinRequestDown:
                if (receivedOn is null || !ReferenceEquals(receivedOn, _wo122Stream)) return;
                if (body.Length != 1 || body[0] != Protocol.JoinQuestVersion)
                {
                    await WritePacketAsync(receivedOn, JoinStatusCodec.Build(src, joinId, Protocol.JoinStateRefused, Protocol.JoinReasonId("join-quest-version"), 0), ct);
                    return;
                }
                await OnJoinRequestAsync(src, joinId, receivedOn, ct);
                return;
            case Protocol.WorldAckDown:
            case Protocol.WorldDoneDown:
            case Protocol.JoinerReadyDown:
                if (!Wo206JoinMessageAdmitted(type, joinId, src)) return;   // WO-206 E: an attempt the host closed (or a new epoch began since)
                if (_hostJoin is { } j && j.JoinId == joinId && j.Joiner == src)
                {
                    j.Inbox.Writer.TryWrite(((byte)type, body));
                }
                else Console.WriteLine($"MP-JOIN host: 0x{type:X2} for join 0x{joinId:x8} from ghost {src} -- no such join here, ignored");
                return;
            case Protocol.JoinAbortDown:
                if (_hostJoin is { } ja && ja.JoinId == joinId && ja.Joiner == src && Wo206JoinMessageAdmitted(type, joinId, src))
                {
                    if (body is [Protocol.JoinAbortJoinerCancel] && ja.Phase is "deferred" or "saving")
                    {
                        // The host does not read Inbox during preflight or the save proof wait.
                        if (payload[1] == _myGhostId && receivedOn != null &&
                            ReferenceEquals(receivedOn, ja.QuestScope.Relay) && ReferenceEquals(receivedOn, _wo122Stream))
                            ja.Cancel("cancel");
                        return;
                    }
                    ja.Inbox.Writer.TryWrite(((byte)type, body));
                    return;
                }
                if (_joinRx is { } rxa && rxa.JoinId == joinId && rxa.Host == src)
                {
                    rxa.Abort();
                    _joinRx = null;
                    string r = Protocol.JoinAbortName(body.Length > 0 ? body[0] : (byte)0);
                    SetJoinUi("aborted", $"The world transfer was stopped ({r}).");
                    Console.WriteLine($"MP-JOIN joiner: the host aborted join 0x{joinId:x8} ({r}) -- staging deleted");
                    // WO-202 III.3: the outgoing join is over too. 0.61.9 left its id set here, so the rejoin tick (which waits while one is
                    // out) never asked again: session A's joiner stayed "the host is reloading" until the 10-minute watchdog sent him home.
                    if (_joinOutId == joinId) _joinOutId = 0;
                    Wo202RejoinFailed(r);
                    return;
                }
                var requested = Volatile.Read(ref _joinCalendarRequest);
                bool fromActiveHost = _jj is { } active && active.JoinId == joinId && active.Host == src ||
                    requested is not null && requested.JoinId == joinId && requested.Host == src;
                if (!fromActiveHost)
                {
                    DropJoinCalendar(src, joinId, "abort-not-current-host");
                    return;
                }
                if (await Wo124OnHostAbortAsync(joinId, Protocol.JoinAbortName(body.Length > 0 ? body[0] : (byte)0))) return;   // WO-124
                if (_joinOutId == joinId) { _joinOutId = 0; SetJoinUi("aborted", "The host stopped the join."); }
                return;
            case Protocol.JoinStatusDown:
                if (payload[1] != _myGhostId) return;
                OnJoinStatusIn(src, joinId, body, receivedOn);
                return;
            case Protocol.LeashDown:        // WO-114
                Wo114OnLeashIn(src, body, ct, receiveWorld);
                return;
            case Protocol.LeashStateDown:   // WO-114
                Wo114OnLeashStateIn(src, joinId, body);   // WO-206 E: the joinId slot is the join epoch the joiner's state belongs to
                return;
            case Protocol.LootAskDown:      // WO-134
            case Protocol.LootHostDown:
                await Wo134OnFrameAsync(type, src, body, ct);
                return;
            case Protocol.QuestHostDown:    // WO-137
            case Protocol.QuestAskDown:
                await Wo137OnFrameAsync(type, src, body);
                return;
            case Protocol.CrimeHostDown:    // WO-139
            case Protocol.CrimeAskDown:
                await Wo139OnFrameAsync(type, src, body);
                return;
            case Protocol.SleepVoteDown:    // WO-140
                await Wo140OnFrameAsync(src, body);
                return;
            case Protocol.ActivityHostDown: // WO-141
            case Protocol.ActivityPeerDown:
                await Wo141OnFrameAsync(type, src, body);
                return;
            case Protocol.ActivityExtraDown: // WO-143
                await Wo143OnFrameAsync(src, body);
                return;
            case Protocol.CarryDown:        // WO-148
                await Wo148OnFrameAsync(src, body);
                return;
            case Protocol.NpcAnimDown:      // WO-208 A.2: the host's NPCs as state
                await Wo208OnNpcAnimAsync(body);
                return;
            case Protocol.NpcOppDown:       // WO-209 A: the host's NPCs' opponents
                await Wo209OnNpcOppAsync(src, body);
                return;
            case Protocol.NpcRouteDown:     // WO-216 A: the host's NPCs' movement requests
                await Wo216OnNpcRouteAsync(body);
                return;
            case Protocol.NpcAnimAskDown:   // WO-210 A.3/A.4: a joiner asks for bodies' whole-body state again
                await Wo210OnAnimAskAsync(src, body);
                return;
            case Protocol.HitVerdictDown:   // WO-161
                await Wo161OnVerdictInAsync(src, joinId, body, ct);
                return;
            case Protocol.W164Down:         // WO-164: the mark ping, the torch side-channel
                await Wo164OnFrameAsync(src, body);
                return;
            case Protocol.ConvDown:         // WO-203 Act I: join the conversation
                await Wo203OnConvFrameAsync(src, body);
                return;
            case Protocol.W203Down:         // WO-203 Act II: the areas' side channel
                await Wo203OnSideFrameAsync(src, body);
                return;
            case Protocol.WorldOfferDown:
                await OnWorldOfferInAsync(src, joinId, body, ct, receiveWorld);
                return;
            case Protocol.WorldChunkDown:
                await OnWorldChunkInAsync(src, joinId, body, ct);
                return;
        }
    }

    private static bool SplitJoinDown(byte[] payload, out byte src, out uint joinId, out byte[] body)
    {
        bool ok = Protocol.TrySplitJoinDown(payload, out src, out _, out joinId, out var span);
        body = ok ? span.ToArray() : [];
        return ok;
    }

    private async Task WriteJoinAsync(byte[] pkt)
    {
        if (_wo122Stream is not Stream s) throw new IOException("no relay connection");
        await WritePacketAsync(s, pkt, _wo122Ct);
    }

    private async Task TrySendStatusAsync(HostJoin j, byte state, string reason, ushort arg = 0)
    {
        try
        {
            var scope = j.QuestScope;
            if (scope.Relay is Stream link && ReferenceEquals(link, _wo122Stream) && !scope.RelayStop.IsCancellationRequested)
                await WriteScopedPacketAsync(link, JoinStatusCodec.Build(j.Joiner, j.JoinId, state, Protocol.JoinReasonId(reason), arg), scope.RelayStop,
                    new RelayWriteScope(() => ReferenceEquals(_wo122Stream, link) ? null : "relay-replaced",
                        why => Console.WriteLine($"MP-JOIN host: status for 0x{j.JoinId:x8} dropped: {why}"), () => { }));
        }
        catch (Exception ex) { Console.WriteLine($"MP-JOIN host: status {Protocol.JoinStateName(state)} not sent: {ex.Message}"); }
    }

    private async Task OnJoinRequestAsync(byte joiner, uint joinId, Stream receivedOn, CancellationToken ct)
    {
        if (!Wo206JoinMessageAdmitted(Protocol.JoinRequestDown, joinId, joiner)) return;   // WO-206 E: a late repeat never reopens a closed attempt
        string who = _ghostNames.TryGetValue(joiner, out var n) ? n : $"player {joiner}";
        string refuse = !_sharedWorld ? "shared-world-off"
                      : !(_combatRoleApplied && _isDamageAuthority) ? "not-host"
                      : _hostWorldHenry == false ? "not-henry"   // WO-125 Phase 7: never paused for a join that cannot happen
                      : "";
        HostJoin? j = null;
        if (refuse == "")
        {
            lock (_joinGate)
            {
                if (_abandonedJoinSaves is { Any: true }) refuse = "previous-save-unresolved";
                else if (_hostJoin is { } cur)
                {
                    if (cur.JoinId == joinId && cur.Joiner == joiner) return;   // a repeat of the one in progress
                    refuse = "another-join";
                }
                else
                {
                    var scope = Wo137CaptureActionScope();
                    if (!ReferenceEquals(scope.Relay, receivedOn)) return;
                    j = new HostJoin { JoinId = joinId, Joiner = joiner, Partner = who, QuestScope = scope };
                    if (Guid.TryParseExact(Interlocked.Exchange(ref _transferProbeNonce, null), "N", out var nonce))
                        j.TransferProbe = nonce;
                    _hostJoin = j;
                }
            }
        }
        if (j is null)
        {
            Console.WriteLine($"MP-JOIN host: join 0x{joinId:x8} from ghost {joiner} refused: {refuse}");
            await TryJoinControlAsync(() => WritePacketAsync(receivedOn, JoinStatusCodec.Build(joiner, joinId, Protocol.JoinStateRefused, Protocol.JoinReasonId(refuse), 0), ct), "join-status-reply");
            return;
        }
        Console.WriteLine($"MP-JOIN host: join 0x{joinId:x8} requested by ghost {joiner} -- timeout {_joinTimeoutS} s once paused");
        Wo206HostJoinStarted(joinId);   // WO-206 E: a new join epoch
        Faults.FireAndLog(RunHostJoinAsync(j), "host-join");
    }

    /// <summary>
    /// Why the AGENT will not pause yet, or null: a load just finished (its
    /// clock check has not run), or a reload convergence is still moving the
    /// clock -- a save written now would not be the world after the resume
    /// (observed live: the host resumed 3.8 game hours past the save it sent).
    /// </summary>
    private string? Wo123AgentBusy()
    {
        if (_wo123LoadStartedUtc != DateTime.MinValue && (DateTime.UtcNow - _wo123LoadStartedUtc).TotalSeconds < JoinLoadStaleS) return "loading";
        if ((DateTime.UtcNow - _wo123GameplayStartedUtc).TotalSeconds < JoinSettleAfterLoadS) return "loading";
        if (_reloadConvergeTarget is not null) return "clock-sync";
        return null;
    }

    /// <summary>Ask the mod to pause (or learn why it cannot); the reply comes back as a join_try event.</summary>
    private async Task<(string Kind, string Arg)?> AskModJoinTryAsync(HostJoin j, bool identifyOnly)
    {
        var tcs = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        j.LuaReply = tcs;
        try
        {
            await ExecLuaAsync(FormattableString.Invariant(
                $"if KCD2MP_JoinMountPreflightV1 then KCD2MP_JoinMountPreflightV1(\"{j.JoinId:x8}\", \"{EscapeLua(j.Partner)}\", {_joinTimeoutS}, \"{j.QuestScope.LoadGeneration}\", {(identifyOnly ? "true" : "false")}) else KCD2MP_EmitEvent(\"join_try\", \"{j.JoinId:x8} busy no-mod\") end"));
            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(JoinLuaReplyTimeoutMs), j.Cts.Token);
        }
        catch (TimeoutException) { return null; }
        finally { j.LuaReply = null; }
    }

    private async Task RunHostJoinAsync(HostJoin j)
    {
        string resumeReason = "failed";
        byte abortReason = 0;
        var ct = j.Cts.Token;
        try
        {
            if (!LoadSequenceEnabled || j.QuestScope.World == 0 || j.QuestScope.LoadGeneration == 0)
                throw new InvalidDataException("Join requires a verified host world generation.");
            if (j.TransferProbe != Guid.Empty)
            {
                var pipe = _combat.CaptureQuestPipe();
                if (pipe.Revision != j.QuestScope.PipeRevision) throw new JoinSaveProofException("save-proof-unconfirmed");
                var lease = new QuestWriteLease(j.QuestScope.LoadStop, pipe.Stop, j.QuestScope.RelayStop,
                    () => Console.WriteLine("MP-W178 transfer-probe retirement unconfirmed"));
                if (!j.AttachTransferLease(lease))
                {
                    await lease.DisposeAsync();
                    throw new JoinSaveProofException("save-proof-unconfirmed");
                }
            }
            // The engine probe may wait for Main. Keep the relay reader available for cancellation.
            using (var proofDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct, j.QuestScope.RelayStop))
            {
                proofDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var probe = await _combat.Wo163Async(Protocol.Wo178OpSaveManual, JoinSaveAgentCommand(false, j), proofDeadline.Token,
                        beforeWrite: () => ReferenceEquals(_hostJoin, j) && !ct.IsCancellationRequested && Wo137ActionCurrent(j.QuestScope));
                    ct.ThrowIfCancellationRequested();
                    if (!Wo137ActionCurrent(j.QuestScope) || probe is not { Ok: true, Payload: [1, 1] })
                        throw new JoinSaveProofException(Wo137ActionCurrent(j.QuestScope) && probe is { Ok: true, Payload: [1, 4] }
                            ? "previous-save-unresolved" : "save-proof-unconfirmed");
                }
                catch (Exception ex) when (ex is not JoinSaveProofException && !ct.IsCancellationRequested)
                {
                    Faults.ReportThrottled("join-save-agent-probe", ex);
                    throw new JoinSaveProofException("save-proof-unconfirmed");
                }
            }
            byte[] selection = new byte[14];
            selection[0] = Protocol.JoinQuestSelected; selection[1] = Protocol.JoinQuestVersion;
            BinaryPrimitives.WriteUInt32LittleEndian(selection.AsSpan(2), j.QuestScope.World);
            BinaryPrimitives.WriteUInt64LittleEndian(selection.AsSpan(6), j.QuestScope.LoadGeneration);
            await SendJoinQuestStatusAsync(j, selection, ct);
            // ---- 1. defer until the mod can pause the world
            string lastBusy = "";
            var lastStatus = DateTime.MinValue;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                void CheckAttempt()
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_hostJoin, j) || j.Phase != "deferred" || !_sharedWorld || !Wo137ActionCurrent(j.QuestScope))
                        throw new InvalidDataException("Host join preflight scope expired.");
                }
                CheckAttempt();
                if (_hostWorldHenry == false)
                {
                    Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8} refused: this world's player is not Henry ({_hostWorldPlayer}) -- not paused");
                    await TrySendStatusAsync(j, Protocol.JoinStateRefused, "not-henry");
                    resumeReason = "not-henry";
                    return;
                }
                bool identify = _hostWorldHenry == null;
                var reply = Wo123AgentBusy() is { } agentBusy ? ("busy", agentBusy) :
                    Volatile.Read(ref _worldSaveBusy) != 0 ? ("busy", "saving") : await AskModJoinTryAsync(j, identify);
                CheckAttempt();
                if (identify && reply is { Kind: "identify" })
                {
                    if (await RequestWorldSaveCoreAsync("identify", j, ct) == null || _hostWorldHenry == null)
                        throw new InvalidDataException("Could not identify the host world before joining.");
                    continue; // The host could have mounted during identification. Read again before pausing.
                }
                if (reply is null)
                {
                    Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: the mod did not answer KCD2MP_JoinTry in {JoinLuaReplyTimeoutMs} ms -- asking again");
                    reply = ("busy", "no-mod");
                }
                if (!identify && reply.Value.Kind == "paused") break;
                string busy = reply.Value.Arg == "" ? "failed" : reply.Value.Arg;
                if (busy != lastBusy || (DateTime.UtcNow - lastStatus).TotalSeconds >= 10)
                {
                    Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8} deferred: {busy} -- telling ghost {j.Joiner} 'your host is busy'");
                    var (busyName, busyArg) = Wo159Rules.BusyReason(busy);   // WO-159: "prologue <min>" -> the reason + minutes left
                    await TrySendStatusAsync(j, Protocol.JoinStateDeferred, busyName, busyArg);
                    lastBusy = busy; lastStatus = DateTime.UtcNow;
                }
                if ((DateTime.UtcNow - j.RequestUtc).TotalSeconds > JoinDeferMaxS)
                {
                    abortReason = Protocol.JoinAbortTimeout; resumeReason = "timeout";
                    Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8} gave up: the host stayed busy ({busy}) for {JoinDeferMaxS} s");
                    return;
                }
                await Task.Delay(2000, ct);
            }
            j.PausedUtc = DateTime.UtcNow;
            j.Deadline = j.PausedUtc.Value.AddSeconds(_joinTimeoutS);
            j.Phase = "saving";
            Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8} paused the world after {(j.PausedUtc.Value - j.RequestUtc).TotalSeconds:F1} s of deferral -- writing the world save");
            Wo202NoteEvent($"a join of ghost {j.Joiner} held the world");   // WO-202 II.4: a quest failure's window names it
            await TrySendStatusAsync(j, Protocol.JoinStatePaused, "none");
            await TrySendStatusAsync(j, Protocol.JoinStateSaving, "none");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(j.Deadline - DateTime.UtcNow);
            j.DeadlineCts = deadline;
            var dct = deadline.Token;

            // ---- 2. the world save (WO-122 Phase 4), with the world frozen
            while (Volatile.Read(ref _worldSaveBusy) != 0) await Task.Delay(250, dct);   // a scheduled save in flight: wait it out
            var t0 = DateTime.UtcNow;
            j.QuestStart = await JoinQuestCutAsync(j, 0, dct);
            var save = await RequestWorldSaveCoreAsync("join", j, dct, transferSample: j.TransferProbe != Guid.Empty);
            dct.ThrowIfCancellationRequested();
            if (j.QuestScope.PipeRevision != _combat.EdgeConnectionRevision)
                throw new JoinSaveProofException("save-proof-unconfirmed");
            if (save is null) { abortReason = Protocol.JoinAbortSaveFailed; resumeReason = "failed"; Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: no world save -- abort"); return; }
            if (await JoinQuestCutAsync(j, 1, dct) != j.QuestStart)
                throw new InvalidDataException("Quest changed during save; snapshot boundary is ambiguous.");
            var bytes = j.TransferProbe == Guid.Empty ? WhsSave.ReadShared(save.FullPath)
                : save.MarkedImage ?? throw new JoinSaveProofException("save-proof-unconfirmed");
            var v = WhsSave.Verify(bytes);
            if (!v.Ok || !string.Equals(v.Md5, Convert.ToHexString(save.Md5), StringComparison.OrdinalIgnoreCase))
            {
                abortReason = Protocol.JoinAbortSaveFailed; resumeReason = "failed";
                Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: {save.Display} failed WhsSave.Verify before sending ({(v.Ok ? "md5 changed since it was announced" : v.Reason)}) -- abort");
                return;
            }
            if (bytes.Length > Protocol.WorldMaxBytes) { abortReason = Protocol.JoinAbortTooBig; resumeReason = "failed"; return; }
            if (_hostWorldHenry == false)   // WO-125: only reachable when the world was unknown until this save
            {
                abortReason = Protocol.JoinAbortNotHenry; resumeReason = "not-henry";
                Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: the join save's player is not Henry ({_hostWorldPlayer}) -- abort");
                return;
            }
            var run = await H21HostOfferRunAsync(save.FullPath, bytes, v.Md5);
            var sender = new WorldSender(bytes, j.JoinId, j.Joiner, save.Seq, save.Md5, run: run);
            j.Sender = sender;
            // WO-151 3.8: the world is truly held from here until the join ends (the mod's ratio 0 and NPC pauses
            // never stopped the engine: the DLL read world=running scale=1.000 through a 76 s "pause").
            await Wo151JoinHoldAsync(j, true);
            // Reliable clock precedes the offer: the joiner arms its pre-update calendar before it issues any load.
            if (!await SendHostCalendarAsync(j.Joiner, frozen: true, joinId: j.JoinId))
            {
                abortReason = Protocol.JoinAbortLoadFailed; resumeReason = "clock-unavailable";
                Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: native calendar unreadable -- offer not sent");
                return;
            }
            string sha = Convert.ToHexString(sender.Offer.Sha256).ToLowerInvariant();
            Console.WriteLine(FormattableString.Invariant(
                $"MP-JOIN host: join 0x{j.JoinId:x8} world={save.Display} bytes={bytes.Length} chunks={sender.ChunkCount} sha256={sha[..16]} worldsaved_seq={save.Seq} md5={v.Md5[..8].ToLowerInvariant()} verify=ok save_ms={(DateTime.UtcNow - t0).TotalMilliseconds:F0}"));

            // ---- 3. offer + windowed chunks
            dct.ThrowIfCancellationRequested();
            j.Phase = "sending";
            await TrySendStatusAsync(j, Protocol.JoinStateSending, "none");
            await Wo125SendBranchReplayAsync(j.JoinId);   // WO-125: the joiner picks the snapshot paired with this branch
            if (run is { } activeRun && !H21HostOfferRunCurrent(activeRun))
            {
                abortReason = Protocol.JoinAbortWorldChanged; resumeReason = "host-reload";
                Console.WriteLine($"MP-H21-RUN result=refused reason=retired-world join={j.JoinId:x8}");
                return;
            }
            var offerLink = j.QuestScope.Relay ?? throw new IOException("missing join connection");
            await WriteScopedPacketAsync(offerLink, sender.BuildOfferPacket(), dct,
                new RelayWriteScope(() => j.CancelReason ?? (ReferenceEquals(offerLink, _wo122Stream) ? null : "relay-replaced"),
                    why => Console.WriteLine($"MP-JOIN offer for 0x{j.JoinId:x8} dropped: {why}"), () => { }));
            dct.ThrowIfCancellationRequested();
            var sendT0 = DateTime.UtcNow;
            var lastProgress = DateTime.MinValue;
            var lastAckAt = DateTime.UtcNow;
            bool done = false;
            while (!done)
            {
                foreach (var pkt in sender.TakeSendable()) await WriteJoinAsync(pkt);
                if ((DateTime.UtcNow - lastProgress).TotalMilliseconds >= 500)
                {
                    lastProgress = DateTime.UtcNow;
                    double pct = 100.0 * sender.AckedBytes / sender.TotalBytes;
                    j.SentPct = (int)pct;
                    _ = ExecLuaAsync(FormattableString.Invariant($"if KCD2MP_JoinProgress then KCD2MP_JoinProgress(\"{j.JoinId:x8}\", {pct:F0}, \"sending\") end"));
                    Wo154HostJoinPanel(j);   // WO-154 4.1
                }
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(dct);
                int silenceS = Math.Max(sender.AllAcked ? JoinDoneTimeoutS : JoinAckTimeoutS, Wo202Rules.JoinSilenceAbortS(W202("rejoin_recover")));
                wait.CancelAfter(TimeSpan.FromSeconds(silenceS));
                (byte Type, byte[] Body) msg;
                try { msg = await j.Inbox.Reader.ReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!dct.IsCancellationRequested)
                {
                    abortReason = Protocol.JoinAbortTimeout; resumeReason = "timeout";
                    Console.WriteLine(FormattableString.Invariant(
                        $"MP-JOIN host: join 0x{j.JoinId:x8}: {(sender.AllAcked ? "no Done" : "no ack")} from ghost {j.Joiner} for {silenceS} s -- nothing at all arrived (acked {sender.AckedBytes}/{sender.TotalBytes} B) -- abort"));
                    return;
                }
                switch (msg.Type)
                {
                    case Protocol.WorldAckDown:
                        uint next = msg.Body.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(msg.Body) : uint.MaxValue;
                        if (!sender.OnAck(next, out string why))
                        {
                            abortReason = Protocol.JoinAbortProtocol; resumeReason = "failed";
                            Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: bad ack ({why}) -- abort");
                            return;
                        }
                        lastAckAt = DateTime.UtcNow;
                        break;
                    case Protocol.WorldDoneDown:
                        if (!sender.AllAcked)
                        {
                            abortReason = Protocol.JoinAbortProtocol; resumeReason = "failed";
                            Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: Done before every chunk was acked -- abort");
                            return;
                        }
                        bool shaOk = msg.Body.Length == 8 && msg.Body.AsSpan().SequenceEqual(sender.Offer.Sha256.AsSpan(0, 8));
                        double s = (DateTime.UtcNow - sendT0).TotalSeconds;
                        Console.WriteLine(FormattableString.Invariant(
                            $"MP-JOIN host: join 0x{j.JoinId:x8} transfer done: {sender.TotalBytes} B in {s:F2} s ({sender.TotalBytes / 1048576.0 / Math.Max(s, 1e-3):F2} MB/s); the joiner's hash + verify passed (sha prefix echo {(shaOk ? "matches" : "DIFFERS")})"));
                        if (!shaOk) { abortReason = Protocol.JoinAbortHashMismatch; resumeReason = "failed"; return; }
                        done = true;
                        break;
                    case Protocol.JoinAbortDown:
                        byte r = msg.Body.Length > 0 ? msg.Body[0] : (byte)0;
                        Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: ghost {j.Joiner} aborted ({Protocol.JoinAbortName(r)}) -- resuming");
                        resumeReason = r == Protocol.JoinAbortJoinerCancel ? "cancel" : "failed";
                        return;
                    case Protocol.JoinerReadyDown:
                        Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: Ready before the transfer finished -- ignored");
                        break;
                }
            }

            // ---- WO-204 IV.1: the world stays paused through the joiner's whole load, until he says ready (the maintainer's decision;
            // WO-202's short hold, which let the host's world run while the joiner loaded, is deleted). The joiner's agent reports its
            // load every 5 s (W203 JoinProgress); 60 s with no message at all from the joiner aborts the join and the world runs again.
            j.LastJoinerMsgMs = Environment.TickCount64;
            deadline.CancelAfter(TimeSpan.FromSeconds(Wo204Rules.JoinLoadSilenceS + 5));   // the deadline is now the joiner's silence

            // ---- 4. the joiner loads (the next WO) and says ready
            j.Phase = "waiting-ready";
            var manifest = await BuildJoinQuestManifestAsync(j, save.Seq, dct);
            await SendJoinQuestStatusAsync(j, manifest.Body, dct);
            await TrySendStatusAsync(j, Protocol.JoinStateWaitingReady, "none");
            _ = LoadWeatherSendAsync(j);
            _ = ExecLuaAsync($"if KCD2MP_JoinProgress then KCD2MP_JoinProgress(\"{j.JoinId:x8}\", 100, \"loading\") end");
            while (true)
            {
                (byte Type, byte[] Body) msg;
                using (var tick = CancellationTokenSource.CreateLinkedTokenSource(dct))
                {
                    tick.CancelAfter(1000);
                    try { msg = await j.Inbox.Reader.ReadAsync(tick.Token); }
                    catch (OperationCanceledException) when (!dct.IsCancellationRequested)
                    {
                        long quietMs = Environment.TickCount64 - Interlocked.Read(ref j.LastJoinerMsgMs);
                        if (Wo204Rules.JoinLoadSilent(quietMs))
                        {
                            abortReason = Protocol.JoinAbortTimeout; resumeReason = "timeout";
                            Interlocked.Increment(ref _w204JoinSilenceAborts);
                            Console.WriteLine(FormattableString.Invariant(
                                $"MP-JOIN host: join 0x{j.JoinId:x8}: nothing from ghost {j.Joiner} for {quietMs / 1000.0:F0} s while they load -- abort (WO-204 IV.1), the world runs again"));
                            return;
                        }
                        continue;
                    }
                }
                if (msg.Type == Protocol.JoinerReadyDown)
                {
                    if (!msg.Body.AsSpan().SequenceEqual(manifest.Receipt))
                        throw new InvalidDataException("Guest did not confirm the offered quest revision.");
                    // Compare and close on the same native lock as recording a change.
                    _joinQuestFloors[j.Joiner] = new(j.QuestScope, manifest.End);
                    j.QuestTailPublished = true;
                    if (await JoinQuestCutAsync(j, 4, dct, manifest.End) != manifest.End)
                        throw new InvalidDataException("Quest revision changed before Ready.");
                    j.QuestCutClosed = true;
                    byte[] accepted = (byte[])manifest.Receipt.Clone();
                    accepted[0] = Protocol.JoinQuestAccepted;
                    await SendJoinQuestStatusAsync(j, accepted, dct);
                    Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8} ready save={save.Seq} quest={manifest.End}");
                    if (_wo122Stream is Stream markerStream) _ = P5AnnounceMarkersAsync(markerStream, _wo122Ct);
                    _ = Wo134SendLedgerAsync(j.Joiner);   // WO-134: this world's chest ledger (what the host took)
                    resumeReason = "ready";
                    return;
                }
                j.LastJoinerMsgMs = Environment.TickCount64;
                if (msg.Type == Protocol.JoinAbortDown)
                {
                    byte r = msg.Body.Length > 0 ? msg.Body[0] : (byte)0;
                    Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: ghost {j.Joiner} aborted while loading ({Protocol.JoinAbortName(r)})");
                    resumeReason = r == Protocol.JoinAbortJoinerCancel ? "cancel" : "failed";
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (j.CancelReason is { } why)
            {
                resumeReason = why;
                abortReason = why switch
                {
                    "cancel" => Protocol.JoinAbortHostCancel,
                    "host-reload" => Protocol.JoinAbortHostReload,
                    "joiner-gone" or "relay-lost" => 0,
                    _ => Protocol.JoinAbortHostCancel,
                };
            }
            else
            {
                resumeReason = "timeout";
                abortReason = Protocol.JoinAbortTimeout;
                Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8}: safety timeout ({_joinTimeoutS} s paused) -- resuming");
            }
        }
        catch (JoinSaveProofException ex)
        {
            resumeReason = ex.Reason;
            await TrySendStatusAsync(j, Protocol.JoinStateRefused, resumeReason);
            Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8} refused: {resumeReason}");
        }
        catch (Exception ex)
        {
            resumeReason = "failed";
            abortReason = Protocol.JoinAbortIo;
            Console.WriteLine($"MP-JOIN host: join 0x{j.JoinId:x8} failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { await FinishHostJoinAsync(j, resumeReason, abortReason); }
            finally { await CloseJoinQuestJournalAsync(j); }
        }
    }

    private async Task FinishHostJoinAsync(HostJoin j, string reason, byte abortReason)
    {
        Task calendarStopped = StopHeldJoinCalendarAsync(j);
        try { await EndHostJoinAsync(j, reason, abortReason); }
        finally
        {
            lock (_saveWaitGate)
            lock (_joinGate)
            {
                if (ReferenceEquals(_hostJoin, j))
                {
                    if (reason != "ready" && j.OpenManualSaves.Any)
                    {
                        _abandonedJoinSaves = j.OpenManualSaves;
                        Console.WriteLine("MP-JOIN previous-save-unresolved: restart the host game and agent before another join.");
                    }
                    _hostJoin = null;
                }
            }
            j.DeadlineCts = null;
            try { await calendarStopped; }
            finally { await j.DisposeAsync(); }
        }
    }

    private async Task EndHostJoinAsync(HostJoin j, string reason, byte abortReason)
    {
        Wo206HostJoinEnded(j.JoinId, reason);   // WO-206 E: first of all -- an abort is a new join epoch, nothing of this attempt counts from here
        double pausedS = j.PausedUtc is { } p ? (DateTime.UtcNow - p).TotalSeconds : 0;
        // Resume first: nothing below may keep the host frozen. WO-151: the engine's own hold first of all
        // (through the pipe -- while the engine holds the world the mod's timer chains do not run; console-called Lua
        // does, which is how WO-154's join panel updates during the hold).
        await Wo151JoinHoldAsync(j, false);
        bool resumed = await ConfirmHostResumeAsync(j, reason);
        if (abortReason != 0 && reason != "joiner-gone" && reason != "relay-lost")
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(j.Joiner, j.JoinId, abortReason)), "host-join-abort");
        if (resumed && reason != "joiner-gone" && reason != "relay-lost")
            await TrySendStatusAsync(j, Protocol.JoinStateResumed, reason, (ushort)Math.Min(pausedS, ushort.MaxValue));
        // A new time basis and running rate travel together; never extrapolate the held seconds at rate 15.
        if (resumed && reason == "ready")
            try { await SendHostCalendarAsync(j.Joiner); }
            catch (Exception ex) { Console.WriteLine($"MP-CALENDAR resumed sample not sent: {ex.GetType().Name}"); }
        Console.WriteLine(FormattableString.Invariant(
            $"MP-JOIN host: resume join=0x{j.JoinId:x8} reason={reason} lua_resume={(resumed ? "confirmed" : "unconfirmed")} paused_s={pausedS:F1} phase_at_end={j.Phase}{(abortReason != 0 ? $" abort_sent={Protocol.JoinAbortName(abortReason)}" : "")}"));
        if (resumed) Wo202NoteEvent(FormattableString.Invariant($"the join's hold ended ({reason}, {pausedS:F0} s)"));
    }

    private async Task<bool> ConfirmHostResumeAsync(HostJoin join, string reason)
    {
        var transport = _transport;
        bool deferred = join.PausedUtc is null;
        string operation = deferred ? "host-join-resume-deferred" : "host-join-resume";
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (!ReferenceEquals(Volatile.Read(ref _hostJoin), join) || !ReferenceEquals(_transport, transport) ||
                ProcessorFrameScope.Capture()?.IsAbandoned == true) return false;
            uint token = (uint)Interlocked.Increment(ref _joinResumeToken);
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            join.ResumeCheck = new(token, reply);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try
            {
                // Keep the same ordered lane as JoinTry. The token identifies
                // this check even if a prior HTTP call did execute late.
                await ExecLuaAsync(
                    $"if KCD2MP_JoinResumeControl then KCD2MP_JoinResumeControl(\"{join.JoinId:x8}\", \"{EscapeLua(reason)}\", \"{token:x8}\", {(deferred ? "true" : "false")}) end",
                    deadline.Token);
                await transport.FlushAsync(deadline.Token);
                if (await reply.Task.WaitAsync(deadline.Token))
                {
                    Console.WriteLine($"MP-JOIN resume-confirmed join=0x{join.JoinId:x8} attempt={attempt} deferred={(deferred ? 1 : 0)}");
                    return true;
                }
                Faults.ReportThrottled(operation, new InvalidOperationException("The mod still reports its join pause."));
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Faults.ReportThrottled(operation, new TimeoutException("The mod did not confirm the join resume within 250 ms."));
            }
            catch (OperationCanceledException) when (ProcessorFrameScope.Capture()?.IsAbandoned == true) { return false; }
            catch (ObjectDisposedException) when (!ReferenceEquals(_transport, transport)) { return false; }
            catch (Exception ex) { Faults.ReportThrottled(operation, ex); }
            finally { join.ResumeCheck = null; }

            if (attempt == 3) break;
            try { await Task.Delay(Timeout.Infinite, deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
        Console.WriteLine($"MP-JOIN resume-unconfirmed join=0x{join.JoinId:x8} attempts=3 fallback=mod-safety-timer");
        return false;
    }

    private async Task TryJoinControlAsync(Func<Task> action, string operation)
    {
        try { await action(); }
        catch (Exception ex) when (JoinControlRetired(ex)) { }
        catch (Exception ex) { Faults.ReportThrottled(operation, ex); }
    }

    private bool JoinControlRetired(Exception error) =>
        error is OperationCanceledException &&
            (_wo122Ct.IsCancellationRequested || ProcessorFrameScope.Capture()?.IsAbandoned == true) ||
        (!_wo122Connected && error is (IOException or System.Net.Sockets.SocketException or ObjectDisposedException));

    // ---------------------------------------------------------------- joiner side

    private object? _joinPreparation;

    private Task SendJoinRequestAsync() => StartJoinRequestAsync(playerRequested: false);

    private async Task StartJoinRequestAsync(bool playerRequested)
    {
        if (!JoinerSharedEffective) { Console.WriteLine($"MP-JOIN mp_join_request needs a shared-world session ({(_hostModeKnown ? "the host runs separate worlds" : "mp_shared_world off here and no word from a host")})"); return; }
        if (!_wo122Connected || !_combatRoleApplied) { Console.WriteLine("MP-JOIN mp_join_request: no session"); return; }
        if (_isDamageAuthority) { Console.WriteLine("MP-JOIN mp_join_request: this machine is the host -- the joiner asks"); return; }
        var preparing = new object();
        lock (_joinGate)
        {
            if (_joinPreparation is not null || _joinRx is not null || _joinOutId != 0 || _jj is not null ||
                _leaveInProgress || _returningFromSharedWorld)
            {
                Console.WriteLine("MP-JOIN request refused reason=transition-active");
                return;
            }
            if (playerRequested && (_gameQuitting || _where is not (GameWhere.World or GameWhere.Menu) ||
                OwnLoadExpected || LinkHeld || HostAbsentPause ||
                (_joinedWorld && !T3AdmitInWorldRejoinFrom("player-request"))))
            {
                Console.WriteLine("MP-JOIN player request refused reason=world-not-ready");
                return;
            }
            if (playerRequested) ResetJoinSessionState("player-request", suppressAutomatic: false);
            _joinPreparation = preparing;
        }
        try
        {
            if (Wo180SlotAvailableOrTell()) await PrepareAndSendJoinAsync(preparing);
        }
        finally
        {
            lock (_joinGate)
                if (ReferenceEquals(_joinPreparation, preparing)) _joinPreparation = null;
        }
    }

    private async Task PrepareAndSendJoinAsync(object preparing)
    {
        var link = _wo122Stream;
        byte host = _hostModeFrom;
        var selection = _joinedWorld ? null : CurrentCharacter();
        string? build = _peerHostBuild;
        uint? seed = HostSeedForOwn();
        (JoinCharacterSelection? Character, string Why) prepared;
        try { prepared = await Task.Run(() => Wo125PrepareCharacter(selection, build, seed)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Console.WriteLine($"MP-HENRY joiner: selected character cannot be prepared ({ex.GetType().Name})");
            lock (_joinGate) if (ReferenceEquals(_joinPreparation, preparing))
                SetJoinUi("no-save", "The selected character cannot be read from this profile.", "no-henry-source");
            return;
        }
        JoinCalendarRequest request;
        lock (_joinGate)
        {
            if (!ReferenceEquals(_joinPreparation, preparing) || _joinRx is not null || _joinOutId != 0 ||
                _jj is not null || _leaveInProgress || _gameQuitting)
            {
                ReleasePendingCharacter(prepared.Character);
                Console.WriteLine("MP-JOIN request refused reason=preparation-retired");
                return;
            }
            if (prepared.Character is null)
            {
                Console.WriteLine($"MP-HENRY joiner: request refused before transfer ({prepared.Why})");
                SetJoinUi("no-save", prepared.Why, "no-henry-source");
                return;
            }
            if (!_hostModeKnown || link is null || !ReferenceEquals(_wo122Stream, link) || _hostModeFrom != host ||
                HostSeedForOwn() != seed || _peerHostBuild != build)
            {
                ReleasePendingCharacter(prepared.Character);
                Console.WriteLine("MP-JOIN mp_join_request: waiting for a confirmed host on this relay connection");
                return;
            }
            request = new((uint)Random.Shared.Next(1, int.MaxValue), host, link) { Character = prepared.Character };
            ClearJoinCharacterRequest();
            _joinOutId = request.JoinId;
            ClearJoinCalendarBootstrap();
            Volatile.Write(ref _joinCalendarRequest, request);
            Wo206NoteOwnAttempt(request.JoinId);
            SetJoinUi("requested", "Asking your host for the world...");
        }
        try
        {
            await WriteScopedPacketAsync(request.Link, WorldReceiver.BuildRequest(request.JoinId, Protocol.JoinQuestVersion, request.Host), _wo122Ct,
                new RelayWriteScope(
                    () => ReferenceEquals(Volatile.Read(ref _joinCalendarRequest), request) &&
                        ReferenceEquals(_wo122Stream, request.Link) ? null : "join-request-retired",
                    reason => Console.WriteLine($"MP-JOIN joiner: join 0x{request.JoinId:x8} request refused reason={reason}"),
                    () => Console.WriteLine($"MP-JOIN joiner: join 0x{request.JoinId:x8} requested from the host")));
        }
        catch (Exception ex)
        {
            lock (_joinGate)
            {
                if (ReferenceEquals(_joinCalendarRequest, request))
                {
                    ClearJoinCharacterRequest();
                    if (_joinOutId == request.JoinId) _joinOutId = 0;
                    ClearJoinCalendarBootstrap();
                }
            }
            Console.WriteLine($"MP-JOIN joiner: request not sent: {ex.Message}");
        }
    }

    private async Task CancelOutgoingJoinAsync()
    {
        const string message = "Join cancelled.";
        JoinerJoin? active;
        WorldReceiver? transfer;
        Stream? link;
        uint id;
        byte host;
        bool preparing;
        lock (_joinGate)
        {
            active = _jj;
            transfer = _joinRx;
            var request = _joinCalendarRequest;
            link = request?.Link ?? _wo122Stream;
            id = active?.JoinId ?? transfer?.JoinId ?? _joinOutId;
            host = active?.Host ?? transfer?.Host ?? request?.Host ?? Protocol.JoinTargetHost;
            if (active is { Phase: not ("preparing" or "loading" or "post-load") } ||
                (id == 0 && _joinPreparation is null))
            {
                Console.WriteLine("MP-JOIN player cancel refused reason=no-active-join");
                return;
            }
            ResetJoinSessionState("player-cancel", suppressAutomatic: true);
            preparing = active?.Phase == "preparing";
            active?.QuestStop.Cancel();
            if (preparing) active!.Abandon();
            if (active is not null && !preparing)
            {
                SetJoinUi("loading", "Waiting for the cancelled load to finish...");
                StartOrphanedJoinCleanup(active, "player-cancel", message);
            }
            else SetJoinUi("aborted", message);
            _joinPreparation = null;
            _joinRx = null;
            _joinOutId = 0;
            ClearJoinCharacterRequest();
            ClearJoinCalendarBootstrap();
            _joinReceivedId = 0;
        }
        transfer?.Abort();
        if (preparing)
        {
            await AbortJoinerJoinAsync(active!, Protocol.JoinAbortJoinerCancel, "player-cancel", message);
            return;
        }
        if (id != 0 && link is not null && ReferenceEquals(link, _wo122Stream))
        {
            try { await WritePacketAsync(link, WorldReceiver.BuildAbort(host, id, Protocol.JoinAbortJoinerCancel), _wo122Ct); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                Console.WriteLine($"MP-JOIN joiner: join 0x{id:x8} player cancel not sent ({ex.GetType().Name})");
            }
        }
        Console.WriteLine($"MP-JOIN joiner: join 0x{id:x8} player-cancel engine_pending={On(active is not null)}");
    }

    private bool JoinReadyCurrent(JoinerJoin join, JoinCalendarRequest request) =>
        ReferenceEquals(request, Volatile.Read(ref _joinCalendarRequest)) &&
        join.CalendarVerified && JoinCalendarActuatorCurrent(join) && join.Phase == "post-load" &&
        join.EngineReceipt?.MatchesTerminal(loaded: true) == true &&
        join.WorldSavedSeq != 0 && _joinReceivedId == join.JoinId && _joinReceivedSeq == join.WorldSavedSeq &&
        (!LoadSequenceEnabled || _worldLoad.Current is { Phase: WorldLoadPhase.Reconstruct } load &&
            load.Generation == join.LoadGeneration && load.HostWorld == join.HostWorldEpoch);

    /// <summary>Ready belongs to the verified attempt all the way through the physical relay writer.</summary>
    private async Task<bool> SendJoinerReadyAsync(JoinerJoin join, JoinCalendarRequest request)
    {
        var stream = request.Link;
        var ct = _wo122Ct;
        if (join.QuestReceipt is not { } receipt || !JoinBaselineStillCurrent(request)) return false;
        byte[] packet = Protocol.BuildJoinUp(Protocol.JoinerReadyUp, join.Host, join.JoinId, receipt);
        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        ValueTask? Admit(Func<ValueTask> send)
        {
            lock (_joinGate)
            {
                if (ct.IsCancellationRequested || !JoinReadyCurrent(join, request) || !JoinBaselineStillCurrent(request) || join.ReadyHandoffStarted)
                {
                    sent.TrySetResult(false);
                    return null;
                }
                join.ReadyHandoffStarted = true;
                return send();
            }
        }

        try
        {
            if (_w213Writer is { } writer && ReferenceEquals(_w213Stream, stream))
            {
                writer.Enqueue(packet, afterWrite: () => sent.TrySetResult(true), startWrite: Admit);
                Task completed = await Task.WhenAny(sent.Task, join.Abandoned.Task).WaitAsync(ct);
                if (completed != sent.Task || !await sent.Task) return false;
            }
            else
            {
                await _tcpWriteLock.WaitAsync(ct);
                try
                {
                    if (Admit(() => stream.WriteAsync(packet, ct)) is not { } physicalWrite) return false;
                    await physicalWrite;
                    if (_sessionRecorder is { } recorder) RecordRelayWrite(recorder, packet);
                }
                finally { _tcpWriteLock.Release(); }
            }
            Console.WriteLine($"MP-JOIN joiner: ready sent for join 0x{join.JoinId:x8} (worldsaved_seq={join.WorldSavedSeq}, wo124)");
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Console.WriteLine($"MP-JOIN joiner: join 0x{join.JoinId:x8} ready write did not confirm: {ex.GetType().Name}");
            return false;
        }
    }

    private uint _joinReceivedId, _joinReceivedSeq;

    private void OnJoinStatusIn(byte src, uint joinId, byte[] body, Stream? receivedOn)
    {
        if (body.Length >= 2 && body[0] is Protocol.JoinQuestSelected or Protocol.JoinQuestManifest or Protocol.JoinQuestAccepted)
        {
            ReceiveJoinQuestStatus(src, joinId, body);
            return;
        }
        if (!JoinStatusCodec.TryDecode(body, out byte state, out byte reason, out ushort arg)) return;
        if (state == Protocol.JoinStateSession) { Wo124OnSessionMode(src, reason, joinId, arg); return; }   // WO-124: the host's session mode (WO-125: + its world)
        if (state == Protocol.JoinStateReloading) { Wo125OnHostReloading(); return; }                   // WO-125: the host started a load
        if (state == Protocol.JoinStateHostKey) { Wo157OnHostKey(joinId); return; }                       // WO-157: the host's install key
        if (state is Protocol.JoinStateRefused or Protocol.JoinStateResumed &&
            (reason == Protocol.JoinReasonId("previous-save-unresolved") || reason == Protocol.JoinReasonId("save-proof-unconfirmed")))
        {
            lock (_joinGate)
            {
                if (_joinCalendarRequest is not { } pending || pending.JoinId != joinId || pending.Host != src ||
                    !ReferenceEquals(pending.Link, receivedOn) || !ReferenceEquals(receivedOn, _wo122Stream) ||
                    _joinOutId != joinId || _jj is not null || _joinRx is not null || _leaveInProgress || _isDamageAuthority) return;
                if (reason == Protocol.JoinReasonId("previous-save-unresolved"))
                    Volatile.Write(ref _blockedJoinRetry, new(pending.Link, pending.Host, _w206.World, _peerTag, CurrentChoice()));
                _joinOutId = 0;
                ClearJoinCharacterRequest();
                ClearJoinCalendarBootstrap();
                SetJoinUi("refused", reason == Protocol.JoinReasonId("previous-save-unresolved")
                    ? "A previous host save could still finish. Restart the host game and agent before rejoining."
                    : "The host could not confirm safe saving. Check that the host agent and game mod are the same build, then restart both.",
                    Protocol.JoinReasonName(reason));
            }
            return;
        }
        if (!Wo206JoinerStatusAdmitted(joinId, state)) return;   // WO-206 E: a status of an attempt not live here never reaches the UI
        string st = Protocol.JoinStateName(state), rs = Protocol.JoinReasonName(reason);
        Console.WriteLine($"MP-JOIN joiner: host status join=0x{joinId:x8} state={st} reason={rs} arg={arg}");
        switch (state)
        {
            case Protocol.JoinStateDeferred: SetJoinUi("deferred", Wo159Rules.DeferredText(rs, arg)); break;   // WO-159: the prologue says how long
            case Protocol.JoinStatePaused:
            case Protocol.JoinStateSaving: SetJoinUi("saving", "Your host is saving the world..."); break;
            case Protocol.JoinStateWaitingReady: SetJoinUi("received", "World received. Loading..."); break;
            case Protocol.JoinStateRefused:
                _joinOutId = 0;
                SetJoinUi("refused", rs == "not-henry" ? "Your host is in a part of the story where you can't join yet." : $"Your host can't take a join right now ({rs}).");   // WO-125
                break;
            case Protocol.JoinStateResumed:
                // WO-124: a message this joiner already gave (no own save, a failed splice) stays.
                if (rs != "ready" && _joinUiState is not ("no-save" or "failed" or "left" or "refused")) SetJoinUi("aborted", $"The join ended ({rs}).");
                break;
        }
    }

    private async Task OnWorldOfferInAsync(byte host, uint joinId, byte[] body, CancellationToken ct, uint receiveWorld)
    {
        if (_joinCalendarRequest is { } selected && selected.JoinId == joinId && selected.Host == host && !selected.QuestVersionSelected)
        {
            if (_joinOutId == joinId) _joinOutId = 0;
            SetJoinUi("failed", "This host does not support verified quest catch-up. Update the host and relay.");
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, Protocol.JoinAbortProtocol)), "join-version");
            return;
        }
        if (!JoinerSharedEffective || _isDamageAuthority)
        {
            Console.WriteLine($"MP-JOIN joiner: offer 0x{joinId:x8} refused ({(!JoinerSharedEffective ? "not a shared-world session" : "this machine is the host")})");
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, Protocol.JoinAbortSharedWorldOff)), "join-status-reply");
            return;
        }
        if (joinId != _joinOutId)
        {
            Console.WriteLine($"MP-JOIN joiner: offer 0x{joinId:x8} refused: this machine asked for 0x{_joinOutId:x8}");
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, Protocol.JoinAbortProtocol)), "join-status-reply");
            return;
        }
        if (Volatile.Read(ref _joinCalendarRequest) is not { } request || request.JoinId != joinId ||
            request.Host != host || !ReferenceEquals(request.Link, _wo122Stream))
        {
            DropJoinCalendar(host, joinId, "offer-not-current-host");
            return;
        }
        var offer = WorldOffer.TryDecode(body, out string why);
        if (offer is null)
        {
            Console.WriteLine($"MP-JOIN joiner: offer 0x{joinId:x8} refused: {why}");
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, why.Contains("limit") ? Protocol.JoinAbortTooBig : Protocol.JoinAbortProtocol)), "join-status-reply");
            return;
        }
        if (offer.Value.Run is { } run && !H21GuestOfferRunCurrent(host, receiveWorld, run))
        {
            DropJoinCalendar(host, joinId, "offer-run-world-not-current");
            return;
        }
        string dir = WorldReceiver.DefaultStagingDir();
        try
        {
            lock (_joinGate)
            {
                if (!ReferenceEquals(request, _joinCalendarRequest) || _joinOutId != joinId ||
                    !ReferenceEquals(request.Link, _wo122Stream) || _joinRx is not null) return;
                _joinRx = new WorldReceiver(dir, joinId, host, offer.Value) { HostWorldEpoch = receiveWorld };
                _joinRxLastDecile = -1;
                Interlocked.Exchange(ref _joinUiTotal, offer.Value.Size);
                Interlocked.Exchange(ref _joinUiBytes, 0);
                SetJoinUi("receiving", "Receiving the world... 0%");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"MP-JOIN joiner: cannot stage the world: {ex.Message}");
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, Protocol.JoinAbortIo)), "join-status-reply");
            return;
        }
        Console.WriteLine(FormattableString.Invariant(
            $"MP-JOIN joiner: offer 0x{joinId:x8} bytes={offer.Value.Size} chunks={offer.Value.ChunkCount} sha256={Convert.ToHexString(offer.Value.Sha256)[..16].ToLowerInvariant()} worldsaved_seq={offer.Value.WorldSavedSeq} md5={Convert.ToHexString(offer.Value.Md5)[..8].ToLowerInvariant()} -> <data>/join-staging"));
    }

    private async Task OnWorldChunkInAsync(byte host, uint joinId, byte[] body, CancellationToken ct)
    {
        if (_joinRx is not { } rx || rx.JoinId != joinId || rx.Host != host || body.Length < 5) return;
        uint index = BinaryPrimitives.ReadUInt32LittleEndian(body);
        var res = rx.Accept(index, body.AsSpan(4), out string why);
        if (res == WorldReceiver.ChunkResult.Error)
        {
            if (!FailWorldTransfer(rx, "The world transfer failed.")) return;
            rx.Abort();
            Console.WriteLine($"MP-JOIN joiner: join 0x{joinId:x8} chunk rejected ({why}) -- staging deleted, aborting");
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, Protocol.JoinAbortProtocol)), "join-status-reply");
            return;
        }
        double secs = (DateTime.UtcNow - rx.StartedUtc).TotalSeconds;
        double rate = rx.Received / Math.Max(secs, 1e-3);
        int decile = (int)(rx.Percent / 10);
        lock (_joinGate)
        {
            if (!ReferenceEquals(_joinRx, rx)) return;
            Interlocked.Exchange(ref _joinUiBytes, rx.Received);
            _joinUiEtaS = rate > 0 ? (rx.Offer.Size - rx.Received) / rate : 0;
            _joinUiMessage = FormattableString.Invariant($"Receiving the world... {rx.Percent:F0}%");
            if (decile != _joinRxLastDecile)
            {
                _joinRxLastDecile = decile;
                Console.WriteLine(FormattableString.Invariant($"MP-JOIN joiner: receiving {rx.Received}/{rx.Offer.Size} B ({rx.Percent:F0}%) eta_s={_joinUiEtaS:F1}"));
            }
        }
        if (res != WorldReceiver.ChunkResult.Complete)
        {
            if (res == WorldReceiver.ChunkResult.AckDue) await WriteJoinAsync(rx.BuildAck());
            return;
        }

        var run = rx.Offer.Run;
        JoinCalendarRequest? transferRequest = null;
        if (run is not null && Volatile.Read(ref _joinCalendarRequest) is { } request && request.JoinId == joinId &&
            request.Host == host && ReferenceEquals(request.Link, _wo122Stream))
            transferRequest = request;
        if (run is null) await WriteJoinAsync(rx.BuildAck());
        else if (transferRequest is not null && !await TryWriteRunTransferAsync(rx, transferRequest, rx.BuildAck())) return;

        if (run is { } scoped && !RunTransferCurrent(rx, transferRequest, scoped))
        {
            await RetireRunTransferAsync(rx, transferRequest);
            return;
        }
        var (ok, reason, fwhy) = rx.Finish();
        if (run is { } finished && !RunTransferCurrent(rx, transferRequest, finished))
        {
            await RetireRunTransferAsync(rx, transferRequest);
            return;
        }
        if (!ok)
        {
            if (!FailWorldTransfer(rx, "The world arrived damaged -- the join was stopped.")) return;
            Console.WriteLine($"MP-JOIN joiner: join 0x{joinId:x8} REJECTED: {fwhy} -- deleted, aborting ({Protocol.JoinAbortName(reason)})");
            await TryJoinControlAsync(() => WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, reason)), "join-status-reply");
            return;
        }
        if (run is { } completed)
        {
            if (!await TryWriteRunTransferAsync(rx, transferRequest!, rx.BuildDone())) return;
            lock (_joinGate)
            {
                if (RunTransferCurrent(rx, transferRequest, completed))
                {
                    _joinRx = null;
                    CompleteWorldTransfer(rx, secs);
                    return;
                }
            }
            await RetireRunTransferAsync(rx, transferRequest);
            return;
        }

        await WriteJoinAsync(rx.BuildDone());
        lock (_joinGate)
        {
            // A player can cancel on another thread while Done is waiting for
            // the writer. Its completed transfer no longer owns an engine load.
            if (ReferenceEquals(_joinRx, rx) && _joinOutId == joinId)
            {
                _joinRx = null;
                CompleteWorldTransfer(rx, secs);
            }
            else Console.WriteLine($"MP-JOIN joiner: join 0x{joinId:x8} completed transfer retired before load");
        }
    }

    private bool FailWorldTransfer(WorldReceiver receiver, string message)
    {
        lock (_joinGate)
        {
            if (!ReferenceEquals(_joinRx, receiver)) return false;
            _joinRx = null;
            _joinOutId = 0;
            ClearJoinCharacterRequest();
            ClearJoinCalendarBootstrap();
            SetJoinUi("failed", message);
            return true;
        }
    }

    private void CompleteWorldTransfer(WorldReceiver rx, double secs)
    {
        _joinReceivedId = rx.JoinId;
        _joinReceivedSeq = rx.Offer.WorldSavedSeq;
        _joinReceivedMd5 = rx.Offer.Md5;   // WO-125: the join save's md5, the key of its matched pair
        _joinOutId = 0;
        SetJoinUi("received", "World received. Loading...");
        Console.WriteLine(FormattableString.Invariant(
            $"MP-JOIN joiner: join 0x{rx.JoinId:x8} received {rx.Received} B in {secs:F2} s -- sha256 ok, WhsSave.Verify ok, md5 = the offer's -> <data>/join-staging/{Path.GetFileName(rx.FinalPath)}"));
        _ = Wo124OnWorldReceivedAsync(rx.JoinId, rx.Host, rx.FinalPath, rx.Offer.WorldSavedSeq, rx.HostWorldEpoch, rx.Offer.Run);   // WO-124: splice, place, load -- off the frame loop (a load takes ~50 s)
    }

    private bool RunTransferCurrent(WorldReceiver rx, JoinCalendarRequest? request, WorldRunOffer run) =>
        ReferenceEquals(_joinRx, rx) && _joinOutId == rx.JoinId && request is not null &&
        ReferenceEquals(Volatile.Read(ref _joinCalendarRequest), request) && ReferenceEquals(_wo122Stream, request.Link) &&
        H21GuestOfferRunCurrent(rx.Host, rx.HostWorldEpoch, run);

    private async Task<bool> TryWriteRunTransferAsync(WorldReceiver rx, JoinCalendarRequest request, byte[] packet)
    {
        try
        {
            await WritePacketAsync(request.Link, packet, _wo122Ct);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Console.WriteLine($"MP-JOIN joiner: transfer 0x{rx.JoinId:x8} write did not confirm ({ex.GetType().Name})");
            await RetireRunTransferAsync(rx, request);
            return false;
        }
    }

    private async Task RetireRunTransferAsync(WorldReceiver rx, JoinCalendarRequest? request)
    {
        Stream? notify = null;
        CancellationToken relayToken = default;
        lock (_joinGate)
        {
            if (ReferenceEquals(_joinRx, rx)) _joinRx = null;
            // The transfer's staging names are keyed by join id. A replacement can own them already.
            if (_joinRx?.JoinId != rx.JoinId)
            {
                rx.Abort();
                var active = _joinCalendarRequest;
                if (active is null ? _joinOutId == rx.JoinId : ReferenceEquals(active, request))
                {
                    if (active is not null && ReferenceEquals(active.Link, _wo122Stream))
                    {
                        notify = active.Link;
                        relayToken = _wo122Ct;
                    }
                    ClearJoinCharacterRequest();
                    ClearJoinCalendarBootstrap();
                    if (_joinOutId == rx.JoinId) _joinOutId = 0;
                    SetJoinUi("aborted", "Your host changed worlds during the transfer.", "world-changed");
                    Wo202RejoinFailed("world-changed");
                }
            }
        }
        DropJoinCalendar(rx.Host, rx.JoinId, "completed-run-transfer-retired");
        if (notify is null) return;
        try { await WritePacketAsync(notify, WorldReceiver.BuildAbort(rx.Host, rx.JoinId, Protocol.JoinAbortWorldChanged), relayToken); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Console.WriteLine($"MP-JOIN joiner: stale transfer 0x{rx.JoinId:x8} abort not sent ({ex.GetType().Name})");
        }
    }

    private void SetJoinUi(string state, string message, string reason = "", bool canFresh = false, int showForMs = 0)
    {
        _joinUiReason = reason;
        _joinUiCanFresh = canFresh;
        _joinUiMessage = message;
        Volatile.Write(ref _joinUiExpiresAtMs, showForMs == 0 ? 0 : Environment.TickCount64 + showForMs);
        _joinUiState = state;
    }

    /// <summary>GET /join-status for the launcher (hand-rolled JSON, like /version-status).</summary>
    internal string JoinStatusJson()
    {
        long b = Interlocked.Read(ref _joinUiBytes), t = Interlocked.Read(ref _joinUiTotal);
        double pct = t > 0 ? 100.0 * b / t : 0;
        string state = _joinUiState;
        long expires = Volatile.Read(ref _joinUiExpiresAtMs);
        // Polling the existing launcher status is enough to end the notice.
        // No delayed write can clear the state of a later join.
        bool expired = state == "in" && expires != 0 && Environment.TickCount64 >= expires;
        var sb = new StringBuilder(160);
        sb.Append("{\"State\":\"").Append(expired ? "idle" : state).Append("\",\"Percent\":").Append(pct.ToString("F1", CultureInfo.InvariantCulture))
          .Append(",\"Bytes\":").Append(b).Append(",\"Total\":").Append(t)
          .Append(",\"EtaS\":").Append(_joinUiEtaS.ToString("F1", CultureInfo.InvariantCulture))
          .Append(",\"Message\":\"").Append(expired ? "" : _joinUiMessage.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"')
          .Append(",\"Reason\":\"").Append(expired ? "" : _joinUiReason).Append("\",\"CanFresh\":").Append(!expired && _joinUiCanFresh ? "true" : "false").Append('}');
        return sb.ToString();
    }
}

