// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;

namespace KcdMp.Client.Tests;

public sealed class JoinCalendarTestPipeTests
{
    [Fact]
    public async Task Clock_trace_distinguishes_loaded_target_from_the_independent_calendar_reply()
    {
        var lines = new List<string>();
        await using var pipe = new JoinCalendarTestPipe(startServer: false) { ClockReplyTrace = lines.Add };
        byte[] request = new byte[18];
        request[0] = 10;
        request[1] = 2;
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(2), 12345);
        BinaryPrimitives.WriteDoubleLittleEndian(request.AsSpan(10), JoinCalendarTestPipe.HostRatio);
        pipe.Reply(0x26, 1, request);
        pipe.ObserveGameplayStarted();
        request[1] = 3;
        pipe.Reply(0x26, 2, request);
        pipe.Reply(0x26, 3, [9]);
        Assert.Contains("result=1 after_ms=12345", lines[1]);
        Assert.Contains($"world_ms={JoinCalendarTestPipe.HostWorldMs} ratio=15", lines[2]);
        pipe.ObserveMainMenu();
        pipe.Reply(0x26, 4, request);
        Assert.Contains("result=0 after_ms=0", lines[3]);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(3d)]
    public async Task Guest_snapshot_reads_applied_rate_only_until_latch_is_retired(double rate)
    {
        await using var pipe = new JoinCalendarTestPipe(startServer: false);
        byte[] request = new byte[18];
        request[0] = 10;
        BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(2), JoinCalendarTestPipe.HostWorldMs);
        BinaryPrimitives.WriteDoubleLittleEndian(request.AsSpan(10), rate);
        byte Follow(byte mode)
        {
            request[1] = mode;
            return pipe.Reply(0x26, 1, request).Body[4];
        }
        double ReadRate() => BinaryPrimitives.ReadDoubleLittleEndian(pipe.Reply(0x26, 2, [9]).Body.AsSpan(13));

        Assert.Equal(2, Follow(2));
        Assert.Equal(JoinCalendarTestPipe.HostRatio, ReadRate());
        pipe.ObserveGameplayStarted();
        Assert.Equal(1, Follow(3));
        Assert.Equal(rate, ReadRate());
        var load = new byte[17];
        load[0] = CombatPipe.LoadSequenceOp;
        load[1] = (byte)WorldLoadPhase.Reconstruct;
        BinaryPrimitives.WriteUInt64LittleEndian(load.AsSpan(5), 1);
        pipe.Reply(0x2B, 3, load);
        Assert.Equal(0, Follow(3));
        Assert.Equal(JoinCalendarTestPipe.HostRatio, ReadRate());

        Follow(2);
        pipe.ObserveGameplayStarted();
        Assert.Equal(rate, ReadRate());
        Follow(0);
        Assert.Equal(0, Follow(3));
        Assert.Equal(JoinCalendarTestPipe.HostRatio, ReadRate());

        Follow(2);
        pipe.ObserveGameplayStarted();
        pipe.ObserveMainMenu();
        pipe.ObserveGameplayStarted();
        Assert.Equal(0, Follow(3));
        Assert.Equal(JoinCalendarTestPipe.HostRatio, ReadRate());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Peer_close_during_a_pending_reply_is_only_graceful_after_shutdown_starts(bool shuttingDown)
    {
        var pipe = new JoinCalendarTestPipe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var beforeReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowReply = new ManualResetEventSlim();
        pipe.BeforeCalendarArm = () =>
        {
            beforeReply.TrySetResult();
            allowReply.Wait(timeout.Token);
        };

        IOException? liveFailure = null;
        try
        {
            var reply = pipe.Pipe.CalendarFollowAsync(2, JoinCalendarTestPipe.HostWorldMs, JoinCalendarTestPipe.HostRatio, timeout.Token);
            try
            {
                await beforeReply.Task.WaitAsync(timeout.Token);
                if (shuttingDown) pipe.BeginShutdown();
                await pipe.Pipe.DisposeAsync();
            }
            finally { allowReply.Set(); }
            Assert.Null(await reply);

            // Observe the actual write result before fixture disposal can cancel the server.
            if (shuttingDown)
                await pipe.Completion.WaitAsync(timeout.Token);
            else
                liveFailure = await Assert.ThrowsAsync<IOException>(() => pipe.Completion.WaitAsync(timeout.Token));
        }
        finally
        {
            if (liveFailure is null)
                await pipe.DisposeAsync();
            else
                Assert.Same(liveFailure, await Assert.ThrowsAsync<IOException>(() => pipe.DisposeAsync().AsTask()));
        }
    }
}
