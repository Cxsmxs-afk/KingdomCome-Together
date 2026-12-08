// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
// Portions from the original project, marczukmichal/kcd2-multiplayer; its author keeps their copyright (AUTHORS).
using KcdMp.Server.Features.ClientHandling;
using KcdMp.Wire;
using System.Globalization;

namespace KcdMp.Server.Features.Tcp;

/// <summary>
/// Service class that handles TCP broadcasts.
///
/// Client snapshots come from <see cref="ClientHandler.GetClients"/>.
/// Authority announcements are serialized across connection changes.
/// </summary>
public class TcpBroadcastService
{
    private readonly bool _echo;
    private readonly ClientHandler _clientHandler;
    private readonly object _combatRoleBroadcast = new();

    public TcpBroadcastService(IConfiguration configuration, ClientHandler clientHandler)
    {
        _echo = configuration.GetValue<bool>("Echo");
        _clientHandler = clientHandler;
    }

	/// <summary>
	/// Broadcasts a position update from <paramref name="source"/> to all other ready clients.
    /// In echo mode also reflects the position back to the sender as ghost id=0.
    /// </summary>
    public void Broadcast(ClientSession source, float x, float y, float z, float rotZ, byte flags, byte[] tail)
    {
        var stamp = PresentationTimeWire.TryPositionStamp(flags, tail, out uint ticks) ? HostStamp(source, ticks) : null;
        foreach (var target in Others(source))
            target.EnqueueGhost(source.Id, x, y, z, rotZ, flags, tail, stamp);

        if (_echo)
        {
            // Place echo ghost 1 m to the right of the player's facing direction
            float sideX = (float)Math.Cos(rotZ);
            float sideY = -(float)Math.Sin(rotZ);
            source.EnqueueGhost(0, x + sideX, y + sideY, z, rotZ, flags, tail, stamp);
        }
    }

    private PresentationStamp? HostStamp(ClientSession source, uint ticks)
    {
        if (ticks == 0) return null;
        long now = PresentationClock.NowMs();
        if (!source.TryPresentationClock(now, out var sender) ||
            !PresentationClock.TryShift(now, -sender.ClientToRelayMs, out long senderNow) ||
            !PresentationClock.TryUnwrap(ticks, senderNow, out long sourceTime)) return null;
        var (host, epoch) = _clientHandler.PresentationAnchor();
        if (host is null || !host.TryPresentationClock(now, out var hostClock)) return null;
        long relayToHost = -hostClock.ClientToRelayMs;
        // A packet captured by the host is already on the authoritative clock.
        if (ReferenceEquals(host, source)) return new(epoch, (ulong)sourceTime, relayToHost);
        if (!PresentationClock.TryShift(sourceTime, sender.ClientToRelayMs, out long relayTime) ||
            !PresentationClock.TryShift(relayTime, relayToHost, out long hostTime)) return null;
        return new(epoch, (ulong)hostTime, relayToHost);
    }

    /// <summary>
    /// Sends a Name (0x03) packet about <paramref name="source"/> to all other ready clients.
    /// </summary>
    public void BroadcastName(ClientSession source)
    {
        if (!source.IsReady) return;

        foreach (var target in Others(source))
            target.EnqueueName(source);
    }

    /// <summary>
    /// Relays a Voice (0x08) frame from <paramref name="source"/> to all other ready clients.
    /// </summary>
    public void BroadcastVoice(ClientSession source, byte[] pcm)
    {
        foreach (var target in Others(source))
            target.EnqueueVoice(source.Id, pcm);
    }

    /// <summary>
    /// Relays a Damage (0x13) event from <paramref name="source"/> to all other
    /// ready clients.
    ///
    /// Deliberately not echoed back to the sender even in echo mode, unlike
    /// Ghost: the sender's game has already applied the hit locally, and
    /// returning it would apply the same damage twice.
    /// </summary>
    public void BroadcastDamage(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueDamage(source.Id, body);
    }

