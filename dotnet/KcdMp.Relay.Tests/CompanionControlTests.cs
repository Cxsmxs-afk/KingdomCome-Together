// SPDX-License-Identifier: GPL-3.0-only
public sealed class CompanionControlTests
{
    [Fact]
    public void FreshPoseAfterStaleFrameRequiresNewFollowCommand()
    {
        var control = new CompanionControl();
        float x = 0, y = 0, yaw = 0;
        control.Observe(5, 0, 0, false);
        control.Dispatch("follow", 0);
        control.Observe(5, 0, 0, true);
        control.Observe(5, 0, 0, false);
        control.Advance(ref x, ref y, 0, ref yaw, out float speed, 0.1, 1);
        Assert.Equal("stale-host", control.Status);
        Assert.Equal(0f, speed);
        Assert.Equal(0f, x);
        control.Dispatch("follow", 1);
        control.Advance(ref x, ref y, 0, ref yaw, out speed, 0.1, 1.1);
        Assert.True(speed > 0 && x > 0);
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
        control.Dispatch("follow", 0);
        control.Dispatch(command, 1);
        control.Advance(ref x, ref y, 0, ref yaw, out float speed, 0.1, 1.1);
        Assert.Equal(0f, speed);
        Assert.Equal(0f, x);
    }
}
