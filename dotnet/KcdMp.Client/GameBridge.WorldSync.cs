// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Diagnostics;
using System.Threading.Channels;
using KcdMp.Wire;

namespace KcdMp.Client;

public partial class GameBridge
{
    private const int WorldSyncRows = 4096, WorldSyncBytes = 4 * 1024 * 1024;
    private sealed record JoinImagePermit(JoinerJoin Join, JoinCalendarRequest Request, uint Snapshot, byte[] Digest, CancellationToken Deadline);
    private sealed class WorldSyncReceiver(Stream stream, WorldSyncScope scope, CancellationToken link, CancellationToken generation)
    {
        public readonly Stream Stream = stream;
        public readonly WorldSyncScope Scope = scope;
        public readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(link, generation);
        public readonly Channel<(int Type, byte[] Body)> Inbox = Channel.CreateBounded<(int, byte[])>(new BoundedChannelOptions(8192)
            { SingleReader = true, SingleWriter = true });
        public readonly Dictionary<WorldBaselineSection, WorldBaselineChunk?[]> Sections = new();
        public readonly WorldRecoveryReceiver Recovery = new();
        public WorldEventReceiveWindow? Events;
        public Task? Work;
        public uint Snapshot;
        public JoinImagePermit? Permit;
        public int Rows, Bytes, JoinRequests;
        public long BaselineAt, LastChunkAt, NextControlAt;
        public volatile bool RequiresEmptyCorpseManager;
        public volatile bool Installed, ServerInstalled, Installing, Failed;
    }

    private WorldSyncReceiver? _worldReceiver;
    private readonly AsyncLocal<bool> _worldBaselineApplying = new();
    private bool WorldSyncEffective => LoadSequenceEnabled && W221On("baseline_events") &&
        (_w213Caps & Protocol.LinkCapWorldSync) != 0 && _combatRoleApplied &&
        (_isDamageAuthority ? _sharedWorld : JoinerSharedEffective);
    private bool WorldSyncReady => _worldBaselineApplying.Value || !WorldSyncEffective ||
        Volatile.Read(ref _worldReceiver) is { Installed: true } receiver && WorldSyncCurrent(receiver) &&
        (receiver.Permit == null || LoadSequenceWritable);

    private bool WorldSyncCurrent(WorldSyncReceiver receiver)
    {
        var s = _worldLoad.Current;
        return WorldSyncEffective && ReferenceEquals(Volatile.Read(ref _worldReceiver), receiver) &&
            !receiver.Stop.IsCancellationRequested && s.Generation == receiver.Scope.Generation &&
            _w206.World == receiver.Scope.HostWorld && s.Phase is not (WorldLoadPhase.Exit or WorldLoadPhase.Menu);
    }

