// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using KcdMp.Client;
using Xunit;

public sealed class TransferSaveProbeTests
{
    [Theory]
    [InlineData("identify", true, true, false)]
    [InlineData("join", false, true, false)]
    [InlineData("join", true, false, false)]
    [InlineData("join", true, true, true)]
    public void Only_the_explicit_transfer_request_can_select_a_sample(string phase, bool selected, bool hostJoin, bool expected)
    {
        const System.Reflection.BindingFlags nested = System.Reflection.BindingFlags.NonPublic;
        var requestType = typeof(GameBridge).GetNestedType("WorldSaveRequest", nested)!;
        var host = hostJoin ? Activator.CreateInstance(typeof(GameBridge).GetNestedType("HostJoin", nested)!, true) : null;
        var request = Activator.CreateInstance(requestType, host, phase, CancellationToken.None, selected);
        Assert.Equal(expected, (bool)requestType.GetField("TransferSample")!.GetValue(request)!);
    }

    [Fact]
    public void Local_frames_keep_default_and_identify_v1_and_bind_both_diagnostic_verbs()
    {
        var agent = Guid.NewGuid();
        var nonce = Guid.NewGuid();
        var permit = Guid.NewGuid().ToByteArray();
        byte[] Encode(bool save, Guid tag) =>
            GameBridge.EncodeJoinSaveCommand(save, agent, tag, 7, 8, 9, permit);
        Assert.Equal(new byte[] { 255, 1, 1 }.Concat(agent.ToByteArray()).ToArray(), Encode(true, Guid.Empty));
        byte[] reserve = Encode(false, nonce), submit = Encode(true, nonce);
        Assert.Equal(83, reserve.Length);
        Assert.Equal((byte)0, reserve[2]);
        Assert.Equal((byte)2, submit[2]);
        Assert.Equal(reserve[3..], submit[3..]);
        Assert.Equal(permit, submit[67..]);
        Assert.Throws<InvalidDataException>(() =>
            GameBridge.EncodeJoinSaveCommand(true, agent, nonce, 7, 8, 9, null));
    }
}
