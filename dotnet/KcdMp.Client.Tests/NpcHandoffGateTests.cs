// SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;

namespace KcdMp.Client.Tests;

public sealed class NpcHandoffGateTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Handoff_request_cannot_authorize_a_named_guest_claim(bool hosting, bool connected)
    {
        var bridge = new GameBridge(new ClientConfig { IsHosting = hosting });
        using var stream = new MemoryStream();
        const BindingFlags priv = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string field, object value) => typeof(GameBridge).GetField(field, priv)!.SetValue(bridge, value);
        Set("_wo122Stream", stream);
        Set("_wo122Connected", connected);
        Set("_combatRoleApplied", connected);
        Set("_isDamageAuthority", hosting && connected);
        Set("_sharedWorld", true);
        Set("_hostAuthority", true);
        typeof(GameBridge).GetMethod("HandleStateMirrorEvent", priv)!.Invoke(bridge, ["wo102_toggle", "npc_handoff on"]);
        Set("_isDamageAuthority", false); // the sender is now the guest
        async Task Claim() => await (Task)typeof(GameBridge).GetMethod("SendNpcStateAsync", priv)!.Invoke(bridge,
            [stream, "Bandit_A", 1f, 2f, 3f, 0f, 100f, (byte)0, CancellationToken.None, true])!;
        await Claim();
        Assert.Equal(0L, stream.Length);
        if (!connected) return;
        Set("_hostAuthority", false); // explicit legacy claim mode
        await Claim();
        Assert.True(stream.Length > 0);
        long legacyBytes = stream.Length;
        var writeLock = (SemaphoreSlim)typeof(GameBridge).GetField("_tcpWriteLock", priv)!.GetValue(bridge)!;
        var epochs = typeof(GameBridge).GetField("_w206", priv)!.GetValue(bridge)!;
        await writeLock.WaitAsync();
        Task queued;
        try
        {
            queued = Claim();
            Assert.False(queued.IsCompleted);
            epochs.GetType().GetMethod("BumpWorld")!.Invoke(epochs, null);
        }
        finally { writeLock.Release(); }
        await queued;
        Assert.Equal(legacyBytes, stream.Length);

        using var replacement = new MemoryStream();
        Set("_wo122Stream", replacement);
        await Claim();
        Assert.Equal(legacyBytes, stream.Length);
    }
}
