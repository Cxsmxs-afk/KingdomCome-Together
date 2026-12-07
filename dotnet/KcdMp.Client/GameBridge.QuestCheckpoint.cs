// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only.
using KcdMp.Wire;

namespace KcdMp.Client;

internal sealed record QuestCheckpoint(uint Serial, uint World, Guid Series, byte Host, Stream Relay,
    ulong LoadGeneration, CancellationToken LoadStop, long PipeRevision, CancellationToken PipeStop);

public partial class GameBridge
{
    // Tokens order broadcasts and snapshot captures on the single quest worker.
    // Exhaustion retires checkpoint writes until the next confirmed relay or world.
    private uint _questSerial, _questSerialWorld;
    private Stream? _questSerialRelay;
    private long _questSerialPipe;
    private Guid _questSerialStream, _questReceivedStream;

    private (uint Serial, Guid Series) NextQuestSerial(Wo137ActionScope scope)
    {
        lock (_questOrderGate)
        {
            if (!Wo137ActionCurrent(scope)) return default;
            return NextQuestSerialLocked(scope);
        }
    }

    private (uint Serial, Guid Series) NextQuestSerialLocked(Wo137ActionScope scope)
    {
        if (!ReferenceEquals(scope.Relay, _questSerialRelay) || scope.World != _questSerialWorld || scope.PipeRevision != _questSerialPipe)
        {
            _questSerial = 0;
            _questSerialWorld = scope.World;
            _questSerialPipe = scope.PipeRevision;
            _questSerialRelay = scope.Relay;
            _questSerialStream = Guid.NewGuid();
        }
        return (_questSerial == uint.MaxValue ? 0 : ++_questSerial, _questSerialStream);
    }

    private readonly object _questOrderGate = new();
    private readonly Dictionary<string, uint> _questLatest = new(StringComparer.Ordinal);
    private uint _questFloor, _questSnapshot, _questOrderWorld;
    private Stream? _questOrderRelay;
    private byte _questOrderHost;
    private bool _questLegacy, _questConflicted;
    private int _questParts;
    private readonly HashSet<int> _questReceivedParts = new();
    private QuestCheckpoint? _questCurrent;

    private void BindQuestOrder(byte host, uint world)
    {
        if (_questOrderWorld == world && ReferenceEquals(_questOrderRelay, _wo122Stream) && _questOrderHost == host) return;
        RevokeQuestWrites();
        _questOrderWorld = world;
        _questOrderRelay = _wo122Stream;
        _questOrderHost = host;
        _questLatest.Clear();
        _questCurrent = null;
        _w164Mism.Clear();
        _questReceivedStream = default;
        _questLegacy = _questConflicted = false;
        _questSnapshot = _questFloor = 0;
    }

    private void QuestOrderAtRead(int type, byte[] payload, Stream relay, uint world)
    {
        if (type != Protocol.QuestHostDown || !_hostModeKnown || !ReferenceEquals(relay, _wo122Stream) ||
            !Protocol.TrySplitJoinDown(payload, out byte host, out byte target, out _, out var body) ||
            host != _hostModeFrom || target != _myGhostId || body.Length == 0 || body[0] != Protocol.QuestHostChange ||
            !LootMsg.TryDecode(body, out var msg)) return;
        bool ordered = Wo137Rules.TrySplitQuestOrder(msg.Text, out uint claimed, out Guid series, out string text);
        if (ordered && claimed != world) return;
        if (Wo137Rules.TryParseChangeText(ordered ? text : msg.Text, out var change))
            NoteQuestDelta(host, change.Path, ordered ? msg.Tok : 0, world, series);
    }

    private bool SameQuestStream(Guid series)
    {
        if (_questConflicted) return false;
        if (series == default && _questReceivedStream == default) { _questLegacy = true; return true; }
        if (series != default && !_questLegacy && (_questReceivedStream == default || _questReceivedStream == series))
        {
            _questReceivedStream = series;
            return true;
        }
        RevokeQuestWrites();
        _questConflicted = true;
        _questFloor = uint.MaxValue;
        QuestCheckpointDrop("checkpoint-host-stream-changed");
        return false;
    }

