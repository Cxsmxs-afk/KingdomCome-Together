// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

public class Wo173StrictTargetTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed class Game : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("<Soul Guid=\"12345678-1234-4321-9876-123456789abc\"/>")
            });
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    public async Task Disconnected_dll_dispatch_counts_refusal_before_game_lookup(bool strict, bool oldDll, bool host = true, bool attributed = true)
    {
        var game = new Game();
        await using var transport = new HttpGameTransport("http://localhost:1403", 5000, game) { BatchingEnabled = false };
        var bridge = strict ? new GameBridge(new()) { StrictWo173TargetTest = true } : new GameBridge(new());
        FieldInfo Field(string name) => typeof(GameBridge).GetField(name, Private)!;
        Field("_transport").SetValue(bridge, transport);
        Field("_isDamageAuthority").SetValue(bridge, host);
        Field("_w173NativeMissing").SetValue(bridge, oldDll);
        Field("_dmgGuardIdentityAtUtc").SetValue(bridge, DateTime.UtcNow);
        ((ConcurrentDictionary<string, uint>)Field("_ghostEntityIds").GetValue(bridge)!)["2"] = 123;
        await ((CombatPipe)Field("_combat").GetValue(bridge)!).DisposeAsync();
        byte[] body = new byte[5 + Protocol.NpcDamageFixedTail];
        body[0] = 2;
        body[1] = 3;
        "npc"u8.CopyTo(body.AsSpan(2));
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(9), 5);
        if (attributed) body[^1] = Protocol.NpcDamageFlagAttributed;
        var type = typeof(GameBridge).GetNestedType("InFrame", BindingFlags.NonPublic)!;
        var frame = Activator.CreateInstance(type, (int)Protocol.NpcDamageDown, body, Stopwatch.GetTimestamp(), 0U);
        await (Task)typeof(GameBridge).GetMethod("ProcessFrameCoreAsync", Private)!.Invoke(bridge, [frame, CancellationToken.None, null])!;
        Assert.Equal(!(host && attributed), game.Calls > 0);
        Assert.Equal(0L, Convert.ToInt64(Field("_w121AttribIn").GetValue(bridge)));
        var stats = Field("_stats").GetValue(bridge)!;
        Assert.Equal(host && attributed ? 1L : 0L, stats.GetType().GetField("DmgInRefused")!.GetValue(stats));
    }
}
