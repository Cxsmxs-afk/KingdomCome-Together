// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using KcdMp.Server.Features.ClientHandling;
using KcdMp.Server.Features.Interactions;
using KcdMp.Server.Features.Tcp;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace KcdMp.Relay.Tests;

public sealed class NpcClaimLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiredConnectionCannotRouteOrReleaseSuccessor(bool replace)
    {
        using var log = new LoggerConfiguration().CreateLogger();
        var config = new ConfigurationBuilder().Build();
        var router = new ClientHandler(log, config);
        var runner = new ClientSessionRunner(log, config, router, new TcpBroadcastService(config, router), new SessionManager(log));
        ClientSession Connect(string name, bool host = false)
        {
            var session = runner.Create(new RelayConnection(Stream.Null, name, host, "fixture", () => {}, name));
            router.AddClient(session);
            var ready = typeof(ClientHandler).GetMethod("TryMarkReady", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.True((bool)ready.Invoke(router, new object?[] { session, name, null })!);
            return session;
        }
        ClientHandler.NpcRoute Route(ClientSession sender) => router.RouteNpcState(sender, "fixture-guard", false, 0, 0, 0);
        var host = Connect("host", true);
        var old = Connect("guest");
        Assert.Equal(ClientHandler.NpcRoute.Broadcast, Route(old));
        Assert.Equal(ClientHandler.NpcRoute.MutedEcho, Route(host));
        if (!replace) router.RemoveClient(old);
        var next = Connect("guest");
        if (!replace) Assert.Equal(old.Id, next.Id);
        Assert.Equal(ClientHandler.NpcRoute.Broadcast, Route(host));
        Assert.Equal(ClientHandler.NpcRoute.Broadcast, Route(next));
        Assert.Equal(ClientHandler.NpcRoute.RejectStaleOwner, Route(old));
        router.RemoveClient(old);
        Assert.Equal(ClientHandler.NpcRoute.MutedEcho, Route(host));
        Assert.Equal(ClientHandler.NpcRoute.Broadcast, Route(next));
        router.RemoveClient(next);
        Assert.Equal(ClientHandler.NpcRoute.Broadcast, Route(host));
    }
}
