// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KcdMp.Client;
using KcdMp.Wire;

static partial class P
{
    private const string BotEnv = "KCDMP_TEST_BOT";
    private const string BaselineEnv = "KCDMP_TEST_BASELINE_EVENTS";
    private const string BaselineFlag = "--test-baseline-events";
    private const string DialogFlag = "--dialog-votes";
    private const string CancelRejoinFlag = "--cancel-rejoin";
    private const string CancelRejoinEnv = "KCDMP_TEST_CANCEL_REJOIN";
    private static readonly Guid BotSwingRow = Guid.Parse("3e27732b-b152-4a27-97d2-1ebba717a588");
    private static readonly HashSet<string> BotVerbs = new(StringComparer.Ordinal)
    {
        "stand", "move", "curve", "strafe", "state", "attack", "block_impulse", "hit", "hit_reaction",
        "vitals", "death", "respawned", "ranged", "appearance", "bow_equip", "activity", "ride", "draw", "sheathe"
    };
    private static readonly string[] BotOptions = ["--bind-log", "--test-bot", "--self-test", "--origin", "--bow-class", "--ranged-kind", "--tables-pak", "--duration", "--wire-version", BaselineFlag, DialogFlag, CancelRejoinFlag];
    private static readonly string[] BotValueOptions =
        ["--bind-log", "--scenario", "--host", "--port", "--name", "--origin", "--bow-class", "--ranged-kind", "--tables-pak", "--duration", "--wire-version"];

    private sealed record BotPlan(IReadOnlyList<Step> Steps, double End);
    private sealed record BotContext(byte Host, uint World, (float X, float Y, float Z)? Origin, WorldRunOffer? Run = null);
    private sealed record BotOptionsParsed(string? Scenario, IPAddress Address, int Port, string Name, TimeSpan Duration,
        (float X, float Y, float Z)? Origin, string? Tables, Guid RangedClass, RangedWeaponKind RangedKind, string WireVersion, bool DialogVotes, string? BindLog, bool CancelRejoin);
    private sealed class BotRoleException() : IOException("Start the host before the T4 joiner.");

    private static uint PlannedHostMs(uint start, double seconds) => unchecked(start + (uint)(seconds * 1000));
    private static int ScheduledAgeMs(uint planned, uint actual) => Math.Max(0, unchecked((int)(actual - planned)));

    private static float Finite(string text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value)
            ? value : throw new FormatException("Expected a finite number.");

    private static double Time(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
            ? value : throw new FormatException("Expected a finite time.");

    private static string BotWireVersion(string wire)
    {
        var (version, build) = BuildId.Split(wire);
        if (!string.Equals(version, BuildId.Split(ReleaseVersionInfo.Wire).Version, StringComparison.Ordinal) ||
            (build.Length != 0 && (!BuildId.IsBuildId(build) || build.Any(char.IsControl))) ||
            !string.Equals(wire, BuildId.Wire(version, build), StringComparison.Ordinal))
            throw new FormatException("Wire version must name this release and use an optional canonical build ID.");
        return wire;
    }

    private static BotOptionsParsed ParseBotOptions(string[] args)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        bool baseline = false, dialog = false, cancelRejoin = false;
        for (int index = 0; index < args.Length; index++)
        {
            string key = args[index];
            if (key == "--test-bot") continue;
            if (key == BaselineFlag && !baseline) { baseline = true; continue; }
            if (key == DialogFlag && !dialog) { dialog = true; continue; }
            if (key == CancelRejoinFlag && !cancelRejoin) { cancelRejoin = true; continue; }
            if (!BotValueOptions.Contains(key) || index + 1 == args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal)
                || !fields.TryAdd(key, args[++index]))
                throw new FormatException("Unknown, duplicate or incomplete T4 option.");
        }
        if (baseline != dialog || baseline && Environment.GetEnvironmentVariable(BaselineEnv) != "1")
            throw new FormatException("Dialogue votes require KCDMP_TEST_BASELINE_EVENTS=1, --test-baseline-events and --dialog-votes.");
        if (dialog && fields.Keys.Any(key => key is "--scenario" or "--origin" or "--bow-class" or "--ranged-kind" or "--tables-pak"))
            throw new FormatException("Dialogue votes use the Host’s live conversation, without a separate route or ranged plan.");


