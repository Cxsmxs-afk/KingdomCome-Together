// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

public sealed partial class JoinCalendarIntegrationTests
{
    [Theory]
    [InlineData(Protocol.JoinStateRefused, "previous-save-unresolved")]
    [InlineData(Protocol.JoinStateResumed, "previous-save-unresolved")]
    [InlineData(Protocol.JoinStateRefused, "save-proof-unconfirmed")]
    [InlineData(Protocol.JoinStateResumed, "save-proof-unconfirmed")]
    public async Task SaveProofTerminal_requires_matching_request(byte state, string reason)
    {
        using var link = new MemoryStream();
        using var old = new MemoryStream();
        var bridge = new GameBridge(new ClientConfig());
        Set(bridge, "_wo122Stream", link);
        Set(bridge, "_myGhostId", (byte)2);
        void Request(uint id)
        {
            var type = typeof(GameBridge).GetNestedType("JoinCalendarRequest", BindingFlags.NonPublic)!;
            Set(bridge, "_joinCalendarRequest", Activator.CreateInstance(type, id, (byte)1, link));
            Set(bridge, "_joinOutId", id);
            Set(bridge, "_joinUiState", "requested");
        }
        Task Status(uint id, byte host, Stream source, byte recipient = 2)
        {
            var up = JoinStatusCodec.Build(recipient, id, state, Protocol.JoinReasonId(reason), 0);
            byte[] down = [host, .. up[3..]];
            return InvokeAsync(bridge, "Wo123OnFrameAsync", (int)Protocol.JoinStatusDown, down, CancellationToken.None, 0u, source);
        }

        Request(41);
        await Status(41, 1, old);
        await Status(41, 3, link);
        await Status(41, 1, link, 4);
        Set(bridge, "_leaveInProgress", true);
        await Status(41, 1, link);
        Set(bridge, "_leaveInProgress", false);
        Assert.Equal("requested", Get<string>(bridge, "_joinUiState"));
        await Status(41, 1, link);
        Assert.Equal("refused", Get<string>(bridge, "_joinUiState"));
        Assert.Equal(reason, Get<string>(bridge, "_joinUiReason"));
        Assert.Equal(0u, Get<uint>(bridge, "_joinOutId"));
        Assert.Null(Get<object?>(bridge, "_joinCalendarRequest"));
        Request(42);
        await Status(41, 1, link);
        Assert.Equal(42u, Get<uint>(bridge, "_joinOutId"));
        Assert.Equal("requested", Get<string>(bridge, "_joinUiState"));
    }

    [Fact]
    public async Task Unresolved_host_save_stays_visible_across_due_auto_ticks_on_the_same_link()
    {
        using var fixture = new SaveFixture();
        fixture.RecordLocalCheckpoint();
        using var link = new MemoryStream();
        using var replacement = new MemoryStream();
        var bridge = new GameBridge(new ClientConfig());
        Set(bridge, "_wo122Stream", link);
        Set(bridge, "_wo122Connected", true);
        Set(bridge, "_combatRoleApplied", true);
        Set(bridge, "_myGhostId", (byte)2);
        Set(bridge, "_hostModeKnown", true);
        Set(bridge, "_hostSharedWorld", true);
        Set(bridge, "_hostModeFrom", (byte)1);
        Set(bridge, "_where", Enum.Parse(Field(bridge, "_where").FieldType, "Menu"));
        Set(bridge, "_peerSeedKnown", true);
        Set(bridge, "_peerHenryWorld", true);
        Set(bridge, "_peerHostBuild", "1.5.5-release_1_5");
        Call(bridge, "Wo125OnConsoleChoice", "fresh");
        var type = typeof(GameBridge).GetNestedType("JoinCalendarRequest", BindingFlags.NonPublic)!;
        Set(bridge, "_joinCalendarRequest", Activator.CreateInstance(type, 41u, (byte)1, link));
        Set(bridge, "_joinOutId", 41u);
        var status = JoinStatusCodec.Build(2, 41, Protocol.JoinStateRefused, Protocol.JoinReasonId("previous-save-unresolved"), 0);
        byte[] down = [1, .. status[3..]];
        await InvokeAsync(bridge, "Wo123OnFrameAsync", (int)Protocol.JoinStatusDown, down, CancellationToken.None, 0u, link);
        for (int i = 0; i < 2; i++)
        {
            Set(bridge, "_autoNextUtc", DateTime.MinValue);
            await InvokeAsync(bridge, "Wo124JoinerTickAsync");
            Assert.Empty(link.ToArray());
            Assert.Equal(0, Get<int>(bridge, "_autoRequests"));
            Assert.Contains("previous-save-unresolved", bridge.JoinStatusJson());
        }
        Set(bridge, "_wo122Stream", replacement);
        await InvokeAsync(bridge, "Wo123OnFrameAsync", (int)Protocol.JoinStatusDown, down, CancellationToken.None, 0u, link);
        await InvokeAsync(bridge, "Wo124JoinerTickAsync");
        Assert.Equal(1, Get<int>(bridge, "_autoRequests"));
        var next = Get<uint>(bridge, "_joinOutId");
        Assert.NotEqual(0u, next);
        Assert.Equal(WorldReceiver.BuildRequest(next, Protocol.JoinQuestVersion, 1), replacement.ToArray());
    }

    [Fact]
    public async Task SaveProofTerminal_host_never_redirects_status()
    {
        using var original = new MemoryStream();
        using var replacement = new MemoryStream();
        var host = new GameBridge(new ClientConfig());
        Set(host, "_wo122Stream", original);
        var type = typeof(GameBridge).GetNestedType("HostJoin", BindingFlags.NonPublic)!;
        var join = Activator.CreateInstance(type)!;
        type.GetField("JoinId")!.SetValue(join, 41u);
        type.GetField("Joiner")!.SetValue(join, (byte)2);
        type.GetField("QuestScope")!.SetValue(join, Call(host, "Wo137CaptureActionScope"));
        Task Send() => InvokeAsync(host, "TrySendStatusAsync", join, Protocol.JoinStateResumed, "previous-save-unresolved", (ushort)0);
        await Send();
        Assert.True(original.Length > 0);
        long confirmedBytes = original.Length;
        var gate = Get<SemaphoreSlim>(host, "_tcpWriteLock");
        await gate.WaitAsync();
        var delayed = Send();
        try { Set(host, "_wo122Stream", replacement); }
        finally { gate.Release(); }
        await delayed;
        Assert.Equal(confirmedBytes, original.Length);
        await Send();
        Assert.Equal(0L, replacement.Length);
    }
}
