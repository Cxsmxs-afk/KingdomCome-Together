// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Collections;
using System.IO.Pipes;
using System.Reflection;
using System.Threading.Channels;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

public sealed class QuestMutationBoundaryTests
{
    private const string State = "Barbora.trosecko.auditQuest.State";
    private const string Dialogue = "Barbora.trosecko.auditQuest.Dialogue";

    [Fact]
    public async Task Competing_host_action_after_query_refuses_the_old_quest_request()
    {
        await using var f = await Fixture.OpenAsync();
        var ask = new QuestChange(1, QuestChange.FNotify, 1, 2, "SetNext", "int", State, 26);
        await f.SendAsync(Protocol.QuestAskRequest, 1, Wo137Rules.RequestText(ask));
        var reply = await f.ReadQuestReplyAsync(Protocol.QuestHostResult);
        Assert.True(Wo137Rules.TryParseResultText(reply.Text, out string verdict, out int value, out _, out _));
        Console.WriteLine($"QUEST-APPLY-RACE queried=1 competitor=3 final={f.Vital} pulses={f.Pulses} verdict={verdict} reported={value}");
        Assert.Equal(("refused", 3, 0, 3), (verdict, value, f.Pulses, f.Vital));

        f.Compete = false;
        await f.SendAsync(Protocol.QuestAskRequest, 2, Wo137Rules.RequestText(ask with { Old = 3 }));
        var fresh = await f.ReadQuestReplyAsync(Protocol.QuestHostResult);
        Assert.True(Wo137Rules.TryParseResultText(fresh.Text, out verdict, out value, out _, out _));
        Assert.Equal(("applied", 2, 1, 2), (verdict, value, f.Pulses, f.Vital));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Held_outport_mutates_only_the_world_it_waited_for(bool reload)
    {
        await using var f = await Fixture.OpenAsync();
        f.SetWhere("Loading");
        await f.SendAsync(Protocol.QuestAskOutPortReplay, 9, Wo200Rules.ReplayText(7, 1, "Out", Dialogue));
        await f.WaitForQueuedReplayAsync();
        Assert.Equal(0, f.Replays);
        if (reload) f.Reload();
        f.SetWhere("World");

        await f.FinishReplayQueueAsync();
        // A Pong from the guest's drain does not wait for the host's write.
        // In the live case, wait for the actual ACK before checking for extras.
        if (!reload)
        {
            var reply = await f.ReadQuestReplyAsync(Protocol.QuestHostReplayAck);
            Assert.Equal((9u, "7 ran 0 " + Dialogue), (reply.Tok, reply.Text));
        }
        var extraReplies = await f.DrainQuestRepliesAsync();
        Console.WriteLine($"QUEST-REPLAY-RELOAD reload={(reload ? 1 : 0)} replays={f.Replays} acks={extraReplies.Length + (reload ? 0 : 1)}");
        Assert.Equal(reload ? 0 : 1, f.Replays);
        Assert.Empty(extraReplies);
        Assert.Equal(0, f.QueuedReplays);

        await f.SendAsync(Protocol.QuestAskOutPortReplay, 10, Wo200Rules.ReplayText(8, 2, "Out", Dialogue));
        var fresh = await f.ReadQuestReplyAsync(Protocol.QuestHostReplayAck);
        Assert.Equal("8 ran 0 " + Dialogue, fresh.Text);
        Assert.Equal(reload ? 1 : 2, f.Replays);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Late_checkpoint_preserves_newer_host_step(bool stash, bool knownPort)
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckLateCheckpointAsync(stash, knownPort);
    }

    [Fact]
    public async Task Reload_discards_stashed_checkpoint()
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckLateCheckpointAsync(stash: true, knownPort: false, reload: true);
    }