        if (cancelRejoin && (Environment.GetEnvironmentVariable(CancelRejoinEnv) != "1" || dialog ||
            fields.Keys.Any(k => k is "--scenario" or "--bind-log" or "--origin" or "--bow-class" or "--ranged-kind" or "--tables-pak")))
            throw new FormatException("Cancel/rejoin requires KCDMP_TEST_CANCEL_REJOIN=1 and no presentation or dialogue options.");
        string address = fields.GetValueOrDefault("--host", "127.0.0.1");
        if (!IPAddress.TryParse(address, out var loopback) || !IPAddress.IsLoopback(loopback))
            throw new FormatException("T4 requires a numeric loopback relay address.");
        if (!int.TryParse(fields.GetValueOrDefault("--port", "7778"), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535)
            throw new FormatException("Invalid relay port.");
        string? scene = fields.GetValueOrDefault("--scenario");
        bool visible = VisibleAction.Lane(scene) != 0;
        string? bindLog = fields.GetValueOrDefault("--bind-log");
        if (visible != (bindLog != null) || visible && fields.Keys.Any(k => k is "--origin" or "--bow-class" or "--ranged-kind" or "--tables-pak"))
            throw new FormatException("Visible action requires --bind-log and a fresh host origin.");
        string name = fields.GetValueOrDefault("--name", visible ? scene! : "t4-bot-joiner");
        if (name.Length is < 1 or > 32 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new FormatException("Bot name requires 1–32 ASCII letters, digits, hyphens or underscores.");
        double duration = Time(fields.GetValueOrDefault("--duration", cancelRejoin ? "240" : scene is VisibleAction.LongTraining or VisibleAction.Companion ? "255" : visible ? "60" : "300"));
        int visibleLimit = scene is VisibleAction.LongTraining or VisibleAction.Companion ? 285 : 90;
        if (visible && duration > visibleLimit) throw new FormatException($"Visible action has a {visibleLimit}-second hard limit.");
        if (cancelRejoin && duration > 240) throw new FormatException("Cancel/rejoin has a 240-second hard limit.");
        if (duration is < 1 or > 900) throw new FormatException("Duration must be 1–900 seconds.");

        (float X, float Y, float Z)? origin = null;
        if (fields.GetValueOrDefault("--origin") is string position)
        {
            var coordinates = position.Split(',');
            if (coordinates.Length != 3) throw new FormatException("Origin must be x,y,z.");
            origin = (Finite(coordinates[0]), Finite(coordinates[1]), Finite(coordinates[2]));
        }
        Guid rangedClass = Guid.Empty;
        if (fields.GetValueOrDefault("--bow-class") is string item && (!Guid.TryParseExact(item, "D", out rangedClass) || rangedClass == Guid.Empty))
            throw new FormatException("Ranged class must be a non-empty GUID.");
        var rangedKind = fields.GetValueOrDefault("--ranged-kind", "bow") switch
        {
            "bow" => RangedWeaponKind.Bow,
            "crossbow" => RangedWeaponKind.Crossbow,
            _ => throw new FormatException("Ranged kind must be bow or crossbow.")
        };
        return new(fields.GetValueOrDefault("--scenario"), loopback, port, name, TimeSpan.FromSeconds(duration), origin,
            fields.GetValueOrDefault("--tables-pak"), rangedClass, rangedKind,
            BotWireVersion(fields.GetValueOrDefault("--wire-version", ReleaseVersionInfo.Wire)), dialog, bindLog, cancelRejoin);
    }

    private static Guid FindBotRangedClass(BotOptionsParsed options)
    {
        string? tables = options.Tables;
        if (tables is null && Environment.GetEnvironmentVariable("KCD2MP_INSTALL") is { Length: > 0 } root)
        {
            string configured = Path.Combine(root, "Data", "Tables.pak");
            if (File.Exists(configured)) tables = configured;
        }
        if (options.RangedClass != Guid.Empty && tables is null && options.RangedKind == RangedWeaponKind.Bow) return options.RangedClass;
        tables ??= WeaponSwingCatalog.FindTablesPak();
        if (tables is null) throw new InvalidOperationException("Set --tables-pak or --bow-class for the ranged station.");
        var catalog = RangedItemCatalog.Read(tables);
        if (options.RangedClass != Guid.Empty)
        {
            if (catalog.Kind(options.RangedClass) != options.RangedKind) throw new InvalidOperationException("The chosen class does not match the ranged kind in Tables.pak.");
            return options.RangedClass;
        }
        foreach (var key in Wo201ItemModels.Read(tables).Keys.Order(StringComparer.Ordinal))
            if (Guid.TryParse(key, out Guid item) && catalog.Kind(item) == options.RangedKind)
                return item;
        throw new InvalidOperationException("Tables.pak contains no usable class for the ranged kind.");
    }

    private static BotPlan ReadBotPlan(IEnumerable<string> lines)
    {
        var steps = new List<Step>();
        double? end = null;
        foreach (var raw in lines)
        {
            var text = raw.Trim();
            if (text.Length == 0 || text.StartsWith('#')) continue;
            if (text.Length > 512 || steps.Count >= 4096 || end.HasValue) throw new FormatException("T4 scenario exceeds its limits or has data after end.");
            var fields = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && fields[0] == "end") { end = Time(fields[1]); continue; }
            if (fields.Length < 3 || fields[0] != "at" || !BotVerbs.Contains(fields[2]))
                throw new FormatException("Invalid T4 scenario verb or time header.");
            double time = Time(fields[1]);
            string[] args = fields[2..];
            ValidateBotStep(args);
            if (time < 0 || (steps.Count > 0 && time < steps[^1].T))
                throw new FormatException("T4 scenario times must be non-negative and ordered.");
            steps.Add(new(time, args));
        }
        if (steps.Count == 0 || steps[0].T != 0 || steps[0].F[0] != "stand" ||
            end is not (> 0 and <= 600) || steps.Any(s => s.T >= end))
            throw new FormatException("T4 scenario must begin with at 0 stand and have an explicit end after all steps.");
        return new(steps, end.Value);
    }

