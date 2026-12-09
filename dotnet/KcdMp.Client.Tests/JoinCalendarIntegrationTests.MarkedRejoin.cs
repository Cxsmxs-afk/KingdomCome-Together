// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

public sealed partial class JoinCalendarIntegrationTests
{
    public enum MarkedCase { Complete, MissingDisk, WrongMarker, OpenIdentify }

    [Theory]
    [InlineData(MarkedCase.Complete)]
    [InlineData(MarkedCase.MissingDisk)]
    [InlineData(MarkedCase.WrongMarker)]
    [InlineData(MarkedCase.OpenIdentify)]
    public Task Marked_transfer_cancel_then_normal_rejoin(MarkedCase scenario) =>
        RunAsync("A", "B", false, extraPeers: 1, startRelayWriter: true, markedCase: scenario);

    private static async Task MarkedRejoinAsync(MarkedCase scenario, GameBridge host, GameBridge guest,
        JoinCalendarTestPipe pipe, JoinCalendarTestEngine hostGame, JoinCalendarTestEngine guestGame,
        byte hostId, byte guestId, JoinWire hostLink, JoinWire guestLink, CancellationToken ct)
    {
        Guid nonce = Guid.NewGuid();
        Set(host, "_transferProbeNonce", nonce.ToString("N"));
        pipe.ExpectedTransferNonce = nonce;
        var submitted = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        int unmarked = 0;
        pipe.ManualSaveAdmitted = () =>
        {
            Interlocked.Increment(ref unmarked);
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
        if (!transferred)
        {
            // No Offer exists. The host's transfer loop cannot drain its inbox while awaiting the save.
            // End the attempt through the normal ID-scoped host command to test B's guard independently.
            hostGame.Emit("join_cancel", a.ToString("x8"));
        }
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
}