    private bool NoteQuestDelta(byte host, string path, uint serial, uint world, Guid series)
    {
        lock (_questOrderGate)
        {
            if (world != _w206.World || QuestRelayFailed(_wo122Stream)) return false;
            BindQuestOrder(host, world);
            if (!SameQuestStream(series)) return false;
            if (serial != 0 && _questLatest.GetValueOrDefault(path) >= serial) return true;
            RevokeQuestWrites(serial == 0 ? null : path);
            if (serial == 0) _questFloor = uint.MaxValue;
            if (_questLatest.Count >= 4000 && !_questLatest.ContainsKey(path))
            {
                RevokeQuestWrites();
                _questFloor = Math.Max(_questFloor, _questLatest.Values.Max());
                _questLatest.Clear();
            }
            _questLatest[path] = Math.Max(serial, _questLatest.GetValueOrDefault(path));
            return true;
        }
    }

    private QuestCheckpoint? StartQuestPart(byte host, uint world, Guid series, uint serial, int part, int parts)
    {
        var load = LoadSequenceCapture();
        var pipe = _combat.CaptureQuestPipe();
        lock (_questOrderGate)
        {
            if (world == 0 || world != _w206.World || world != _w206FrameStamp || serial == 0) return null;
            if (_wo122Stream is not { } relay) return null;
            BindQuestOrder(host, world);
            if (!SameQuestStream(series) || serial <= _questFloor || serial < _questSnapshot) return null;
            if (serial == _questSnapshot) return parts == _questParts && _questReceivedParts.Add(part) ? _questCurrent : null;
            RevokeQuestWrites();
            _questSnapshot = serial;
            _questParts = parts;
            _questCurrent = new(serial, world, series, host, relay, load.Generation, load.Token, pipe.Revision, pipe.Stop);
            _questReceivedParts.Clear();
            _questReceivedParts.Add(part);
            _w151CpStash.Clear();
            lock (_w151CpLock)
            {
                _w151CpDone.Clear();
                _w151CpComplete = false;
                _w151CpNParts = parts;
            }
            return _questCurrent;
        }
    }

    private bool QuestProofCurrent(string path, QuestCheckpoint proof)
    {
        lock (_questOrderGate)
            return ReferenceEquals(proof, _questCurrent) && proof.Serial > _questFloor && _questLatest.GetValueOrDefault(path) < proof.Serial &&
                proof.World == _w206.World && W137Joiner && _w137SyncOn && _w137HostModeOn && !HostAbsentPause && !_leaveInProgress &&
                proof.PipeRevision == _combat.EdgeConnectionRevision && !proof.PipeStop.IsCancellationRequested &&
                LoadSequenceWritable && (!LoadSequenceEnabled || (!proof.LoadStop.IsCancellationRequested && proof.LoadGeneration == _worldLoad.Current.Generation)) &&
                _hostModeKnown && _hostModeFrom == proof.Host && !_wo122Ct.IsCancellationRequested &&
                !QuestRelayFailed(proof.Relay) && ReferenceEquals(proof.Relay, _wo122Stream);
    }

    private void QuestCheckpointDrop(string reason)
    {
        long count = _w137VetoCounts.AddOrUpdate(reason, 1, (_, n) => n + 1);
        if (count == 1 || count % 100 == 0)
            Console.WriteLine($"MP-W137 checkpoint rejected reason={reason} count={count}");
    }

    // One registration per outstanding physical write. Neither the relay nor a peer chooses these names.
    private readonly Dictionary<QuestWriteLease, string> _questWrites = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Stream, object> _questFailedRelays = new();
    private bool QuestRelayFailed(Stream? relay) => relay is not null && _questFailedRelays.TryGetValue(relay, out _);

