// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("KcdMp.Relay.Tests")]

namespace KcdMp.Server.Features.ClientHandling;

public partial class ClientHandler
{
    // Offline sequencing preview only. Registration is a host assertion, not a body readback.
    internal readonly record struct NpcNetId(ulong Value);
    internal readonly record struct PreviewOwner(Guid Relay, Guid HostRun, uint World, NpcNetId Npc, ulong Epoch);
    internal readonly record struct HandoffTicket(PreviewOwner From, ulong Generation);
    private sealed record PendingHandoff(HandoffTicket Ticket, ClientSession Candidate, long Start, TimeSpan Lifetime, bool Quiesced);
    private sealed class PreviewNpc(PreviewOwner owner, ClientSession session)
    {
        public PreviewOwner Owner = owner;
        public ClientSession? Session = session;
        public PendingHandoff? Pending;
        public void AbandonPending()
        {
            if (Pending?.Quiesced == true) Session = null;
            Pending = null;
        }

        public void Fence() { Session = null; Pending = null; }
    }

    private readonly Dictionary<NpcNetId, PreviewNpc> _previewNpcs = new();
    internal TimeProvider PreviewClock { get; init; } = TimeProvider.System;
    private ulong _previewSerial, _previewBegun, _previewQuiesced, _previewCommits, _previewAborts;
    private bool _handoffWorldUnconfirmed;

    private bool PreviewReady(ClientSession session) => !session.IsSuperseded && _readyClients.Contains(session);
    private bool PreviewHost(ClientSession host, uint world) => host == _sessionHost && PreviewReady(host) &&
        IsDamageAuthority(host) && !_handoffWorldUnconfirmed && world != 0 && world == host.AnnouncedWorldEpoch &&
        host.AnnouncedRunId != Guid.Empty;

    private void Expire(PreviewNpc npc)
    {
        if (npc.Pending is { } p && PreviewClock.GetElapsedTime(p.Start) >= p.Lifetime) npc.AbandonPending();
    }

    private void DepartPreviewSession(ClientSession client)
    {
        if (client == _sessionHost) { _previewNpcs.Clear(); return; }
        foreach (var npc in _previewNpcs.Values)
        {
            if (npc.Session == client)
            {
                npc.Fence();
                if (_sessionHost is { } host && PreviewHost(host, npc.Owner.World) &&
                    host.AnnouncedRunId == npc.Owner.HostRun && _previewSerial < ulong.MaxValue)
                {
                    npc.Owner = npc.Owner with { Epoch = ++_previewSerial };
                    npc.Session = host;
                }
            }
            else if (npc.Pending?.Candidate == client) npc.AbandonPending();
        }
    }

    private HandoffPreviewCounts? PreviewCountsLocked()
    {
        if (_previewBegun == 0) return null;
        ulong pending = 0;
        foreach (var npc in _previewNpcs.Values)
        {
            Expire(npc);
            if (npc.Pending != null) ++pending;
        }
        return new(_previewBegun, _previewQuiesced, _previewCommits, _previewAborts,
            _previewBegun - _previewCommits - _previewAborts - pending, pending != 0);
    }

    internal PreviewOwner? RegisterPreviewNpc(ClientSession host, uint world, NpcNetId id)
    {
        lock (_lock)
        {
            if (!PreviewHost(host, world) || id.Value == 0 || _previewNpcs.ContainsKey(id) ||
                _previewNpcs.Count >= 4096 || _previewSerial == ulong.MaxValue) return null;
            var owner = new PreviewOwner(RosterInstance, host.AnnouncedRunId, world, id, ++_previewSerial);
            _previewNpcs.Add(id, new(owner, host));
            return owner;
        }
    }

    internal HandoffTicket? BeginHandoff(ClientSession host, ClientSession candidate, PreviewOwner owner, TimeSpan lifetime)
    {
        lock (_lock)
        {
            if (!PreviewHost(host, owner.World) || !PreviewReady(candidate) || lifetime <= TimeSpan.Zero ||
                !_previewNpcs.TryGetValue(owner.Npc, out var npc) || _previewSerial == ulong.MaxValue) return null;
            Expire(npc);
            if (npc.Owner != owner || npc.Pending != null || npc.Session is null || npc.Session == candidate ||
                !PreviewReady(npc.Session)) return null;
            var ticket = new HandoffTicket(owner, ++_previewSerial);
            npc.Pending = new(ticket, candidate, PreviewClock.GetTimestamp(), lifetime, false);
            ++_previewBegun;
            return ticket;
        }
    }

    private PreviewNpc? CurrentPreview(HandoffTicket ticket)
    {
        if (!_previewNpcs.TryGetValue(ticket.From.Npc, out var npc)) return null;
        Expire(npc);
        return npc.Pending is { } p && p.Ticket == ticket && npc.Session is { } owner && PreviewReady(owner) &&
            PreviewReady(p.Candidate) && _sessionHost is { } host && PreviewHost(host, ticket.From.World) ? npc : null;
    }

    internal bool QuiescedHandoff(ClientSession sender, HandoffTicket ticket)
    {
        lock (_lock)
        {
            if (CurrentPreview(ticket) is not { Pending: { Quiesced: false } p } npc || npc.Session != sender) return false;
            npc.Pending = p with { Quiesced = true };
            ++_previewQuiesced;
            return true;
        }
    }

    internal bool CommitHandoff(ClientSession sender, HandoffTicket ticket)
    {
        lock (_lock)
        {
            if (CurrentPreview(ticket) is not { Pending: { Quiesced: true } p } npc || sender != _sessionHost) return false;
            npc.Session = p.Candidate;
            npc.Owner = ticket.From with { Epoch = ticket.Generation };
            npc.Pending = null;
            ++_previewCommits;
            return true;
        }
    }

    internal bool AbortHandoff(ClientSession sender, HandoffTicket ticket)
    {
        lock (_lock)
        {
            if (CurrentPreview(ticket) is not { Pending: {} p } npc ||
                (sender != _sessionHost && sender != npc.Session && sender != p.Candidate)) return false;
            npc.AbandonPending();
            ++_previewAborts;
            return true;
        }
    }
}
