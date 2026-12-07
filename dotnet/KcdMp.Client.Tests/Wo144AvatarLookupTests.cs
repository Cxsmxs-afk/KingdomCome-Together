// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Collections.Concurrent;
using System.Reflection;
using KcdMp.Client;

namespace KcdMp.Client.Tests;

public class Wo144AvatarLookupTests
{
    private static readonly Guid Live = Guid.Parse("026314f3-d093-856b-b659-fc773649cb90");
    private static readonly Guid Saved = Guid.Parse("026314f3-d093-856b-b659-fc773649cb91");
    private const uint Eid = 0x540193;
    private static FieldInfo Field(string name) =>
        typeof(GameBridge).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Maps_only_the_current_bodys_soul(bool live)
    {
        await using var http = new HttpGameTransport("http://127.0.0.1:0");
        var bridge = new GameBridge(new ClientConfig());
        Field("_httpForMenu").SetValue(bridge, http);
        var bodies = (ConcurrentDictionary<string, uint>)Field("_ghostEntityIds").GetValue(bridge)!;
        bodies["2"] = Eid;
        int calls = 0;
        await bridge.Wo144OnAvatarKeyAsync("2 b659fc773649cb90", eid =>
        {
            Assert.Equal(Eid, eid);
            calls++;
            return Task.FromResult<Guid?>(live ? Live : Saved);
        });
        Assert.Equal(1, calls);
        if (live) Assert.Equal(Live, http.LiveSouls["kcd2mp_2"]);
        else Assert.Empty(http.LiveSouls);
    }

    [Fact]
    public async Task A_result_in_flight_cannot_map_an_avatar_after_its_binding_changes()
    {
        await using var http = new HttpGameTransport("http://127.0.0.1:0");
        var bridge = new GameBridge(new ClientConfig());
        Field("_httpForMenu").SetValue(bridge, http);
        var bodies = (ConcurrentDictionary<string, uint>)Field("_ghostEntityIds").GetValue(bridge)!;
        bodies["2"] = Eid;
        int calls = 0;
        await bridge.Wo144OnAvatarKeyAsync("2 b659fc773649cb90", _ =>
        {
            calls++;
            bodies["2"] = Eid + 1;
            return Task.FromResult<Guid?>(Live);
        });
        Assert.Equal(1, calls);
        Assert.Empty(http.LiveSouls);
    }

    [Fact]
    public async Task Reconnect_discards_an_inflight_answer_even_when_the_entity_id_is_reused()
    {
        await using var http = new HttpGameTransport("http://127.0.0.1:0");
        var bridge = new GameBridge(new ClientConfig());
        Field("_httpForMenu").SetValue(bridge, http);
        var bodies = (ConcurrentDictionary<string, uint>)Field("_ghostEntityIds").GetValue(bridge)!;
        bodies["2"] = Eid;
        var reply = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task first = bridge.Wo144OnAvatarKeyAsync("2 b659fc773649cb90", _ => reply.Task);
        int duplicateLookups = 0;
        await bridge.Wo144OnAvatarKeyAsync("2 b659fc773649cb90", _ =>
        {
            duplicateLookups++;
            return Task.FromResult<Guid?>(Live);
        });
        Assert.Equal(0, duplicateLookups);
        typeof(GameBridge).GetMethod("Wo144ForgetLiveSouls", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(bridge, null);
        reply.SetResult(Live);
        await first;
        Assert.Empty(http.LiveSouls);
        await bridge.Wo144OnAvatarKeyAsync("2 b659fc773649cb91", _ => Task.FromResult<Guid?>(Saved));
        Assert.Equal(Saved, http.LiveSouls["kcd2mp_2"]);
    }
}
