// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

/// <summary>The native side of the calendar join fixture. GameBridge owns all relay frames and load decisions.</summary>
internal sealed class JoinCalendarTestPipe : IAsyncDisposable
{
    public const long HostWorldMs = 572_161_000;
    public const double HostRatio = 15;

    private const byte Pong = 0x83, Result = 0x81, Wo140Reply = 0xA4, Wo151Reply = 0xAB, Wo163Reply = 0xAC;
    private const int BrokenPipe = unchecked((int)0x8007006D);
    private const int PipeClosing = unchecked((int)0x800700E8);
    private const int PipeNotConnected = unchecked((int)0x800700E9);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serverLoop;
    private volatile bool _shutdownStarted;
    private readonly bool _failCalendarArm;
    private readonly bool _failCalendarVerify;
    private readonly bool _refuseHold;
    private readonly Func<long>? _nativeClock;
    private int _refusedRenewals;
    private int _renewalAttempts;
    private int _pauseStarts;
    private long _pauseDeadline;
    private readonly TaskCompletionSource _arm = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _verify = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _calendar = new();
    private long? _armedWorldMs, _loadedWorldMs, _verifiedWorldMs;
    private double _armedRatio;
    private int _snapshotWhileHeld;
    private int _armRequests;
    private bool _held;
    private byte _loadPhase, _loadFlags, _lifecyclePhase;
    private ulong _loadGeneration, _lifecycleGeneration;

    public CombatPipe Pipe { get; }
    internal Task Completion => _serverLoop;
    public Func<int, string, bool>? SaveListed { get; set; }
    public Action? ManualSaveAdmitted { get; set; }
    public bool QuestApplyAvailable { get; init; } = true;
    public bool QuestReadAvailable { get; init; } = true;
    public bool CanQuickSave { get; init; } = true;
    public Action<string>? ClockReplyTrace { get; init; }
    public Action? BeforeCalendarArm { get; set; }
    public Action<string>? RequestScopedSnapshot { get; set; }
    public Task ArmObserved => _arm.Task;
    public int ArmRequests => Volatile.Read(ref _armRequests);
    public Task VerifyObserved => _verify.Task;
    public Task HoldObserved => _hold.Task;
    public Task ReleaseObserved => _release.Task;
    public int RenewalAttempts => Volatile.Read(ref _renewalAttempts);
    public int PauseStarts => Volatile.Read(ref _pauseStarts);
    public bool NativePauseEffective => Volatile.Read(ref _held) &&
        (_nativeClock is null || _nativeClock() <= Interlocked.Read(ref _pauseDeadline));
    public bool SnapshotWhileHeld => Volatile.Read(ref _snapshotWhileHeld) != 0;
    public long? ArmedWorldMs { get { lock (_calendar) return _armedWorldMs; } }
    public long? VerifiedWorldMs { get { lock (_calendar) return _verifiedWorldMs; } }

    public JoinCalendarTestPipe(bool failCalendarArm = false, bool failCalendarVerify = false, bool refuseHold = false,
        Func<long>? nativeClock = null, int refusedRenewals = 0, TimeProvider? controlTime = null, bool startServer = true)
    {
        _failCalendarArm = failCalendarArm;
        _failCalendarVerify = failCalendarVerify;
        _refuseHold = refuseHold;
        _nativeClock = nativeClock;
        _refusedRenewals = refusedRenewals;
        string name = $"h20-calendar-{Guid.NewGuid():N}";
        Pipe = new CombatPipe(name) { ControlTime = controlTime ?? TimeProvider.System };
        _serverLoop = startServer ? ServeAsync(name, _stop.Token) : Task.CompletedTask;
    }

    // Called by the load boundary before publishing the guest's physical Gameplay marker in kcd.log.
    public void ObserveGameplayStarted()
    {
        lock (_calendar)
        {
            _loadedWorldMs = _armedWorldMs;
        }
    }

    public void ObserveMainMenu()
    {
        ClearFollower();
    }

    private void ClearFollower()
    {
        lock (_calendar) _armedWorldMs = _loadedWorldMs = null;
    }

    // The bridge may cancel a physical write during teardown before this fixture is disposed.
    public void BeginShutdown() => _shutdownStarted = true;

