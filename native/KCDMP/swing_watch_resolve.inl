// SPDX-License-Identifier: GPL-3.0-only
// Shared with the engine-free watcher fault fixture. Included inside the watcher namespace.
void w_switch_off(const char* site) {
    if (g_watchFaulted.exchange(true)) return;
    g_watchFaultSite = site;
    c_wFaults.fetch_add(1);
    logf("WO167-SHOWN switched OFF for the session -- a fault at %s (every queued swing counts as shown again, as in 0.48.2)", site);
    for (auto& w : g_watches) {
        if (w.timelineToken) timelineactions::observed(w.timelineToken, false);
        if (w.anim && same_swing_body(w.body)) w_release(w.anim);
    }
    g_watches.clear();
}

void w_resolve(SwingWatch& w, wo167rules::Seen s, double now) {
    const bool current = same_swing_body(w.body);
    if (w.timelineToken) timelineactions::observed(std::exchange(w.timelineToken, 0), current && s == wo167rules::Seen::Installed);
    // A fault leaves the effect of Release unknown. Cleanup must not retry this reference.
    void* anim = std::exchange(w.anim, nullptr);
    if (current && !w_release(anim)) { w_switch_off("wo167::watch_release"); return; }
    if (!current) { c_wNever.fetch_add(1, std::memory_order_relaxed); return; }
    (s == wo167rules::Seen::Installed ? c_wInstalled : c_wNever).fetch_add(1);
    SwingLast& l = g_swingSeen[w.body.eid];
    l = {w.body, s, now, static_cast<float>(now - w.t0)};
}
