using System.Text;

namespace KcdMp.Client.Tests;

public sealed class ReceiptDiscoveryTests
{
    [Theory]
    [InlineData("both", true, 3)]
    [InlineData("discovery-v1", false, 1)]
    [InlineData("replace-at-confirm", false, 3)]
    [InlineData("old-dll", false, 1)]
    [InlineData("dll-off", false, 1)]
    [InlineData("wrong-version", false, 2)]
    [InlineData("wrong-challenge", false, 2)]
    [InlineData("replace-before-ack", false, 2)]
    [InlineData("replace-after-offer", false, 1)]
    public async Task Stream_bound_status_exchange(string mode, bool expected, int count)
    {
        bool current = true;
        int calls = 0;
        Task<byte[]?> Exchange(byte[] request, CancellationToken ct)
        {
            calls++;
            Assert.Equal(144, request[0]);
            if (request.Length == 1)
            {
                if (mode == "replace-after-offer") current = false;
                string ad = mode is "old-dll" or "dll-off" ? "w211 bits=0" : mode == "discovery-v1" ? "w211 receipt_offer=1 w211 bits=0" : "w211 receipt_offer=2 w211 bits=0";
                return Task.FromResult<byte[]?>([1,0,144,0,..Encoding.ASCII.GetBytes(ad)]);
            }
            Assert.Equal(22, request.Length);
            if (calls == 3)
            {
                Assert.True(request.AsSpan(1,5).SequenceEqual("RCPC\x02"u8));
                if (mode == "replace-at-confirm") current=false;
                return Task.FromResult<byte[]?>([1,2,144,0,.. "RCPA"u8,2,..request.AsSpan(6)]);
            }
            Assert.True(request.AsSpan(1,5).SequenceEqual("RCP?\x02"u8));
            if (mode == "replace-before-ack") current = false;
            byte[] reply = [1,1,144,0,.. "RCP!"u8,2,..request.AsSpan(6)];
            if (mode == "wrong-version") reply[8]++;
            if (mode == "wrong-challenge") reply[9]++;
            return Task.FromResult<byte[]?>(reply);
        }
        Assert.Equal(expected, await CombatPipe.CheckReceiptStatusAsync(() => current, Exchange, TimeSpan.FromSeconds(2)));
        Assert.Equal(count, calls);
    }

    [Fact]
    public async Task Replacement_stream_renegotiates_while_old_reply_is_pending()
    {
        var cache = new CombatPipe.ReceiptProbeCache();
        object first = new(), second = new(), active = first;
        int calls = 0;
        var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Old() { calls++; return late.Task; }
        Task<bool> New() { calls++; return Task.FromResult(true); }
        Assert.False(await cache.CheckAsync(first, false, () => active == first, Old));
        var old = cache.CheckAsync(first, true, () => active == first, Old);
        active = second;
        Assert.True(await cache.CheckAsync(second, true, () => active == second, New));
        late.SetResult(true);
        Assert.False(await old);
        Assert.True(await cache.CheckAsync(second, true, () => active == second, New));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Expired_probe_never_accepts_a_late_reply()
    {
        var reply = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(await CombatPipe.CheckReceiptStatusAsync(() => true, (_, _) => reply.Task, TimeSpan.FromMilliseconds(20)));
        reply.SetResult([1,0,144,0,.. "w211 receipt_offer=1 w211 bits=0"u8]);
    }
}
