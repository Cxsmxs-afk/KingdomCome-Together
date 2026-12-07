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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Fresh_multipart_checkpoint_corrects_guest_drift(bool knownPort, bool decreasing)
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckFreshCheckpointAsync(knownPort, decreasing);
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

    [Fact]
    public async Task Ordered_checkpoint_sender_binds_capture_to_host_stream_and_reload()
    {
        await using var f = await Fixture.OpenAsync(hostMemory: true);
        await f.CheckHostCaptureAsync();
    }

    [Fact]
    public async Task Ordered_checkpoint_reader_refuses_mixed_parts_legacy_and_foreign_world()
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckWireBoundariesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordered_checkpoint_reload_revokes_a_dispatched_write(bool knownPort)
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckInflightAsync(false, knownPort, reload: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordered_checkpoint_pipe_drop_revokes_a_dispatched_write(bool knownPort)
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckInflightAsync(false, knownPort, dropPipe: true);
    }

    [Fact]
    public async Task Ordered_checkpoint_timeout_closes_admission_to_an_uncertain_write()
    {
        var uncertain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var load = new CancellationTokenSource();
        using var pipe = new CancellationTokenSource();
        using var relay = new CancellationTokenSource();
        await using var lease = new QuestWriteLease(load.Token, pipe.Token, relay.Token, () => uncertain.TrySetResult());
        string prefix = "KCT.Q1." + Convert.ToHexString(lease.Id);
        using var acquired = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var engine = Task.Run(() =>
        {
            using var gate = Mutex.OpenExisting(prefix + ".gate");
            gate.WaitOne();
            try { acquired.Set(); finish.Wait(TimeSpan.FromSeconds(15)); }
            finally { gate.ReleaseMutex(); }
        });
        try
        {
            Assert.True(acquired.Wait(TimeSpan.FromSeconds(5)));
            await Task.WhenAll(Task.Run(load.Cancel), Task.Run(pipe.Cancel), Task.Run(relay.Cancel))
                .WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(uncertain.Task.IsCompleted);
            await uncertain.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(Mutex.TryOpenExisting(prefix + ".permit", out var permit));
            permit?.Dispose();
        }
        finally { finish.Set(); await engine; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordered_checkpoint_reader_remains_live_during_native_commit(bool timeout)
    {
        await using var f = await Fixture.OpenAsync(joiner: true);
        await f.CheckCommitFenceAsync(timeout);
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

        private Fixture(ReplayRelay relay, ReplayPeer host, ReplayPeer guest, bool joiner, bool hostMemory)
        {
            _relay = relay;
            _host = host;
            _guest = guest;
            string name = $"kct-quest-{Guid.NewGuid():N}";
            _native = joiner || hostMemory ? null : new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _combat = _native is null ? new(name) { QuestTestTransport = async body =>
            {
                if (_beforeNative is { } hook) await hook(body[0]);
                return NativeReply(0x23, 1, body)[3..];
            } } : new(name);
            SetWhere("World");
            Set("_combatRoleApplied", true);
            Set("_isDamageAuthority", !joiner);
            Set("_joinedWorld", joiner);
            if (joiner) { Set("_hostModeKnown", true); Set("_hostSharedWorld", true); Set("_hostModeFrom", host.Id); }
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
            _pipe = _native is null ? Task.CompletedTask : ServeNativeAsync();
            _worker = (Task)Call("Wo137WorkLoopAsync", _work.Reader, _stop.Token);
            _receiver = (Task)Call("ReceiveLoopAsync", wire, _stop.Token);
        }

        public static async Task<Fixture> OpenAsync(bool joiner = false, bool hostMemory = false)
        {
            var relay = await ReplayRelay.StartAsync();
            ReplayPeer? host = null, guest = null;
            Fixture? fixture = null;
            try
            {
                host = await ReplayPeer.ConnectAsync(relay.Port, "QuestHost");
                guest = await ReplayPeer.ConnectAsync(relay.Port, "QuestGuest");
                await host.DrainAsync();
                fixture = new Fixture(relay, host, guest, joiner, hostMemory);
                if (fixture._native is not null)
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

        public async Task CheckInflightAsync(bool duringRead, bool knownPort, bool reload = false, bool dropPipe = false)
        {
            Compete = false;
            Call("Wo147LearnPortValue", State, knownPort ? "SetPrevious" : "", 1, "int");
            Volatile.Write(ref _vital, 2);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _beforeNative = async op =>
            {
                if (op != (duringRead ? 3 : knownPort ? 11 : 12)) return;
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
            if (dropPipe) await _combat.DisposeAsync();
            else if (reload)
            {
                uint world = Epochs.World + 1;
                var epoch = new LootMsg(Protocol.W203Epoch, 7, Wo206Rules.EpochText(world, Epochs.Join, "load"));
                await _host.SendAsync(epoch.BuildUp(Protocol.W203Up, _guest.Id), _stop.Token);
                while (Epochs.World != world) await Task.Delay(1, _stop.Token);
            }
            else
            {
                await SendHostAsync(Protocol.QuestHostChange, Wo137Rules.ChangeText(step));
                while ((uint)Get("_w137LastHostSeq") != 12) await Task.Delay(1, _stop.Token);
            }
            release.SetResult();
            await correction;
            Console.WriteLine($"{DateTime.UtcNow:O} in-flight read={duringRead} knownPort={knownPort} final={Vital} writes={Pulses}");
            Assert.Equal((2, 0), (Vital, Pulses));
        }

        private Action? _atCommit;

        public async Task CheckCommitFenceAsync(bool timeout)
        {
            Compete = false;
            Volatile.Write(ref _vital, 2);
            Call("Wo147LearnPortValue", State, "SetPrevious", 1, "int");
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _atCommit = () => { entered.TrySetResult(); release.Wait(_stop.Token); };
            await SendHostAsync(Protocol.QuestHostCheckpoint, Wo137Rules.CheckpointTexts([new(State, 1, "")]).Single());
            var queue = (QuestApplyQueue)Get("_w137Queue");
            while (queue.Count == 0) await Task.Delay(1, _stop.Token);
            Assert.True(queue.TryPeek(out var correction));
            var old = Task.Run(() => (Task)Call("Wo137ApplyOneAsync", correction, false));
            try
            {
                await entered.Task.WaitAsync(_stop.Token);
                var step = new QuestChange(12, QuestChange.FNotify, 1, 2, "SetNext", "int", State, 26) { WorldEpoch = Epochs.World };
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await SendHostAsync(Protocol.QuestHostChange, Wo137Rules.ChangeText(step));
                await _host.SendAsync(PositionCodec.BuildPosition(8, 9, 10, 0, false, false, null, 101), _stop.Token);
                var positions = (IDictionary)Get("_w147PeerPos");
                while (!positions.Contains(_host.Id) && watch.ElapsedMilliseconds < 1000) await Task.Delay(1);
                Assert.True(positions.Contains(_host.Id), "movement behind quest commit exceeded 1 s");
                ((IDictionary)Get("_pingsSent"))[123L] = System.Diagnostics.Stopwatch.GetTimestamp();
                await _guest.SendAsync(ReplayPeer.Frame(Protocol.Ping, BitConverter.GetBytes(123L)), _stop.Token);
                while ((long)Get("_w202PingsAtRead") == 0 && watch.ElapsedMilliseconds < 1000) await Task.Delay(1);
                Assert.True((long)Get("_w202PingsAtRead") > 0, "pong behind quest commit exceeded 1 s");
                Console.WriteLine($"quest commit held: movement and pong read after {watch.ElapsedMilliseconds} ms");
                var result = await (Task<Wo208Rules.QuestStep>)Call("Wo137ApplyOneAsync", step, false);
                Assert.Equal(Wo208Rules.QuestStep.NodeWaits, result);
                Assert.Equal(0, Pulses);
                if (timeout)
                {
                    while (!(bool)Call("QuestRelayFailed", _guest.Wire)) await Task.Delay(5, _stop.Token);
                    Assert.False((bool)Call("QuestRelayFailed", _host.Wire));
                    await _host.BarrierAsync(_stop.Token);
                    Assert.False(_guest.Wire.CanRead);
                }
                release.Set();
                await old;
                while ((bool)Call("QuestPathBusy", State)) await Task.Delay(1, _stop.Token);
                await (Task)Call("Wo137ApplyOneAsync", step, false);
                Assert.Equal(timeout ? (1, 1) : (2, 2), (Vital, Pulses));
            }
            finally { release.Set(); await old; }
        }

        public async Task CheckFreshCheckpointAsync(bool knownPort, bool decreasing)
        {
            Compete = false;
            int target = decreasing ? 1 : 2;
            Volatile.Write(ref _vital, decreasing ? 2 : 1);
            string port = decreasing ? "SetPrevious" : "SetNext";
            Call("Wo147LearnPortValue", State, knownPort ? port : "", target, "int");
            var parts = Wo137Rules.CheckpointTexts([new(Dialogue, 1, ""), new(State, target, "")], 64);
            Assert.Equal(2, parts.Count);
            foreach (var part in parts.AsEnumerable().Reverse()) await SendHostAsync(Protocol.QuestHostCheckpoint, part);
            if (knownPort)
            {
                var queue = (QuestApplyQueue)Get("_w137Queue");
                while (queue.Count == 0) await Task.Delay(1, _stop.Token);
                Assert.True(queue.TryPeek(out var correction));
                await (Task)Call("Wo137ApplyOneAsync", correction, false);
                Assert.True(queue.Remove(correction));
            }
            while (!(bool)Get("_w151CpComplete"))
            {
                await (Task)Call("Wo151ProcessStashedPartsAsync");
                await Task.Delay(1, _stop.Token);
            }
            await (Task)Call("W164QuestFixAllAsync", "before-talk", 0d);
            Assert.Equal((target, 1), (Vital, Pulses));
        }

        public async Task CheckHostCaptureAsync()
        {
            ((PeerSet)Get("_peers")).Connected(_guest.Id, "QuestGuest");
            Call("ObserveQuestChanges", _work);
            var change = new QuestChange(10, QuestChange.FNotify, 2, 1, "SetPrevious", "int", State, 26);
            _combat.OnQuestChange!(change);
            var first = await ReadQuestReplyAsync(Protocol.QuestHostChange);
            Assert.True(Wo137Rules.TrySplitQuestOrder(first.Text, out uint world, out Guid series, out _));
            Assert.Equal(Epochs.World, world);

            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _beforeNative = async op =>
            {
                if (op != 3) return;
                reached.TrySetResult();
                await release.Task.WaitAsync(_stop.Token);
            };
            await SendAsync(Protocol.QuestAskResync, 0, "joined");
            await reached.Task.WaitAsync(_stop.Token);
            // Equal value after another observation: the async read cannot certify this cut.
            _combat.OnQuestChange(change with { Seq = 11 });
            release.SetResult();
            var second = await ReadQuestReplyAsync(Protocol.QuestHostChange);
            Assert.True(second.Tok > first.Tok + 1);
            await SendAsync(Protocol.QuestAskResync, 0, "joined");
            var snapshot = await ReadQuestReplyAsync(Protocol.QuestHostCheckpoint);
            Assert.True(Wo137Rules.TrySplitQuestOrder(snapshot.Text, out uint capturedWorld, out Guid snapshotSeries, out string body));
            Assert.Equal((world, series), (capturedWorld, snapshotSeries));
            Assert.True(snapshot.Tok > second.Tok);
            Assert.True(Wo137Rules.TryParseCheckpointText(body, out _, out _, out var rows));
            Assert.Equal(State, Assert.Single(rows).Path);

            Set("_questSerial", uint.MaxValue - 1);
            await SendAsync(Protocol.QuestAskResync, 0, "joined");
            Assert.Equal(uint.MaxValue, (await ReadQuestReplyAsync(Protocol.QuestHostCheckpoint)).Tok);
            await SendAsync(Protocol.QuestAskResync, 0, "joined");
            // A subsequent delta fences the exhausted checkpoint worker on the same queue.
            while (!((System.Collections.Concurrent.ConcurrentDictionary<string, long>)Get("_w137VetoCounts")).ContainsKey("checkpoint-scope"))
                await Task.Delay(1, _stop.Token);
            _combat.OnQuestChange(change with { Seq = 12 });
            Assert.Equal(0u, (await ReadQuestReplyAsync(Protocol.QuestHostChange)).Tok);
            Reload();
            await SendAsync(Protocol.QuestAskResync, 0, "reloaded");
            var fresh = await ReadQuestReplyAsync(Protocol.QuestHostCheckpoint);
            Assert.Equal(1u, fresh.Tok);
            Assert.True(Wo137Rules.TrySplitQuestOrder(fresh.Text, out capturedWorld, out snapshotSeries, out _));
            Assert.NotEqual(world, capturedWorld);
            Assert.NotEqual(series, snapshotSeries);
        }

        public async Task CheckWireBoundariesAsync()
        {
            const byte cp = Protocol.QuestHostCheckpoint;
            string first = $"1 2 1:-:{State}", last = $"2 2 1:-:{Dialogue}";
            string prefix = Wo137Rules.QuestOrderPrefix(Epochs.World, _series);
            await Frame(0, prefix + first);
            await Frame(41, first);
            await Frame(41, Wo137Rules.QuestOrderPrefix(Epochs.World + 1, _series) + first);
            await Fence(9);
            Assert.Equal(0L, (long)Get("_w137Checkpoints"));
            Assert.Equal(0u, (uint)Get("_questSnapshot"));
            await Frame(40, prefix + first);
            await Frame(41, prefix + last);
            await Frame(40, prefix + last);
            await Frame(41, prefix + last);
            await Fence(10);
            Assert.False((bool)Get("_w151CpComplete"));
            Assert.Single((HashSet<int>)Get("_w151CpDone"));
            await Frame(41, prefix + first);
            await Fence(11);
            Assert.True((bool)Get("_w151CpComplete"));
            Assert.Equal(2, ((HashSet<int>)Get("_w151CpDone")).Count);
            await Frame(42, Wo137Rules.QuestOrderPrefix(Epochs.World, Guid.NewGuid()) + first);
            while ((uint)Get("_questFloor") != uint.MaxValue) await Task.Delay(1, _stop.Token);
            Assert.Equal(uint.MaxValue, (uint)Get("_questFloor"));

            ValueTask Frame(uint serial, string text) =>
                _host.SendAsync(new LootMsg(cp, serial, text).BuildUp(Protocol.QuestHostUp, _guest.Id), _stop.Token);

            async Task Fence(uint seq)
            {
                var delta = new QuestChange(seq, QuestChange.FNotify, 1, 1, "SetNext", "int", Dialogue, 26);
                await SendHostAsync(Protocol.QuestHostChange, Wo137Rules.ChangeText(delta));
                while ((uint)Get("_w137LastHostSeq") != seq) await Task.Delay(1, _stop.Token);
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _work.Writer.WriteAsync(() => { done.SetResult(); return Task.CompletedTask; });
                await done.Task.WaitAsync(_stop.Token);
                ((QuestApplyQueue)Get("_w137Queue")).Reset();
                await (Task)Call("Wo151ProcessStashedPartsAsync");
            }
        }

        private readonly Guid _series = Guid.NewGuid();

        private ValueTask SendHostAsync(byte kind, string text) =>
            _host.SendAsync(new LootMsg(kind, kind == Protocol.QuestHostChange ? 12u : 11u, Wo137Rules.QuestOrderPrefix(Epochs.World, _series) + text).BuildUp(Protocol.QuestHostUp, _guest.Id), _stop.Token);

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
                Assert.Equal(1, body[1]);
                int pathLength = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2));
                string readPath = System.Text.Encoding.ASCII.GetString(body, 4, pathLength);
                Assert.True(readPath is State or Dialogue);
                BinaryPrimitives.WriteInt32LittleEndian(read.AsSpan(4), readPath == State ? Vital : 1);
                return ReplayPeer.Frame(0x9D, [1, sequence, op, 0, .. read]);
            }
            if (type == 0x23 && op is 2 or 9 or 10 or 11 or 12)
            {
                if (Compete) Volatile.Write(ref _vital, 3);
                int before = Vital;
                // Model the old unconditional engine pulse and the new
                // wire request's compare at dispatch. Native guard behavior
                // is exercised separately through wo137.cpp.
                bool checkpoint = op is 11 or 12;
                int end = body.Length - (checkpoint ? 16 : 0);
                bool stale = op is 10 or 11 && before != BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(end - 8));
                using var gate = checkpoint ? Open(".gate") : null;
                bool acquired = gate?.WaitOne(0) ?? false;
                using var permit = acquired ? Open(".permit") : null;
                if (checkpoint && permit is null) stale = true;
                Mutex? Open(string suffix) => Mutex.TryOpenExisting("KCT.Q1." + Convert.ToHexString(body.AsSpan(end)) + suffix, out var mutex) ? mutex : null;
                if (checkpoint && !stale) { permit!.Dispose(); _atCommit?.Invoke(); }
                if (!stale)
                {
                    Interlocked.Increment(ref _pulses);
                    int target = op is 9 or 12 ? BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(end - 4))
                        : System.Text.Encoding.ASCII.GetString(body).Contains("SetPrevious") ? 1 : 2;
                    Volatile.Write(ref _vital, target);
                }
                if (acquired) gate!.ReleaseMutex();
                byte[] applied = [(byte)(checkpoint && permit is null ? 13 : stale ? 12 : 0), 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 3, (byte)'i', (byte)'n', (byte)'t'];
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
