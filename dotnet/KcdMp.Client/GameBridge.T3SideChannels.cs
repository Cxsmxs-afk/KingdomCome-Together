// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using KcdMp.Wire;

namespace KcdMp.Client;

public partial class GameBridge
{
    private sealed record T3SideValue(byte Source, float? Rain = null, string? Profile = null, ushort Blend = 0,
        HostCalendarSample? Calendar = null, long CalendarGeneration = 0);
    // Both weather encodings share one latest slot; an older profile must not overwrite a newer full sample.
    private const byte T3Clock = 0, T3Weather = 1, T3WeatherProfile = T3Weather;
    private readonly T3SideChannelQueue<T3SideValue> _t3SideChannels = new();
    private readonly AsyncLocal<T3SideChannelQueue<T3SideValue>.Lease?> _t3SideAmbient = new();
    private bool T3SideWorldWritable => _where == GameWhere.World && !OwnLoadExpected && !LoadGraceOwn &&
        !LinkHeld && LoadSequenceWritable && WorldSyncReady &&
        (_isDamageAuthority || (_joinedWorld && _jj is null));
    private T3SideChannelQueue<T3SideValue>.Lease T3SideLease() => _t3SideAmbient.Value ?? _t3SideChannels.Capture(_w206.World);
    private sealed class T3SideContext : IDisposable
    {
        private readonly GameBridge _owner;
        private readonly T3SideChannelQueue<T3SideValue>.Lease? _previous;
        public T3SideContext(GameBridge owner, T3SideChannelQueue<T3SideValue>.Lease lease)
        { _owner = owner; _previous = owner._t3SideAmbient.Value; owner._t3SideAmbient.Value = lease; }
        public void Dispose() => _owner._t3SideAmbient.Value = _previous;
    }
    private bool T3SideReady => _t3SideChannels.Ready(T3SideLease(), Environment.TickCount64) && T3SideWorldWritable;
    private void T3SideGuard(T3SideChannelQueue<T3SideValue>.Lease lease, bool requireReady = false)
    {
        ProcessorFrameScope.ThrowIfAbandoned();
        if (!_t3SideChannels.IsCurrent(lease) || lease.World != _w206.World || (requireReady && !T3SideReady))
            throw new OperationCanceledException("side channel belongs to an abandoned world/life", lease.Token);
    }
    private void T3SideChannelsInvalidate(string why) => _t3SideChannels.Invalidate(_w206.World, preserveGameplay: why == "role-change");
    private void T3SideChannelsGameplayStarted() => _t3SideChannels.GameplayStarted(_w206.World, Environment.TickCount64);
    private bool T3SideSource(byte source) => !_isDamageAuthority && source == (_jj?.Host ?? (_hostModeKnown ? _hostModeFrom : (byte)0xFF));

    /// <summary>The reader does no HTTP/native work. Clock bootstrap is cached immediately; only following is deferred.</summary>
    private bool T3TryDeferSideChannel(InFrame frame)
    {
        if (!T3SideChannelFrame.TryDecode(frame.Type, frame.Payload, WeatherBlendSeconds, out var message)) return false;
        var lease = T3SideLease();
        if (frame.Stamp != _w206.World || !T3SideSource(message.Source)) return true;
        if (message.Kind == Protocol.W164Clock)
        {
            if (CacheHostCalendar(message.Source, message.Text) is not { } clock) return true;
            _t3SideChannels.Put(T3Clock, new(message.Source, Calendar: clock.Sample, CalendarGeneration: clock.Generation), lease);
        }
        else
        {
            if (!config.WeatherSyncEnabled) return true;
            RememberRecoveryWeather(frame, message);
            var request = Volatile.Read(ref _worldReceiver)?.Permit?.Request ?? Volatile.Read(ref _joinCalendarRequest);
            if (message.Profile is { } live && request != null && request.WeatherCutWorld != 0 &&
                request.Host == message.Source && ReferenceEquals(request.Link, _w213Stream) &&
                frame.Stamp == request.WeatherCutWorld && WeatherNamePattern.IsMatch(live))
            {
                lock (request.WeatherGate)
                {
                    if (request.WeatherProfile != live || request.WeatherRevision == 0)
                    {
                        request.WeatherRevision++;
                        request.WeatherProfile = live;
                        request.WeatherBlend = message.Blend;
                        request.WeatherAttempts = 0;
                        request.WeatherNextAttempt = 0;
                        request.WeatherFinished = request.WeatherWriterReturned = false;
                    }
                }
            }
            _t3SideChannels.Put(T3Weather, new(message.Source, message.Rain, message.Profile, message.Blend), lease);
            if (!LoadSequenceWritable && message.Profile is { } profile) LoadSequenceWeather(profile, "deferred");
        }
        T3Increment("deferred_sidechannel");
        return true;
    }

