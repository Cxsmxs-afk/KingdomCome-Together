// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using KcdMp.Client;
using KcdMp.Server.Features.ClientHandling;
using Microsoft.Extensions.DependencyInjection;

namespace KcdMp.Relay.Tests;

public sealed class T4BotRelayTests(RelayFixture relay) : IClassFixture<RelayFixture>
{
    private const uint World = 43;
    private const long FrozenWorldMs = 28_800_000;
    private static readonly Guid Item = new("00000001-0000-0000-0000-000000000001");
    private static readonly Guid Bow = new("00000002-0000-0000-0000-000000000002");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(12);
    private string Port => relay.TcpPort.ToString(CultureInfo.InvariantCulture);
    private ClientHandler Clients => relay.Services.GetRequiredService<ClientHandler>();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Synth_training_session_is_explicit(bool separate)
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous peers still connected");
        using var fixture = new BotFixture();
        string save = fixture.Write("training.whs", BotFixture.Save());
        string bind = fixture.Write("binding.log", "");
        var args = new List<string> { "--test-bot", "--join-host125", save, "--world-time", "28800",
            "--name", "training-host", "--port", Port, "--duration", "45" };
        if (separate) args.Add("--test-separate-training");
        await using var host = T4BotTools.Start("SynthPeer", true, args.ToArray());
        await WaitForAsync(() => Clients.DamageAuthority?.Name == "training-host", "Host failed to start", host);
        await using var guest = T4BotTools.Start("AvatarPeer", true, "--test-bot", "--scenario", "solo-training",
            "--bind-log", bind, "--port", Port, "--duration", "15");
        var result = await guest.WaitAsync();
        // The empty bind log deliberately prevents either process run from completing the scene.
        Assert.Equal(1, result.ExitCode);
        Assert.Contains(separate ? "separate-training=1 world=1 peer=" : "complete=0 reason=io-or-join", result.Output);
        if (!separate) Assert.DoesNotContain("separate-training=1", result.Output);
        Assert.DoesNotContain("spawned=native-bind-confirmed", result.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Synth_host_replies_to_an_actual_world_request(bool separate)
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers still connected");
        using var fixture = new BotFixture();
        var args = new List<string> { "--test-bot", "--join-host125", fixture.Write("probe.whs", BotFixture.Save()),
            "--world-time", "28800", "--name", "wire-host", "--port", Port, "--duration", "45" };
        if (separate) args.Add("--test-separate-training");
        await using var host = T4BotTools.Start("SynthPeer", true, args.ToArray());
        await WaitForAsync(() => Clients.DamageAuthority?.Name == "wire-host", "Host failed to start", host);
        byte hostId = Clients.DamageAuthority!.Id;
        await using var guest = await Peer.ConnectAsync(relay.TcpPort, "wire-probe");
        Assert.Equal(new byte[] { 0 }, await guest.ReadUntilAsync(Protocol.CombatRole, Wait));
        const uint request = 1234;
        await guest.SendRawAsync(WorldReceiver.BuildRequest(request));
        var timer = Stopwatch.StartNew();
        while (true)
        {
            var (type, payload) = await guest.ReadPacketAsync(Wait - timer.Elapsed);
            if (type != Protocol.WorldOfferDown && type != Protocol.JoinStatusDown) continue;
            var (source, join, body) = ReadJoin(payload);
            if (source != hostId || join != request || payload[1] != guest.Id) continue;
            if (type == Protocol.WorldOfferDown)
            {
                Assert.False(separate, "Separate training offered a save before refusing this request");
                Assert.True(WorldOffer.TryDecode(body, out string reason).HasValue, reason);
                return;
            }
            if (!JoinStatusCodec.TryDecode(body, out byte state, out byte why, out _) || state != Protocol.JoinStateRefused) continue;
            Assert.True(separate);
            Assert.Equal(Protocol.JoinReasonId("shared-world-off"), why);
            return;
        }
    }

