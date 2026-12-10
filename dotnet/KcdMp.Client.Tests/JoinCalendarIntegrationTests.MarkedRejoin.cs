// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

public sealed partial class JoinCalendarIntegrationTests
{
    public enum MarkedCase { Complete, MissingDisk, WrongMarker, OpenIdentify, UnmarkedReload }

    [Theory]
    [InlineData(MarkedCase.Complete)]
    [InlineData(MarkedCase.MissingDisk)]
    [InlineData(MarkedCase.WrongMarker)]
    [InlineData(MarkedCase.OpenIdentify)]
    public Task Marked_transfer_cancel_then_normal_rejoin(MarkedCase scenario) =>
        RunAsync("A", "B", false, extraPeers: 1, startRelayWriter: true, markedCase: scenario);

    [Fact]
    public Task Unmarked_transferred_cancel_still_refuses_a_fresh_peer_after_host_reload() =>
        RunAsync("A", "B", false, startRelayWriter: true, markedCase: MarkedCase.UnmarkedReload);

    private static async Task MarkedRejoinAsync(MarkedCase scenario, GameBridge host, GameBridge guest,
        JoinCalendarTestPipe pipe, JoinCalendarTestEngine hostGame, JoinCalendarTestEngine guestGame,
        byte hostId, byte guestId, JoinWire hostLink, JoinWire guestLink, string hostSave, int relayPort, CancellationToken ct)
    {
        bool reload = scenario == MarkedCase.UnmarkedReload;
        Guid nonce = reload ? Guid.Empty : Guid.NewGuid();
        Set(host, "_transferProbeNonce", reload ? "" : nonce.ToString("N"));
        pipe.ExpectedTransferNonce = nonce;
        var submitted = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        int unmarked = 0;
        pipe.ManualSaveAdmitted = () =>
        {
            Interlocked.Increment(ref unmarked);
            if (reload)
                Assert.True(submitted.TrySetResult(GetVisible<uint>(Get<object>(host, "_hostJoin"), "JoinId")));
            hostGame.PublishHostSave();
        };
        pipe.TransferAdmitted = (actual, id) =>
        {
            hostGame.PublishManual(scenario == MarkedCase.WrongMarker ? Guid.NewGuid() : actual, scenario != MarkedCase.MissingDisk);
            Assert.True(submitted.TrySetResult(id));
        };
        if (scenario == MarkedCase.OpenIdentify)
        {
            hostGame.ModelIdentify = true;
            Set(host, "_hostWorldHenry", null);
        }

        async Task LoadHostAsync()
        {
            var sequence = Get<WorldLoadSequence>(host, "_worldLoad");
            var before = sequence.Current;
            Assert.True(File.Exists(hostSave));
            hostGame.Feed($"[CryAction] LoadGame: '{hostSave}'");
            hostGame.Feed("Sending concept notification 'EntityModuleOnPostLoadGame'");
            hostGame.Feed("Gameplay started");
            await WaitAsync(() =>
            {
                Call(host, "LoadSequenceTick");
                var now = sequence.Current;
                return now.Generation > before.Generation && now.HostWorld > before.HostWorld &&
                    now.Phase == WorldLoadPhase.Play && !now.LinkHeld;
            }, "new host generation and world in Play", ct);
        }
        if (reload)
        {
            var initial = Get<WorldLoadSequence>(host, "_worldLoad").Current;
            Assert.True(initial.HostWorld > 0 && initial.Phase == WorldLoadPhase.Play && !initial.LinkHeld);
            const uint first = 41, second = 42;
            await using (var peer = await ReplayPeer.ConnectAsync(relayPort, "before-reload", ct))
            {
                await peer.SendAsync(WorldReceiver.BuildRequest(first, Protocol.JoinQuestVersion, hostId), ct);
                Assert.Equal(first, await submitted.Task.WaitAsync(ct));
                await VerifyTransferAndCancelAsync(peer, hostId, first, ct);
                await WaitAsync(() => hostLink.Aborts.Contains(first), "verified guest cancel reached host", ct);
                Assert.Equal("cancel", await hostGame.Resumed.WaitAsync(ct));
                await WaitAsync(() => Get<object?>(host, "_hostJoin") is null, "host finished A", ct);
                Assert.DoesNotContain(first, hostLink.ReadyReceived);
            }
            await LoadHostAsync();
            await using var fresh = await ReplayPeer.ConnectAsync(relayPort, "after-reload", ct);
            await fresh.SendAsync(WorldReceiver.BuildRequest(second, Protocol.JoinQuestVersion, hostId), ct);
            while (true)
            {
                var packet = await fresh.ReadAsync(ct);
                if (!ForJoin(packet, hostId, fresh.Id, second)) continue;
                Assert.False(packet.Type is Protocol.WorldOfferDown or Protocol.WorldChunkDown, "Transfer before refusal");
                if (packet.Type != Protocol.JoinStatusDown) continue;
                AssertReloadRefusal(packet.Payload, second, hostId, fresh.Id);
                break;
            }
            Assert.DoesNotContain(await fresh.DrainAsync(ct), packet =>
                (packet.Type is Protocol.WorldOfferDown or Protocol.WorldChunkDown) && ForJoin(packet, hostId, fresh.Id, second));
            Assert.Equal(1, Volatile.Read(ref unmarked));
            Assert.Null(Get<object?>(host, "_hostJoin"));
            return;
        }
        guestGame.Emit("wo124_where", "world");
        guestGame.DeferJoinFileRead = true;
        guestGame.Emit("join_request", "");
        uint a = await submitted.Task.WaitAsync(ct);
        bool transferred = scenario is MarkedCase.Complete or MarkedCase.OpenIdentify;
        if (transferred)
        {
            await guestGame.WaitForJoinLoadAsync(ct);
            var attempt = Get<object>(guest, "_jj");
            Assert.Equal(a, GetVisible<uint>(attempt, "JoinId"));
            await GetVisible<TaskCompletionSource>(attempt, "DispatchEnded").Task.WaitAsync(ct);
            await F4ResourceCheck.WaitForNativeTransitionAsync(guest, ct);
        }
        guestGame.Emit("join_cancel", "");
        await WaitAsync(() => hostLink.Aborts.Contains(a), "guest cancel for A reached the host reader", ct);
        await WaitAsync(() => Get<object?>(host, "_hostJoin") is null, "host teardown for A", ct);
        Assert.Equal("cancel", await hostGame.Resumed.WaitAsync(ct));
        if (transferred)
        {
            guestGame.CompleteJoinLoad();
            await WaitForPrivateReturnAsync(guest, ct);
        }
        Assert.DoesNotContain(a, guestLink.ReadySent);
        Assert.Equal(transferred ? 1 : 0, guestGame.JoinLoadsIssued);
        Assert.Equal(scenario == MarkedCase.OpenIdentify ? 1 : 0, Volatile.Read(ref unmarked));

        var sent = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new TaskCompletionSource<(byte State, byte Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int offers = 0;
        hostLink.OnDeliveredFrame = pkt =>
        {
            if (pkt.Type == Protocol.JoinRequestDown && Protocol.TrySplitJoinDown(pkt.Payload, out var src, out var dst, out var id, out _) &&
                src == guestId && (dst == hostId || dst == Protocol.JoinTargetHost) && id != a && id != 0)
                sent.TrySetResult(id);
        };
        guestLink.OnDeliveredFrame = pkt =>
        {
            if (!sent.Task.IsCompletedSuccessfully || !Protocol.TrySplitJoinDown(pkt.Payload, out var src, out var dst, out var id, out var body) ||
                src != hostId || dst != guestId || id != sent.Task.Result) return;
            if (pkt.Type == Protocol.WorldOfferDown) Interlocked.Increment(ref offers);
            if (pkt.Type == Protocol.JoinStatusDown && JoinStatusCodec.TryDecode(body, out var state, out var reason, out _) &&
                state is Protocol.JoinStateRefused or Protocol.JoinStateResumed) terminal.TrySetResult((state, reason));
        };
        try
        {
            guestGame.DeferJoinFileRead = false;
            guestGame.Emit("join_request", "");
            uint b = await sent.Task.WaitAsync(ct);
            var outcome = await terminal.Task.WaitAsync(ct);
            if (scenario != MarkedCase.Complete)
            {
                Assert.Equal((Protocol.JoinStateRefused, Protocol.JoinReasonId("previous-save-unresolved")), outcome);
                Assert.Equal(0, Volatile.Read(ref offers));
                Assert.Equal(transferred ? 1 : 0, guestGame.JoinLoadsIssued);
                Assert.DoesNotContain(b, guestLink.ReadySent);
                Assert.DoesNotContain(b, hostLink.ReadyReceived);
                return;
            }
            Assert.Equal((Protocol.JoinStateResumed, Protocol.JoinReasonId("ready")), outcome);
            Assert.Equal(1, Volatile.Read(ref offers));
            Assert.Equal(1, Volatile.Read(ref unmarked));
            Assert.Equal(2, guestGame.JoinLoadsIssued);
            Assert.Equal(b, Assert.Single(guestLink.ReadySent));
            Assert.Equal(b, Assert.Single(hostLink.ReadyReceived));
            await guestGame.WaitForJoinedNotificationAsync(ct);
        }
        finally
        {
            hostLink.OnDeliveredFrame = null;
            guestLink.OnDeliveredFrame = null;
        }
    }

    private static bool ForJoin(ReplayPacket packet, byte host, byte guest, uint id) =>
        Protocol.IsJoinDown(packet.Type, packet.Payload.Length) &&
        Protocol.TrySplitJoinDown(packet.Payload, out var from, out var to, out var join, out _) &&
        (from, to, join) == (host, guest, id);

    private static async Task VerifyTransferAndCancelAsync(ReplayPeer peer, byte host, uint id, CancellationToken ct)
    {
        string staging = Directory.CreateTempSubdirectory().FullName;
        WorldReceiver? receiver = null;
        try
        {
            while (true)
            {
                var packet = await peer.ReadAsync(ct);
                if (!ForJoin(packet, host, peer.Id, id)) continue;
                var body = packet.Payload[(1 + Protocol.JoinHeaderLen)..];
                Assert.NotEqual(Protocol.JoinAbortDown, packet.Type);
                if (packet.Type == Protocol.WorldOfferDown)
                {
                    Assert.Null(receiver);
                    var offer = WorldOffer.TryDecode(body, out var why);
                    Assert.True(offer is not null, why);
                    receiver = new WorldReceiver(staging, id, host, offer.Value);
                }
                if (packet.Type != Protocol.WorldChunkDown) continue;
                Assert.NotNull(receiver);
                var result = receiver.Accept(BinaryPrimitives.ReadUInt32LittleEndian(body), body.AsSpan(4), out var error);
                Assert.True(result != WorldReceiver.ChunkResult.Error, error);
                if (result is WorldReceiver.ChunkResult.AckDue or WorldReceiver.ChunkResult.Complete)
                    await peer.SendAsync(receiver.BuildAck(), ct);
                if (result != WorldReceiver.ChunkResult.Complete) continue;
                var verified = receiver.Finish();
                Assert.True(verified.Ok, verified.Why);
                await peer.SendAsync(WorldReceiver.BuildAbort(host, id, Protocol.JoinAbortJoinerCancel), ct);
                return;
            }
        }
        finally
        {
            receiver?.Dispose();
            Directory.Delete(staging, true);
        }
    }

    private static void AssertReloadRefusal(byte[] status, uint id, byte host, byte guest)
    {
        Assert.True(Protocol.TrySplitJoinDown(status, out var from, out var to, out var join, out var body));
        Assert.Equal((host, guest, id), (from, to, join));
        Assert.True(JoinStatusCodec.TryDecode(body, out var state, out var reason, out _));
        Assert.Equal((Protocol.JoinStateRefused, Protocol.JoinReasonId("previous-save-unresolved")), (state, reason));
    }
}