    private async Task ServeAsync(string name, CancellationToken ct)
    {
        try
        {
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            while (!ct.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(ct);
                try
                {
                    var header = new byte[3];
                    byte seq = 0;
                    while (await server.ReadAtLeastAsync(header, header.Length, false, ct) == header.Length)
                    {
                        var payload = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1))];
                        if (await server.ReadAtLeastAsync(payload, payload.Length, false, ct) != payload.Length)
                            break;
                        var (type, body) = Reply(header[0], seq++, payload);
                        if (header[0] == 0x23 && payload is [15, ..])
                        {
                            string requested = payload.Length == 9
                                ? BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(1)).ToString("X16")
                                : "missing";
                            Console.WriteLine($"[calendar-double] WO137/15 requested={requested} current={_loadGeneration:X16} phase={_loadPhase} flags=0x{_loadFlags:X2} replyType=0x{type:X2} seq={body[1]}");
                        }
                        byte[] frame = [type, (byte)body.Length, (byte)(body.Length >> 8), .. body];
                        await server.WriteAsync(frame, ct);
                        await server.FlushAsync(ct);
                    }
                }
                catch (IOException error) when (PeerDeparted(server, error))
                {
                    if (_shutdownStarted) return;
                    // CombatPipe explicitly drops streams when the physical
                    // framing or the first sequence can no longer be trusted.
                    // An unexpected live close still fails the fixture.
                    string reason = Pipe.LastConnectionDropReason;
                    if (reason != "sequence-unconfirmed" && !reason.StartsWith("physical-write-cancelled-", StringComparison.Ordinal))
                    {
                        Console.WriteLine($"[calendar-double] unexpected peer close reason={reason} hresult=0x{error.HResult:x8}");
                        throw;
                    }
                }
                server.Disconnect();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) when (ct.IsCancellationRequested) { }
    }

    private static bool PeerDeparted(NamedPipeServerStream server, IOException error) =>
        !server.IsConnected ||
        error.HResult is BrokenPipe or PipeClosing or PipeNotConnected ||
        error.InnerException is SocketException
        {
            SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown or SocketError.NotConnected
        };

    internal (byte Type, byte[] Body) Reply(byte type, byte seq, byte[] request) => type switch
    {
        0x03 => (Pong, []),
        // Session, respawn and combat setup have no readback beyond these Result ACKs.
        0x0C or 0x0D or 0x16 or 0x18 or 0x20 or 0x2C => (Result, [1, seq, 0]),
        0x1D when request.Length >= 3 && request.Length == 3 + request[2] => (0x8D, SaveList(seq, request)),
        0x1E => (0x8E, [1, seq, 1, 1, 1]),
        0x23 when request is [13, ..] => (0x9D, EmptyJoinJournal(seq, request)),
        0x23 when request is [15, ..] => (0x9D, JoinQuestScope(seq, request)),
        0x26 when request is [9] => (Wo140Reply, CalendarSnapshot(seq)),
        0x26 when request is [10, ..] && request.Length == 18 => (Wo140Reply, CalendarFollow(seq, request)),
        0x2A when request is [8, _, _, _] => (Wo151Reply, JoinHold(seq, request)),
        0x2B when request.Length > 0 => (Wo163Reply, Wo163(seq, request)),
        _ => (Result, [0, seq, (byte)PipeReason.UnknownCommand]),
    };

    // Synthetic calendar saves have no journal mutations; start and end are both zero.
    private uint _capturedJoin;
    private byte[] EmptyJoinJournal(byte seq, ReadOnlySpan<byte> request)
    {
        if (request.Length != 10) return [0, seq, 13, 1];
        uint join = BinaryPrimitives.ReadUInt32LittleEndian(request[2..]);
        if (join == 0) return [0, seq, 13, 1];
        if (request[1] == 0)
        {
            if (_capturedJoin != 0) return [0, seq, 13, 3];
            _capturedJoin = join;
        }
        if (_capturedJoin != join) return [0, seq, 13, 3];
        switch (request[1])
        {
            case 0:
            case 1: return ReplyBody(seq, 13, 4);
            case 3:
                _capturedJoin = 0;
                return ReplyBody(seq, 13, 0);
            case 4:
                if (BinaryPrimitives.ReadUInt32LittleEndian(request[6..]) != 0) return [0, seq, 13, 3];
                _capturedJoin = 0;
                return ReplyBody(seq, 13, 4);
            default: return [0, seq, 13, 1];
        }
    }

    private byte[] JoinQuestScope(byte seq, ReadOnlySpan<byte> request)
    {
        // ServeAsync dispatches serially, so the load stamp cannot change between
        // receiving this command and evaluating it here. Native load_allows reads
        // the trailing generation before wo137::handle validates the exact shape.
        if (request.Length < 9 || _loadPhase != (byte)WorldLoadPhase.Reconstruct ||
            _loadFlags != 0 || _loadGeneration == 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(request[^8..]) != _loadGeneration)
            return [0, seq, 15, (byte)PipeReason.LoadRefused];
        if (request.Length != 9 || !QuestApplyAvailable || !QuestReadAvailable)
            return [0, seq, 15, 1]; // wo137::kRBadRequest
        return [1, seq, 15, 0];
    }

    private byte[] SaveList(byte seq, ReadOnlySpan<byte> request)
    {
        bool listed = SaveListed?.Invoke((sbyte)request[1], System.Text.Encoding.ASCII.GetString(request[3..])) ?? true;
        return [1, seq, (byte)(listed ? 1 : 0), 0, 0, 1, 0, request[1], request[1], 0, 0, 0];
    }

    private byte[] CalendarSnapshot(byte seq)
    {
        if (_held) Volatile.Write(ref _snapshotWhileHeld, 1);
        byte[] body = ReplyBody(seq, 9, 17);
        body[4] = 1;
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(5), HostWorldMs);
        // The synthetic Gameplay event applies the armed follower. A host has no
        // applied follower and reports its ordinary rate unless the host is held.
        lock (_calendar)
            BinaryPrimitives.WriteDoubleLittleEndian(body.AsSpan(13),
                _held ? 0 : _loadedWorldMs.HasValue ? _armedRatio : HostRatio);
        ClockReplyTrace?.Invoke(FormattableString.Invariant(
            $"[calendar-double] guest op=9 seq={seq} gen={_loadGeneration} phase={_loadPhase} world_ms={BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(5))} ratio={BinaryPrimitives.ReadDoubleLittleEndian(body.AsSpan(13))}"));
        return body;
    }

    private byte[] CalendarFollow(byte seq, ReadOnlySpan<byte> request)
    {
        byte[] body = ReplyBody(seq, 10, 17);
        long worldMs = BinaryPrimitives.ReadInt64LittleEndian(request[2..]);
        double ratio = BinaryPrimitives.ReadDoubleLittleEndian(request[10..]);
        bool valid = worldMs is >= 0 and <= HostCalendar.MaxWorldMs && ratio is >= 0 and <= HostRatio;
        lock (_calendar)
        {
            switch (request[1])
            {
                case 0:
                    _armedWorldMs = _loadedWorldMs = null;
                    break;
                case 1:
                    if (!valid || !_loadedWorldMs.HasValue) break;
                    _armedWorldMs = _loadedWorldMs = worldMs;
                    _armedRatio = ratio;
                    body[4] = 1;
                    BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(13), worldMs);
                    break;
                case 2:
                    Interlocked.Increment(ref _armRequests);
                    BeforeCalendarArm?.Invoke();
                    // The real mode 2 accepts a new latch in an already loaded world.
                    // The old Gameplay receipt cannot verify that newly armed latch.
                    if (!_failCalendarArm && valid)
                    {
                        _armedRatio = ratio;
                        _armedWorldMs = worldMs;
                        _loadedWorldMs = null;
                        body[4] = 2;
                    }
                    _arm.TrySetResult();
                    break;
                case 3:
                    if (!_failCalendarVerify && _loadedWorldMs is { } loaded)
                    {
                        _verifiedWorldMs = loaded;
                        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(5), loaded);
                        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(13), loaded);
                        body[4] = 1;
                    }
                    _verify.TrySetResult();
                    break;
            }
        }
        ClockReplyTrace?.Invoke(FormattableString.Invariant(
            $"[calendar-double] guest op=10 mode={request[1]} seq={seq} gen={_loadGeneration} phase={_loadPhase} requested_ms={worldMs} requested_ratio={BinaryPrimitives.ReadDoubleLittleEndian(request[10..])} result={body[4]} after_ms={BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(13))}"));
        return body;
    }

    private byte[] JoinHold(byte seq, ReadOnlySpan<byte> request)
    {
        bool held = request[1] != 0;
        if (held && _nativeClock is not null)
        {
            Interlocked.Increment(ref _renewalAttempts);
            if (_refusedRenewals > 0)
            {
                --_refusedRenewals;
                return [0, seq, 8, 0, (byte)(NativePauseEffective ? 1 : 0)];
            }
        }
        SetHold(held, BinaryPrimitives.ReadUInt16LittleEndian(request[2..]));
        return [1, seq, 8, 0, (byte)(held ? 1 : 0)];
    }

    private void SetHold(bool held, ushort seconds)
    {
        if (held && _nativeClock is not null)
        {
            if (!NativePauseEffective) Interlocked.Increment(ref _pauseStarts);
            Interlocked.Exchange(ref _pauseDeadline, _nativeClock() + seconds * 1000L);
        }
        if (_held == held) return;
        Volatile.Write(ref _held, held);
        if (held) _hold.TrySetResult();
        else _release.TrySetResult();
    }

    private byte[] Wo163(byte seq, ReadOnlySpan<byte> request) => request[0] switch
    {
        CombatPipe.LoadSequenceOp when request.Length == 17 => LoadSequence(seq, request),
        Protocol.Wo216OpLifecycle when request.Length == 1 + Wo216LifecycleCodec.RequestArgsLength => Lifecycle(seq, request),
        Protocol.DeathMarkerControlOp when request.Length == 45 => DeathMarker(seq, request),
        Protocol.Wo216OpConfig when request.Length == 14 => [1, seq, request[0], 0],
        Protocol.Wo216OpBrains when request.Length == 1 => [1, seq, request[0], 0, .. "decision_gate=armed story_gate=armed"u8],
        Protocol.Wo200OpConfig when request.Length == 7 => [1, seq, request[0], 0, request[1], request[2]],
        Protocol.Wo184OpSaveState when request.Length == 1 => [1, seq, request[0], 0, 1, 0, 0, (byte)(CanQuickSave ? 1 : 0)],
        Protocol.Wo178OpSaveManual when request.Length == 84 && request[1] == 255 && request[2] == 2 =>
            TransferManual(seq, request),
        Protocol.Wo178OpSaveManual when request.Length == 20 && request[1] == 0xff && request[2] == 1 =>
            ScopedManualSave(seq, request),
        Protocol.Wo178OpSaveManual when ManualSaveAdmitted is { } accept && request.Length >= 2 &&
            request.Length == 2 + request[1] => AcceptManualSave(seq, accept),
        Protocol.H21OpSnapshot when request.Length == 26 => ScopedSnapshot(seq, request[1..]),
        _ => [0, seq, request[0], (byte)PipeReason.UnknownCommand],
    };

    public Guid ExpectedTransferNonce { get; set; }
    public Action<Guid, uint>? TransferAdmitted { get; set; }
    private byte[]? _reservation;
    private bool _submitted;

    private byte[] TransferManual(byte seq, ReadOnlySpan<byte> row)
    {
        byte[] bad = [0, seq, row[0], (byte)PipeReason.LoadRefused];
        var agent = new Guid(row.Slice(4, 16));
        uint join = BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
        ulong gen = BinaryPrimitives.ReadUInt64LittleEndian(row[28..]);
        if (ExpectedTransferNonce == Guid.Empty || agent == Guid.Empty || join == 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(row[24..]) == 0 || gen == 0 || gen != _loadGeneration ||
            _loadPhase is (byte)WorldLoadPhase.Menu or (byte)WorldLoadPhase.Exit ||
            System.Text.Encoding.ASCII.GetString(row.Slice(36, 32)) != ExpectedTransferNonce.ToString("N") ||
            _saveAgent.HasValue && _saveAgent != agent) return bad;
        string name = "KCT.Q1." + Convert.ToHexString(row[68..]);
        if (!Mutex.TryOpenExisting(name + ".gate", out var gate)) return bad;
        using (gate)
        {
            if (!gate.WaitOne(0)) return bad;
            try
            {
                if (!Mutex.TryOpenExisting(name + ".permit", out var permit)) return bad;
                permit.Dispose();
                if (row[3] == 0 && _reservation == null) _reservation = row[4..].ToArray();
                else if (row[3] == 2 && !_submitted && _reservation != null &&
                    row[4..].SequenceEqual(_reservation) && TransferAdmitted != null)
                {
                    _submitted = true;
                    _saveAgent = agent;
                    TransferAdmitted(ExpectedTransferNonce, join);
                }
                else return bad;
                return [1, seq, row[0], 0, 1, 1];
            }
            finally { gate.ReleaseMutex(); }
        }
    }

    private Guid? _saveAgent;
    private byte[] ScopedManualSave(byte seq, ReadOnlySpan<byte> request)
    {
        var agent = new Guid(request[4..]);
        byte result = 4;
        if (agent != Guid.Empty && (_saveAgent == null || _saveAgent == agent))
        {
            if (request[3] == 0) result = 1;
            if (request[3] == 1 && ManualSaveAdmitted is { } admit)
            {
                _saveAgent = agent;
                admit();
                result = 1;
            }
        }
        return [1, seq, request[0], 0, 1, result];
    }

    private static byte[] AcceptManualSave(byte seq, Action accept)
    {
        accept();
        return [1, seq, Protocol.Wo178OpSaveManual, 0, 1];
    }

    private byte[] ScopedSnapshot(byte seq, ReadOnlySpan<byte> body)
    {
        bool phase = _loadPhase is (byte)WorldLoadPhase.Settle or (byte)WorldLoadPhase.Play ||
            _loadPhase == (byte)WorldLoadPhase.Exit && body[24] == 1;
        if (!phase || _loadFlags != 0 || _loadGeneration != BinaryPrimitives.ReadUInt64LittleEndian(body[16..]))
            return [0, seq, Protocol.H21OpSnapshot, 20];
        RequestScopedSnapshot?.Invoke("kct_h21_" + Convert.ToHexString(body[..16]).ToLowerInvariant());
        return [1, seq, Protocol.H21OpSnapshot, 0, 1];
    }

    private byte[] LoadSequence(byte seq, ReadOnlySpan<byte> request)
    {
        if (request[1] != CombatPipe.LoadSequenceQuery)
        {
            _loadPhase = request[1];
            _loadFlags = request[2];
            ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(request[5..]);
            if (generation != _loadGeneration) ClearFollower();
            _loadGeneration = generation;
            SetHold((_loadFlags & 3) != 0 && !_refuseHold, BinaryPrimitives.ReadUInt16LittleEndian(request[3..]));
        }
        byte[] body = ReplyBody(seq, request[0], 14);
        body[4] = _loadPhase;
        body[5] = (byte)(_loadFlags | (((_loadFlags & 3) == 0 || NativePauseEffective) ? 0x80 : 0));
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(6), _loadGeneration);
        request[13..17].CopyTo(body.AsSpan(14));
        return body;
    }

    private byte[] Lifecycle(byte seq, ReadOnlySpan<byte> request)
    {
        if (request[1] != Protocol.Wo216LifecycleQuery)
        {
            _lifecyclePhase = request[1];
            _lifecycleGeneration = BinaryPrimitives.ReadUInt64LittleEndian(request[2..]);
        }
        byte[] body = ReplyBody(seq, request[0], Wo216LifecycleCodec.AckPayloadLength);
        body[4] = _lifecyclePhase;
        body[5] = (byte)(_lifecyclePhase == Protocol.Wo216LifecycleDisabled ? 0 : 1);
        body[6] = (byte)(_lifecyclePhase == Protocol.Wo216LifecycleGameplay ? 1 : 0);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(7), _lifecycleGeneration);
        request[10..14].CopyTo(body.AsSpan(19));
        return body;
    }

    private static byte[] DeathMarker(byte seq, ReadOnlySpan<byte> request)
    {
        byte[] body = ReplyBody(seq, request[0], 16);
        body[4] = 1;
        body[5] = request[2];
        request[5..17].CopyTo(body.AsSpan(8));
        return body;
    }

    private static byte[] ReplyBody(byte seq, byte op, int payloadLength)
    {
        var body = new byte[4 + payloadLength];
        body[0] = 1;
        body[1] = seq;
        body[2] = op;
        return body;
    }

    public async ValueTask DisposeAsync()
    {
        BeginShutdown();
        await _stop.CancelAsync();
        try
        {
            await Pipe.DisposeAsync();
            await _serverLoop;
        }
        finally { _stop.Dispose(); }
    }
}
