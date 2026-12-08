// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

public sealed class LegacyDialogVoteTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed class Stage : HttpMessageHandler
    {
        public readonly TaskCompletionSource<string> Command = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.True(Command.TrySetResult(Uri.UnescapeDataString(request.RequestUri!.Query)), "unexpected second Lua command");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }

    [Theory]
    [InlineData("decision")]
    [InlineData("relay")]
    [InlineData("refused")]
    [InlineData("applied")]
    public async Task Received_vote_must_keep_its_decision_and_receive_both_receipts(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var bridge = new GameBridge(new ClientConfig());
        var type = typeof(GameBridge);
        void Set(string name, object value) => type.GetField(name, Hidden)!.SetValue(bridge, value);
        object State(string name) => Activator.CreateInstance(type.GetNestedType(name, BindingFlags.NonPublic)!, true)!;
        void Field(object obj, string name, object value) => obj.GetType().GetField(name)!.SetValue(obj, value);
        void Receipt(string token, string value) => type.GetMethod("Wo124OnEvent", Hidden)!.Invoke(bridge, ["wo124_reply", token + " " + value]);

        using var relay = new MemoryStream();
        using var replacement = new MemoryStream();
        var game = new Stage();
        await using var http = new HttpGameTransport("http://localhost:1403", 2000, game);
        var name = "dialog-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var pipe = new CombatPipe(name);
        var accept = server.WaitForConnectionAsync(ct);
        Assert.True(await pipe.EnsureConnectedAsync(ct));
        await accept;
        Set("_combat", pipe); Set("_transport", http); Set("_wo122Stream", relay); Set("_wo122Ct", ct);
        Set("_sharedWorld", true); Set("_combatRoleApplied", true); Set("_isDamageAuthority", true);
        Set("_loadSequenceRuntime", false);
        var talk = State("W203Talk");
        Field(talk, "Cid", 10);
        ((HashSet<byte>)talk.GetType().GetField("Listeners")!.GetValue(talk)!).Add(2);
        Set("_w3cTalk", talk);
        var conv = State("W204ConvState");
        Field(conv, "Cid", 10); Field(conv, "DecId", 11); Field(conv, "SnapSeq", 12u); Field(conv, "Open", true);
        Field(conv, "Rows", new List<Wo204Rules.OptRow> { new(0, false, "", 0, 0, "ui_row") });
        Set("_w204Conv", conv);
        type.GetMethod("Wo204OnConvFrame", Hidden)!.Invoke(bridge,
            [(byte)2, new LootMsg(Protocol.ConvVote, 0, Wo204Rules.VoteText(10, 11, 0))]);
        string lua = await game.Command.Task.WaitAsync(ct);
        var tokens = Regex.Matches(lua, "[0-9a-f]{32}|[0-9a-f]{8}");
        string ask = tokens[0].Value, token = tokens[1].Value;
        if (mode == "decision") lock (conv) Field(conv, "DecId", 12);
        if (mode == "relay") Set("_wo122Stream", replacement);
        Receipt(ask, "staged");
        if (mode is "applied" or "refused")
        {
            byte[] header = new byte[3];
            await server.ReadExactlyAsync(header, ct);
            var body = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1))];
            await server.ReadExactlyAsync(body, ct);
            Assert.Equal(92, body[0]);
            Assert.Equal(12u, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(3)));
            Assert.Equal(token, Encoding.ASCII.GetString(body, 7, 32));
            await server.WriteAsync(new byte[] { 0xAC, 5, 0, 1, 0, 92, 0, (byte)(mode == "applied" ? 0 : 4) }, ct);
            if (mode == "applied") Receipt(token, "applied");
        }
        var gate = (SemaphoreSlim)type.GetField("_w204VoteApply", Hidden)!.GetValue(bridge)!;
        await gate.WaitAsync(ct);
        gate.Release();
        Assert.Equal(mode == "applied" ? 1L : 0L, (long)type.GetField("_w204VoteIcons", Hidden)!.GetValue(bridge)!);
    }
}
