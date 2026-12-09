// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("KcdMp.Relay.Tests")]

namespace KcdMp.Server.Features.ClientHandling;

public partial class ClientHandler
{
    // Single-flight sequencing preview. There is deliberately no wire producer,
    // and completing a transaction does not touch the live NPC claim table.
    internal readonly record struct HandoffTicket(Guid Relay, Guid HostRun, uint World, Guid Soul, ulong Generation);
    private sealed record PendingHandoff(HandoffTicket Ticket, ClientSession Host, ClientSession Candidate, bool Quiesced);
    private PendingHandoff? _handoff;
    private ulong _handoffGeneration;
    private bool _handoffWorldUnconfirmed;

    private bool HandoffConnectionsCurrent(ClientSession host, ClientSession candidate) =>
        host != candidate && !host.IsSuperseded && !candidate.IsSuperseded &&
        _readyClients.Contains(host) && _readyClients.Contains(candidate) && IsDamageAuthority(host);

    internal HandoffTicket? BeginHandoff(ClientSession host, ClientSession candidate, uint world, Guid soul)
    {
        lock (_lock)
        {
            if (_handoff != null || _handoffWorldUnconfirmed || host != _sessionHost || host.AnnouncedRunId == Guid.Empty ||
                world != host.AnnouncedWorldEpoch || world == 0 || soul == Guid.Empty || _handoffGeneration == ulong.MaxValue ||
                !HandoffConnectionsCurrent(host, candidate)) return null;
            var ticket = new HandoffTicket(RosterInstance, host.AnnouncedRunId, world, soul, ++_handoffGeneration);
            _handoff = new(ticket, host, candidate, false);
            return ticket;
        }
    }

    internal bool QuiescedHandoff(ClientSession sender, HandoffTicket ticket)
    {
        lock (_lock)
        {
            if (_handoff is not { Quiesced: false } p || p.Ticket != ticket || p.Host != sender ||
                !HandoffConnectionsCurrent(p.Host, p.Candidate)) return false;
            _handoff = p with { Quiesced = true };
            return true;
        }
    }

    internal bool CommitHandoff(ClientSession sender, HandoffTicket ticket)
    {
        lock (_lock)
        {
            if (_handoff is not { Quiesced: true } p || p.Ticket != ticket || p.Host != sender ||
                !HandoffConnectionsCurrent(p.Host, p.Candidate)) return false;
            _handoff = null;
            return true;
        }
    }

    internal bool AbortHandoff(ClientSession sender, HandoffTicket ticket)
    {
        lock (_lock)
        {
            if (_handoff is not { } p || p.Ticket != ticket || (sender != p.Host && sender != p.Candidate)) return false;
            _handoff = null;
            return true;
        }
    }
}