    private bool QuestPathBusy(string path)
    {
        lock (_questOrderGate) return _questWrites.ContainsValue(path);
    }

    private void QuestWriteUncertain(Stream relay)
    {
        // An engine call which already won the commit gate did not return within the pipe deadline.
        // End this exact session instead of admitting its next delta ahead of an uncertain mutation.
        _questFailedRelays.GetOrCreateValue(relay);
        Console.WriteLine("MP-W137 checkpoint native mutation did not retire in 5 s; its relay session is closed");
        try { relay.Dispose(); }
        catch (IOException ex) { Faults.ReportThrottled("quest-uncertain-relay-close", ex); }
    }

    private QuestWriteLease? BeginQuestWrite(string path, Func<bool> current)
    {
        lock (_questOrderGate)
        {
            if (!current() || _questWrites.Count >= 16 || QuestPathBusy(path)) return null;
            var proof = _questCurrent!;
            var ticket = new QuestWriteLease(proof.LoadStop, proof.PipeStop, _wo122Ct, () => QuestWriteUncertain(proof.Relay));
            _questWrites.Add(ticket, path);
            return ticket;
        }
    }

    private async Task EndQuestWriteAsync(QuestWriteLease ticket)
    {
        await ticket.DisposeAsync();
        lock (_questOrderGate) _questWrites.Remove(ticket);
    }

    private void RetireQuestSnapshot()
    {
        lock (_questOrderGate)
        {
            RevokeQuestWrites();
            _questFloor = Math.Max(_questFloor, _questSnapshot);
            _questCurrent = null;
            _w164Mism.Clear();
            _w151CpStash.Clear();
        }
    }

    private void RevokeQuestWrites(string? path = null)
    {
        lock (_questOrderGate)
            foreach (var item in _questWrites)
                if (path is null || item.Value == path) item.Key.Revoke();
    }
}

internal sealed class QuestWriteLease : IAsyncDisposable
{
    internal readonly byte[] Id = Guid.NewGuid().ToByteArray();
    private readonly Mutex _gate;
    private Mutex? _permit;

    private readonly CancellationTokenRegistration _load, _pipe, _relay;
    private readonly object _lifetime = new();

    private readonly Action _uncertain;

    internal QuestWriteLease(CancellationToken load, CancellationToken pipe, CancellationToken relay, Action uncertain)
    {
        _uncertain = uncertain;
        string prefix = "KCT.Q1." + Convert.ToHexString(Id);
        _gate = new Mutex(false, prefix + ".gate");
        try { _permit = new Mutex(false, prefix + ".permit"); }
        catch { _gate.Dispose(); throw; }
        _load = load.Register(Revoke);
        _pipe = pipe.Register(Revoke);
        _relay = relay.Register(Revoke);
    }

    internal void Revoke()
    {
        lock (_lifetime) RevokeLocked();
    }

    private Task _retired = Task.CompletedTask;

    private void RevokeLocked()
    {
        if (_permit is null) return;
        // Close admission immediately, then fence a native caller which already opened the permit.
        // The main thread only tries the gate, it never waits for the reader.
        _permit.Dispose();
        _permit = null;
        if (TryRetire(TimeSpan.Zero)) return;
        long deadline = Environment.TickCount64 + (long)CombatPipe.ReplyDeadline.TotalMilliseconds;
        // At most one waiter per lease (16 leases total). Mutex ownership stays on this thread.
        _retired = Task.Factory.StartNew(() =>
        {
            var remaining = TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));
            if (!TryRetire(remaining)) _uncertain();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private bool TryRetire(TimeSpan timeout)
    {
        try { if (!_gate.WaitOne(timeout)) return false; }
        catch (AbandonedMutexException) { }
        _gate.ReleaseMutex();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        Revoke();
        await _retired.ConfigureAwait(false);
        await _load.DisposeAsync();
        await _pipe.DisposeAsync();
        await _relay.DisposeAsync();
        _gate.Dispose();
    }
}
