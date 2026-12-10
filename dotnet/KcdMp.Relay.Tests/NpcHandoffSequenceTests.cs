// SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using System.Collections;
using Decision = KcdMp.Server.Features.ClientHandling.ClientHandler.PreviewDecision;
using KcdMp.Server.Features.ClientHandling;
using KcdMp.Server.Features.Interactions;
using KcdMp.Server.Features.Tcp;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace KcdMp.Relay.Tests;

public sealed class NpcHandoffSequenceTests
{
    private sealed class Clock : TimeProvider
    {
        public long Tick;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Tick;
    }

    // Synthetic registered row solely for exercising the downstream router sequence.
    private static ClientHandler.PreviewOwner Seed(ClientHandler router, ClientSession host, uint world, ClientHandler.NpcNetId id)
    {
        Assert.Equal(Decision.BodyUnverified, router.RegisterPreviewNpc(host, world, id));
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var serial = typeof(ClientHandler).GetField("_previewSerial", fields)!;
        ulong epoch = (ulong)serial.GetValue(router)! + 1;
        serial.SetValue(router, epoch);
        var owner = new ClientHandler.PreviewOwner(router.RosterInstance, host.AnnouncedRunId, world, id, epoch);
        var rows = (IDictionary)typeof(ClientHandler).GetField("_previewNpcs", fields)!.GetValue(router)!;
        rows.Add(id, Activator.CreateInstance(rows.GetType().GenericTypeArguments[1], owner, host));
        return owner;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_current_connections_can_finish_one_fenced_transaction(bool replaceOldHost)
    {
        using var log = new LoggerConfiguration().CreateLogger();
        var cfg = new ConfigurationBuilder().Build();
        var clock = new Clock();
        var router = new ClientHandler(log, cfg) { PreviewClock = clock };
        var runner = new ClientSessionRunner(log, cfg, router, new TcpBroadcastService(cfg, router), new SessionManager(log));
        ClientSession Connect(string name, bool host = false)
        {
            var peer = runner.Create(new RelayConnection(Stream.Null, name, host, "fixture", () => {}, name));
            router.AddClient(peer);
            var ready = typeof(ClientHandler).GetMethod("TryMarkReady", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.True((bool)ready.Invoke(router, [peer, name, null])!);
            return peer;
        }
        var old = Connect("host", true);
        var next = Connect("guest");
        var id = new ClientHandler.NpcNetId(1);
        var otherId = new ClientHandler.NpcNetId(2);
        var lifetime = TimeSpan.FromSeconds(1); // fixture clock, no gameplay default
        Assert.Null(router.GetNpcClaimCounters().HandoffPreview);
        Assert.NotEqual(Decision.Accepted, router.RegisterPreviewNpc(old, 1, id));
        var run = Guid.NewGuid();
        Assert.True(router.ObserveHostAnnouncement(old, 1, run));
        Assert.NotEqual(Decision.Accepted, router.RegisterPreviewNpc(next, 1, id));
        Assert.NotEqual(Decision.Accepted, router.RegisterPreviewNpc(old, 1, default));
        var first = Seed(router, old, 1, id);
        var second = Seed(router, old, 1, otherId);
        Assert.NotEqual(Decision.Accepted, router.RegisterPreviewNpc(old, 1, id));
        Assert.Null(router.BeginHandoff(next, old, first, lifetime));
        Assert.Null(router.BeginHandoff(old, next, first with { Epoch = first.Epoch + 1 }, lifetime));
        var a = router.BeginHandoff(old, next, first, lifetime)!.Value;
        var other = router.BeginHandoff(old, next, second, lifetime);
        Assert.True(other.HasValue, "independent NPC was blocked by first NPC");
        Assert.Null(router.BeginHandoff(old, next, first, lifetime));
        Assert.False(router.CommitHandoff(old, a));
        Assert.False(router.QuiescedHandoff(next, a));
        Assert.False(router.QuiescedHandoff(old, a with { From = second }));
        Assert.False(router.QuiescedHandoff(old, a with { From = first with { World = 2 } }));
        Assert.True(router.QuiescedHandoff(old, a));
        Assert.False(router.QuiescedHandoff(old, a));
        Assert.False(router.CommitHandoff(next, a));
        Assert.False(router.CommitHandoff(old, a)); // Candidate has not confirmed Taken.
        Assert.Equal(Decision.NotOwner, router.TakenHandoff(old, a));
        Assert.Equal(Decision.Accepted, router.TakenHandoff(next, a));
        Assert.Equal(Decision.WrongPhase, router.TakenHandoff(next, a));
        Assert.True(router.CommitHandoff(old, a));
        Assert.False(router.CommitHandoff(old, a));
        Assert.Null(router.BeginHandoff(old, next, first, lifetime));
        var guestOwner = first with { Epoch = a.Generation };
        var back = router.BeginHandoff(old, old, guestOwner, lifetime)!.Value;
        Assert.False(router.QuiescedHandoff(old, back));
        Assert.True(router.QuiescedHandoff(next, back));
        Assert.Equal(Decision.Accepted, router.TakenHandoff(old, back));
        Assert.True(router.CommitHandoff(old, back));
        Assert.True(router.AbortHandoff(next, other.Value));
        Assert.False(router.AbortHandoff(next, other.Value));
        var retry = router.BeginHandoff(old, next, second, lifetime)!.Value;
        Assert.True(router.AbortHandoff(old, retry));
        var returned = first with { Epoch = back.Generation };
        var expiring = router.BeginHandoff(old, next, returned, lifetime)!.Value;
        Assert.True(router.QuiescedHandoff(old, expiring));
        clock.Tick += lifetime.Ticks;
        Assert.False(router.CommitHandoff(old, expiring));
        Assert.Null(router.BeginHandoff(old, next, returned, lifetime));
        Assert.Equal(Decision.NotOwner, router.RecoverHandoff(next, expiring, false, out _));
        Assert.Equal(Decision.StaleEpoch, router.RecoverHandoff(old, expiring with { Generation = expiring.Generation + 1 }, true, out _));
        Assert.Equal(Decision.Accepted, router.RecoverHandoff(old, expiring, replaceOldHost, out var recovered));
        Assert.True(recovered.Epoch > expiring.Generation);
        Assert.Equal(Decision.StaleEpoch, router.RecoverHandoff(old, expiring, false, out _));
        var third = Seed(router, old, 1, new(3));
        var duringLoad = router.BeginHandoff(old, next, third, lifetime)!.Value;
        Assert.True(router.QuiescedHandoff(old, duringLoad));
        Assert.True(router.ObserveHostAnnouncement(old, 2, Guid.Empty));
        Assert.False(router.CommitHandoff(old, duringLoad));
        Assert.NotEqual(Decision.Accepted, router.RegisterPreviewNpc(old, 1, id));
        Assert.True(router.ObserveHostAnnouncement(old, 2, run));
        Assert.Null(router.BeginHandoff(old, next, returned, lifetime));
        var fresh = Seed(router, old, 2, id);
        var c = router.BeginHandoff(old, next, fresh, lifetime)!.Value;
        Assert.True(router.QuiescedHandoff(old, c));
        var leaving = Connect("leaving");
        var independent = Seed(router, old, 2, otherId);
        var departed = router.BeginHandoff(old, leaving, independent, lifetime)!.Value;
        router.RemoveClient(leaving);
        Assert.False(router.QuiescedHandoff(old, departed));
        Assert.False(router.AbortHandoff(old, departed));
        Assert.True(router.ObserveHostAnnouncement(old, 2, run));
        var replacement = Connect(replaceOldHost ? "host" : "guest", replaceOldHost);
        Assert.False(router.CommitHandoff(old, c));
        Assert.False(router.CommitHandoff(replacement, c));
        var counts = Assert.IsType<HandoffPreviewCounts>(router.GetNpcClaimCounters().HandoffPreview);
        Assert.Equal(new HandoffPreviewCounts(8, 5, 2, 2, 4, false), counts);
        Assert.Equal(ClientHandler.NpcRoute.Broadcast, router.RouteNpcState(replaceOldHost ? replacement : old, "fixture", false, 0, 0, 0));
    }
    [Fact]
    public void Expired_unquiesced_claim_and_guest_departure_allow_only_the_current_host_epoch()
    {
        using var log = new LoggerConfiguration().CreateLogger();
        var cfg = new ConfigurationBuilder().Build();
        var clock = new Clock();
        var router = new ClientHandler(log, cfg) { PreviewClock = clock };
        var runner = new ClientSessionRunner(log, cfg, router, new TcpBroadcastService(cfg, router), new SessionManager(log));
        ClientSession Connect(string name, bool host = false)
        {
            var peer = runner.Create(new RelayConnection(Stream.Null, name, host, "fixture", () => {}, name));
            router.AddClient(peer);
            var ready = typeof(ClientHandler).GetMethod("TryMarkReady", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.True((bool)ready.Invoke(router, [peer, name, null])!);
            return peer;
        }
        var host = Connect("host", true);
        var guest = Connect("guest");
        var other = Connect("other");
        Assert.True(router.ObserveHostAnnouncement(host, 1, Guid.NewGuid()));
        var owner = Seed(router, host, 1, new(42));
        var lifetime = TimeSpan.FromSeconds(1);
        var expired = router.BeginHandoff(host, guest, owner, TimeSpan.FromDays(1))!.Value;
        clock.Tick += TimeSpan.FromSeconds(2).Ticks;
        Assert.False(router.QuiescedHandoff(host, expired));
        var transfer = router.BeginHandoff(host, guest, owner, lifetime)!.Value;
        Assert.True(router.QuiescedHandoff(host, transfer));
        Assert.Equal(Decision.Accepted, router.TakenHandoff(guest, transfer));
        Assert.True(router.CommitHandoff(host, transfer));
        var guestEpoch = owner with { Epoch = transfer.Generation };
        var interrupted = router.BeginHandoff(host, other, guestEpoch, lifetime)!.Value;
        Assert.True(router.QuiescedHandoff(guest, interrupted));
        Assert.True(router.AbortHandoff(other, interrupted));
        Assert.Equal(Decision.NotOwner, router.RecoverHandoff(host, interrupted, false, out _));
        Assert.Equal(Decision.NotOwner, router.RecoverHandoff(guest, interrupted, true, out _));
        Assert.Equal(Decision.Accepted, router.RecoverHandoff(guest, interrupted, false, out guestEpoch));
        router.RemoveClient(guest);
        var stale = guestEpoch;
        Assert.Null(router.BeginHandoff(host, other, stale, lifetime));
        // No intervening registration or transaction in this isolated router.
        var returned = stale with { Epoch = guestEpoch.Epoch + 1 };
        var next = router.BeginHandoff(host, other, returned, lifetime)!.Value;
        Assert.False(router.QuiescedHandoff(guest, next));
        Assert.True(router.QuiescedHandoff(host, next));
    }

}
