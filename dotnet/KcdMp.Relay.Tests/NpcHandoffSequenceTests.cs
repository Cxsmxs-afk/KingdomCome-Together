// SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using KcdMp.Server.Features.ClientHandling;
using KcdMp.Server.Features.Interactions;
using KcdMp.Server.Features.Tcp;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace KcdMp.Relay.Tests;

public sealed class NpcHandoffSequenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_current_connections_can_finish_one_fenced_transaction(bool replaceOldHost)
    {
        using var log = new LoggerConfiguration().CreateLogger();
        var cfg = new ConfigurationBuilder().Build();
        var router = new ClientHandler(log, cfg);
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
        var soul = Guid.NewGuid(); // synthetic authored identity; no provenance decision here
        Assert.Null(router.GetNpcClaimCounters().HandoffPreview);
        Assert.Null(router.BeginHandoff(old, next, 1, soul));
        var run = Guid.NewGuid();
        Assert.True(router.ObserveHostAnnouncement(old, 1, run));
        Assert.Null(router.BeginHandoff(next, old, 1, soul));
        Assert.Null(router.BeginHandoff(old, next, 1, Guid.Empty));
        var a = router.BeginHandoff(old, next, 1, soul)!.Value;
        Assert.Null(router.BeginHandoff(old, next, 1, soul));
        Assert.False(router.CommitHandoff(old, a));
        Assert.False(router.QuiescedHandoff(next, a));
        Assert.False(router.QuiescedHandoff(old, a with { Soul = Guid.NewGuid() }));
        Assert.False(router.QuiescedHandoff(old, a with { World = 2 }));
        Assert.True(router.QuiescedHandoff(old, a));
        Assert.False(router.QuiescedHandoff(old, a));
        Assert.False(router.CommitHandoff(next, a));
        Assert.True(router.CommitHandoff(old, a));
        Assert.False(router.CommitHandoff(old, a));
        var b = router.BeginHandoff(old, next, 1, soul)!.Value;
        Assert.NotEqual(a, b);
        Assert.False(router.AbortHandoff(next, a));
        Assert.True(router.AbortHandoff(next, b));
        Assert.False(router.QuiescedHandoff(old, b));
        var retired = router.BeginHandoff(old, next, 1, soul)!.Value;
        Assert.True(router.QuiescedHandoff(old, retired));
        Assert.True(router.ObserveHostAnnouncement(old, 2, Guid.Empty));
        Assert.False(router.CommitHandoff(old, retired));
        Assert.Null(router.BeginHandoff(old, next, 1, soul));
        Assert.True(router.ObserveHostAnnouncement(old, 2, run));
        var c = router.BeginHandoff(old, next, 2, soul)!.Value;
        Assert.True(router.QuiescedHandoff(old, c));
        var replacement = Connect(replaceOldHost ? "host" : "guest", replaceOldHost);
        Assert.False(router.CommitHandoff(old, c));
        Assert.False(router.CommitHandoff(replacement, c));
        var counts = Assert.IsType<HandoffPreviewCounts>(router.GetNpcClaimCounters().HandoffPreview);
        Assert.Equal(new HandoffPreviewCounts(4, 3, 1, 1, 2, false), counts);
        // The shadow commit never installed a claim or muted host output.
        Assert.Equal(ClientHandler.NpcRoute.Broadcast, router.RouteNpcState(replaceOldHost ? replacement : old, "fixture", false, 0, 0, 0));
    }
}
