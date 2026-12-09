// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Buffers.Binary;
using System.Reflection;

namespace KcdMp.Client.Tests;

[Collection("Join calendar resources")]
public sealed class JoinCalendarTestEngineTests
{
    [Theory]
    [InlineData(WorldLoadPhase.Reconstruct, 0, 1, true, true, 0)]
    [InlineData(WorldLoadPhase.Play, 0, 1, true, true, 20)]
    [InlineData(WorldLoadPhase.Reconstruct, 1, 1, true, true, 20)]
    [InlineData(WorldLoadPhase.Reconstruct, 0, 2, true, true, 20)]
    [InlineData(WorldLoadPhase.Reconstruct, 0, 0, true, true, 20)]
    [InlineData(WorldLoadPhase.Reconstruct, 0, 1, false, true, 1)]
    [InlineData(WorldLoadPhase.Reconstruct, 0, 1, true, false, 1)]
    public async Task JoinQuestScopeReply_checks_the_loaded_scope_and_both_ports(
        WorldLoadPhase phase, byte flags, ulong requested, bool apply, bool read, byte reason)
    {
        await using var pipe = new JoinCalendarTestPipe(startServer: false)
            { QuestApplyAvailable = apply, QuestReadAvailable = read };
        var load = new byte[17];
        load[0] = CombatPipe.LoadSequenceOp;
        load[1] = (byte)phase;
        load[2] = flags;
        BinaryPrimitives.WriteUInt64LittleEndian(load.AsSpan(5), 1);
        pipe.Reply(0x2B, 31, load);
        var request = new byte[9];
        request[0] = 15;
        BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(1), requested);
        var reply = pipe.Reply(0x23, 32, request);
        Assert.Equal(0x9D, reply.Type);
        Assert.Equal(new byte[] { (byte)(reason == 0 ? 1 : 0), 32, 15, reason }, reply.Body);
    }

    [Fact]
    public async Task Host_resume_does_not_signal_guest_post_load_completion()
    {
        var root = Directory.CreateTempSubdirectory("kct-join-drain-");
        try
        {
            await using var engine = new JoinCalendarTestEngine(Path.Combine(root.FullName, "game.log"), root.FullName, null, () => { });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var guestDone = engine.WaitForJoinedNotificationAsync(deadline.Token);
            await engine.Transport.ExecuteNowAsync("""KCD2MP_JoinResume("00000007", "ready")""");
            Assert.Equal("ready", await engine.Resumed.WaitAsync(deadline.Token));
            Assert.False(guestDone.IsCompleted);
            await engine.Transport.ExecuteNowAsync("""KCD2MP_Wo124Msg("Co-op: you are in your host's world.")""");
            await guestDone;
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Empty_join_journal_closes_only_for_the_captured_join_and_revision()
    {
        await using var pipe = new JoinCalendarTestPipe(startServer: false);
        byte[] Request(byte mode, uint join, uint revision)
        {
            var frame = new byte[10];
            frame[0] = 13;
            frame[1] = mode;
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(2), join);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(6), revision);
            var reply = pipe.Reply(0x23, 41, frame);
            Assert.Equal(0x9D, reply.Type);
            return reply.Body;
        }
        byte[] emptyCut = [1, 41, 13, 0, 0, 0, 0, 0];
        byte[] refused = [0, 41, 13, 3];
        Assert.Equal(emptyCut, Request(0, 7, 0));
        Assert.Equal(refused, Request(0, 8, 0));
        Assert.Equal(refused, Request(3, 8, 0));
        Assert.Equal(refused, Request(4, 7, 1));
        Assert.Equal(emptyCut, Request(1, 7, 0));
        Assert.Equal(emptyCut, Request(4, 7, 0));
        Assert.Equal(refused, Request(4, 7, 0));
        Assert.Equal(emptyCut, Request(0, 8, 0));
        Assert.Equal(new byte[] { 1, 41, 13, 0 }, Request(3, 8, 0));
    }

    [Fact]
    public async Task Quest_input_replies_to_the_request_token_and_releases_only_the_held_lease()
    {
        var root = Directory.CreateTempSubdirectory("kct-join-input-");
        try
        {
            await using var engine = new JoinCalendarTestEngine(Path.Combine(root.FullName, "game.log"), root.FullName, null, () => { });
            var replies = new List<string>();
            engine.Transport.GameEvent += (name, args) => { if (name == "wo124_reply") replies.Add(args); };
            const string lease = "00000001-0000000000000001", other = "00000001-0000000000000002";
            Task Ask(string token, string owner, string action) => engine.Transport.ExecuteNowAsync(
                $"KCD2MP_JoinQuestInput(\"{token}\", \"{owner}\", {action})");
            Task Release(string owner) => engine.Transport.ExecuteNowAsync($"KCD2MP_JoinQuestInput(nil, \"{owner}\", false, false)");
            const string acquire = "true, nil, \"1\", \"00000002\"";
            await Ask("00000001", lease, acquire);
            Assert.Equal(new[] { "00000001 refused" }, replies);
            Directory.CreateDirectory(Path.Combine(root.FullName, "playline0"));
            File.WriteAllBytes(Path.Combine(root.FullName, "playline0", "mpworld00000001.whs"), new byte[] { 1 });
            Task Load() => engine.Transport.ExecuteNowAsync("""KCD2MP_Wo124LoadGame(0,"mpworld00000001","join-command")""");
            await Load();
            await Ask("00000002", lease, acquire);
            await Ask("00000003", other, acquire);
            Task Waiting(string token, string owner) => engine.Transport.ExecuteNowAsync($"KCD2MP_JoinQuestWaiting(\"{token}\", \"{owner}\")");
            await Waiting("0000000a", other);
            Assert.Equal(0, engine.QuestWaitingDisplays);
            await Waiting("0000000b", lease);
            Assert.Equal(1, engine.QuestWaitingDisplays);
            await Release(other);
            await Ask("00000004", other, "\"verify\"");
            await Ask("00000005", lease, "\"verify\"");
            await Release(lease);
            await Ask("00000006", lease, "\"verify\"");
            await Ask("00000007", other, acquire);
            await Load();
            await Ask("00000008", other, "\"verify\"");
            Assert.Equal(new[] { "00000001 refused", "00000002 held", "00000003 refused", "0000000a shown", "0000000b shown", "00000004 refused",
                "00000005 held", "00000006 refused", "00000007 held", "00000008 refused" }, replies);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Http_dispatch_returns_while_the_engine_log_is_busy()
    {
        var root = Directory.CreateTempSubdirectory("kct-join-console-boundary-");
        try
        {
            // The deadlock watchdog owns this test's deadline. The HTTP timeout
            // would otherwise expire during the intentional hold.
            await using var engine = new JoinCalendarTestEngine(Path.Combine(root.FullName, "game.log"), root.FullName,
                null, () => { }, httpTimeoutMs: 15_000);
            var logGate = typeof(JoinCalendarTestEngine).GetField("_logGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
            var logLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deadline = TimeSpan.FromSeconds(5);
            using var releaseLog = new ManualResetEventSlim();
            Task log = Task.Run(() =>
            {
                lock (logGate)
                {
                    logLocked.SetResult();
                    releaseLog.Wait();
                }
            });
            Task<Task> handoff = Task.FromResult(Task.CompletedTask);
            try
            {
                await logLocked.Task.WaitAsync(deadline);
                handoff = Task.Factory.StartNew(
                    () => engine.Transport.ExecuteNowAsync("KCD2MP_W154Where(\"r12345678\")"),
                    CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
                try
                {
                    await handoff.WaitAsync(deadline);
                }
                catch (TimeoutException error)
                {
                    throw new TimeoutException("The HTTP handoff waited synchronously for the held log.", error);
                }
                Assert.Equal(0, engine.WhereQueries);
            }
            finally
            {
                releaseLog.Set();
                await log.WaitAsync(deadline);
                await handoff.Unwrap().WaitAsync(deadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            await handoff.Unwrap().WaitAsync(deadline);
            Assert.Equal(1, engine.WhereQueries);
        }
        finally { root.Delete(recursive: true); }
    }
}