    private void WorldSyncStop(Stream stream)
    {
        var active = Volatile.Read(ref _worldReceiver);
        if (active is null || !ReferenceEquals(active.Stream, stream) ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _worldReceiver, null, active), active)) return;
        WorldSyncRetireStatsReceiver(active);
        active.Inbox.Writer.TryComplete();
        _ = DisposeWorldSyncReceiverAsync(active);
    }

    private static async Task DisposeWorldSyncReceiverAsync(WorldSyncReceiver receiver)
    {
        try
        {
            await receiver.Stop.CancelAsync();
            if (receiver.Work is { } work) await work;
        }
        finally { receiver.Stop.Dispose(); }
    }

    private void WorldSyncTick(CancellationToken ct)
    {
        var stream = _w213Stream;
        if (stream is null) return;
        var active = Volatile.Read(ref _worldReceiver);
        if (!WorldSyncEffective)
        {
            if (active is not null)
            {
                WorldSyncSend(active, WorldSyncOperation.Close, requireScope: false);
                WorldSyncStop(active.Stream);
            }
            return;
        }
        var phase = _worldLoad.Current;
        if (phase.Generation == 0 || _w206.World == 0 || phase.HostWorld != _w206.World ||
            phase.Phase is WorldLoadPhase.Menu or WorldLoadPhase.Exit)
        {
            if (active is not null) WorldSyncStop(active.Stream);
            return;
        }
        if (active is null || !WorldSyncCurrent(active))
        {
            if (active is not null) WorldSyncStop(active.Stream);
            var capture = LoadSequenceCapture();
            if (capture.Generation != phase.Generation || capture.Token.IsCancellationRequested) return;
            active = new WorldSyncReceiver(stream, new(_w206.World, phase.Generation), ct, capture.Token);
            WorldSyncTrackStatsReceiver(active);
            var receiver = active;
            active.Work = Task.Run(() => RunWorldSyncReceiverAsync(receiver));
            Volatile.Write(ref _worldReceiver, active);
        }

        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref active.NextControlAt) || active.Failed) return;
        if (active.Installed)
        {
            if (!active.ServerInstalled)
            {
                Volatile.Write(ref active.NextControlAt, now + 2000);
                WorldSyncSend(active, WorldSyncOperation.BaselineApplied);
            }
            return;
        }
        if (active.Snapshot == 0)
        {
            Volatile.Write(ref active.NextControlAt, now + 500);
            WorldSyncSend(active, WorldSyncOperation.Open);
        }
        else if (Volatile.Read(ref active.Permit) is { } permit && JoinImageCurrent(active, permit))
        {
            if (active.Installing || now - Volatile.Read(ref active.LastChunkAt) < 1500) return;
            if (++active.JoinRequests > 12) { WorldSyncRejectBaseline(active, "join-image-retry-limit"); return; }
            Volatile.Write(ref active.NextControlAt, now + 2000);
            WorldSyncSend(active, WorldSyncOperation.JoinImageV1);
        }
        else if (active.Permit == null && LoadSequenceWritable && !active.Installing && now - Volatile.Read(ref active.LastChunkAt) >= 1500)
        {
            Volatile.Write(ref active.NextControlAt, now + 1500);
            WorldSyncSend(active, WorldSyncOperation.Ready);
        }
    }

    private bool WorldSyncAtRead(int type, byte[] body, Stream stream)
    {
        bool recovery = type is Protocol.WorldDigestDown or Protocol.WorldRepairDown;
        if (!recovery && type is not (Protocol.WorldBaselineDown or Protocol.WorldEventDown or Protocol.WorldSyncStatusDown))
            return false;
        if (recovery && !WorldRecoveryWireEffective) return true;
        var active = Volatile.Read(ref _worldReceiver);
        if (active is null || !ReferenceEquals(active.Stream, stream) || !WorldSyncCurrent(active) || active.Failed) return true;
        if (active.Inbox.Writer.TryWrite((type, body)) || recovery) return true;
        active.Failed = true;
        WorldSyncEventDropped(active);
        Console.WriteLine($"MP-WORLD-EVENT-FAULT role={LoadSequenceRole} world={active.Scope.HostWorld} gen={active.Scope.Generation} snapshot={active.Snapshot} kind=receiver-overflow");
        return true;
    }

    private void WorldSyncSend(WorldSyncReceiver receiver, WorldSyncOperation operation, WorldEventChannel channel = 0, ulong id = 0, bool requireScope = true,
        WorldEventFrame? acknowledged = null)
    {
        if (_w213Writer is not { } writer || !ReferenceEquals(_w213Stream, receiver.Stream)) return;
        uint snapshot = operation is WorldSyncOperation.Open or WorldSyncOperation.Ready or WorldSyncOperation.Close ? 0 : receiver.Snapshot;
        if (requireScope && !WorldSyncCurrent(receiver)) return;
        var permit = Volatile.Read(ref receiver.Permit);
        bool Allowed() => WorldSyncCurrent(receiver) && (operation switch
        {
            WorldSyncOperation.JoinImageV1 => permit != null && JoinImageCurrent(receiver, permit),
            WorldSyncOperation.Ready => receiver.Permit == null && LoadSequenceWritable,
            WorldSyncOperation.BaselineApplied when permit != null => LoadSequenceWritable,
            _ => true
        });
        if (requireScope && !Allowed()) return;
        var packet = WorldSyncWire.BuildSync(new(operation, receiver.Scope, snapshot, channel, id,
            operation == WorldSyncOperation.JoinImageV1 ? permit!.Digest : null));
        try
        {
            writer.Enqueue(packet, requireScope ? Allowed : null,
                acknowledged is { } item ? () => WorldSyncEventLine(item, "ack-written") : null);
        }
        catch (IOException) { } // the link monitor is responsible for the close
    }

    private async Task RunWorldSyncReceiverAsync(WorldSyncReceiver receiver)
    {
        var ct = receiver.Stop.Token;
        try
        {
            await foreach (var (type, body) in receiver.Inbox.Reader.ReadAllAsync(ct))
            {
                if (!WorldSyncCurrent(receiver) || receiver.Failed) return;
                if (type is Protocol.WorldDigestDown or Protocol.WorldRepairDown)
                {
                    if (WorldRecoveryWireEffective && receiver.Installed && LoadSequenceWritable)
                        await ReceiveWorldRecoveryAsync(receiver, type, body, ct);
                }
                else if (type == Protocol.WorldSyncStatusDown)
                {
                    if (WorldSyncStatusWire.TryRead(body, out var status) && status.Scope == receiver.Scope &&
                        status.Recipient == _myGhostId && WorldSyncSnapshot(receiver, status.SnapshotId))
                    {
                        WorldSyncRelayStats(receiver, status);
                        if (status.Counts.Dropped != 0 && receiver.Permit != null && !LoadSequenceWritable)
                            WorldSyncRejectBaseline(receiver, "relay-event-gap");
                    }
                }
                else if (type == Protocol.WorldBaselineDown)
                {
                    if (WorldSyncWire.TryReadBaseline(body, out var chunk) && chunk.Scope == receiver.Scope &&
                        WorldSyncSnapshot(receiver, chunk.SnapshotId))
                        await ReceiveWorldBaselineAsync(receiver, chunk, ct);
                }
                else if (WorldSyncWire.TryReadEvent(body, out var item) && item.Scope == receiver.Scope &&
                    receiver.Snapshot == item.SnapshotId && receiver.Installed && LoadSequenceWritable)
                {
                    receiver.ServerInstalled = true;
                    await ReceiveWorldEventAsync(receiver, item, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !WorldSyncCurrent(receiver)) { }
        catch (Exception ex)
        {
            receiver.Failed = true;
            WorldSyncEventDropped(receiver);
            Console.WriteLine($"MP-WORLD-EVENT-FAULT role={LoadSequenceRole} world={receiver.Scope.HostWorld} gen={receiver.Scope.Generation} snapshot={receiver.Snapshot} kind={ex.GetType().Name}");
        }
    }

    private bool WorldSyncSnapshot(WorldSyncReceiver receiver, uint id)
    {
        if (receiver.Snapshot != 0) return receiver.Snapshot == id;
        receiver.Events = new WorldEventReceiveWindow(receiver.Scope, id, capacity: WorldSyncRows);
        receiver.Snapshot = id;
        WorldSyncBeginStats(receiver, id, _myGhostId);
        return true;
    }

    private async Task ReceiveWorldBaselineAsync(WorldSyncReceiver receiver, WorldBaselineChunk chunk, CancellationToken ct)
    {
        if (receiver.Installed)
        {
            WorldSyncSend(receiver, WorldSyncOperation.BaselineApplied);
            return;
        }
        var permit = Volatile.Read(ref receiver.Permit);
        if (permit != null)
        {
            if (chunk.Version != 2 || !permit.Digest.AsSpan().SequenceEqual(chunk.JoinDigest) || !JoinImageCurrent(receiver, permit)) return;
        }
        else if (chunk.Version != 1 || !LoadSequenceWritable) return;
        Volatile.Write(ref receiver.LastChunkAt, Environment.TickCount64);
        if (receiver.BaselineAt == 0) receiver.BaselineAt = Stopwatch.GetTimestamp();
        if (!receiver.Sections.TryGetValue(chunk.Section, out var rows))
        {
            if (chunk.Count > WorldSyncRows) { WorldSyncRejectBaseline(receiver, "parts"); return; }
            receiver.Sections.Add(chunk.Section, rows = new WorldBaselineChunk?[chunk.Count]);
        }
        if (rows.Length != chunk.Count) { WorldSyncRejectBaseline(receiver, "part-count"); return; }
        if (rows[chunk.Index] is { } previous)
        {
            if (!previous.Payload.AsSpan().SequenceEqual(chunk.Payload)) WorldSyncRejectBaseline(receiver, "conflicting-part");
            return;
        }
        if (++receiver.Rows > WorldSyncRows + 6 || (receiver.Bytes += chunk.Payload.Length) > WorldSyncBytes)
        { WorldSyncRejectBaseline(receiver, "size"); return; }
        rows[chunk.Index] = chunk;
        if (receiver.Sections.Count != 6 || receiver.Sections.Values.Any(section => section.Any(row => !row.HasValue))) return;

        receiver.Installing = true;
        var complete = receiver.Sections.OrderBy(kv => kv.Key).SelectMany(kv => kv.Value).Select(row => row!.Value).ToArray();
        if (!await InstallWorldBaselineAsync(receiver, complete, ct))
        {
            if (!receiver.Failed && WorldSyncCurrent(receiver)) WorldSyncRejectBaseline(receiver, "application-unconfirmed");
            return;
        }
        if (WorldRecoveryWireEffective) receiver.Recovery.Install(complete);
        receiver.Installed = true;
        receiver.Installing = false;
        WorldSyncBaselineApplied(receiver, chunk.Version, (long)Stopwatch.GetElapsedTime(receiver.BaselineAt).TotalMilliseconds);
        Console.WriteLine($"MP-WORLD-BASELINE role={LoadSequenceRole} world={receiver.Scope.HostWorld} gen={receiver.Scope.Generation} snapshot={receiver.Snapshot} version={chunk.Version} rows={receiver.Rows} result=applied");
        WorldSyncSend(receiver, WorldSyncOperation.BaselineApplied);
    }

    private bool JoinImageCurrent(WorldSyncReceiver receiver, JoinImagePermit permit) =>
        WorldSyncCurrent(receiver) && !receiver.Failed && ReferenceEquals(receiver.Permit, permit) &&
        ReferenceEquals(receiver.Stream, permit.Request.Link) && receiver.Snapshot == permit.Snapshot &&
        !permit.Deadline.IsCancellationRequested && !permit.Join.QuestStop.IsCancellationRequested && !permit.Request.ConflictingQuestManifest &&
        !HostAbsentPause && !_leaveInProgress && JoinReadyCurrent(permit.Join, permit.Request);

    private async Task<bool> ConfirmJoinImageAsync(WorldSyncReceiver receiver, JoinImagePermit permit,
        WorldBaselineChunk[] chunks, CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct, permit.Deadline, permit.Join.QuestStop.Token);
        ct = active.Token;
        bool Refuse(string reason)
        {
            WorldSyncRejectBaseline(receiver, reason);
            return false;
        }
        foreach (var chunk in chunks)
        {
            if (!JoinImageCurrent(receiver, permit) || chunk.Version != 2 ||
                !permit.Digest.AsSpan().SequenceEqual(chunk.JoinDigest)) return false;
            if (chunk.Payload.Length == 0) continue;
            byte type = chunk.Payload[0];
            byte[] data = chunk.Payload[1..];
            if (!WorldSyncCatalog.TryBaseline(type, data, permit.Request.Host, out var section, out _) ||
                section != chunk.Section) return false;
            string lease = $"{permit.Join.JoinId:x8}-{receiver.Scope.Generation:x16}";
            string generationArg = FormattableString.Invariant($"\"{receiver.Scope.Generation}\"");
            async Task<string> Pose(string kind, string name) => await AskModAsync("KCD2MP_S3ReadBody", 800,
                $"{generationArg},\"{kind}\",\"{EscapeLua(name)}\",\"{lease}\"", ct);
            if (section == WorldBaselineSection.Corpse)
            {
                if (type != Protocol.LootHostDown || chunk.Count != 1 || chunk.Index != 0 ||
                    !TryWorldLootFrame(data, out byte source, out var census) || source != permit.Request.Host ||
                    data[1] != _myGhostId || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2)) != 0 ||
                    census.Kind != Protocol.LootHostCorpses || census.Tok != 0 || census.Text != "-")
                    return Refuse("unsupported-corpse-census");
                receiver.RequiresEmptyCorpseManager = true;
                if (!Wo134JoinerRole || !W217On("encounter_world") || !Wo217FreshCorpseManager)
                    return Refuse("corpse-manager-not-fresh");
                string scope = $"{receiver.Scope.HostWorld:X8}-{permit.Snapshot:X8}-{Convert.ToHexString(permit.Digest)}";
                string observed = await AskModAsync("KCD2MP_JoinEmptyCorpseCensus", 800,
                    $"{generationArg},\"{lease}\",\"{source}\",\"{scope}\"", ct, requireActiveLog: true);
                if (observed != "empty " + scope || !JoinImageCurrent(receiver, permit) || !Wo217FreshCorpseManager)
                    return Refuse("empty-corpse-manager-unconfirmed");
                continue;
            }
            if (section == WorldBaselineSection.Body && type == Protocol.Ghost &&
                PositionCodec.TryDecodeGhost(data, out var ghost) && !ghost.IsStale)
            {
                if (ghost.GhostId != permit.Request.Host || ghost.GhostId == _myGhostId ||
                    !WorldBaselinePose.Finite(ghost.X, ghost.Y, ghost.Z, ghost.RotZ)) return Refuse("unsupported-host-figure");
                if (ghost.IsRiding)
                {
                    // The V2 ghost row has a riding flag but no authoritative horse identity.
                    // Inspect an existing pair without claiming, creating or moving either actor.
                    string seat = await AskModAsync("KCD2MP_ReadJoinHostRide", 800,
                        $"{generationArg},\"{lease}\",\"{ghost.GhostId}\",\"{receiver.Scope.HostWorld:X8}\"", ct, requireActiveLog: true);
                    if (!JoinImageCurrent(receiver, permit)) return false;
                    return Refuse(seat == "bound" ? "mounted-host-snapshot-lacks-horse-identity" : "mounted-host-pair-unconfirmed");
                }
                string scope = FormattableString.Invariant(
                    $"{receiver.Scope.HostWorld:X8}-{permit.Snapshot:X8}-{Convert.ToHexString(permit.Digest)}");
                string args = FormattableString.Invariant(
                    $"{generationArg},\"{lease}\",\"{ghost.GhostId}\",{ghost.X:R},{ghost.Y:R},{ghost.Z:R},{ghost.RotZ:R},\"{scope}\"");
                string claim = await AskModAsync("KCD2MP_ClaimJoinHostFigure", 2000, args + ",true", ct, requireActiveLog: true);
                if (claim == "timeout" && JoinImageCurrent(receiver, permit))
                    claim = await AskModAsync("KCD2MP_ClaimJoinHostFigure", 1500, args + ",false", ct, requireActiveLog: true);
                if (claim != "bound " + scope || !JoinImageCurrent(receiver, permit))
                    return Refuse("host-figure-claim-unconfirmed");
                bool visibleAtTarget = false;
                for (int attempt = 0; attempt < 6 && JoinImageCurrent(receiver, permit); attempt++)
                {
                    if (attempt > 0) await Task.Delay(150, ct);
                    string pose = await Pose("ghost", ghost.GhostId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (WorldBaselinePose.Confirms(pose, ghost.X, ghost.Y, ghost.Z, ghost.RotZ, null, null, null))
                    { visibleAtTarget = true; break; }
                }
                if (!visibleAtTarget || !JoinImageCurrent(receiver, permit)) return Refuse("host-figure-model-or-pose-unconfirmed");
                continue;
            }
            if (section == WorldBaselineSection.Body && type == Protocol.PlayerStateDown)
            {
                if (data.Length != Protocol.PlayerStateDownPayloadLen || data[0] != permit.Request.Host ||
                    data[0] == _myGhostId) return Refuse("vitals-source-unconfirmed");
                float health = ReadFloat(data, 1), stamina = ReadFloat(data, 5);
                if (!float.IsFinite(health) || !ReloadReconcile.VitalsClearDeathTag(health) ||
                    !float.IsFinite(stamina) || (stamina < 0 && stamina != Protocol.UnknownStat) ||
                    data[9] != 0 || (_w132PeerFlags.TryGetValue(data[0], out byte prior) && prior != 0))
                    return Refuse("vitals-need-live-state-transition");
                string args = FormattableString.Invariant(
                    $"{generationArg},\"{data[0]}\",\"{lease}\",{health:F1},{stamina:F1}");
                string observed = await AskModAsync("KCD2MP_JoinBaselineVitals", 800, args, ct, requireActiveLog: true);
                if (!JoinImageCurrent(receiver, permit) ||
                    observed != FormattableString.Invariant($"{health:F1} {stamina:F1} 0"))
                    return Refuse("host-vitals-presentation-unconfirmed");
                continue;
            }
            if (section == WorldBaselineSection.Npc && type == Protocol.NpcStateDown &&
                NpcCompact.TryReadDown(data, out _, out string name, out var npc) && NpcNamePattern.IsMatch(name))
            {
                if (!WorldBaselinePose.Confirms(await Pose("npc", name), npc.X, npc.Y, npc.Z, npc.Rot,
                    (npc.Flags & Protocol.NpcStateFlagDead) != 0, (npc.Flags & Protocol.NpcStateFlagUnconscious) != 0,
                    npc.Hp >= 0 ? npc.Hp : null)) return Refuse("npc-pose-unconfirmed");
                continue;
            }
            if (!T3SideChannelFrame.TryDecode(type, data, WeatherBlendSeconds, out var row) ||
                row.Source != permit.Request.Host) return Refuse($"no-bound-writer-{section}-{type:x2}");
            if (section == WorldBaselineSection.Clock && row.Kind == Protocol.W164Clock &&
                TryParseHostCalendar(row.Text, out var clock) && clock.Ratio1000 == 0 &&
                (clock.JoinId == 0 || clock.JoinId == permit.Join.JoinId))
            {
                // The join follower already corrects the loaded Calendar on pre_modules_update.
                // Its frozen target must agree with this relay row before we wait for convergence.
                bool sameTarget;
                lock (_hostCalendarLock)
                    sameTarget = _hostCalendarBootstrap is { } target && target.WorldMs == clock.WorldMs &&
                        target.ReadyForJoin(Environment.TickCount64, permit.Join.JoinId) &&
                        _hostCalendarBootstrapWorld == receiver.Scope.HostWorld &&
                        ReferenceEquals(_hostCalendarBootstrapStream, receiver.Stream);
                if (!sameTarget) return Refuse("clock-conflicts-with-frozen-join-target");
                bool confirmed = false;
                for (int attempt = 0; attempt < 6 && JoinImageCurrent(receiver, permit); attempt++)
                {
                    if (attempt != 0) await Task.Delay(125, ct);
                    if (!JoinImageCurrent(receiver, permit)) return false;
                    var latch = await _combat.CalendarFollowAsync(3, ct: ct);
                    if (!JoinImageCurrent(receiver, permit)) return false;
                    if (latch is { Result: 1 } applied && Math.Abs(applied.AfterMs - clock.WorldMs) <= 1000 &&
                        await _combat.CalendarSnapshotAsync(ct) is { } read &&
                        Math.Abs(read.WorldMs - clock.WorldMs) <= 1000 && Math.Abs(read.Ratio) <= 0.025)
                    { confirmed = true; break; }
                }
                if (!confirmed) return Refuse("clock-follower-did-not-converge");
            }
            else if (section == WorldBaselineSection.Weather && row.Kind == Protocol.W164Weather &&
                config.WeatherSyncEnabled && (row.Profile != null || row.Rain.HasValue))
            {
                // Only the profile name crosses into Play. Rain still requires engine readback here.
                if (row.Profile is { } profile)
                {
                    if (!WeatherNamePattern.IsMatch(profile)) return Refuse("invalid-weather-profile");
                    var request = permit.Request;
                    string scope = $"wp1-{lease}-{receiver.Scope.HostWorld:X8}-{permit.Snapshot:X8}-{Convert.ToHexString(permit.Digest)}";
                    lock (request.WeatherGate)
                    {
                        // An older relay may carry contradicting names without cross-channel order.
                        if (request.WeatherRevision == 0 && request.WeatherProfile is { } previous && previous != profile)
                            return Refuse("ambiguous-weather-profile-order");
                        if (request.WeatherRevision == 0) { request.WeatherProfile = profile; request.WeatherBlend = row.Blend; }
                        if (request.WeatherScope == null) request.WeatherLife = T3SideLease().Token;
                        if (request.WeatherLife.IsCancellationRequested) return Refuse("weather-handoff-retired");
                        request.WeatherScope = scope;
                    }
                    string args = $"{generationArg},\"{lease}\",\"{request.Host}\",\"{receiver.Scope.HostWorld:X8}\",\"{scope}\"";
                    if (await AskModAsync("KCD2MP_JoinWeatherBind", 800, args, ct, requireActiveLog: true) != "bound" ||
                        !JoinImageCurrent(receiver, permit)) return Refuse("weather-handoff-unbound");
                    LoadSequenceWeather(profile, "pending-play");
                }
                if (row.Rain is float expected)
                {
                    if (!float.IsFinite(expected) || expected is < 0 or > 1) return Refuse("invalid-rain");
                    string args = $"{generationArg},\"{lease}\"";
                    bool confirmed = false;
                    for (int attempt = 0; attempt < 6 && JoinImageCurrent(receiver, permit); attempt++)
                    {
                        if (attempt != 0) await Task.Delay(125, ct);
                        if (!JoinImageCurrent(receiver, permit)) return false;
                        string result = await AskModAsync("KCD2MP_S3ReadRain", 800, args, ct);
                        if (!JoinImageCurrent(receiver, permit)) return false;
                        if (!float.TryParse(result, System.Globalization.CultureInfo.InvariantCulture, out float rain) ||
                            !float.IsFinite(rain) || rain is < 0 or > 1) return Refuse("rain-read-unavailable");
                        if (Math.Abs(rain - expected) <= 0.12) { confirmed = true; break; }
                        if (attempt == 0 && await AskModAsync("KCD2MP_JoinBaselineRain", 800,
                            FormattableString.Invariant($"{args},{expected:R}"), ct) != "accepted")
                            return Refuse("rain-write-refused");
                    }
                    if (!confirmed) return Refuse("rain-did-not-converge");
                }
            }
            else return Refuse($"unsupported-join-state-{section}");
        }
        return JoinImageCurrent(receiver, permit);
    }

    private void WorldSyncRejectBaseline(WorldSyncReceiver receiver, string reason)
    {
        if (receiver.Permit is { } permit && JoinImageCurrent(receiver, permit))
            permit.Join.QuestWaitFailure = $"The host world baseline could not be confirmed ({reason}).";
        receiver.Failed = true;
        Console.WriteLine($"MP-WORLD-BASELINE role={LoadSequenceRole} world={receiver.Scope.HostWorld} gen={receiver.Scope.Generation} snapshot={receiver.Snapshot} result=unconfirmed reason={reason}");
    }

    private InFrame WorldSyncFrame(WorldSyncScope scope, byte type, byte[] payload, CancellationToken ct) =>
        new(type, payload, Stopwatch.GetTimestamp(), scope.HostWorld)
        {
            LoadScoped = true, LoadGeneration = scope.Generation, LoadCancellation = ct,
            LootGeneration = P1Lifecycle.Current.Generation, MarkerPeerSerial = P5PeerAtRead(type, payload)
        };

    private async Task<bool> InstallWorldBaselineAsync(WorldSyncReceiver receiver, WorldBaselineChunk[] all, CancellationToken ct, bool recovery = false)
    {
        if (!recovery && receiver.Permit is { } permit)
            return await ConfirmJoinImageAsync(receiver, permit, all, ct);
        byte authority = _isDamageAuthority ? _myGhostId : _hostModeFrom;
        foreach (var chunk in all)
        {
            if (chunk.Version != 1 || (chunk.Payload.Length != 0 &&
                (!WorldSyncCatalog.TryBaseline(chunk.Payload[0], chunk.Payload.AsSpan(1), authority, out var section, out _) ||
                    section != chunk.Section))) return false;
        }
        _worldBaselineApplying.Value = true;
        try
        {
            if (all.Any(chunk => chunk.Section == WorldBaselineSection.Loot) &&
                !await RetryBaselineStateAsync(receiver, () => StageWorldBaselineAsync(all, ct), ct)) return false;
            foreach (var chunk in all)
            {
                if (chunk.Payload.Length == 0) continue;
                if (!WorldSyncCurrent(receiver) || !LoadSequenceWritable) return false;
                byte type = chunk.Payload[0];
                byte[] payload = chunk.Payload[1..];
                var frame = WorldSyncFrame(receiver.Scope, type, payload, ct);
                if (!await RetryBaselineStateAsync(receiver, () => recovery
                    ? ApplyWorldRecoveryRowAsync(chunk, frame, ct)
                    : ApplyWorldBaselineAsync(chunk, frame, ct), ct)) return false;
            }
        }
        finally { _worldBaselineApplying.Value = false; }
        return WorldSyncCurrent(receiver) && LoadSequenceWritable;
    }

    // Baseline rows express absolute state. The ordered event path below never
    // retries an application that might already have performed a relative effect.
    private async Task<bool> RetryBaselineStateAsync(WorldSyncReceiver receiver, Func<Task<bool>> apply, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 5 && WorldSyncCurrent(receiver) && LoadSequenceWritable; attempt++)
        {
            if (await apply()) return true;
            if (attempt < 4) await Task.Delay(200, ct);
        }
        return false;
    }

    private async Task ReceiveWorldEventAsync(WorldSyncReceiver receiver, WorldEventFrame item, CancellationToken ct)
    {
        var window = receiver.Events!;
        if (WorldSyncCatalog.EventChannel(item.Type, item.Payload) != item.Channel)
        {
            receiver.Failed = true;
            WorldSyncEventDropped(receiver);
            return;
        }
        var offered = window.Offer(item);
        if (offered is WorldEventOffer.DuplicateApplied)
        {
            WorldSyncSend(receiver, WorldSyncOperation.EventApplied, item.Channel, window.LastApplied(item.Channel), acknowledged: item);
            return;
        }
        if (offered is WorldEventOffer.OutOfWindow or WorldEventOffer.Conflict or WorldEventOffer.Invalid)
        {
            receiver.Failed = true;
            WorldSyncEventGap(receiver);
            return;
        }
        while (WorldSyncCurrent(receiver) && LoadSequenceWritable && window.TryTake(item.Channel, out var next))
        {
            var frame = WorldSyncFrame(receiver.Scope, next.Type, next.Payload, ct);
            bool applied = await ApplyWorldEventAsync(next, frame, ct);
            if (!WorldSyncCurrent(receiver)) return;
            if (!applied)
            {
                // A missing application receipt is ambiguous. Keep the in-flight id
                // pinned so a retry cannot repeat an inventory/corpse side effect.
                receiver.Failed = true;
                WorldSyncEventDropped(receiver);
                WorldSyncEventLine(next, "unconfirmed");
                return;
            }
            if (!window.Complete(next.Channel, next.Id, applied: true)) return;
            WorldSyncEventApplied(receiver);
            WorldSyncEventLine(next, "applied");
            WorldSyncSend(receiver, WorldSyncOperation.EventApplied, next.Channel, next.Id, acknowledged: next);
        }
    }

    private void WorldSyncEventLine(WorldEventFrame item, string result)
    {
        string kind = "-";
        uint token = 0;
        if (item.Payload.Length > 1 + Protocol.JoinHeaderLen)
        {
            byte sub = item.Payload[1 + Protocol.JoinHeaderLen];
            if (item.Type == Protocol.LootHostDown) kind = Protocol.LootHostName(sub);
            else if (item.Type == Protocol.ConvDown && sub == Protocol.ConvVote) kind = "vote";
            if (LootMsg.TryDecode(item.Payload.AsSpan(1 + Protocol.JoinHeaderLen), out var message)) token = message.Tok;
        }
        Console.WriteLine($"MP-WORLD-EVENT role={LoadSequenceRole} world={item.Scope.HostWorld} gen={item.Scope.Generation} snapshot={item.SnapshotId} channel={item.Channel} id={item.Id} type=0x{item.Type:X2} kind={kind} token={token} source={item.Payload[0]} result={result}");
    }
}