    private async Task T3DrainSideChannels(CancellationToken ct)
    {
        using var caller = ProcessorFrameScope.Link(ct);
        var receiver = Volatile.Read(ref _worldReceiver);
        var permit = receiver?.Permit;
        bool boundWeather = receiver != null && permit != null && Volatile.Read(ref permit.Request.WeatherScope) != null &&
            WorldSyncCurrent(receiver) && !receiver.Failed && !permit.Request.WeatherLife.IsCancellationRequested && T3SideSource(permit.Request.Host);
        if (boundWeather && T3SideReady && permit!.Join.Phase == "in")
            await DrainJoinWeatherAsync(receiver!, permit, ct);
        foreach (var work in _t3SideChannels.Take(_w206.World, Environment.TickCount64, T3SideWorldWritable))
        {
            using var context = new T3SideContext(this, work.Lease);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ProcessorFrameScope.CurrentToken, work.Lease.Token);
            using var scope = ProcessorFrameScope.Link(linked.Token);
            T3SideGuard(work.Lease, true);
            var value = work.Value;
            if (boundWeather && value.Profile != null) value = value with { Profile = null };
            if (work.Kind == T3Clock && value.Calendar is { } calendar)
            {
                if (!HostCalendarOwned) await ResumeHostCalendarAsync(calendar, value.CalendarGeneration);
                T3SideGuard(work.Lease, true);
                if (HostCalendarOwned) await UpdateHostCalendarAsync(calendar, value.CalendarGeneration);
            }
            else if (work.Kind == T3Weather && value.Rain is float rain)
                await Wo166OnHostWeatherAsync(rain, value.Profile);
            else if (value.Profile is string profile)
            {
                await Wo151OnHostWeatherAsync(profile);
                T3SideGuard(work.Lease, true);
                await T3ApplyWeatherProfileAsync(profile, value.Blend);
            }
            T3SideGuard(work.Lease, true);
        }
    }

    private async Task DrainJoinWeatherAsync(WorldSyncReceiver receiver, JoinImagePermit permit, CancellationToken ct)
    {
        var request = permit.Request;
        long revision;
        string profile;
        ushort blend;
        int attempt;
        lock (request.WeatherGate)
        {
            if (request.WeatherFinished || request.WeatherAttempts >= 3 || request.WeatherProfile == null ||
                Environment.TickCount64 < request.WeatherNextAttempt) return;
            revision = request.WeatherRevision;
            profile = request.WeatherProfile;
            blend = request.WeatherBlend;
            attempt = ++request.WeatherAttempts;
            request.WeatherNextAttempt = Environment.TickCount64 + 2000;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, receiver.Stop.Token, T3SideLease().Token);
        bool Current() => !request.WeatherLife.IsCancellationRequested && !stop.IsCancellationRequested && WorldSyncCurrent(receiver) && !receiver.Failed &&
            ReferenceEquals(receiver.Permit, permit) && ReferenceEquals(_w213Stream, request.Link) &&
            T3SideReady && T3SideSource(request.Host) && permit.Join.Phase == "in" &&
            Interlocked.Read(ref request.WeatherRevision) == revision;
        if (!Current()) return;
        bool called = false;
        try
        {
            await Wo151OnHostWeatherAsync(profile);
            if (!Current() || _w151WeatherGate != profile) return;
            called = await T3ApplyWeatherProfileAsync(profile, blend, request.WeatherScope, receiver.Scope.Generation, revision, stop.Token);
        }
        finally
        {
            lock (request.WeatherGate)
            {
                if (revision == request.WeatherRevision)
                {
                    request.WeatherWriterReturned = called;
                    request.WeatherFinished = called || attempt == 3;
                    if (!called && attempt == 3 && Current() && _joinUiState == "in")
                        SetJoinUi("in", "Host weather profile delayed. The blend request could not be confirmed.", showForMs: 15000);
                    LoadSequenceWeather(profile, called ? "writer-returned" : attempt == 3 ? "writer-unconfirmed" : "retry-pending");
                }
            }
        }
    }

    private async Task<bool> T3ApplyWeatherProfileAsync(string profile, ushort blendSec, string? joinScope = null,
        ulong generation = 0, long revision = 0, CancellationToken ct = default)
    {
        ProcessorFrameScope.ThrowIfAbandoned();
        var lease = T3SideLease();
        T3SideGuard(lease);
        if (!WeatherNamePattern.IsMatch(profile)) return false;
        if (!T3SideReady)
        {
            if (joinScope != null) return false;
            _t3SideChannels.Put(T3WeatherProfile, new(0, Profile: profile, Blend: blendSec), lease);
            LoadSequenceWeather(profile, "deferred");
            T3Increment("deferred_sidechannel"); return false;
        }
        if (joinScope != null)
        {
            string args = FormattableString.Invariant($"\"{generation}\",\"{joinScope}\",\"{revision:X16}\",\"{profile}\",{blendSec}");
            if (await AskModAsync("KCD2MP_JoinWeatherCall", 700, args, ct, requireActiveLog: true) != "writer-returned") return false;
            T3SideGuard(lease, true);
            _lastAppliedWeatherProfile = profile;
            return true;
        }
        if (profile == _lastAppliedWeatherProfile) return true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ProcessorFrameScope.CurrentToken, lease.Token);
        using var scope = ProcessorFrameScope.Link(linked.Token);
        T3SideGuard(lease, true);
        await GameCalls.ExecuteNowAsync(string.Create(CultureInfo.InvariantCulture,
            $"if KCD2MP_ApplyWeather then KCD2MP_ApplyWeather(\"{profile}\",{blendSec}) end"), linked.Token);
        T3SideGuard(lease, true);
        _lastAppliedWeatherProfile = profile;
        LoadSequenceWeather(profile, "applied");
        Console.WriteLine($"[weather] applied profile '{profile}' blend={blendSec}");
        return true;
    }
}