    private static void ValidateBotStep(string[] f)
    {
        bool Count(int min, int max) => f.Length >= min && f.Length <= max;
        void Values(int begin, int end)
        {
            for (int i = begin; i < end; i++) _ = Finite(f[i]);
        }
        switch (f[0])
        {
            case "stand" when Count(5, 5): Values(1, 5); return;
            case "respawned" when Count(4, 4): Values(1, 4); return;
            case "move" when Count(4, 5):
            case "curve" when Count(5, 5):
            case "strafe" when Count(4, 4):
                Values(1, f.Length);
                if (Finite(f[1]) is > 0 and <= 20 && Finite(f[3]) is > 0 and <= 120) return;
                break;
            case "state" when Count(2, 8):
                if (f.Skip(1).All(s => s is "crouch=0" or "crouch=1" or "combat=0" or "combat=1" or
                    "block=0" or "block=1" or "locked=0" or "locked=1" or "downed=0" or "downed=1")) return;
                break;
            case "attack" when Count(2, 3):
            case "block_impulse" when Count(2, 3):
            case "hit_reaction" when Count(2, 2):
                if (Guid.TryParseExact(f[1], "D", out Guid row) && row != Guid.Empty) return;
                break;
            case "hit" when Count(3, 4):
            case "vitals" when Count(3, 4):
                if (Finite(f[1]) is >= 0 and <= 100 && Finite(f[2]) is >= 0 and <= 100 &&
                    (f.Length == 3 || (f[0] == "hit" ? f[3] == "unarmed" : f[3] is "downed" or "knockeddown" or "knockout"))) return;
                break;
            case "death" or "bow_equip" or "draw" or "sheathe" when Count(1, 1): return;
            case "ranged" when Count(2, 2): _ = BotRangedPhase(f[1]); return;
            case "appearance" when Count(2, 2):
                if (f[1].Split(',').All(s => Guid.TryParseExact(s, "D", out Guid id) && id != Guid.Empty)) return;
                break;
            case "activity":
                if (Count(2, 2) && f[1] == "none") return;
                if (Count(4, 4) && f[1] == "stance" && byte.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out byte stance) &&
                    stance is >= 1 and <= 7 && f[3].Length == 16 && ulong.TryParse(f[3], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong obj) && obj != 0) return;
                break;
            case "ride" when Count(2, 2):
                if (Encoding.UTF8.GetByteCount(f[1]) <= byte.MaxValue && f[1] != "-") return;
                break;
        }
        throw new FormatException("Invalid parameters for a T4 scenario step.");
    }

    private static byte BotRangedPhase(string phase) => phase switch
    {
        "charge" => 1, "aim" => 2, "fire" => 3, "reload" => 4, "uncharge" => 5,
        _ => throw new FormatException("Unknown ranged phase.")
    };

    private static BotPlan DefaultBotPlan((float X, float Y, float Z) p) => ReadBotPlan(FormattableString.Invariant(
        $"""
        at 0 stand {p.X:R} {p.Y:R} {p.Z:R} 0
        at 1 vitals 100 100
        at 2 move 1.3 0 3
        at 5 move 1.3 0 0.4 {p.Z + 0.15f:R}
        at 5.4 move 1.3 0 0.6
        at 6 move 1.3 0 0.4 {p.Z + 0.30f:R}
        at 6.4 move 1.3 0 0.6
        at 7 move 1.3 0 0.4 {p.Z + 0.45f:R}
        at 8.5 curve 2.7 0 4 1.5708
        at 13 curve 4.4 1.5708 3 3.1416
        at 17 state crouch=1
        at 18 move 0.65 3.1416 3
        at 22 state crouch=0 combat=1
        at 24 attack {BotSwingRow:D}
        at 26 state block=1
        at 28 state block=0
        at 30 hit 1 2 unarmed
        at 32 vitals 25 20 knockeddown
        at 32 state combat=0 downed=1
        at 36 vitals 70 70
        at 36 state downed=0
        at 39 vitals 0 0 downed
        at 39 state downed=1
        at 39 death
        at 43 respawned {p.X:R} {p.Y:R} {p.Z:R}
        at 43 state downed=0
        at 47 bow_equip
        at 50 ranged charge
        at 52 ranged aim
        at 54 ranged fire
        at 56 ranged reload
        end 60
        """).ReplaceLineEndings("\n").Split('\n'));

    private static byte[] BuildBotRanged(byte host, uint world, ulong epoch, uint sequence, byte phase, Guid item, uint age,
        RangedWeaponKind kind = RangedWeaponKind.Bow) =>
        new LootMsg(Protocol.W164RangedStep, 0u,
            new RangedStepV2(world, 1, epoch, sequence, phase, kind, item, age, 1).Encode())
        .BuildUp(Protocol.W164Up, host);

    private static byte[] BotEpochAck(uint world, uint join) =>
        new LootMsg(Protocol.W203Epoch, 0u, Wo206Rules.EpochText(world, join, Wo206Rules.Ack))
            .BuildUp(Protocol.W203Up, Protocol.JoinTargetHost);

    // Separate worlds is an existing host-announced mode. A presentation peer has
    // no game/save to reconstruct and must never acknowledge a shared-world join.
    private static async Task<BotContext> PrepareTrainingAsync(NetworkStream stream, byte me, CancellationToken token)
    {
        Console.WriteLine("BOT-T4 training=waiting requires=separate-world-announcement,world-epoch,host-position");
        bool guest = false, separate = false;
        byte? peer = null;
        uint world = 0;
        while (true)
        {
            var (type, body) = await ReadPacket(stream, token);
            if (type == Protocol.CombatRole && body.Length == 1)
            {
                if (body[0] != 0) throw new BotRoleException();
                guest = true;
            }
            if ((type == Protocol.Name || type == Protocol.RosterPeerDown) && body.Length > 0 && body[0] != me)
            {
                if (peer.HasValue && peer != body[0]) throw new IOException("Training needs an isolated pair.");
                peer = body[0];
            }
            if (type == Protocol.Disconnect || TrainingLifeEdge(type, body))
                throw new IOException("Training session ended before placement.");
            if (type == Protocol.JoinStatusDown && body.Length == 10 && body[1] == me &&
                JoinStatusCodec.TryDecode(body.AsSpan(6), out byte state, out byte reason, out _) && state == Protocol.JoinStateSession)
            {
                if (reason != Protocol.JoinReasonId("separate") || peer.HasValue && peer != body[0])
                    throw new IOException("Training requires the host's separate-world session.");
                separate = true;
                peer = body[0];
            }
            if (Wo206Rules.TryReadEpochFrame(type, body, out byte source, out uint epoch, out uint join, out string why) &&
                source == peer && epoch != 0 && why != Wo206Rules.Ack)
            {
                if (world != 0 && world != epoch) throw new IOException("Training world retired.");
                world = epoch;
                await Send(stream, BotEpochAck(world, join), token);
            }
            if (guest && separate && world != 0 && type == Protocol.Ghost &&
                PositionCodec.TryDecodeGhost(body, out var pose) && pose.GhostId == peer && !pose.IsStale &&
                float.IsFinite(pose.X) && float.IsFinite(pose.Y) && float.IsFinite(pose.Z))
                return new(pose.GhostId, world, (pose.X - 3, pose.Y, pose.Z));
        }
    }

    private static bool TrainingLifeEdge(byte type, byte[] body) =>
        type is Protocol.PlayerDeathDown or Protocol.PlayerRespawnedDown ||
        type == Protocol.PlayerStateDown && body.Length == Protocol.PlayerStateDownPayloadLen &&
        ((body[^1] & Protocol.PlayerStateFlagUnconscious) != 0 || BinaryPrimitives.ReadSingleLittleEndian(body.AsSpan(1)) <= 0);

    private sealed record CancelAttempt(char Label, uint Id, BotContext? Previous)
    {
        public void Note(string stage) => Console.WriteLine($"BOT-T4-REJOIN attempt={Label} join=0x{Id:x8} {stage}");
    }
    private sealed class CancelAttemptRefused(byte reason) : IOException("Host refused the diagnostic join.")
    {
        public byte Reason { get; } = reason;
    }

    private static async Task<int> RunCancelRejoinProbeAsync(Stream stream, byte myId, uint first, uint second, CancellationToken token)
    {
        var a = await PrepareBotAsync(stream, myId, false, token, cancel: new('A', first, null));
        try
        {
            await PrepareBotAsync(stream, myId, false, token, cancel: new('B', second, a));
            Console.WriteLine("BOT-T4-REJOIN result=second-transfer-verified gameplay=not-tested");
            return 0;
        }
        catch (CancelAttemptRefused ex)
        {
            string reason = Protocol.JoinReasonName(ex.Reason);
            // The host can send Resumed before clearing its previous attempt.
            // Neither this response nor a fixed delay can certify teardown.
            string result = reason switch
            {
                "another-join" => "inconclusive-host-still-closing",
                "previous-save-unresolved" => "save-fence-refused",
                _ => "second-join-refused"
            };
            Console.WriteLine($"BOT-T4-REJOIN result={result} reason={reason} gameplay=not-tested");
            return reason == "another-join" ? 2 : 1;
        }
    }

    private static async Task<BotContext> PrepareBotAsync(Stream stream, byte myId, bool needsOrigin, CancellationToken token,
        bool dialogOnly = false, int offsetX = 3, CancelAttempt? cancel = null)
    {
        string staging = Directory.CreateTempSubdirectory("kcdmp-t4-").FullName;
        WorldReceiver? receiver = null;
        uint joinId = cancel?.Id ?? (uint)Random.Shared.Next(1, int.MaxValue);
        bool requested = false, ready = false, resumed = false, cancelSent = false, hostRefused = false;
        byte? host = cancel?.Previous?.Host;
        var epochs = new Dictionary<byte, (uint World, uint Join)>();
        var positions = new Dictionary<byte, (float X, float Y, float Z)>();
        try
        {
            async Task Request()
            {
                var request = cancel is null ? WorldReceiver.BuildRequest(joinId)
                    : WorldReceiver.BuildRequest(joinId, Protocol.JoinQuestVersion);
                await Send(stream, request, token);
                requested = true;
                cancel?.Note("stage=request-sent");
            }
            if (cancel?.Previous is not null) await Request(); // same stream and assigned guest role
            // Keep one pending frame read across heartbeat ticks, including partial headers/chunks.
            var read = ReadPacket(stream, token);
            long lastHeartbeat = Stopwatch.GetTimestamp();
            while (!token.IsCancellationRequested)
            {
                if (cancel is null && requested && Stopwatch.GetElapsedTime(lastHeartbeat).TotalSeconds >= 2)
                {
                    await Send(stream, dialogOnly ? BotDialogPing() : PositionCodec.BuildPosition(0, 0, 0, 0, false, true, null), token);
                    lastHeartbeat = Stopwatch.GetTimestamp();
                }
                if (!read.IsCompleted && await Task.WhenAny(read, Task.Delay(100, token)) != read) continue;
                var (type, payload) = await read;
                if (type == Protocol.CombatRole && payload.Length == 1)
                {
                    if (payload[0] != 0) throw new BotRoleException();
                    if (!requested) await Request();
                }
                else if (Wo206Rules.TryReadEpochFrame(type, payload, out byte source, out uint world, out uint join, out string why)
                    && world != 0 && source != myId && why != Wo206Rules.Ack)
                {
                    if (source == host && (receiver?.HostWorldEpoch ?? cancel?.Previous?.World) is uint pinned && pinned != world)
                        throw new IOException("Host changed world during the T4 join.");
                    epochs[source] = (world, join);
                    if (source == host) await Send(stream, BotEpochAck(world, join), token);
                }
                else if (type == Protocol.Ghost && PositionCodec.TryDecodeGhost(payload, out var ghost) && ghost.GhostId != myId &&
                    !ghost.IsStale && float.IsFinite(ghost.X) && float.IsFinite(ghost.Y) && float.IsFinite(ghost.Z))
                    positions[ghost.GhostId] = (ghost.X + offsetX, ghost.Y, ghost.Z);
                else if (cancel is not null && type == Protocol.Disconnect)
                    throw new IOException("Host/relay connection changed during the cancel probe.");
                else if (Protocol.IsJoinDown(type, payload.Length) && payload[1] == myId &&
                    BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(2)) == joinId && payload[0] != myId)
                {
                    byte from = payload[0];
                    if (host is byte expected && expected != from) throw new IOException("T4 join sender changed.");
                    if (host is null && epochs.TryGetValue(from, out var known))
                        await Send(stream, BotEpochAck(known.World, known.Join), token);
                    host = from;
                    byte[] body = payload[(1 + Protocol.JoinHeaderLen)..];
                    if (type == Protocol.JoinAbortDown) throw new IOException("Host aborted the T4 join.");
                    if (type == Protocol.JoinStatusDown && JoinStatusCodec.TryDecode(body, out byte state, out byte reason, out _))
                    {
                        if (state == Protocol.JoinStateRefused)
                        {
                            if (cancel is null) throw new IOException("Host refused the T4 join.");
                            hostRefused = true;
                            cancel.Note($"stage=refused reason={Protocol.JoinReasonName(reason)}");
                            throw new CancelAttemptRefused(reason);
                        }
                        if (state == Protocol.JoinStateResumed)
                        {
                            if (cancel is null)
                            {
                                if (!ready || reason != Protocol.JoinReasonId("ready"))
                                    throw new IOException("Host did not resume the verified T4 join.");
                            }
                            else
                            {
                                if (!cancelSent || reason != Protocol.JoinReasonId("cancel"))
                                    throw new IOException("Host did not confirm the requested diagnostic cancel.");
                                cancel.Note("stage=resume-confirmed reason=cancel");
                            }
                            resumed = true;
                        }
                    }
                    else if (type == Protocol.WorldOfferDown)
                    {
                        uint epoch = epochs.TryGetValue(from, out var offered) ? offered.World : cancel?.Previous?.World ?? 0;
                        if (receiver is not null || epoch == 0 || cancel?.Previous is { } previous && previous.World != epoch)
                            throw new IOException("Duplicate T4 offer or missing/changed host world epoch.");
                        var offer = WorldOffer.TryDecode(body, out _)
                            ?? throw new IOException("Invalid T4 world offer.");
                        if (cancel?.Previous is { } prior && prior.Run != offer.Run)
                            throw new IOException("Host run scope changed before the second offer.");
                        receiver = new WorldReceiver(staging, joinId, from, offer) { HostWorldEpoch = epoch };
                        cancel?.Note($"stage=offer world={epoch} save_seq={offer.WorldSavedSeq}");
                    }
                    else if (type == Protocol.WorldChunkDown)
                    {
                        if (receiver is null || body.Length < 4) throw new IOException("World chunk before valid T4 offer.");
                        var result = receiver.Accept(BinaryPrimitives.ReadUInt32LittleEndian(body), body.AsSpan(4), out _);
                        if (result == WorldReceiver.ChunkResult.Error) throw new IOException("Invalid T4 world chunk.");
                        if (result is WorldReceiver.ChunkResult.AckDue or WorldReceiver.ChunkResult.Complete)
                            await Send(stream, receiver.BuildAck(), token);
                        if (result == WorldReceiver.ChunkResult.Complete)
                        {
                            var (ok, _, _) = receiver.Finish();
                            if (!ok) throw new IOException("T4 save verification failed.");
                            if (cancel is not null)
                            {
                                await Send(stream, WorldReceiver.BuildAbort(from, joinId, Protocol.JoinAbortJoinerCancel), token);
                                cancelSent = true;
                                cancel.Note($"stage=cancel-sent transfer=verified bytes={receiver.Received} done=0 ready=0");
                            }
                            else
                            {
                                await Send(stream, receiver.BuildDone(), token);
                                await Send(stream, WorldReceiver.BuildReady(joinId, receiver.Offer.WorldSavedSeq), token);
                                ready = true;
                            }
                        }
                    }
                }

                if (resumed && receiver is not null && host is byte accepted &&
                    (!needsOrigin || positions.ContainsKey(accepted)))
                    return new(accepted, receiver.HostWorldEpoch, positions.TryGetValue(accepted, out var at) ? at : null, receiver.Offer.Run);
                read = ReadPacket(stream, token);
            }
            token.ThrowIfCancellationRequested();
            throw new IOException("T4 join did not complete.");
        }
        catch (Exception ex) when (requested && !resumed && !cancelSent && !hostRefused && !token.IsCancellationRequested && ex is IOException)
        {
            try { await Send(stream, WorldReceiver.BuildAbort(Protocol.JoinTargetHost, joinId, Protocol.JoinAbortProtocol), token); }
            catch (IOException) { }
            throw;
        }
        finally
        {
            receiver?.Abort();
            receiver?.Dispose();
            Directory.Delete(staging);
        }
    }

    private static int BotSelfTest()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var plan = DefaultBotPlan((132.5f, -220, 23));
            var bow = Guid.Parse("10000000-0000-0000-0000-000000000009");
            var packet = BuildBotRanged(0, 42, 2, 7, 3, bow, 11);
            var crossbow = BuildBotRanged(0, 42, 2, 8, 3, bow, 12, RangedWeaponKind.Crossbow);
            if (plan.End != 60 || plan.Steps.Count(s => s.F[0] == "curve") != 2 ||
                !new[] { "hit", "vitals", "death", "respawned", "ranged", "attack" }
                    .All(verb => plan.Steps.Any(s => s.F[0] == verb))
                || !plan.Steps.Any(s => s.F.SequenceEqual(new[] { "state", "block=1" }))
                || plan.Steps.Single(s => s.F.SequenceEqual(new[] { "ranged", "fire" })).T != 54 ||
                packet[0] != Protocol.W164Up || packet[3] != 0 ||
                !LootMsg.TryDecode(packet.AsSpan(3 + Protocol.JoinHeaderLen), out var msg) || msg.Kind != Protocol.W164RangedStep ||
                !RangedStepV2.TryDecode(msg.Text, out var step) || step is not { World: 42, Epoch: 2, Sequence: 7, Phase: 3, AgeMs: 11 }
                || step.ItemClass != bow || step.Kind != RangedWeaponKind.Bow
                || !LootMsg.TryDecode(crossbow.AsSpan(3 + Protocol.JoinHeaderLen), out var crossbowMsg)
                || !RangedStepV2.TryDecode(crossbowMsg.Text, out var crossbowStep) || crossbowStep.Kind != RangedWeaponKind.Crossbow
                || ParseBotOptions(["--test-bot", "--ranged-kind", "crossbow"]).RangedKind != RangedWeaponKind.Crossbow
                || PlannedHostMs(uint.MaxValue - 499, 0.5) != 0 || ScheduledAgeMs(uint.MaxValue - 5, 10) != 16)
                throw new InvalidOperationException("T4 joiner plan or packet self-test failed.");
            try
            {
                _ = ReadBotPlan(["at 0 stand 0 0 0 0", "at 0.1 appearance mirror", "end 1"]);
                throw new InvalidOperationException("T4 plans must not depend on the host's appearance.");
            }
            catch (FormatException) { }
            var handoverPlan = ReadBotPlan(["at 0 stand 0 0 0 0", "at 2 activity stance 3 0123456789abcdef",
                "at 3 activity none", "at 4 ride horse[rig]", "at 5 ride off", "end 6"]);
            if (handoverPlan.Steps.Count != 5) throw new InvalidOperationException("T4 owner handover plan self-test failed.");
            var stancePlan = ReadBotPlan(["at 0 stand 0 0 0 0", "at 2 state crouch=1", "at 3 state crouch=0", "at 4 draw", "at 5 sheathe", "end 6"]);
            if (stancePlan.Steps.Count != 5) throw new InvalidOperationException("T4 controller stance plan self-test failed.");
            var reactionPlan = ReadBotPlan(["at 0 stand 0 0 0 0", $"at 1 hit_reaction {bow:D}", "end 2"]);
            if (reactionPlan.Steps.Count != 2) throw new InvalidOperationException("T4 hit reaction plan self-test failed.");
            if (ReadBotPlan(["at 0 stand 0 0 0 0", "at 1 vitals 20 30 knockout", "end 3"]).Steps.Count != 2)
                throw new InvalidOperationException("T4 engine-knockout fixture self-test failed.");
            foreach (string invalid in new[] { "activity stance 3 0000000000000000", "activity stance 256 0123456789abcdef", "activity bad", "ride", "ride -", "ride " + new string('á', 128), "draw extra", "sheathe extra" })
            {
                try
                {
                    _ = ReadBotPlan(["at 0 stand 0 0 0 0", "at 1 " + invalid, "end 2"]);
                    throw new InvalidOperationException("T4 accepted an invalid owner handover step.");
                }
                catch (FormatException) { }
            }
            string localVersion = BuildId.Split(ReleaseVersionInfo.Wire).Version;
            string testWire = BuildId.Wire(localVersion, "t4-fixture-0000000000");
            if (ParseBotOptions(["--test-bot"]).WireVersion != ReleaseVersionInfo.Wire ||
                ParseBotOptions(["--test-bot", "--wire-version", testWire]).WireVersion != testWire)
                throw new InvalidOperationException("T4 bot must send the staged wire release.");
            try
            {
                _ = BotWireVersion(localVersion + "+invalid build");
                throw new InvalidOperationException("T4 must reject invalid artifact build identifiers.");
            }
            catch (FormatException) { }
            TestBotDialogue();
            TestBotCancelRejoinAsync().GetAwaiter().GetResult();
            Console.WriteLine("BOT-T4 role=joiner selftest=PASS");
            return 0;
        }
        finally { CultureInfo.CurrentCulture = original; }
    }
}