    [Fact]
    public async Task Training_guest_refuses_a_session_with_another_guest()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers still connected");
        await using var host = await Peer.ConnectAsync(relay.TcpPort, "training-host");
        Assert.Equal(new byte[] { 1 }, await host.ReadUntilAsync(Protocol.CombatRole, Wait));
        await using var other = await Peer.ConnectAsync(relay.TcpPort, "other-guest");
        Assert.Equal(new byte[] { 0 }, await other.ReadUntilAsync(Protocol.CombatRole, Wait));
        using var fixture = new BotFixture();
        await using var guest = T4BotTools.Start("AvatarPeer", true, "--test-bot", "--scenario", "solo-training",
            "--bind-log", fixture.Write("binding.log", ""), "--port", Port, "--duration", "15");
        var result = await guest.WaitAsync();
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("complete=0 reason=io-or-join", result.Output);
        Assert.DoesNotContain("separate-training=1", result.Output);
    }

    [Fact]
    public async Task Scripted_joiner_refuses_to_play_when_it_would_be_the_relay_authority()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        using var fixture = new BotFixture();
        string scenario = fixture.Write("wrong-role.txt", "at 0 stand 0 0 0 0\nend 1\n");
        await using var bot = T4BotTools.Start("AvatarPeer", true, "--test-bot", "--scenario", scenario,
            "--host", "127.0.0.1", "--port", Port, "--duration", "10");
        var result = await bot.WaitAsync();
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("reason=relay_role", result.Output);
        Assert.DoesNotContain("BOT-T4 role=joiner ready=1", result.Output);
    }

    [Fact]
    public async Task Scripted_host_refuses_when_another_peer_already_has_relay_authority()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        await using var host = await Peer.ConnectAsync(relay.TcpPort, "t4-already-hosting");
        Assert.Equal(new byte[] { 1 }, await host.ReadUntilAsync(Protocol.CombatRole, Wait));
        using var fixture = new BotFixture();
        string save = fixture.Write("world.whs", BotFixture.Save());
        string plan = fixture.Write("host-plan.txt", "at 0 pos 1 2 3\n");
        await using var bot = T4BotTools.Start("SynthPeer", true, "--test-bot", "--join-host125", save,
            "--bot-plan", plan, "--world-time", "28800", "--host", "127.0.0.1", "--port", Port, "--duration", "10");
        var result = await bot.WaitAsync();
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("refused=relay_role", result.Output);
        Assert.Equal(host.Id, Clients.DamageAuthority?.Id);
    }

    [Fact]
    public async Task Joiner_plays_typed_bow_and_stamped_positions_after_transfer_and_resume()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        await using var host = await Peer.ConnectAsync(relay.TcpPort, "t4-fixture-host");
        Assert.Equal(new byte[] { 1 }, await host.ReadUntilAsync(Protocol.CombatRole, Wait));
        using var fixture = new BotFixture();
        string scenario = fixture.Write("route.txt", "at 0 stand 10 20 30 0\nat 0.02 ranged charge\nat 0.2 ranged fire\nend 0.6\n");
        await using var bot = T4BotTools.Start("AvatarPeer", true, "--test-bot", "--scenario", scenario,
            "--bow-class", Bow.ToString("D"), "--host", "127.0.0.1", "--port", Port, "--duration", "20");

        byte botId = await ResumeBotJoinerAsync(host, bot);

        var steps = new List<RangedStepV2>();
        GhostSample? position = null;
        long since = Stopwatch.GetTimestamp();
        while (steps.Count < 2 || position is null)
        {
            TimeSpan left = Wait - Stopwatch.GetElapsedTime(since);
            Assert.True(left > TimeSpan.Zero, "The bot did not send its typed actions and live position");
            var (type, payload) = await host.ReadPacketAsync(left);
            if (type == Protocol.Ghost && PositionCodec.TryDecodeGhost(payload, out var sample)
                && sample.GhostId == botId && !sample.IsStale)
                position = sample;
            if (type != Protocol.W164Down) continue;
            var (source, _, body) = ReadJoin(payload);
            if (source != botId || !LootMsg.TryDecode(body, out var message) || message.Kind != Protocol.W164RangedStep) continue;
            Assert.True(RangedStepV2.TryDecode(message.Text, out var ranged));
            steps.Add(ranged);
        }

        Assert.Equal((10f, 20f, 30f), (position.Value.X, position.Value.Y, position.Value.Z));
        Assert.NotEqual(0u, position.Value.SenderMs);
        Assert.Equal(new byte[] { 1, 3 }, steps.Select(step => step.Phase));
        Assert.True(steps[0].Sequence < steps[1].Sequence);
        Assert.All(steps, step =>
        {
            Assert.Equal(World, step.World);
            Assert.Equal(RangedWeaponKind.Bow, step.Kind);
            Assert.Equal(Bow, step.ItemClass);
        });
        var result = await bot.WaitAsync();
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("BOT-T4 role=joiner presentation_clock=ready", result.Output);
        Assert.Contains("BOT-T4 role=joiner complete=1", result.Output);
        var planned = Regex.Matches(result.Output, @"BOT-T4-STATION role=joiner station=\w+ planned_host_ms=(\d+)")
            .Select(match => uint.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(3, planned.Length);
        Assert.Equal(new uint[] { 0, 20, 200 }, planned.Select(stamp => unchecked(stamp - planned[0])));
    }

    [Fact]
    public void VisibleAction_samples_absolute_time_and_clears_once_when_late()
    {
        var scene = new VisibleAction();
        Assert.Equal(("walk-out", 1f, 1, false, true), scene.Advance(3));
        Assert.False(scene.Advance(3).Edge);
        Assert.Equal(("walk-back", 1f, 1, true, true), scene.Advance(6));
        Assert.Equal("attack", scene.Advance(8).Phase);
        Assert.False(scene.Advance(8.5).Edge);
        Assert.Equal("crouch", scene.Advance(10).Phase);
        Assert.Equal(("clear", 0f, 0, false, true), scene.Advance(22));
        Assert.Equal(("clear", 0f, 0, false, false), scene.Advance(8));
    }

    [Fact]
    public async Task VisibleAction_requires_a_fresh_matching_complete_native_bind()
    {
        using var fixture = new BotFixture();
        string path = fixture.Write("bind.log", "MP-NPCBIND npc=kcd2mp_2 result=ok eid=0x123\n");
        using var log = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        log.Seek(0, SeekOrigin.End);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var reader = new TaskCompletionSource();
        var gate = VisibleAction.AwaitBind(log, 2, () => Task.CompletedTask, reader.Task, limit.Token);
        await File.AppendAllTextAsync(path, "MP-NPCBIND npc=kcd2mp_12 result=ok eid=0x123\n" +
            "MP-NPCBIND npc=kcd2mp_2 result=refused eid=0x123\nMP-NPCBIND npc=kcd2mp_2 result=ok eid=0x0\n" +
            "MP-NPCBIND npc=kcd2mp_2 result=ok eid=0xAB");
        await Task.Delay(150);
        Assert.False(gate.IsCompleted);
        await File.AppendAllTextAsync(path, "\n");
        await gate;
    }

    [Theory]
    [InlineData("visible-action-left", 7f)]
    [InlineData("visible-action-right", 13f)]
    [InlineData("solo-training", 7f)]
    [InlineData("solo-training", 7f, true)]
    [InlineData("solo-training-long", 7f, true)]
    public async Task Visible_action_joins_walks_holds_clears_and_leaves(string scene, float laneX, bool endLife = false)
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Prior test session did not close");
        await using var host = await Peer.ConnectAsync(relay.TcpPort, "fixture-host");
        Assert.Equal(new byte[] { 1 }, await host.ReadUntilAsync(Protocol.CombatRole, Wait));
        using var fixture = new BotFixture();
        string bindLog = fixture.Write("native.log", "");
        await using var bot = T4BotTools.Start("AvatarPeer", true, "--test-bot", "--bind-log", bindLog, "--scenario", scene,
            "--host", "127.0.0.1", "--port", Port, "--duration", "45");
        bool training = VisibleAction.IsTraining(scene);
        bool extended = scene == VisibleAction.LongTraining;
        Assert.Equal(extended ? 195 : 15, VisibleAction.EndSeconds(scene));
        Stopwatch? neutral = null;
        byte id;
        if (training)
        {
            id = (await host.ReadUntilAsync(Protocol.Name, Wait))[0];
            await host.SendRawAsync(JoinStatusCodec.Build(id, 0, Protocol.JoinStateSession, Protocol.JoinReasonId("separate"), 0));
            await host.SendRawAsync(new LootMsg(Protocol.W203Epoch, 0, Wo206Rules.EpochText(World, 1, "tick"))
                .BuildUp(Protocol.W203Up, id));
            await host.SendRawAsync(PositionCodec.BuildPosition(10, 20, 30, 0, false, false, null, 300_000));
        }
        else id = await ResumeBotJoinerAsync(host, bot);
        bool start = false, outbound = false, inbound = false, held = false, cleared = false;
        int holds = 0, clears = 0, attacks = 0;
        var inbox = new ActionInbox();
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var (type, payload) = await host.ReadPacketAsync(TimeSpan.FromSeconds(30) - deadline.Elapsed);
            if (type == Protocol.Disconnect && payload[0] == id) break;
            if (type == Protocol.ActionDown) {
                var action = inbox.Accept(payload, out _);
                Assert.True(inbound && !held);
                Assert.Equal(ActionKind.Attack, action!.Value.Kind);
                ++attacks;
            }
            if (type != Protocol.Ghost || !PositionCodec.TryDecodeGhost(payload, out var row) ||
                row.GhostId != id || row.IsStale) continue;
            Assert.InRange(row.X, laneX - 0.01f, laneX + 0.01f);
            Assert.InRange(row.Y, 19.99f, 22.01f);
            Assert.Equal(30f, row.Z);
            if (!start && row.Y < 20.1f) {
                await File.AppendAllTextAsync(bindLog, $"MP-NPCBIND npc=kcd2mp_{id} result=ok eid=0x123\n");
                start = true;
            }
            if (start && row.Y > 21.95f) outbound = true;
            if (outbound && row.Y < 20.05f) inbound = true;
            if (extended && neutral is not null && neutral.Elapsed >= TimeSpan.FromSeconds(3))
            {
                Assert.InRange(row.Y, 19.99f, 20.01f);
                await host.SendRawAsync([Protocol.PlayerDeathUp, 0, 0]);
                neutral = null;
            }
            if (row.State2 is not { } body) continue;
            bool holding = training ? body.Bits.HasFlag(BodyState2Bits.BlockHeld) : body.Bits.HasFlag(BodyState2Bits.Crouched);
            if (training && holding) Assert.Equal(WireGuardStance.Right, body.GuardStance);
            if (holding) {
                Assert.True(inbound && !cleared);
                Assert.Equal(0, body.SpeedCm);
                if (!held)
                {
                    ++holds;
                    if (endLife && !extended) await host.SendRawAsync([Protocol.PlayerDeathUp, 0, 0]);
                }
                held = true;
            } else if (held && !cleared) {
                Assert.Equal(0, body.SpeedCm);
                cleared = true;
                ++clears;
                if (extended) neutral = Stopwatch.StartNew();
            }
        }
        var result = await bot.WaitAsync();
        if (endLife)
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("training=retired", result.Output);
            Assert.Equal((1, 1), (holds, attacks));
            return;
        }
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(start && outbound && inbound && held && cleared, result.Output);
        Assert.Equal((1, 1, 1), (holds, clears, attacks));
        Assert.Contains("phase=clear", result.Output);
    }

    [Fact]
    public async Task Joiner_keeps_its_fixed_route_when_the_host_sends_a_pull()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        await using var host = await Peer.ConnectAsync(relay.TcpPort, "t4-fixture-host");
        Assert.Equal(new byte[] { 1 }, await host.ReadUntilAsync(Protocol.CombatRole, Wait));
        using var fixture = new BotFixture();
        string scenario = fixture.Write("route.txt", "at 0 stand 10 20 30 0\nat 0 move 1 0 2\nend 2.5\n");
        await using var bot = T4BotTools.Start("AvatarPeer", true, "--test-bot", "--scenario", scenario,
            "--host", "127.0.0.1", "--port", Port, "--duration", "20");
        byte botId = await ResumeBotJoinerAsync(host, bot);
        var pull = new LeashCommand(Protocol.LeashKindPull, 7, Protocol.LeashReasonDistance, 250, 360, 77, 350);
        await host.SendRawAsync(pull.Build(botId));

        float furthest = 20;
        long since = Stopwatch.GetTimestamp();
        while (true)
        {
            TimeSpan left = Wait - Stopwatch.GetElapsedTime(since);
            Assert.True(left > TimeSpan.Zero, "The scripted route did not finish after the pull");
            var (type, payload) = await host.ReadPacketAsync(left);
            if (type == Protocol.Disconnect && payload.Length > 0 && payload[0] == botId) break;
            if (type != Protocol.Ghost || !PositionCodec.TryDecodeGhost(payload, out var sample)
                || sample.GhostId != botId || sample.IsStale) continue;
            Assert.Equal(10f, sample.X);
            Assert.Equal(30f, sample.Z);
            Assert.InRange(sample.Y, 20f, 22.1f);
            furthest = Math.Max(furthest, sample.Y);
        }
        Assert.True(furthest > 21.2f, "The joiner did not keep walking after the pull");
        var result = await bot.WaitAsync();
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("BOT-T4 role=joiner complete=1", result.Output);
    }

    [Fact]
    public async Task Host_sends_the_supplied_world_and_returns_scripted_pickup_results()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        using var fixture = new BotFixture();
        byte[] save = BotFixture.Save();
        string savePath = fixture.Write("world.whs", save);
        string plan = fixture.Write("host-plan.txt", $"setup witem {Item:D} 1 2 3\nat 0 pos 1 2 3\nat 0.6 pos 4 5 6\n");
        await using var bot = T4BotTools.Start("SynthPeer", true, "--test-bot", "--join-host125", savePath,
            "--bot-plan", plan, "--world-time", "28800", "--host", "127.0.0.1", "--port", Port, "--name", "t4-scripted-host", "--duration", "20");
        await WaitForAsync(() => Clients.DamageAuthority?.Name == "t4-scripted-host", "Bot-Host did not acquire relay authority", bot);
        await using var joiner = await Peer.ConnectAsync(relay.TcpPort, "t4-fixture-joiner");
        Assert.Equal(new byte[] { 0 }, await joiner.ReadUntilAsync(Protocol.CombatRole, Wait));

        byte hostId = await LoadHostedWorldAsync(joiner, fixture, save, 125);

        var ghosts = new List<GhostSample>();
        long since = Stopwatch.GetTimestamp();
        while (ghosts.Count < 2)
        {
            TimeSpan left = Wait - Stopwatch.GetElapsedTime(since);
            Assert.True(left > TimeSpan.Zero, "Timed host positions did not arrive");
            if (!PositionCodec.TryDecodeGhost(await joiner.ReadUntilAsync(Protocol.Ghost, left), out var ghost)
                || ghost.GhostId != hostId || ghost.IsStale || ghost.X is not (1f or 4f)
                || (ghosts.Count != 0 && ghosts[^1].X == ghost.X)) continue;
            ghosts.Add(ghost);
        }
        Assert.Equal(new[] { (1f, 2f, 3f), (4f, 5f, 6f) }, ghosts.Select(g => (g.X, g.Y, g.Z)));
        Assert.All(ghosts, ghost => Assert.NotEqual(0u, ghost.SenderMs));


        foreach (var (item, expected, token) in new[] { (Item, "ok", 1u), (Item, "ok", 1u), (Item, "gone", 2u), (Bow, "unknown", 3u) })
            await ExpectPickupAsync(joiner, hostId, item, token, expected);
    }

    [Fact]
    public async Task Host_sends_weather_during_verified_load_before_joiner_ready()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        using var fixture = new BotFixture();
        byte[] save = BotFixture.Save();
        string savePath = fixture.Write("world.whs", save);
        string plan = fixture.Write("host-plan.txt", "at 0 pos 1 2 3\n");
        // Synthetic transition for this protocol fixture and its disposable save.
        byte[] row = [1,0,0,0, QuestChange.FNotify | QuestChange.FOldOk | QuestChange.FNewOk,
            0,0,0,0, 1,0,0,0, 7, .. "SetNext"u8, 3, .. "int"u8,
            20,0, .. "Barbora.Fixture.Step"u8, 15,0];
        string capture = fixture.Write("capture.json", JsonSerializer.Serialize(new
        {
            SaveSha256 = Convert.ToHexString(SHA256.HashData(save)), WorldTimeMs = FrozenWorldMs,
            Rain = 0f, Start = 0u, RowHex = Convert.ToHexString(row)
        }));
        await using var bot = T4BotTools.StartCapturedLoad(capture, "--test-bot", "--join-host125", savePath,
            "--bot-plan", plan, "--world-time", "28800", "--host", "127.0.0.1", "--port", Port,
            "--name", "t4-weather-host", "--duration", "20", "--test-load-sequence", "--weather-during-load", "Cloudy");
        await WaitForAsync(() => Clients.DamageAuthority?.Name == "t4-weather-host", "Weather bot did not acquire relay authority", bot);
        await using var joiner = await Peer.ConnectAsync(relay.TcpPort, "t4-weather-joiner");
        const uint join = 127;
        await LoadHostedWorldAsync(joiner, fixture, save, join, beforeReady: async host =>
        {
            bool waiting = false;
            byte[]? manifest = null;
            long since = Stopwatch.GetTimestamp();
            while (true)
            {
                TimeSpan left = Wait - Stopwatch.GetElapsedTime(since);
                Assert.True(left > TimeSpan.Zero, "Host did not send load weather before Ready");
                var (type, payload) = await joiner.ReadPacketAsync(left);
                if (type == Protocol.JoinStatusDown)
                {
                    var (source, id, body) = ReadJoin(payload);
                    if (source == host && id == join && body.Length == 48 + row.Length &&
                        body[0] == Protocol.JoinQuestManifest && body[1] == Protocol.JoinQuestVersion)
                    {
                        Assert.Equal(join, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(2)));
                        Assert.Equal(row, body[48..]);
                        manifest = body;
                    }
                    if (source == host && id == join && JoinStatusCodec.TryDecode(body, out byte state, out _, out _))
                        waiting |= state == Protocol.JoinStateWaitingReady;
                }
                if (type != Protocol.WeatherDown) continue;
                Assert.True(waiting, "Weather arrived before the verified WaitingReady status");
                byte[] expected = [host, 6, .. "Cloudy"u8, 0, 0];
                Assert.Equal(expected, payload);
                Assert.NotNull(manifest);
                return [Protocol.JoinQuestManifest, Protocol.JoinQuestVersion, .. SHA256.HashData(manifest)];
            }
        });
    }

    [Fact]
    public async Task Host_rejects_pickups_from_a_reused_peer_id_until_that_connection_completes_its_own_join()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        using var fixture = new BotFixture();
        byte[] save = BotFixture.Save();
        string savePath = fixture.Write("world.whs", save);
        string plan = fixture.Write("host-plan.txt", $"setup witem {Item:D} 1 2 3\nsetup witem {Bow:D} 1 2 3\nat 0 pos 1 2 3\n");
        await using var bot = T4BotTools.Start("SynthPeer", true, "--test-bot", "--join-host125", savePath,
            "--bot-plan", plan, "--world-time", "28800", "--host", "127.0.0.1", "--port", Port, "--name", "t4-scripted-host", "--duration", "20");
        await WaitForAsync(() => Clients.DamageAuthority?.Name == "t4-scripted-host", "Bot-Host did not acquire relay authority", bot);

        byte formerId;
        await using (var original = await Peer.ConnectAsync(relay.TcpPort, "t4-original"))
        {
            Assert.Equal(new byte[] { 0 }, await original.ReadUntilAsync(Protocol.CombatRole, Wait));
            formerId = original.Id;
            byte hostId = await LoadHostedWorldAsync(original, fixture, save, 125);
            await ExpectPickupAsync(original, hostId, Item, 51, "ok");
        }
        await WaitForAsync(() => Clients.ReadyClientCount == 1, "Relay did not release the original wire ID");

        await using var replacement = await Peer.ConnectAsync(relay.TcpPort, "t4-replacement");
        Assert.Equal(new byte[] { 0 }, await replacement.ReadUntilAsync(Protocol.CombatRole, Wait));
        Assert.Equal(formerId, replacement.Id);
        // Try both the prior connection's cached grant and an uncached write.
        // The next WorldOffer is the reliable reply barrier for these two requests.
        await replacement.SendRawAsync(Pickup(Item, 51));
        await replacement.SendRawAsync(Pickup(Bow, 52));
        byte replacementHost = await LoadHostedWorldAsync(replacement, fixture, save, 126, refusePreOfferPickups: true);
        await ExpectPickupAsync(replacement, replacementHost, Item, 51, "gone");
        await ExpectPickupAsync(replacement, replacementHost, Bow, 52, "ok");
    }

    [Fact]
    public async Task World_events_bot_host_sends_corpse_inventory_verdict_and_settles_actual_peer_receipts()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        using var fixture = new BotFixture();
        byte[] save = BotFixture.Save();
        string savePath = fixture.Write("world.whs", save);
        const string body = "test_corpse";
        string plan = fixture.Write("host-plan.txt", $"setup bodyset {body} {Item:D}:2:1\nat 0 pos 1 2 3\n");
        await using var bot = T4BotTools.StartBaselineEvents("SynthPeer", true, "--test-bot", "--test-baseline-events",
            "--join-host125", savePath, "--bot-plan", plan, "--world-time", "28800", "--port", Port,
            "--name", "t4-corpse-host", "--duration", "22");
        await WaitForAsync(() => Clients.DamageAuthority?.Name == "t4-corpse-host", "Bot-Host did not acquire relay authority", bot);
        await using var joiner = await Peer.ConnectAsync(relay.TcpPort, "t4-corpse-joiner");
        Assert.Equal(new byte[] { 0 }, await joiner.ReadUntilAsync(Protocol.CombatRole, Wait));
        byte host = await LoadHostedWorldAsync(joiner, fixture, save, 127);

        Task Ask(byte kind, uint token, string text) =>
            joiner.SendRawAsync(new LootMsg(kind, token, text).BuildUp(Protocol.LootAskUp, Protocol.JoinTargetHost));
        async Task<LootMsg> Expect(byte kind)
        {
            while (true)
            {
                var (source, _, payload) = ReadJoin(await joiner.ReadUntilAsync(Protocol.LootHostDown, Wait));
                Assert.Equal(host, source);
                Assert.True(LootMsg.TryDecode(payload, out var message));
                if (message.Kind == kind) return message;
            }
        }
        async Task<Wo217LootRules.Item> ItemList()
        {
            var list = await Expect(Protocol.LootHostBodyList);
            string[] fields = list.Text.Split(' ');
            Assert.Equal(body, fields[0]);
            return Assert.Single(Wo217LootRules.ParseItems(fields[4])!);
        }

        await Ask(Protocol.LootAskBodyOpen, 70, body);
        var initial = await ItemList();
        Assert.Equal(2, initial.Amt);
        Assert.Equal(Item, initial.Cls);
        string take = $"{body} {initial.Id} {Item:D} 1";
        await Ask(Protocol.LootAskTakeReq, 71, take);
        Assert.Equal(new LootMsg(Protocol.LootHostTakeVerdict, 71, $"grant {body} {initial.Id} - 0"),
            await Expect(Protocol.LootHostTakeVerdict));
        await Ask(Protocol.LootAskTakeAck, 71, $"{body} cancel");
        Assert.Equal(initial, await ItemList());

        await Ask(Protocol.LootAskTakeReq, 72, take);
        var granted = await Expect(Protocol.LootHostTakeVerdict);
        Assert.Equal(new LootMsg(Protocol.LootHostTakeVerdict, 72, $"grant {body} {initial.Id} - 0"), granted);
        await Ask(Protocol.LootAskTakeReq, 72, take); // wire retry of the same transaction
        Assert.Equal(granted, await Expect(Protocol.LootHostTakeVerdict));
        await Ask(Protocol.LootAskTakeAck, 72, $"{body} applied");
        Assert.Equal(initial with { Amt = 1 }, await ItemList());
    }

    [Fact]
    public async Task Recovery_bot_host_announces_an_immutable_identity_to_the_replacement_connection()
    {
        await WaitForAsync(() => Clients.ReadyClientCount == 0, "Previous relay peers did not disconnect");
        using var fixture = new BotFixture();
        string save = fixture.Write("world.whs", BotFixture.Save());
        await using var bot = T4BotTools.StartWorldRecovery("SynthPeer", true, "--test-bot", "--test-world-recovery",
            "--join-host125", save, "--world-time", "28800", "--port", Port, "--name", "t4-recovery-host", "--duration", "22");
        await WaitForAsync(() => Clients.DamageAuthority?.Name == "t4-recovery-host", "Bot-Host did not acquire relay authority", bot);

        async Task<(byte Source, uint Seed, uint Key, string Epoch)> Identity(Peer peer)
        {
            uint seed = 0, key = 0;
            byte? authority = null;
            string? epoch = null;
            long since = Stopwatch.GetTimestamp();
            while (seed == 0 || key == 0 || epoch is null)
            {
                var remaining = Wait - Stopwatch.GetElapsedTime(since);
                Assert.True(remaining > TimeSpan.Zero, "The synthetic authority did not announce its complete recovery identity");
                var (type, payload) = await peer.ReadPacketAsync(remaining);
                if (type is not (Protocol.W203Down or Protocol.JoinStatusDown) || payload.Length < 2 || payload[1] != peer.Id) continue;
                var (from, value, body) = ReadJoin(payload);
                if (type == Protocol.W203Down)
                {
                    if (LootMsg.TryDecode(body, out var msg) && msg.Kind == Protocol.W203Epoch &&
                        msg.Text.StartsWith("v1|1|1|tick|r1|", StringComparison.Ordinal))
                    {
                        Assert.True(authority is null || authority == from);
                        authority = from;
                        epoch = msg.Text;
                    }
                    continue;
                }
                if (!JoinStatusCodec.TryDecode(body, out byte state, out _, out ushort flags)) continue;
                if (state == Protocol.JoinStateSession && (flags & Protocol.SessionSeedKnown) != 0) seed = value;
                else if (state == Protocol.JoinStateHostKey) key = value;
                else continue;
                Assert.True(authority is null || authority == from);
                authority = from;
            }
            string[] parts = epoch.Split('|');
            Assert.True(Guid.TryParseExact(parts[5], "N", out var nonce) && nonce != Guid.Empty);
            Assert.Equal("1", parts[6]);
            return (authority!.Value, seed, key, epoch);
        }

        (byte Source, uint Seed, uint Key, string Epoch) first;
        await using (var peer = await Peer.ConnectAsync(relay.TcpPort, "t4-recovery-joiner"))
            first = await Identity(peer);
        await WaitForAsync(() => Clients.ReadyClientCount == 1, "Relay did not retire the cut Joiner connection");
        await using var replacement = await Peer.ConnectAsync(relay.TcpPort, "t4-recovery-joiner");
        Assert.Equal(first, await Identity(replacement));
    }

    private static byte[] Pickup(Guid item, uint token) => new LootMsg(Protocol.LootAskItemTake, token, $"{item:D} 1 2 3 0")
        .BuildUp(Protocol.LootAskUp, Protocol.JoinTargetHost);

    private static async Task ExpectPickupAsync(Peer joiner, byte host, Guid item, uint token, string expected)
    {
        await joiner.SendRawAsync(Pickup(item, token));
        while (true)
        {
            var (source, _, body) = ReadJoin(await joiner.ReadUntilAsync(Protocol.LootHostDown, Wait));
            Assert.Equal(host, source);
            Assert.True(LootMsg.TryDecode(body, out var result));
            if (result.Kind != Protocol.LootHostItemResult) continue;
            Assert.Equal(token, result.Tok);
            Assert.StartsWith(expected + " ", result.Text);
            return;
        }
    }

    private static async Task<byte> ResumeBotJoinerAsync(Peer host, T4BotTools bot)
    {
        byte[] request;
        try { request = await host.ReadUntilAsync(Protocol.JoinRequestDown, Wait); }
        catch (OperationCanceledException) when (bot.HasExited)
        {
            throw await BotFailureAsync(bot, "Bot-Joiner exited before requesting the test world");
        }
        var (botId, join, _) = ReadJoin(request);
        byte[] save = BotFixture.Save();
        var sender = new WorldSender(save, join, botId, 1, Convert.FromHexString(WhsSave.Verify(save).Md5));
        await host.SendRawAsync(new LootMsg(Protocol.W203Epoch, 0, Wo206Rules.EpochText(World, join, "tick"))
            .BuildUp(Protocol.W203Up, botId));
        await host.SendRawAsync(PositionCodec.BuildPosition(10, 20, 30, 0, false, false, null, 300_000));
        await host.SendRawAsync(sender.BuildOfferPacket());
        foreach (byte[] chunk in sender.TakeSendable()) await host.SendRawAsync(chunk);
        var (readyPeer, readyJoin, readyBody) = ReadJoin(await host.ReadUntilAsync(Protocol.JoinerReadyDown, Wait));
        Assert.Equal((botId, join), (readyPeer, readyJoin));
        Assert.Equal(sender.Offer.WorldSavedSeq, BinaryPrimitives.ReadUInt32LittleEndian(readyBody));
        await host.SendRawAsync(JoinStatusCodec.Build(botId, join, Protocol.JoinStateResumed, Protocol.JoinReasonId("ready"), 0));
        return botId;
    }

    private static async Task<byte> LoadHostedWorldAsync(Peer joiner, BotFixture fixture, byte[] expectedSave, uint joinId,
        bool refusePreOfferPickups = false, Func<byte, Task<byte[]>>? beforeReady = null)
    {
        await joiner.SendRawAsync(WorldReceiver.BuildRequest(joinId, beforeReady == null ? (byte)0 : Protocol.JoinQuestVersion));
        byte[] body;
        byte? frozenSource = null;
        long since = Stopwatch.GetTimestamp();
        while (true)
        {
            TimeSpan left = Wait - Stopwatch.GetElapsedTime(since);
            Assert.True(left > TimeSpan.Zero, "The bot did not offer its world");
            var (type, payload) = await joiner.ReadPacketAsync(left);
            if (type == Protocol.WorldOfferDown) { body = payload; break; }
            if (type == Protocol.W164Down)
            {
                var (source, _, data) = ReadJoin(payload);
                if (LootMsg.TryDecode(data, out var clock) && clock.Kind == Protocol.W164Clock)
                {
                    Assert.True(HostCalendar.TryParse(clock.Text, Environment.TickCount64, 0, false, 0, out var frozen));
                    if (frozen.JoinId == joinId)
                    {
                        Assert.Equal(FrozenWorldMs, frozen.WorldMs);
                        Assert.Equal(0, frozen.Ratio1000);
                        frozenSource = source;
                    }
                }
            }
            if (refusePreOfferPickups && type == Protocol.LootHostDown
                && LootMsg.TryDecode(ReadJoin(payload).Body, out var result))
                Assert.False(result.Kind == Protocol.LootHostItemResult,
                    $"Replacement peer {joiner.Id} received pickup token {result.Tok} before its own world offer");
        }
        var (hostId, offerId, offerBody) = ReadJoin(body);
        Assert.Equal(joinId, offerId);
        Assert.True(frozenSource == hostId, "Host sent the save offer before its typed frozen calendar for this join");
        var offer = WorldOffer.TryDecode(offerBody, out string why);
        Assert.True(offer.HasValue, why);
        using var receiver = new WorldReceiver(fixture.Directory, joinId, hostId, offer.Value);
        for (int i = 0; i < offer.Value.ChunkCount; i++)
        {
            var (sender, chunkJoin, chunkBody) = ReadJoin(await joiner.ReadUntilAsync(Protocol.WorldChunkDown, Wait));
            Assert.Equal((hostId, joinId), (sender, chunkJoin));
            var chunk = receiver.Accept(BinaryPrimitives.ReadUInt32LittleEndian(chunkBody), chunkBody.AsSpan(4), out why);
            Assert.NotEqual(WorldReceiver.ChunkResult.Error, chunk);
            if (chunk is WorldReceiver.ChunkResult.AckDue or WorldReceiver.ChunkResult.Complete)
                await joiner.SendRawAsync(receiver.BuildAck());
        }
        var verified = receiver.Finish();
        Assert.True(verified.Ok, verified.Why);
        Assert.Equal(expectedSave, await File.ReadAllBytesAsync(receiver.FinalPath));
        await joiner.SendRawAsync(receiver.BuildDone());
        byte[] ready = beforeReady == null ? WorldReceiver.BuildReady(joinId, offer.Value.WorldSavedSeq)
            : Protocol.BuildJoinUp(Protocol.JoinerReadyUp, hostId, joinId, await beforeReady(hostId));
        await joiner.SendRawAsync(ready);
        await WaitForReadyAsync(joiner, hostId, joinId);
        return hostId;
    }

    private static async Task WaitForReadyAsync(Peer peer, byte host, uint join)
    {
        long since = Stopwatch.GetTimestamp();
        while (true)
        {
            TimeSpan left = Wait - Stopwatch.GetElapsedTime(since);
            Assert.True(left > TimeSpan.Zero, "The bot did not resume its scripted host world");
            var (source, id, body) = ReadJoin(await peer.ReadUntilAsync(Protocol.JoinStatusDown, left));
            if (source != host || id != join || !JoinStatusCodec.TryDecode(body, out byte state, out byte reason, out _)) continue;
            Assert.NotEqual(Protocol.JoinStateRefused, state);
            if (state != Protocol.JoinStateResumed) continue;
            Assert.Equal(Protocol.JoinReasonId("ready"), reason);
            return;
        }
    }

    private static (byte Source, uint Join, byte[] Body) ReadJoin(byte[] payload)
    {
        Assert.True(Protocol.TrySplitJoinDown(payload, out byte source, out _, out uint join, out var body));
        return (source, join, body.ToArray());
    }

    private static async Task WaitForAsync(Func<bool> condition, string reason, T4BotTools? bot = null)
    {
        long since = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (bot?.HasExited == true) throw await BotFailureAsync(bot, reason);
            Assert.True(Stopwatch.GetElapsedTime(since) < Wait, reason);
            await Task.Delay(15);
        }
    }

    private static async Task<Xunit.Sdk.XunitException> BotFailureAsync(T4BotTools bot, string reason)
    {
        var (exitCode, output) = await bot.WaitAsync();
        return new Xunit.Sdk.XunitException($"{reason} (exit {exitCode}).\n{output}");
    }

    private sealed class BotFixture : IDisposable
    {
        public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("kcdmp-t4-").FullName;

        public string Write(string name, string text) => Write(name, System.Text.Encoding.UTF8.GetBytes(text));

        public string Write(string name, byte[] bytes)
        {
            string path = Path.Combine(Directory, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public static byte[] Save()
        {
            // Only a synthetic container, with the identity fields the shipped verifier reads.
            byte[] name = [.. "player_henry\0"u8, 0x77, 0x77, 0, 0, 0, 0, 0, 0];
            var henry = Tlv(0x115E, [.. Guid.Parse(WhsSave.HenrySoul).ToByteArray(), .. new byte[16], .. Tlv(0x12F9, name)]);
            var souls = Tlv(0x01F8, Tlv(0x7308, Tlv(0x3529, Tlv(0x1161, henry))));
            var body = Tlv(0x01F4, [.. Tlv(0x01FB, [0xD1, 0xB0, 0, 0]), .. souls]);
            var file = WhsSave.Deflate("<SaveGame LevelName=\"synthetic\"/>"u8.ToArray(), [23, 0, 0, 0, .. body], new byte[44]);
            Assert.True(WhsSave.Verify(file).Ok);
            Assert.True(WhsSave.PlayerOf(WhsSave.Inflate(file).Raw).IsHenry);
            return file;
        }

        private static byte[] Tlv(ushort tag, byte[] payload)
        {
            var bytes = new byte[6 + payload.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, tag);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(2), (uint)payload.Length);
            payload.CopyTo(bytes, 6);
            return bytes;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, true);
    }
}