    /// <summary>
    /// Relays a Death (0x15) event from <paramref name="source"/> to all other
    /// ready clients. Idempotent at the receiver, so a duplicate is harmless.
    /// </summary>
    public void BroadcastDeath(ClientSession source, byte[] soulGuid)
    {
        foreach (var target in Others(source))
            target.EnqueueDeath(source.Id, soulGuid);
    }

    /// <summary>
    /// Relays an Appearance (0x1B) update from <paramref name="source"/> to
    /// all other ready clients. Idempotent at the receiver like Damage/Death:
    /// it is a diff against last-applied state, not an event, so a duplicate
    /// or a stale resend is harmless.
    /// </summary>
    public void BroadcastAppearance(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueAppearance(source.Id, body);
    }

    /// <summary>
    /// Relays a PauseUp (0x1C) transition from <paramref name="source"/> to
    /// all other ready clients (WO-11). Idempotent at the receiver like
    /// Appearance: it is current state, not a one-shot event, so a duplicate
    /// or a stale resend is harmless -- the receiver tracks which peers are
    /// currently reporting paused and only acts on the set becoming
    /// empty/non-empty, not on each individual packet.
    /// </summary>
    public void BroadcastPause(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueuePause(source.Id, body);
    }

    /// <summary>
    /// Relays a PlayerStateUp (0x1F) to all other ready clients as a
    /// PlayerStateDown (0x20) (WO-28 Flow A). Idempotent at the receiver like
    /// Appearance -- it is current state, not an event, so a duplicate or a
    /// stale resend is harmless.
    /// </summary>
    public void BroadcastPlayerState(ClientSession source, byte[] body, uint senderTicks = 0)
    {
        var stamp = HostStamp(source, senderTicks);
        foreach (var target in Others(source))
            target.EnqueuePlayerState(source.Id, body, stamp);
    }

