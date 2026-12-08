// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;

namespace KCDMP_launcher.Models;

public enum SessionRole { Host, Join }

public sealed record SessionLaunchPlan(SessionRole Role, ServerInfo Server)
{
    public bool Hosting => Role == SessionRole.Host;
    public string HostClaimArgument => Hosting ? " --hosting" : "";
}

public sealed class LauncherSessionRole
{
    private ServerInfo? _joinTarget;

    public ServerInfo? JoinTarget => _joinTarget is { } server ? CopyTarget(server) : null;

    // A direct diagnostic can remember a destination without selecting a session role.
    public void RememberJoinTarget(ServerInfo server) => _joinTarget = CopyTarget(server);

    public SessionLaunchPlan? Select(SessionRole role, ServerInfo? server = null)
    {
        ServerInfo? target = server ?? (role == SessionRole.Join ? _joinTarget : null);
        return target is null ? null : new(role, CopyTarget(target));
    }

    public static bool MenuSwitchAllowed(GameStage stage, bool launchWaiting, bool currentGame, bool agentActive, bool menuActionStarted) =>
        stage == GameStage.Menu && launchWaiting && currentGame && !agentActive && !menuActionStarted;

    public static bool MenuActionAllowed(SessionRole role, string kind) => role switch
    {
        SessionRole.Host => kind is "load" or "newadv",
        SessionRole.Join => kind == "join",
        _ => false
    };

    public static async Task<bool> DispatchMenuActionAsync(SessionRole role, GameStage stage, MenuTakeoverRule.MenuChoice choice,
        Func<MenuTakeoverRule.MenuChoice, Task> hostAction, Func<MenuTakeoverRule.MenuChoice, Task> joinAction)
    {
        if (stage != GameStage.Menu || !MenuActionAllowed(role, choice.Kind)) return false;
        if (role == SessionRole.Host) await hostAction(choice);
        else await joinAction(choice);
        return true;
    }

    internal static ServerInfo CopyTarget(ServerInfo server) => new()
    {
        Name = server.Name, Ip = server.Ip, Port = server.Port, InfoPort = server.InfoPort, Ping = server.Ping, SteamCode = server.SteamCode
    };
}

// A local menu revision owns one immutable list. Only its opaque slot IDs leave the launcher.
public sealed class SavedHostMenu
{
    private readonly ServerInfo[] targets;
    private readonly string ticket = Guid.NewGuid().ToString("N");
    private bool closed;

    public SavedHostMenu(IEnumerable<ServerInfo> approved)
    {
        targets = approved.Where(s => s.SteamCode == null && s.Port is > 0 and <= 65535 &&
            !string.IsNullOrWhiteSpace(s.Ip) && Uri.CheckHostName(s.Ip) != UriHostNameType.Unknown)
            .DistinctBy(s => (s.Ip.ToLowerInvariant(), s.Port)).Take(4).Select(LauncherSessionRole.CopyTarget).ToArray();
    }

    public string Model(long ack = 0, string receipt = "", string status = "")
    {
        string labels = string.Join(",", targets.Select(s => MenuTakeoverRule.Lua(s.Ip.Length <= 64
            ? $"{s.Ip}:{s.Port}" : $"{s.Ip[..28]}...{s.Ip[^28..]}:{s.Port}")));
        return $"if KCD2MP_W159Model then KCD2MP_W159Model({{role=\"neutral\",sig=\"{ticket}-{ack}\",roleAck={ack},receipt={MenuTakeoverRule.Lua(receipt)},roleStatus={MenuTakeoverRule.Lua(status)},ticket=\"{ticket}\",targets={{{labels}}}}}) end";
    }

    public bool TryTake(MenuTakeoverRule.MenuChoice choice, out ServerInfo? target)
    {
        target = null;
        if (closed || choice.Kind != "savedhost" || choice.Name != ticket ||
            choice.Playline < 0 || choice.Playline > targets.Length) return false;
        closed = true;
        if (choice.Playline != 0) target = LauncherSessionRole.CopyTarget(targets[choice.Playline - 1]);
        return true;
    }
}
