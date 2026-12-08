// SPDX-License-Identifier: GPL-3.0-only
public sealed class CompanionControlTests
{
    [Fact]
    public void FreshPoseAfterStaleFrameRequiresNewFollowCommand()
    {
        var control = new CompanionControl();
        float x = 0, y = 0, yaw = 0;
        control.Observe(5, 0, 0, false);
        control.Dispatch("follow", 0, x, y, 0);
        control.Observe(5, 0, 0, true);
        control.Observe(5, 0, 0, false);
        control.Advance(ref x, ref y, 0, ref yaw, out float speed, 0.1, 1, out var ended);
        Assert.Equal(CompanionControl.Outcome.Halted, ended?.Result);
        Assert.Equal("stale-host", control.Status);
        Assert.Equal(0f, speed);
        Assert.Equal(0f, x);
        control.Dispatch("follow", 1, x, y, 0);
        control.Advance(ref x, ref y, 0, ref yaw, out speed, 0.1, 1.1, out _);
        Assert.True(speed > 0 && x > 0);
    }

    [Fact]
    public void EachHaltHasItsOwnReceiptEvenAtRest()
    {
        var control = new CompanionControl();
        var first = control.Dispatch("halt", 0, 0, 0, 0);
        var second = control.Dispatch("halt", 1, 0, 0, 0);
        Assert.Equal(CompanionControl.Outcome.Halted, first.Result);
        Assert.Equal(first.Result, second.Result);
        Assert.Equal(first.Sequence + 1, second.Sequence);
    }

    [Theory]
    [InlineData("goto NaN 0 0")]
    [InlineData("goto 21 0 0")]
    [InlineData("goto 3 0 1")]
    public void RejectedPointClearsPreviousCommand(string command)
    {
        var control = new CompanionControl();
        float x = 0, y = 0, yaw = 0;
        control.Observe(5, 0, 0, false);
        control.Dispatch("follow", 0, x, y, 0);
        var receipt = control.Dispatch(command, 1, x, y, 0);
        Assert.Equal(CompanionControl.Outcome.Rejected, receipt.Result);
        control.Advance(ref x, ref y, 0, ref yaw, out float speed, 0.1, 1.1, out _);
        Assert.Equal(0f, speed);
        Assert.Equal(0f, x);
    }
}
