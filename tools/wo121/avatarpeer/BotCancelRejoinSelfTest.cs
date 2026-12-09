// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using KcdMp.Client;
using KcdMp.Wire;

static partial class P
{
    // In-memory relay transcript for the actual bot read/write/verify path; no sockets or real saves.
    private sealed class CancelProbeStream(byte[] inbound) : MemoryStream(inbound, writable: false)
    {
        public List<(byte[] Frame, long ReadThrough)> Sent { get; } = [];
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Sent.Add((frame.ToArray(), Position));
            return ValueTask.CompletedTask;
        }
    }

    private static async Task TestBotCancelRejoinAsync()
    {
        string? priorSetting = Environment.GetEnvironmentVariable(CancelRejoinEnv);
        try
        {
            void Reject(params string[] args)
            {
                try { _ = ParseBotOptions(args); }
                catch (FormatException) { return; }
                throw new InvalidOperationException("T4 allowed an unsafe cancel/rejoin option.");
            }
            Environment.SetEnvironmentVariable(CancelRejoinEnv, null);
            if (ParseBotOptions(["--test-bot"]).CancelRejoin) throw new InvalidOperationException("Cancel/rejoin became the default.");
            Reject("--test-bot", CancelRejoinFlag);
            Environment.SetEnvironmentVariable(CancelRejoinEnv, "1");
            if (!ParseBotOptions(["--test-bot", CancelRejoinFlag]).CancelRejoin)
                throw new InvalidOperationException("Explicit loopback cancel/rejoin mode unavailable.");
            Reject("--test-bot", CancelRejoinFlag, "--host", "192.0.2.1");
            Reject("--test-bot", CancelRejoinFlag, "--duration", "241");
            Reject("--test-bot", CancelRejoinFlag, "--scenario", "never-read.txt");
        }
        finally { Environment.SetEnvironmentVariable(CancelRejoinEnv, priorSetting); }

        const uint a = 41, b = 42;
        const byte host = 0, me = 1;
        static uint Id(byte[] frame) => BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4));
        static bool HostAcceptsRequest(byte[] frame)
        {
            if (frame.Length < 3 || BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(1)) != frame.Length - 3)
                return false;
            byte[] downPayload = [me, .. frame.AsSpan(3)];
            return Protocol.TrySplitJoinDown(downPayload, out _, out byte target, out _, out var body)
                && target == Protocol.JoinTargetHost && body.Length == 1 && body[0] == Protocol.JoinQuestVersion;
        }
        static byte[] Down(byte down, byte[] up) =>
            [down, unchecked((byte)(up.Length - 2)), (byte)((up.Length - 2) >> 8), host, .. up.AsSpan(3).ToArray()];
        static byte[] Status(uint id, byte state, string reason) =>
            Down(Protocol.JoinStatusDown, JoinStatusCodec.Build(me, id, state, Protocol.JoinReasonId(reason), 0));

        // Minimal Henry soul in documented WHS framing, generated here from scratch.
        byte[] soul = [.. Guid.Parse(WhsSave.HenrySoul).ToByteArray(), .. new byte[16]];
        foreach (ushort tag in new ushort[] { 0x115e, 0x1161, 0x3529, 0x7308, 0x1f8, 0x1f4 })
        {
            var nested = new byte[6 + soul.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(nested, tag);
            BinaryPrimitives.WriteInt32LittleEndian(nested.AsSpan(2), soul.Length);
            soul.CopyTo(nested, 6);
            soul = nested;
        }
        byte[] file = WhsSave.Deflate([], [23, 0, 0, 0, .. soul], new byte[44]);
        var verify = WhsSave.Verify(file);
        if (!verify.Ok) throw new InvalidOperationException("Bad diagnostic WHS fixture.");
        byte[] md5 = Convert.FromHexString(verify.Md5);
        static byte[] Offer(WorldSender sender) => Down(Protocol.WorldOfferDown, sender.BuildOfferPacket());
        static byte[] Chunks(WorldSender sender) => sender.TakeSendable().SelectMany(p => Down(Protocol.WorldChunkDown, p)).ToArray();
        var run = new WorldRunOffer(Guid.Parse("00000000-0000-4000-8000-000000000001"), 1, 9, 3);
        WorldSender Sender(uint id) => new(file, id, me, id, md5, run: run);
        byte[] epoch = Down(Protocol.W203Down, new LootMsg(Protocol.W203Epoch, 0, Wo206Rules.EpochText(9, a, "tick")).BuildUp(Protocol.W203Up, me));
        var first = Sender(a);
        byte[] beforeResume = [Protocol.CombatRole, 1, 0, 0, .. epoch, .. Offer(first), .. Chunks(first), .. Status(a + 5, Protocol.JoinStateResumed, "cancel")];
        byte[] resumed = Status(a, Protocol.JoinStateResumed, "cancel");

        var second = Sender(b);
        byte[] accepted = [.. Offer(second), .. Chunks(second), .. Status(b, Protocol.JoinStateResumed, "cancel")];
        foreach (var (tail, expected, admitted) in new (byte[], int, bool)[]
                 {
                     (accepted, 0, true),
                     (Status(b, Protocol.JoinStateRefused, "previous-save-unresolved"), 1, false),
                     (Status(b, Protocol.JoinStateRefused, "another-join"), 2, false)
                 })
        {
            using var stream = new CancelProbeStream([.. beforeResume, .. resumed, .. tail]);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            int result = await RunCancelRejoinProbeAsync(stream, me, a, b, deadline.Token);
            var requests = stream.Sent.Where(p => p.Frame[0] == Protocol.JoinRequestUp).ToArray();
            if (requests.Any(p => !HostAcceptsRequest(p.Frame)))
                throw new InvalidOperationException("Cancel/rejoin request failed the host join-quest-version contract.");
            var aborts = stream.Sent.Where(p => p.Frame[0] == Protocol.JoinAbortUp).Select(p => p.Frame).ToArray();
            if (result != expected || requests.Length != 2 || Id(requests[0].Frame) != a || Id(requests[1].Frame) != b
                || requests[1].ReadThrough != beforeResume.Length + resumed.Length || aborts.Length != (admitted ? 2 : 1)
                || Id(aborts[0]) != a || admitted && Id(aborts[1]) != b
                || aborts.Any(p => p[8] != Protocol.JoinAbortJoinerCancel)
                || stream.Sent.Any(p => p.Frame[0] is Protocol.WorldDoneUp or Protocol.JoinerReadyUp))
                throw new InvalidOperationException("T4 cancel/rejoin transcript violated its normal cancel or stage boundary.");
        }
        var changed = new WorldSender(file, b, me, b, md5, run: run with { HostGeneration = 4 });
        using var changedWorld = new CancelProbeStream([.. beforeResume, .. resumed, .. Offer(changed)]);
        try
        {
            await RunCancelRejoinProbeAsync(changedWorld, me, a, b, CancellationToken.None);
            throw new InvalidOperationException("T4 accepted B from a different host world generation.");
        }
        catch (IOException) { }
        if (changedWorld.Sent.Any(p => Id(p.Frame) == b && p.Frame[0] is Protocol.WorldAckUp or Protocol.WorldDoneUp or Protocol.JoinerReadyUp))
            throw new InvalidOperationException("T4 accepted B chunks after the host scope changed.");
        using var unconfirmed = new CancelProbeStream(beforeResume);
        try
        {
            await RunCancelRejoinProbeAsync(unconfirmed, me, a, b, CancellationToken.None);
            throw new InvalidOperationException("T4 treated another join's resume as proof.");
        }
        catch (IOException) { }
        if (unconfirmed.Sent.Count(p => p.Frame[0] == Protocol.JoinRequestUp) != 1)
            throw new InvalidOperationException("T4 requested B without A's matching resume.");
    }
}
