// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using MoonSharp.Interpreter;

namespace KcdMp.Client.Tests;

public sealed class Wo123ResumeLuaTests
{
    [Theory]
    [InlineData("true", "mounted")]
    [InlineData("nil", "mount-unreadable")]
    [InlineData("false", "requested")]
    public void Join_save_rechecks_seat_after_the_host_was_paused(string readback, string expected)
    {
        string source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Lua", "kdcmp.lua"));
        int start = source.IndexOf("function KCD2MP_HostWorldSave(", StringComparison.Ordinal);
        int end = source.IndexOf("-- The hitch:", start, StringComparison.Ordinal);
        var script = new Script();
        script.DoString("""
            KCD2MP = { w122 = { saveReqN = 0 }, w123 = { paused = true, joinId = "abc", phase = "saving" },
                       w136 = { loadSequence = { generation = "7" } } }
            function mp_log() end
            function KCD2MP_W178RequestSave(ticket) assert(ticket == "fixture"); return true end
            """);
        script.DoString($"player = {{ human = {{ IsMounted = function() return {readback} end }} }}");
        script.DoString(source[start..end]);
        var result = script.DoString("""
            local sent = KCD2MP_JoinWorldSaveV1("join", 2, "abc", "fixture", "7")
            assert(KCD2MP.w122.saveReqN == (sent and 1 or 0))
            return sent and "requested" or KCD2MP.w123.saveWaitReason
            """);
        Assert.Equal(expected, result.String);
    }

    [Theory]
    [InlineData("horse", "bound")]
    [InlineData("other", "other-horse")]
    [InlineData("nil", "unreadable")]
    public void Join_observes_the_bound_horse_through_the_riders_engine_wuid(string resolved, string expected)
    {
        string source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Lua", "kdcmp.lua"));
        int start = source.IndexOf("function KCD2MP_RideBinding(", StringComparison.Ordinal);
        int end = source.IndexOf("function KCD2MP_ScheduleRideMount(", start, StringComparison.Ordinal);
        var script = new Script();
        script.DoString("""
            function mp_log(message) evidence = message end
            horse, other = { id = 8, class = "Horse" }, { id = 9, class = "Horse" }
            horse.GetGUID = function() return {value0=0x59b6,value1=0x77fc,value2=0x4936,value3=0x90cb} end
            rider = { id = 7, human = { IsMounted = function() return true end, GetHorse = function() return 42 end } }
            local g = { entity = rider, istate = {}, outfitBirth = 1 }
            g.joinBirth = { registration = g, entity = rider, identity = "peer", birth = 1, origin = "o", lease = "l" }
            KCD2MP = { ghosts = { h = g }, horseGhosts = { h = { entity = horse } }, ghostNames = { h = "peer" },
                t3Input = { questJoin = { host = "h", world = "w", origin = "o" } },
                w136 = { loadSequence = { generation = "7", session = "s" } },
                s3ReadableWorld = function(gen, lease) return gen == "7" and lease == "l" end }
            System = { GetEntity = function(id) return ({[7]=rider,[8]=horse})[id] end }
            function KCD2MP_JoinFigureCurrent(f) return f == g.joinBirth end
            function KCD2MP_EmitEvent(_, value) reply = value end
            """);
        script.DoString($"XGenAIModule = {{ GetEntityByWUID = function(w) assert(w == 42); return {resolved} end }}");
        int sample = source.IndexOf("function KCD2MP_JoinHorseSample(", StringComparison.Ordinal);
        script.DoString(source[sample..source.IndexOf("function KCD2MP_JoinTry(", sample, StringComparison.Ordinal)]);
        script.DoString(source[start..end]);
        script.DoString("""KCD2MP_ReadJoinHostRide("tok", "7", "l", "h", "w")""");
        Assert.Equal("tok " + expected, script.Globals.Get("reply").String);
        if (expected == "bound")
            Assert.Contains("entity_key=b659fc773649cb90", script.Globals.Get("evidence").String);
        else
            Assert.True(script.Globals.Get("evidence").IsNil());
        script.DoString("""KCD2MP_ReadJoinHostRide("tok", "8", "l", "h", "w")""");
        Assert.Equal("tok unbound", script.Globals.Get("reply").String);
    }

    [Fact]
    public void The_lua_receipt_requires_clock_readback_and_a_retired_try_cannot_pause_again()
    {
        string source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Lua", "kdcmp.lua"));
        int start = source.IndexOf("function KCD2MP_JoinTry(", StringComparison.Ordinal);
        int end = source.IndexOf("function KCD2MP_JoinProgress(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var script = new Script();
        script.DoString("""
            KCD2MP = { w123 = { tries = 0, ratioSet = false, safetyGen = 0, scanGen = 0, resumes = 0 }, _npcPaused = {} }
            ratio, lastEvent, failRestore = 15, "", true
            os.clock = function() return 10 end
            Calendar = {
                GetWorldTimeRatio = function() return ratio end,
                GetWorldTime = function() return 100 end,
                SetWorldTimeRatio = function(value) if value ~= 0 and failRestore then error("fixture") end; ratio = value end
            }
            Script = { SetTimer = function() end }
            function KCD2MP_JoinBusyReason() end
            function KCD2MP_JoinScanNpcs() return 0 end
            function KCD2MP_JoinHold() return true, "fixture" end
            function mp_log() end
            function KCD2MP_ShowInteractionMsg() end
            function KCD2MP_EmitEvent(name, arg) lastEvent = name .. " " .. arg end
            """);
        script.DoString(source[start..end], codeFriendlyName: "production JoinTry/JoinResume");
        script.DoString("""
            KCD2MP_JoinTry("00000001", "player", 180)
            KCD2MP_JoinResumeControl("00000001", "ready", "000000a1", false)
            """);
        Assert.Equal(0, script.Globals.Get("ratio").Number);
        Assert.Equal("join_resume_check 00000001 000000a1 paused", script.Globals.Get("lastEvent").String);
        script.DoString("""
            failRestore = false
            KCD2MP_JoinResumeControl("00000001", "ready", "000000a2", false)
            """);
        Assert.Equal(15, script.Globals.Get("ratio").Number);
        Assert.Equal("join_resume_check 00000001 000000a2 running", script.Globals.Get("lastEvent").String);
        Assert.False(script.DoString("""return KCD2MP_JoinTry("00000001", "player", 180)""").Boolean);
        Assert.Equal(15, script.Globals.Get("ratio").Number);
        Assert.True(script.DoString("""return KCD2MP_JoinTry("00000002", "player", 180)""").Boolean);
        script.DoString("""KCD2MP_JoinResumeControl("00000001", "cancel", "000000a3", true)""");
        Assert.Equal(0, script.Globals.Get("ratio").Number);
        Assert.Equal("join_resume_check 00000001 000000a3 paused", script.Globals.Get("lastEvent").String);
    }
}