    [Fact]
    public async Task Fresh_multipart_checkpoint_corrects_guest_drift()
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckFreshCheckpointAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task New_delta_invalidates_inflight_checkpoint(bool duringRead, bool knownPort)
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckInflightAsync(duringRead, knownPort);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(15));
        private readonly GameBridge _bridge = new(new ClientConfig());
        private readonly ReplayRelay _relay;
        private readonly ReplayPeer _host, _guest;
        private readonly NamedPipeServerStream? _native;
        private readonly CombatPipe _combat;
        private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>();
        private readonly TaskCompletionSource _nativeAccepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _receiver, _worker, _pipe;
        private Func<byte, Task>? _beforeNative;
        private int _vital = 1, _pulses, _replays;

        private Fixture(ReplayRelay relay, ReplayPeer host, ReplayPeer guest, bool joiner)
        {
            _relay = relay;
            _host = host;
            _guest = guest;
            string name = $"kct-quest-{Guid.NewGuid():N}";
            _native = joiner ? null : new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _combat = joiner ? new(name) { QuestTestTransport = async body =>
            {
                if (_beforeNative is { } hook) await hook(body[0]);
                return NativeReply(0x23, 1, body)[3..];
            } } : new(name);
            SetWhere("World");
            Set("_combatRoleApplied", true);
            Set("_isDamageAuthority", !joiner);
            Set("_joinedWorld", joiner);
            Set("_hostAuthority", true);
            Set("_sharedWorld", true);
            Set("_myGhostId", joiner ? _guest.Id : _host.Id);
            Set("_combat", _combat);
            Set("_w137Work", _work);
            var wire = joiner ? _guest.Wire : _host.Wire;
            Set("_wo122Stream", wire);
            Set("_wo122Ct", _stop.Token);
            Set("_t3StatsNextMs", long.MaxValue);
            // The destructive-policy branch has separate tests. This case
            // reaches the regular query, authorization and native mutation.
            Set("_w147QuestSafety", false);
            Epochs.EnsureHost();
            Epochs.NoteAck(_guest.Id, Epochs.World);
            _pipe = joiner ? Task.CompletedTask : ServeNativeAsync();
            _worker = (Task)Call("Wo137WorkLoopAsync", _work.Reader, _stop.Token);
            _receiver = (Task)Call("ReceiveLoopAsync", wire, _stop.Token);
        }

        public static async Task<Fixture> OpenAsync(bool joiner = false)
        {
            var relay = await ReplayRelay.StartAsync();
            ReplayPeer? host = null, guest = null;
            Fixture? fixture = null;
            try
            {
                host = await ReplayPeer.ConnectAsync(relay.Port, "QuestHost");
                guest = await ReplayPeer.ConnectAsync(relay.Port, "QuestGuest");
                await host.DrainAsync();
                fixture = new Fixture(relay, host, guest, joiner);
                if (!joiner)
                {
                    Assert.True(await fixture._combat.EnsureConnectedAsync(fixture._stop.Token));
                    await fixture._nativeAccepted.Task.WaitAsync(fixture._stop.Token);
                }
                return fixture;
            }
            catch
            {
                if (fixture is not null) await fixture.DisposeAsync();
                else
                {
                    if (guest is not null) await guest.DisposeAsync();
                    if (host is not null) await host.DisposeAsync();
                    await relay.DisposeAsync();
                }
                throw;
            }
        }

        public async Task CheckLateCheckpointAsync(bool stash, bool knownPort, bool reload = false)
        {
            Compete = false;
            Call("Wo147LearnPortValue", State, knownPort ? "SetPrevious" : "", 1, "int");
            var step = new QuestChange(12, QuestChange.FNotify | QuestChange.FOldOk | QuestChange.FNewOk,
                1, 2, "SetNext", "int", State, 26);
            var checkpoint = Wo137Rules.CheckpointTexts([new(State, 1, "")]).Single();
            await SendHostAsync(Protocol.QuestHostChange, Wo137Rules.ChangeText(step));
            var queue = (QuestApplyQueue)Get("_w137Queue");
            while (!queue.TryPeek(out _)) await Task.Delay(1, _stop.Token);
            if (!stash) await DrainAsync();
            await SendHostAsync(Protocol.QuestHostCheckpoint, checkpoint);
            if (stash)
            {
                while ((long)Get("_w151StashedParts") == 0) await Task.Delay(1, _stop.Token);
                await DrainAsync();
                if (reload) Epochs.LearnWorld(Epochs.World + 1, Epochs.Join);
                await (Task)Call("Wo151ProcessStashedPartsAsync");
            }
            else
            {
                while ((long)Get("_w137Checkpoints") == 0) await Task.Delay(1, _stop.Token);
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _work.Writer.WriteAsync(() => { done.SetResult(); return Task.CompletedTask; });
                await done.Task.WaitAsync(_stop.Token);
            }
            Assert.Equal(2, Vital);
            await DrainAsync();
            await (Task)Call("W164QuestFixAllAsync", "before-talk", 0d);
            Console.WriteLine($"{DateTime.UtcNow:O} late checkpoint stash={stash} knownPort={knownPort} final={Vital} writes={Pulses}");
            Assert.Equal((2, 1), (Vital, Pulses));

            async Task DrainAsync()
            {
                while (queue.TryPeek(out var c))
                {
                    await (Task)Call("Wo137ApplyOneAsync", c, false);
                    Assert.True(queue.Remove(c));
                }
            }
        }

        public async Task CheckInflightAsync(bool duringRead, bool knownPort)
        {
            Compete = false;
            Call("Wo147LearnPortValue", State, knownPort ? "SetPrevious" : "", 1, "int");
            Volatile.Write(ref _vital, 2);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _beforeNative = async op =>
            {
                if (op != (duringRead ? 3 : knownPort ? 2 : 9)) return;
                reached.TrySetResult();
                await release.Task.WaitAsync(_stop.Token);
            };
            var checkpoint = Wo137Rules.CheckpointTexts([new(State, 1, "")]).Single();
            await SendHostAsync(Protocol.QuestHostCheckpoint, checkpoint);
            var queue = (QuestApplyQueue)Get("_w137Queue");
            async Task FinishCorrectionAsync()
            {
                while ((long)Get("_w137Checkpoints") == 0) await Task.Delay(1, _stop.Token);
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _work.Writer.WriteAsync(() => { done.SetResult(); return Task.CompletedTask; });
                await done.Task.WaitAsync(_stop.Token);
                if (knownPort && queue.TryPeek(out var c) && c.Seq == 0)
                    await (Task)Call("Wo137ApplyOneAsync", c, false);
                if (!knownPort) await (Task)Call("W164QuestFixAllAsync", "before-talk", 0d);
            }
            var correction = FinishCorrectionAsync();
            await reached.Task.WaitAsync(_stop.Token);
            var step = new QuestChange(12, QuestChange.FNotify, 1, 2, "SetNext", "int", State, 26);
            await SendHostAsync(Protocol.QuestHostChange, Wo137Rules.ChangeText(step));
            while ((uint)Get("_w137LastHostSeq") != 12) await Task.Delay(1, _stop.Token);
            release.SetResult();
            await correction;
            Console.WriteLine($"{DateTime.UtcNow:O} in-flight read={duringRead} knownPort={knownPort} final={Vital} writes={Pulses}");
            Assert.Equal((2, 0), (Vital, Pulses));
        }

        public async Task CheckFreshCheckpointAsync()
        {
            Compete = false;
            Call("Wo147LearnPortValue", State, "", 2, "int");
            var parts = Wo137Rules.CheckpointTexts([new(Dialogue, 1, ""), new(State, 2, "")], 64);
            Assert.Equal(2, parts.Count);
            foreach (var part in parts) await SendHostAsync(Protocol.QuestHostCheckpoint, part);
            while (!(bool)Get("_w151CpComplete")) await Task.Delay(1, _stop.Token);
            await (Task)Call("W164QuestFixAllAsync", "before-talk", 0d);
            Assert.Equal((2, 1), (Vital, Pulses));
        }

        private ValueTask SendHostAsync(byte kind, string text) =>
            _host.SendAsync(new LootMsg(kind, 0, text).BuildUp(Protocol.QuestHostUp, _guest.Id), _stop.Token);

        public int Vital => Volatile.Read(ref _vital);
        public int Pulses => Volatile.Read(ref _pulses);
        public int Replays => Volatile.Read(ref _replays);
        public bool Compete { get; set; } = true;
        public int QueuedReplays => ((ICollection)Get("_w200HostQueue")).Count;
        private Wo206Epochs Epochs => (Wo206Epochs)Get("_w206");

        public void SetWhere(string place) => Set("_where", Enum.Parse(Field("_where").FieldType, place));
        public void Reload()
        {
            Call("Wo206HostWorldLoad", "fixture-reload");
            Epochs.NoteAck(_guest.Id, Epochs.World);
        }

        private bool ReplayQueueBusy => (int)Get("_w200HostBusy") != 0;

        public async Task FinishReplayQueueAsync()
        {
            // The Reader can already own this tick. Wait for that worker
            // as well, including the old-world case that sends no reply.
            while (true)
            {
                await (Task)Call("Wo200HostQueueTickAsync");
                if (QueuedReplays == 0 && !ReplayQueueBusy) return;
                await Task.Delay(1, _stop.Token);
            }
        }

        public async Task WaitForQueuedReplayAsync()
        {
            while (QueuedReplays == 0 || ReplayQueueBusy)
                await Task.Delay(1, _stop.Token);
        }

        public ValueTask SendAsync(byte kind, uint token, string text) =>
            _guest.SendAsync(new LootMsg(kind, token, text).BuildUp(Protocol.QuestAskUp, _host.Id), _stop.Token);

        public async Task<LootMsg> ReadQuestReplyAsync(byte kind)
        {
            var payload = await _guest.ReadUntilAsync(Protocol.QuestHostDown, _stop.Token);
            var msg = DecodeReply(payload);
            Assert.Equal(kind, msg.Kind);
            return msg;
        }

        private LootMsg DecodeReply(byte[] payload)
        {
            Assert.True(Protocol.TrySplitJoinDown(payload, out var source, out _, out _, out var body));
            Assert.Equal(_host.Id, source);
            Assert.True(LootMsg.TryDecode(body.ToArray(), out var msg));
            return msg;
        }

        public async Task<LootMsg[]> DrainQuestRepliesAsync()
        {
            var replies = new List<LootMsg>();
            foreach (var packet in await _guest.DrainAsync(_stop.Token))
            {
                if (packet.Type != Protocol.QuestHostDown) continue;
                replies.Add(DecodeReply(packet.Payload));
            }
            return [.. replies];
        }

        private async Task ServeNativeAsync()
        {
            var ct = _stop.Token;
            try
            {
                await _native!.WaitForConnectionAsync(ct);
                _nativeAccepted.SetResult();
                byte seq = 0;
                var header = new byte[3];
                while (await _native.ReadAtLeastAsync(header, header.Length, false, ct) == header.Length)
                {
                    var body = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1))];
                    await _native.ReadExactlyAsync(body, ct);
                    var reply = NativeReply(header[0], ++seq, body);
                    await _native.WriteAsync(reply, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private byte[] NativeReply(byte type, byte sequence, byte[] body)
        {
            byte op = body[0];
            if (type == 0x23 && op == 3)
            {
                byte[] read = [1, 1, 0, 1, 0, 0, 0, 0];
                BinaryPrimitives.WriteInt32LittleEndian(read.AsSpan(4), Vital);
                return ReplayPeer.Frame(0x9D, [1, sequence, op, 0, .. read]);
            }
            if (type == 0x23 && op is 2 or 9 or 10)
            {
                if (Compete) Volatile.Write(ref _vital, 3);
                int before = Vital;
                // Model the old unconditional engine pulse and the new
                // wire request's compare at dispatch. Native guard behavior
                // is exercised separately through wo137.cpp.
                bool stale = op == 10 && before != BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(body.Length - 8));
                if (!stale)
                {
                    Interlocked.Increment(ref _pulses);
                    int target = op == 9 ? BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(body.Length - 4))
                        : System.Text.Encoding.ASCII.GetString(body).Contains("SetPrevious") ? 1 : 2;
                    Volatile.Write(ref _vital, target);
                }
                byte[] applied = [(byte)(stale ? 12 : 0), 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 3, (byte)'i', (byte)'n', (byte)'t'];
                BinaryPrimitives.WriteInt32LittleEndian(applied.AsSpan(2), before);
                BinaryPrimitives.WriteInt32LittleEndian(applied.AsSpan(7), Vital);
                return ReplayPeer.Frame(0x9D, [1, sequence, op, 0, .. applied]);
            }
            Assert.Equal((0x2B, (int)Protocol.Wo200OpReplay), ((int)type, (int)op));
            Interlocked.Increment(ref _replays);
            return ReplayPeer.Frame(0xAC, [1, sequence, op, 0, 1, 0]);
        }

        private static FieldInfo Field(string name) => typeof(GameBridge).GetField(name, Private)!;
        private void Set(string name, object value) => Field(name).SetValue(_bridge, value);
        private object Get(string name) => Field(name).GetValue(_bridge)!;
        private object Call(string name, params object[] args) =>
            typeof(GameBridge).GetMethod(name, Private)!.Invoke(_bridge, args)!;

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _work.Writer.TryComplete();
            await _combat.DisposeAsync();
            try { await Task.WhenAll(_receiver, _worker, _pipe); }
            finally
            {
                await _host.DisposeAsync();
                await _guest.DisposeAsync();
                await _relay.DisposeAsync();
                if (_native is not null) await _native.DisposeAsync();
                _stop.Dispose();
            }
        }
    }
}
