// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

public sealed partial class JoinCalendarIntegrationTests
{
    [Theory]
    [InlineData("saving", false, false)]
    [InlineData("saving", true, false)]
    [InlineData("deferred", false, true)]
    public async Task PreOfferCancel_retires_only_the_current_join(string phase, bool commitFirst, bool disconnectFirst)
    {
        using var link = new MemoryStream();
        using var stale = new MemoryStream();
        var host = new GameBridge(new ClientConfig());
        Set(host, "_wo122Stream", link);
        Set(host, "_myGhostId", (byte)1);
        var type = typeof(GameBridge).GetNestedType("HostJoin", BindingFlags.NonPublic)!;
        await using var join = (IAsyncDisposable)Activator.CreateInstance(type)!;
        type.GetField("JoinId")!.SetValue(join, 41u);
        type.GetField("Joiner")!.SetValue(join, (byte)2);
        type.GetField("Phase")!.SetValue(join, phase);
        type.GetField("QuestScope")!.SetValue(join, Call(host, "Wo137CaptureActionScope"));
        Set(host, "_hostJoin", join);
        var cts = GetVisible<CancellationTokenSource>(join, "Cts");
        var orders = GetVisible<GameBridge.OpenHostSaveOrders>(join, "OpenManualSaves");
        var order = new GameBridge.HostSaveOrder(Guid.NewGuid(), Guid.NewGuid(), 41, 1, 1, 1, 1, "ticket", phase, Guid.NewGuid());
        Assert.True(orders.Admit(order));
        Task Frame(byte sender, uint id, Stream transport)
        {
            var up = WorldReceiver.BuildAbort(1, id, Protocol.JoinAbortJoinerCancel);
            byte[] down = [sender, .. up[3..]];
            return InvokeAsync(host, "Wo123OnFrameAsync", (int)Protocol.JoinAbortDown, down, CancellationToken.None, 0u, transport);
        }
        await Frame(3, 41, link);
        await Frame(2, 40, link);
        await Frame(2, 41, stale);
        Assert.False(cts.IsCancellationRequested);
        if (commitFirst) Assert.True(orders.Confirmed(order));
        if (disconnectFirst) await InvokeAsync(host, "Wo123OnPeerGoneAsync", (byte)2);
        await Frame(2, 41, link);
        Assert.True(cts.IsCancellationRequested, "The authenticated cancel arrived while the save waiter still owned the host hold.");
        await Frame(2, 41, link);
        await InvokeAsync(host, "Wo123OnPeerGoneAsync", (byte)2);
        Assert.Equal(disconnectFirst ? "joiner-gone" : "cancel", GetVisible<string>(join, "CancelReason"));
        Assert.Equal(!commitFirst, orders.Any);
        Assert.Equal(!commitFirst, orders.Confirmed(order));
        Assert.False(orders.Any);
    }
}