    /// <summary>
    /// Relays an NpcStateUp (0x26) from the world authority to all other ready
    /// clients as an NpcStateDown (0x27) (WO-32). Idempotent at the receiver:
    /// it is current state, not an event -- a duplicate simply re-targets the
    /// receiver's interp toward the same position. The caller has already
    /// verified the sender holds Rule 2's authority.
    /// </summary>
    public void BroadcastNpcState(ClientSession source, byte[] body)
    {
        var stamp = HostStamp(source, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(^Protocol.SenderMsLen)));
        foreach (var target in Others(source))
            target.EnqueueNpcState(source.Id, body, stamp);
    }

    /// <summary>
    /// Relays a TimeSkipUp (0x28) from <paramref name="source"/> to all other
    /// ready clients as a TimeSkipDown (0x29) (WO-38 Phase 1). The caller has
    /// already applied the one-active-skip routing rules -- by the time a
    /// packet reaches here it is meant for everyone else, and the initiator
    /// deliberately never hears their own skip back (their own game already
    /// showed them the sleep/wait UI).
    /// </summary>
    public void BroadcastTimeSkip(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueTimeSkip(source.Id, body);
    }

    /// <summary>
    /// Relays a HorseInfoUp (0x2A) from <paramref name="source"/> to all other
    /// ready clients as a HorseInfoDown (0x2B) (WO-38 Phase 5). Idempotent at
    /// the receiver like Appearance: it is current state, not an event.
    /// </summary>
    public void BroadcastHorseInfo(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueHorseInfo(source.Id, body);
    }

    /// <summary>
    /// Relays a CombatEventUp (0x2C) from <paramref name="source"/> to all
    /// other ready clients as a CombatEventDown (0x2D) (WO-39 Phase 1).
    /// Cosmetic on every receiver, so no authority gate -- same reasoning as
    /// HorseInfo: a fact about the sender, not about the shared world.
    /// </summary>
    public void BroadcastCombatEvent(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueCombatEvent(source.Id, body);
    }

    /// <summary>
    /// Relays an ActionUp (0x3B) from <paramref name="source"/> to all other
    /// ready clients as an ActionDown (0x3C) (WO-100.5 Phase 3). The payload is
    /// opaque here by design -- one packet pair serves every action kind, so a
    /// new action costs a payload and not a protocol change at the relay.
    /// </summary>
    public void BroadcastAction(ClientSession source, byte[] body)
    {
        var stamp = PresentationTimeWire.TryActionStamp(body, out uint ticks) ? HostStamp(source, ticks) : null;
        foreach (var target in Others(source))
            target.EnqueueAction(source.Id, body, stamp);
    }

    /// <summary>
    /// Relays a StoryBeatUp (0x37) from <paramref name="source"/> to all other
    /// ready clients as a StoryBeatDown (0x38) (WO-90). A fact about the
    /// sender's own campaign -- no authority gate, nothing to arbitrate, and
    /// receivers only report it.
    /// </summary>
    public void BroadcastStoryBeat(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueStoryBeat(source.Id, body);
    }

    /// <summary>
    /// WO-113: relays a sender fact (PlayerRespawnedUp 0x3E, GraveAddUp 0x40,
    /// GraveRemoveUp 0x42) to all other ready clients under
    /// <paramref name="downType"/> with the sender id prefixed. No gate, no
    /// state: the owner re-announces its graves for late joiners.
    /// </summary>
    public void BroadcastSenderFact(ClientSession source, byte downType, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueSenderFact(downType, source.Id, body);
    }

    /// <summary>
    /// Relays a WeatherUp (0x2E) from <paramref name="source"/> to all other
    /// ready clients as a WeatherDown (0x2F) (WO-40 Phase 3). Cosmetic and
    /// idempotent at the receiver (applied only on profile change), so no
    /// authority gate -- only the arbiter sends by convention.
    /// </summary>
    public void BroadcastWeather(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueWeather(source.Id, body);
    }

    /// <summary>
    /// Relays an NpcDamageUp (0x30) from <paramref name="source"/> to all
    /// other ready clients as an NpcDamageDown (0x31) (WO-40 Phase 5).
    /// Name-addressed damage -- same no-gate reasoning as 0x12: any client
    /// reports damage it observed in its own world.
    /// </summary>
    public void BroadcastNpcDamage(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueNpcDamage(source.Id, body);
    }

    /// <summary>
    /// Relays an ItemDropUp (0x32) from <paramref name="source"/> to all
    /// other ready clients as an ItemDropDown (0x33) (WO-48). Stateless: the
    /// dropper's agent heartbeats its own unclaimed drops for late joiners.
    /// </summary>
    public void BroadcastItemDrop(ClientSession source, byte[] body)
    {
        foreach (var target in Others(source))
            target.EnqueueItemDrop(source.Id, body);
    }

    /// <summary>
    /// Echoes an ItemClaimUp (0x34) to ALL ready clients -- including the
    /// claimant -- as an ItemClaimDown (0x35) (WO-48). The echo-to-all is
    /// deliberate and load-bearing: relay arrival order is the entire race
    /// arbiter, and every client (the claimant above all) resolves the drop
    /// on the first echo it receives. An others-only broadcast would make
    /// two simultaneous claimants both conclude they lost.
    /// </summary>
    public void BroadcastItemClaim(ClientSession source, byte[] body)
    {
        foreach (var target in _clientHandler.GetClients().Where(c => c.IsReady))
            target.EnqueueItemClaim(source.Id, body);
    }

    /// <summary>
    /// Routes a PlayerHitUp (0x21) to the single player it names, as a
    /// PlayerHitDown (0x22) (WO-28 Flow B).
    ///
    /// **Not a broadcast.** This is a hit taken by one specific player, and
    /// only their own client may act on it (Rule 1: a player's health is
    /// authoritative on their own machine). Everyone else learns about it the
    /// ordinary way, from that player's next Flow A broadcast.
    ///
    /// A hit naming an unknown or departed id is dropped silently: the sender
    /// sampled a ghost that has since disconnected, which is a race, not an
    /// error. A hit a client aims at itself is dropped too -- its own game
    /// already applied it.
    /// </summary>
    public void RoutePlayerHit(ClientSession source, byte[] body)
    {
        byte targetId = body[0];
        if (targetId == source.Id) return;

        foreach (var target in _clientHandler.GetClients())
            if (target.IsReady && target.Id == targetId)
            {
                target.EnqueuePlayerHit(body);
                return;
            }
    }

    /// <summary>
    /// WO-123: routes one join-channel message (ProtocolWo123.cs) to the one
    /// peer it is for, as the row's down type with the sender's id prefixed.
    /// The joiner's messages go to the damage authority (the host) only; the
    /// host's are accepted only from it; aborts go either way. Returns the
    /// destination, or null with the drop counted under <paramref name="why"/>.
    /// </summary>
    public ClientSession? RouteJoin(ClientSession source, byte downType, KcdMp.Wire.Protocol.JoinFrom from, byte[] body, out string why,
        uint senderTicks = 0)
    {
        why = "";
        if (downType is Protocol.JoinStatusDown or Protocol.JoinerReadyDown &&
            !Protocol.ValidJoinHandoffBody(downType, body.AsSpan(Protocol.JoinHeaderLen)))
        { why = "join-handoff-format"; return null; }
        uint announcedWorld = 0;
        Guid announcedRun = Guid.Empty;
        if (downType == Protocol.W203Down && body.Length > Protocol.JoinHeaderLen)
        {
            switch (body[Protocol.JoinHeaderLen])
            {
                case Protocol.W203HostRestarted:
                    why = "relay-only";
                    return null;
                case Protocol.W203HostRestartTicket:
                    if (body[0] != Protocol.JoinTargetHost || !LootMsg.TryDecode(body.AsSpan(Protocol.JoinHeaderLen), out var request) ||
                        request.Text != "v1") { why = "malformed-host-restart-ticket-request"; return null; }
                    if (_clientHandler.IssueHostRestartTicket(source) is not { } ticket)
                    { why = "host-restart-ticket-not-issuer"; return null; }
                    SendRestartFact(source, Protocol.JoinTargetHost, Protocol.W203HostRestartTicket, Convert.ToHexString(ticket));
                    return source;
                case Protocol.W203HostRestartProof:
                    return RouteHostRestart(source, body, out why);
            }
        }
        if (downType == Protocol.W203Down && body.Length > Protocol.JoinHeaderLen && body[Protocol.JoinHeaderLen] == Protocol.W203Epoch)
        {
            if (!LootMsg.TryDecode(body.AsSpan(Protocol.JoinHeaderLen), out var epoch) ||
                !TryWorldEpochDirection(epoch.Text, out from, out announcedWorld))
            { why = "invalid-world-epoch"; return null; }
            if (announcedWorld != 0) HostAbsentRules.TryReadRun(epoch.Text, out announcedRun);
        }
        byte target = body[0];
        if (_clientHandler.AbsentHost is { } held)
        {
            // Only a matching declaration from the returning host can cross
            // the paused relay. Refused epochs must never update a peer's world.
            if (announcedWorld == 0 || Find(target) is not { } peer || ReferenceEquals(peer, source))
            { why = "host-absent"; return null; }
            if (!HostAbsentRules.SameReturn(held, source.IdentityKey, source.Name ?? "", announcedWorld, announcedRun))
            {
                if (_clientHandler.IsReturningHost(source)) source.NoteAnnouncement(0, Guid.Empty);
                why = "host-absent-wrong-world";
                return null;
            }
            source.NoteAnnouncement(announcedWorld, announcedRun);
            if (!_clientHandler.TryResumeHost(source))
            { why = "host-absent-awaiting-claim"; return null; }
            BroadcastCombatRole();
        }
        bool fromHost = _clientHandler.IsDamageAuthority(source);
        ClientSession? dest = null;
        switch (from)
        {
            case KcdMp.Wire.Protocol.JoinFrom.Joiner:
                if (fromHost) { why = "from-the-host"; return null; }
                dest = _clientHandler.DamageAuthority;
                if (dest is null) { why = "no-host"; return null; }
                if (target != KcdMp.Wire.Protocol.JoinTargetHost && target != dest.Id) { why = "target-not-host"; return null; }
                break;
            case KcdMp.Wire.Protocol.JoinFrom.Host:
                if (!fromHost) { why = "not-the-host"; return null; }
                dest = Find(target);
                break;
            default:
                dest = target == KcdMp.Wire.Protocol.JoinTargetHost ? _clientHandler.DamageAuthority : Find(target);
                break;
        }
        if (dest is null || ReferenceEquals(dest, source))
        {
            why = dest is null && _clientHandler.HostAbsent ? "host-absent" : "no-target";
            return null;
        }
        if (downType == Protocol.JoinStatusDown && body.Length == Protocol.JoinHeaderLen + 4 &&
            body[Protocol.JoinHeaderLen] == Protocol.JoinStateSession && !_clientHandler.ObserveHostMode(source))
        { why = "not-the-host"; return null; }
        if (announcedWorld != 0)
        {
            if (!_clientHandler.ObserveHostAnnouncement(source, announcedWorld, announcedRun))
            { why = "not-the-host"; return null; }
            source.ObserveWorldSyncEpoch(source.Id, announcedWorld);
            dest.ObserveWorldSyncEpoch(source.Id, announcedWorld);
        }
        if (fromHost && downType == Protocol.JoinStatusDown && body.Length >= Protocol.JoinHeaderLen + 46 &&
            body[Protocol.JoinHeaderLen] == Protocol.JoinQuestManifest)
            dest.CaptureJoinImage(source.Id, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1)),
                body.AsSpan(Protocol.JoinHeaderLen));
        dest.EnqueueSenderFact(downType, source.Id, body, HostStamp(source, senderTicks));
        return dest;
    }

    private ClientSession? RouteHostRestart(ClientSession source, byte[] body, out string why)
    {
        if (body[0] != Protocol.JoinTargetHost || !LootMsg.TryDecode(body.AsSpan(Protocol.JoinHeaderLen), out var proof) ||
            !HostRestartWire.TryProof(proof.Text, out var next, out var ticket))
        { why = "malformed-host-restart"; return null; }
        if (!_clientHandler.TryReopenHost(source, next, ticket, out var previous, out why)) return null;

        // Inform all current guests before enabling the host's ordinary world announcements.
        string notice = HostRestartWire.Notice(previous, next);
        foreach (var guest in Others(source)) SendRestartFact(guest, source.Id, Protocol.W203HostRestarted, notice);
        BroadcastCombatRole();
        return source; // Relay consumed the request. The ticket never goes to another peer.
    }

    private static void SendRestartFact(ClientSession target, byte source, byte kind, string text)
    {
        byte[] frame = new LootMsg(kind, 0, text).BuildUp(Protocol.W203Up, target.Id);
        target.EnqueueSenderFact(Protocol.W203Down, source, frame.AsSpan(3).ToArray());
    }

    private static bool TryWorldEpochDirection(string text, out Protocol.JoinFrom from, out uint announcedWorld)
    {
        from = Protocol.JoinFrom.Host;
        announcedWorld = 0;
        var words = text.Split('|');
        if (words.Length < 4 || words[0] != "v1" ||
            !uint.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint world) || world == 0 ||
            !uint.TryParse(words[2], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            words[3].Length is < 1 or > 24 || !words[3].All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        if (words[3] == "ack")
        {
            from = Protocol.JoinFrom.Joiner;
            return words.Length == 4;
        }
        if (words.Length > 4 && words[4] == "r1" &&
            (words.Length != 7 || !Guid.TryParseExact(words[5], "N", out var hostSession) || hostSession == Guid.Empty ||
                !ulong.TryParse(words[6], NumberStyles.None, CultureInfo.InvariantCulture, out ulong generation) || generation == 0))
            return false;
        announcedWorld = world;
        return true;
    }

    private ClientSession? Find(byte id)
    {
        foreach (var c in _clientHandler.GetClients())
            if (c.IsReady && c.Id == id) return c;
        return null;
    }

    /// <summary>
    /// WO-121: routes a PlayerHit v8 (0x44) to the victim it names, as 0x45 with
    /// the attacker's id. Unknown/departed victim or a hit on oneself: dropped.
    /// </summary>
    public void RoutePlayerHitV8(ClientSession source, byte[] body)
    {
        byte victimId = body[0];
        if (victimId == source.Id) return;
        foreach (var target in _clientHandler.GetClients())
            if (target.IsReady && target.Id == victimId)
            {
                target.EnqueuePlayerHitV8(source, body);
                return;
            }
    }

    internal void AnnouncePvpPeers(ClientSession source)
    {
        foreach (var peer in Others(source))
        {
            if (!peer.LinkPvpContact) continue;
            source.EnqueuePvpPeer(peer);
            peer.EnqueuePvpPeer(source);
        }
    }

    internal void BroadcastPvpLife(ClientSession source)
    {
        foreach (var peer in Others(source))
            if (peer.LinkPvpLife) peer.EnqueuePvpPeer(source);
    }

    /// <summary>
    /// Relays a PlayerDeathUp (0x23) to all other ready clients as a
    /// PlayerDeathDown (0x24) (WO-28 Flow C). Idempotent at the receiver.
    /// </summary>
    public void BroadcastPlayerDeath(ClientSession source)
    {
        foreach (var target in Others(source))
            target.EnqueuePlayerDeath(source.Id);
    }

    /// <summary>
    /// Tells every ready client whether it currently holds Rule 2's NPC→player
    /// damage authority (0x25, WO-28).
    ///
    /// Called whenever the connection set changes -- a join or a disconnect can
    /// both move the role. Sent unconditionally to everyone rather than only to
    /// the two clients whose answer changed: it is one byte on a rare event,
    /// and "tell everyone the current answer" cannot leave a client holding a
    /// stale yes, which is the failure that would actually hurt (two authorities
    /// at once is exactly the N-damage-streams problem the role exists to stop).
    /// </summary>
    public void BroadcastCombatRole()
    {
        lock (_combatRoleBroadcast)
        {
            _clientHandler.LogAuthorityDecision("combat-role");
            var authority = _clientHandler.DamageAuthority;
            foreach (var target in _clientHandler.GetClients().Where(c => c.IsReady))
                target.EnqueueCombatRole(ReferenceEquals(target, authority));
        }
    }

    /// <summary>
    /// Broadcasts a Disconnect (0x06) packet to all remaining clients so they can remove the ghost.
    /// </summary>
    public void BroadcastDisconnect(ClientSession disconnected)
    {
        foreach (var target in _clientHandler.GetClients().Where(c => c.IsReady))
            target.EnqueueDisconnect(disconnected.Id);
    }

    /// <summary>
    /// Sends Name (0x03) packets of all currently ready clients to <paramref name="newClient"/>.
    /// </summary>
    public void SendAllNamesTo(ClientSession newClient)
    {
        foreach (var c in Others(newClient))
            newClient.EnqueueName(c);
    }

    /// <summary>
    /// Sends a ReleaseVersion (0x1E, WO-19) packet about <paramref name="source"/>
    /// to all other ready clients -- mirrors <see cref="BroadcastName"/>. A
    /// no-op when the source's Handshake carried no release version.
    /// </summary>
    public void BroadcastReleaseVersion(ClientSession source)
    {
        if (source.ReleaseVersion is null) return;

        foreach (var target in Others(source))
            target.EnqueueReleaseVersion(source.Id, source.ReleaseVersion);
    }

    /// <summary>
    /// Sends ReleaseVersion (0x1E) packets of all currently ready clients that
    /// have one to <paramref name="newClient"/> -- mirrors <see cref="SendAllNamesTo"/>.
    /// </summary>
    public void SendAllReleaseVersionsTo(ClientSession newClient)
    {
        foreach (var c in Others(newClient))
            if (c.ReleaseVersion is not null)
                newClient.EnqueueReleaseVersion(c.Id, c.ReleaseVersion);
    }

    /// <summary>All ready clients except <paramref name="self"/>.</summary>
    private ClientSession[] Others(ClientSession self) =>
        [.. _clientHandler.GetClients().Where(c => c != self && c.IsReady)];
}
