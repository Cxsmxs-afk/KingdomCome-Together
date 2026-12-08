// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Security.Cryptography;
using KcdMp.Wire;

namespace KcdMp.Client;

public partial class GameBridge
{
    private const int JoinQuestRows = 64;
    private sealed record JoinQuestImage(byte[] Body, byte[] Receipt, uint End);
    private sealed record JoinQuestFloor(Wo137ActionScope Scope, uint Last);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<byte, JoinQuestFloor> _joinQuestFloors = new();

    private bool SendOrdinaryQuestTo(byte peer, Wo137ActionScope scope, uint sequence)
    {
        if (_hostJoin is { } join && join.Joiner == peer && join.QuestScope == scope && !join.QuestTailPublished)
            return false;
        return !_joinQuestFloors.TryGetValue(peer, out var floor) || floor.Scope != scope || sequence > floor.Last;
    }

    private async Task SendJoinQuestStatusAsync(HostJoin join, byte[] body, CancellationToken ct)
    {
        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, join.Cts.Token, join.QuestScope.RelayStop);
        stop.CancelAfter(TimeSpan.FromSeconds(6));
        var scope = join.QuestScope;
        await WriteScopedPacketAsync(scope.Relay!, Protocol.BuildJoinUp(Protocol.JoinStatusUp, join.Joiner, join.JoinId, body),
            stop.Token, new(() => Wo137ActionCurrent(scope) && ReferenceEquals(join, _hostJoin) &&
                !stop.IsCancellationRequested ? null : "join scope expired",
                _ => sent.TrySetResult(false), () => sent.TrySetResult(true)));
        if (!await sent.Task.WaitAsync(stop.Token)) throw new IOException("Join status write was retired.");
    }

    private async Task<byte[]> JoinJournalAsync(HostJoin join, byte op, uint index, CancellationToken ct)
    {
        bool Current() => Wo137ActionCurrent(join.QuestScope) && ReferenceEquals(_hostJoin, join) && !join.Cts.IsCancellationRequested;
        if (op != 3 && !Current()) throw new InvalidDataException("Quest capture scope expired.");
        byte[] args = new byte[9];
        args[0] = op;
        BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(1), join.JoinId);
        BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(5), index);
        bool Permit() => op == 3 ? join.QuestScope.PipeRevision == _combat.EdgeConnectionRevision : Current();
        var reply = await _combat.Wo137Async(13, args, ct, Permit);
        if (reply is not { Ok: true } r || !Permit()) throw new InvalidDataException("Native join quest journal unavailable or exceeded its bound.");
        return r.Payload;
    }

    private async Task<uint> JoinQuestCutAsync(HostJoin join, byte op, CancellationToken ct, uint expected = 0)
    {
        var bytes = await JoinJournalAsync(join, op, expected, ct);
        if (bytes.Length != 4) throw new InvalidDataException("Missing native quest cut.");
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private async Task CloseJoinQuestJournalAsync(HostJoin join)
    {
        if (join.QuestScope.Relay == null || join.QuestCutClosed) return;
        try { await JoinJournalAsync(join, 3, 0, _wo122Ct); }
        catch (Exception ex) { Console.WriteLine($"MP-JOIN journal close join={join.JoinId:x8} reason={ex.GetType().Name}"); }
    }

    // The verified save is the baseline. Every raw native revision in its tail occupies
    // one slot. A zero-length slot denotes a filtered private/non-shared change.
    private async Task<JoinQuestImage> BuildJoinQuestManifestAsync(HostJoin join, uint save, CancellationToken ct)
    {
        uint end = await JoinQuestCutAsync(join, 1, ct);
        if (end < join.QuestStart || end - join.QuestStart > JoinQuestRows) throw new InvalidDataException("Quest revision gap.");
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream);
        output.Write(Protocol.JoinQuestManifest);
        output.Write(Protocol.JoinQuestVersion);
        output.Write(join.JoinId); output.Write(join.QuestScope.World); output.Write(save);
        output.Write(join.QuestScope.LoadGeneration); output.Write(join.QuestStart); output.Write(end);
        output.Write(join.Sender!.Offer.Md5);
        for (uint i = 0; i < end - join.QuestStart; i++)
        {
            var bytes = await JoinJournalAsync(join, 2, i, ct);
            if (!QuestChange.TryParse(bytes, out var row) || row.Seq != join.QuestStart + i + 1)
                throw new InvalidDataException("Quest journal discontinuity.");
            if (Wo137Rules.HostSendVeto(row) != null || _w154Contest.IsContested(row.Path))
                output.Write((ushort)0);
            else
            {
                if (!_w137SyncOn || _w137HostPlayer != 0 || !JoinQuestRowAllowed(row)) throw new InvalidDataException("Quest change has no verified native apply port.");
                output.Write(checked((ushort)bytes.Length));
                output.Write(bytes);
            }
        }
        byte[] body = stream.ToArray();
        return new(body, QuestReceipt(body), end);
    }

    private static bool JoinQuestRowAllowed(QuestChange c) =>
        c.OldOk && c.NewOk && c.Port.Length != 0 && Wo137Text.IsPortOrDash(c.Port) &&
        c.QuestLen <= c.Path.Length && Wo137Rules.HostSendVeto(c) == null;

    private static byte[] QuestReceipt(byte[] body) =>
        [Protocol.JoinQuestManifest, Protocol.JoinQuestVersion, .. SHA256.HashData(body)];

    private void ReceiveJoinQuestStatus(byte host, uint id, byte[] body)
    {
        var r = Volatile.Read(ref _joinCalendarRequest);
        if (r == null || r.Host != host || r.JoinId != id || !ReferenceEquals(r.Link, _wo122Stream) ||
            body[1] != Protocol.JoinQuestVersion || !_hostModeKnown || host != _hostModeFrom || _isDamageAuthority) return;
        if (body[0] == Protocol.JoinQuestSelected && body.Length == 14 && !r.QuestVersionSelected)
        {
            r.RequiresRelayBaseline = WorldSyncEffective;
            r.QuestHostWorld = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(2));
            r.QuestHostGeneration = BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(6));
            r.QuestVersionSelected = r.QuestHostWorld == _w206.World && r.QuestHostGeneration != 0;
        }
        else if (r.QuestVersionSelected && body[0] == Protocol.JoinQuestManifest && body.Length is >= 46 and <= Protocol.JoinQuestMaxBytes)
        {
            if (!r.QuestManifest.TrySetResult(body) && !body.AsSpan().SequenceEqual(r.QuestManifest.Task.Result))
                r.ConflictingQuestManifest = true;
        }
        else if (r.QuestVersionSelected && body[0] == Protocol.JoinQuestAccepted && body.Length == Protocol.JoinQuestReadyBytes)
            r.QuestAccepted.TrySetResult(body);
    }

    private async Task<bool> ApplyJoinQuestManifestAsync(JoinerJoin join, JoinCalendarRequest request)
    {
        var pipe = _combat.CaptureQuestPipe();
        var load = LoadSequenceCapture();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(join.QuestStop.Token, load.Token, pipe.Stop, _wo122Ct);
        stop.CancelAfter(TimeSpan.FromSeconds(40));
        bool Current() => !stop.IsCancellationRequested && (request.JoinBaseline == null || JoinBaselineStillCurrent(request)) && !request.ConflictingQuestManifest && JoinReadyCurrent(join, request) && W137JoinerSession &&
            LoadSequenceEnabled && join.LoadGeneration != 0 && load.Generation == join.LoadGeneration &&
            !HostAbsentPause && !_leaveInProgress && !QuestRelayFailed(request.Link) && pipe.Revision == _combat.EdgeConnectionRevision;
        try
        {
            byte[] body = await request.QuestManifest.Task.WaitAsync(stop.Token);
            using var input = new BinaryReader(new MemoryStream(body, writable: false));
            if (!Current() || input.ReadByte() != Protocol.JoinQuestManifest || input.ReadByte() != Protocol.JoinQuestVersion ||
                input.ReadUInt32() != join.JoinId || input.ReadUInt32() != join.HostWorldEpoch ||
                input.ReadUInt32() != join.WorldSavedSeq || input.ReadUInt64() != request.QuestHostGeneration ||
                request.QuestHostWorld != join.HostWorldEpoch || !request.QuestVersionSelected ||
                (join.RunOffer is { } run && (run.HostGeneration != request.QuestHostGeneration || run.HostWorldEpoch != request.QuestHostWorld))) return false;
            uint start = input.ReadUInt32(), end = input.ReadUInt32();
            if (end < start || end - start > JoinQuestRows || join.OfferMd5 is not { Length: 16 } md5 ||
                !input.ReadBytes(16).AsSpan().SequenceEqual(md5)) return false;
            byte[] generation = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(generation, join.LoadGeneration);
            if (await _combat.Wo137Async(15, generation, stop.Token, Current) is not { Ok: true } || !Current()) return false;
            var rows = new List<QuestChange>();
            for (uint i = 0; i < end - start; i++)
            {
                int length = input.ReadUInt16();
                if (length == 0) continue;
                if (length > 600) return false;
                var raw = input.ReadBytes(length);
                if (raw.Length != length || !QuestChange.TryParse(raw, out var c) ||
                    c.Seq != start + i + 1 || !JoinQuestRowAllowed(c) || _w154Contest.IsContested(c.Path)) return false;
                rows.Add(c);
            }
            if (input.BaseStream.Position != body.Length) return false;
            // Preserve the negotiated relay image as a prerequisite across reconnect/capability changes.
            // Its existing writer alone may publish Installed. Never promote Reconstruct to Play here.
            if (request.RequiresRelayBaseline || WorldSyncEffective)
            {
                request.RequiresRelayBaseline = true;
                SetJoinUi("synchronizing", "Waiting for the confirmed host world baseline...");
                join.QuestWaitFailure = "The host world baseline was not confirmed before the synchronization deadline.";
                await AskModAsync("KCD2MP_JoinQuestWaiting", 3000,
                    $"\"{join.JoinId:x8}-{join.LoadGeneration:x16}\"", stop.Token);
                byte[] digest = SHA256.HashData(body);
                WorldSyncReceiver? bound = null;
                while (Current())
                {
                    var receiver = Volatile.Read(ref _worldReceiver);
                    if (receiver != null && ReferenceEquals(receiver.Stream, request.Link) &&
                        receiver.Scope == new WorldSyncScope(join.HostWorldEpoch, join.LoadGeneration) && WorldSyncCurrent(receiver))
                    {
                        if (receiver.Failed || bound != null && !ReferenceEquals(bound, receiver)) return false;
                        if (bound == null && receiver.Snapshot != 0)
                        {
                            var permit = new JoinImagePermit(join, request, receiver.Snapshot, digest, stop.Token);
                            if (receiver.Installed || Interlocked.CompareExchange(ref receiver.Permit, permit, null) != null) return false;
                            bound = receiver;
                        }
                        if (ReferenceEquals(receiver, bound) && receiver.Installed && ReferenceEquals(receiver.Permit?.Request, request)) { request.JoinBaseline = receiver; break; }
                    }
                    await Task.Delay(200, stop.Token);
                }
                if (!Current() || !JoinBaselineStillCurrent(request)) return false;
                join.QuestWaitFailure = null;
                SetJoinUi("synchronizing", "Applying your host's quest changes...");
            }
            foreach (var row in rows)
            {
                if (!Current()) return false;
                QuestWriteLease lease;
                lock (_questOrderGate)
                {
                    if (!Current() || QuestPathBusy(row.Path) || _questWrites.Count >= 16) return false;
                    lease = new(stop.Token, pipe.Stop, _wo122Ct, () => QuestWriteUncertain(request.Link));
                    _questWrites.Add(lease, row.Path);
                }
                try
                {
                    var applied = await _combat.ApplyJoinQuestAsync(row, lease.Id, join.LoadGeneration, Current, stop.Token);
                    if (applied is not { Result: 0 or 1, NewOk: true } result || result.New != row.New || !Current()) return false;
                }
                finally { await EndQuestWriteAsync(lease); }
            }
            // A later graph pulse can cascade into a path already confirmed above.
            var last = rows.GroupBy(row => row.Path).Select(group => group.Last()).ToArray();
            foreach (var batch in last.Chunk(8))
            {
                if (!Current()) return false;
                var read = await _combat.Wo137ReadStatesAsync(batch.Select(row => row.Path).ToArray(), stop.Token);
                if (read == null || read.Count != batch.Length || !Current()) return false;
                for (int i = 0; i < batch.Length; ++i)
                    if (!read[i].Found || !read[i].Ok || read[i].Val != batch[i].New) return false;
            }
            string inputLease = $"{join.JoinId:x8}-{join.LoadGeneration:x16}";
            if (!Current() || await AskModAsync("KCD2MP_JoinQuestInput", 4000, $"\"{inputLease}\", \"verify\"", stop.Token) != "held" || !Current())
                return false;
            join.QuestReceipt = QuestReceipt(body);
            Console.WriteLine($"MP-JOIN quest applied join={join.JoinId:x8} world={join.HostWorldEpoch} gen={join.LoadGeneration} cut={start}..{end} shared={rows.Count}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
        { Console.WriteLine($"MP-JOIN quest refused join={join.JoinId:x8} reason={ex.GetType().Name}"); return false; }
    }

    private bool JoinBaselineStillCurrent(JoinCalendarRequest request) =>
        !request.ConflictingQuestManifest &&
        (request.RequiresRelayBaseline || WorldSyncEffective
            ? request.JoinBaseline is { Installed: true, Failed: false } receiver && ReferenceEquals(receiver.Permit?.Request, request) && WorldSyncCurrent(receiver) &&
              (!receiver.RequiresEmptyCorpseManager || Wo217FreshCorpseManager)
            : true);

    private async Task<bool> ConfirmJoinQuestAsync(JoinerJoin join, JoinCalendarRequest request)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_wo122Ct, join.QuestStop.Token, LoadSequenceCapture().Token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            byte[] accepted = await request.QuestAccepted.Task.WaitAsync(stop.Token);
            return JoinReadyCurrent(join, request) && JoinBaselineStillCurrent(request) && join.QuestReceipt is { } receipt &&
                accepted.Length == receipt.Length && accepted.AsSpan(1).SequenceEqual(receipt.AsSpan(1));
        }
        catch (OperationCanceledException) { return false; }
    }
}
