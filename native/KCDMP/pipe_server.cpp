// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
#include "crash_capture.h"
#include "pipe_server.h"
#include "reader_binding.h"
#include "wo208.h"
#include "wo216.h"
#include "wo209.h"
#include "wo214.h"
#include "mannequin_read.h"
#include "local_state.h"
#include "npc_scan.h"
#include "main_thread.h"
#include "engine.h"
#include "rttr_abi.h"
#include "combat_swing.h"
#include "combat_actions.h"
#include "npc_death_release.h"
#include "npcstate.h"
#include "lua_closure.h"
#include "script_context.h"
#include "concept_read.h"
#include "respawn.h"
#include "p5_marker.h"
#include "p6_missile.h"
#include "p6_render_rules.h"
#include "rp_measure.h"
#include "rp_timeline_actions.h"
#include "load_sequence.h"
#include "dialog_vote_rules.h"
#include "respawn_actions.h"
#include "npc_drive.h"
#include "motion.h"
#include "hits.h"
#include "npc_trace.h"
#include "npcprov.h"
#include "join_native.h"
#include "p4.h"
#include "savelist.h"
#include "pipe_outbox.h"
#include "pipe_control_reader.h"
#include "edge_lanes.h"
#include "edge_lanes_rules.h"
#include "leash.h"
#include "wo131.h"
#include "wo187.h"
#include "wo132.h"
#include "wo166.h"
#include "wo137.h"
#include "weather.h"
#include "wo138.h"
#include "wo139.h"
#include "wo140.h"
#include "wo141.h"
#include "wo195.h"
#include "wo143.h"
#include "wo210_hit.h"
#include "fault_guard.h"
#include "wo147.h"
#include "wo151.h"
#include "wo163.h"
#include "wo178.h"
#include "wo203.h"
#include "wo213.h"
#include "wo201.h"
#include "buffs.h"
#include "instance.h"
#include "wo206.h"
#include "wo218_rules.h"
#include "wo221.h"
#include "wo215.h"
#include "body_order.h"
#include "wo200.h"
#include "wo197.h"
#include "wo173.h"
#include "log.h"

#include <windows.h>
#include <array>
#include <atomic>
#include <condition_variable>
#include <cmath>
#include <cstring>
#include <algorithm>
#include <unordered_map>
#include <deque>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace kcdmp::pipe {

namespace {

// WO-206 A.2: \\.\pipe\kcdmp for players; \\.\pipe\kcdmp-<id> for a test-bench copy (instance.h).
const char* pipe_name() { return instance::pipe_name().c_str(); }

std::atomic<bool>   g_running{false};
std::atomic<bool>   g_connected{false};
std::atomic<HANDLE> g_pipe{INVALID_HANDLE_VALUE};
uint8_t             g_seq = 0;
std::atomic<uint64_t> g_connGen{0};

enum class Priority { Normal, Realtime, Admission };
struct EdgeReplyCapture {
    uint8_t type = 0;
    std::vector<uint8_t> frame;
};
thread_local EdgeReplyCapture* t_edgeReply = nullptr;

struct Tx {
    std::mutex mutex;
    std::condition_variable cv;
    pipeout::Outbox queue;
    std::deque<std::vector<uint8_t>> edgeRealtime, edgeAdmission;
    size_t edgeBytes = 0;
    unsigned edgeTurn = 0;
    std::array<hits::PvpTrace, 64> pvpTraces{};
    size_t pvpTraceHead = 0, pvpTraceCount = 0;
    std::atomic<uint64_t> pvpTraceDropped{0};
    HANDLE handle = INVALID_HANDLE_VALUE;
    uint64_t generation = 0;
    bool connected = false, writing = false, failed = false;
} g_tx;

// The pipe is duplex and both directions are in use at once: the serve loop
// parks in a read while the game thread pushes hits out. On a *synchronous*
// handle the I/O manager serialises every request against the file object, so
// that write would queue behind the parked read and never issue -- the read is
// waiting on the agent, which is waiting on the write. That deadlock is what
// silently swallowed every outbound LocalHit. Hence FILE_FLAG_OVERLAPPED on the
// handle and an explicit OVERLAPPED per operation here; a lock is still needed,
// but only to keep two writers from interleaving their frames.
struct Op {
    OVERLAPPED ov{};
    Op()  { ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr); }
    ~Op() { if (ov.hEvent) CloseHandle(ov.hEvent); }
    Op(const Op&) = delete;
    Op& operator=(const Op&) = delete;
};

bool write_physical(HANDLE h, const void* data, DWORD len) {
    const auto* p = static_cast<const BYTE*>(data);
    Op op;
    if (!op.ov.hEvent) return false;
    DWORD done = 0;
    while (done < len) {
        DWORD n = 0;
        ResetEvent(op.ov.hEvent);
        if (!WriteFile(h, p + done, len - done, &n, &op.ov)) {
            if (GetLastError() != ERROR_IO_PENDING) return false;
            // Only the writer thread waits. A dead/stalled agent cannot hold a game frame.
            if (WaitForSingleObject(op.ov.hEvent, 2000) != WAIT_OBJECT_0) {
                CancelIoEx(h, &op.ov);
                GetOverlappedResult(h, &op.ov, &n, TRUE); // reclaim OVERLAPPED only after cancellation completes
                SetLastError(ERROR_TIMEOUT);
                return false;
            }
            if (!GetOverlappedResult(h, &op.ov, &n, FALSE)) return false;
        }
        if (n == 0) return false;
        done += n;
    }
    return true;
}

bool enqueue_raw(HANDLE h, const void* data, size_t len, uint64_t generation, Priority priority = Priority::Normal) {
    const auto* p = static_cast<const uint8_t*>(data);
    if (t_edgeReply && len >= 3 && p[0] == t_edgeReply->type) {
        t_edgeReply->frame.assign(p, p + len);
        return true;
    }
    std::lock_guard<std::mutex> lock(g_tx.mutex);
    if (h != g_tx.handle || !pipeout::same_connection(generation, g_tx.generation, g_tx.connected) || g_tx.failed) {
        SetLastError(ERROR_BROKEN_PIPE); return false;
    }
    bool ok = false;
    if (priority == Priority::Normal) {
        ok = g_tx.queue.push_wire(std::vector<uint8_t>(p, p + len));
    } else if (len <= pipeout::Outbox::kReliableBytes - g_tx.edgeBytes) {
        auto& queue = priority == Priority::Admission ? g_tx.edgeAdmission : g_tx.edgeRealtime;
        queue.emplace_back(p, p + len);
        g_tx.edgeBytes += len;
        ok = true;
    }
    if (!ok) { g_tx.failed = true; SetLastError(ERROR_NOT_ENOUGH_MEMORY); } // explicit failure, never a silently missing reliable event
    g_tx.cv.notify_one();
    return ok;
}

void clear_tx() {
    g_tx.queue.clear();
    g_tx.edgeAdmission.clear();
    g_tx.edgeRealtime.clear();
    g_tx.edgeBytes = 0;
    g_tx.edgeTurn = 0;
}

bool pop_tx(std::vector<uint8_t>& frame) {
    auto* edgeQueue = !g_tx.edgeAdmission.empty() ? &g_tx.edgeAdmission : &g_tx.edgeRealtime;
    if (edgeQueue->empty() || (g_tx.edgeAdmission.empty() && g_tx.edgeTurn >= 32 && !g_tx.queue.empty())) {
        g_tx.edgeTurn = 0;
        return g_tx.queue.pop(&frame);
    }
    frame = std::move(edgeQueue->front());
    edgeQueue->pop_front();
    g_tx.edgeBytes -= frame.size();
    ++g_tx.edgeTurn;
    return true;
}

void tx_connected(HANDLE h) {
    std::lock_guard<std::mutex> lock(g_tx.mutex);
    clear_tx();
    g_tx.handle = h; g_tx.generation = g_connGen.load(); g_tx.connected = true; g_tx.failed = false;
}
void tx_disconnected(HANDLE h) {
    std::unique_lock<std::mutex> lock(g_tx.mutex);
    g_tx.connected = false;
    CancelIoEx(h, nullptr);
    g_tx.cv.notify_all();
    // Pipe thread only: no CloseHandle while the writer owns an OVERLAPPED on it.
    g_tx.cv.wait(lock, [] { return !g_tx.writing; });
    clear_tx(); g_tx.handle = INVALID_HANDLE_VALUE;
}
void write_loop() {
    for (;;) {
        std::vector<uint8_t> frame;
        HANDLE h = INVALID_HANDLE_VALUE;
        uint64_t generation = 0;
        bool failed = false, write = false;
        hits::PvpTrace trace{};
        {
            std::unique_lock<std::mutex> lock(g_tx.mutex);
            g_tx.cv.wait(lock, [] { return !g_running || g_tx.pvpTraceCount || (g_tx.connected &&
                (g_tx.failed || !g_tx.queue.empty() || !g_tx.edgeAdmission.empty() || !g_tx.edgeRealtime.empty())); });
            if (!g_running) break;
            if (g_tx.pvpTraceCount) {
                trace = g_tx.pvpTraces[g_tx.pvpTraceHead];
                g_tx.pvpTraceHead = (g_tx.pvpTraceHead + 1) % g_tx.pvpTraces.size();
                --g_tx.pvpTraceCount;
            }
            if (g_tx.connected) {
                h = g_tx.handle; generation = g_tx.generation; failed = g_tx.failed;
                write = failed || pop_tx(frame);
                g_tx.writing = write;
            }
        }
        if (write) {
            bool report = false;
            const bool ok = !failed && write_physical(h, frame.data(), static_cast<DWORD>(frame.size()));
            const DWORD error = ok ? 0 : (failed ? ERROR_NOT_ENOUGH_MEMORY : GetLastError());
            {
                std::lock_guard<std::mutex> lock(g_tx.mutex);
                if (!ok && pipeout::same_connection(generation, g_tx.generation, g_tx.connected)) {
                    g_tx.connected = false; g_tx.failed = true;
                    CancelIoEx(h, nullptr); // wake serve() and let its normal disconnect path reconcile the session
                    report = true;
                }
                g_tx.writing = false;
            }
            g_tx.cv.notify_all();
            if (report) logf("PIPE: outbound connection failed (%s, error=%lu); queued reliable data requires session recovery", failed ? "queue full" : "write", error);
        }
        if (trace.result) {
            hits::log_pvp_trace(trace);
            const auto dropped = g_tx.pvpTraceDropped.exchange(0, std::memory_order_relaxed);
            if (dropped)
                logf("WO121-HITS trace_dropped=%llu reason=writer-busy-or-full", static_cast<unsigned long long>(dropped));
        }
    }
}

bool read_all(HANDLE h, void* data, DWORD len) {
    auto* p = static_cast<BYTE*>(data);
    Op op;
    if (!op.ov.hEvent) return false;
    DWORD done = 0;
    while (done < len) {
        DWORD n = 0;
        ResetEvent(op.ov.hEvent);
        if (!ReadFile(h, p + done, len - done, &n, &op.ov)) {
            if (GetLastError() != ERROR_IO_PENDING) return false;
            if (!GetOverlappedResult(h, &op.ov, &n, TRUE)) return false;
        }
        if (n == 0) return false;
        done += n;
    }
    return true;
}

// Head and body go out as one write so a frame cannot be split across two I/O
// operations. Byte-mode pipes do not require it, but it removes the question.
bool send_frame(HANDLE h, uint8_t type, const void* payload, uint16_t len, uint64_t generation = ~0ull) {
    if (generation == ~0ull) generation = g_connGen.load();
    BYTE frame[3 + 1024];
    if (len > sizeof(frame) - 3) return false;
    frame[0] = type;
    frame[1] = static_cast<BYTE>(len & 0xFF);
    frame[2] = static_cast<BYTE>((len >> 8) & 0xFF);
    if (len) std::memcpy(frame + 3, payload, len);
    return enqueue_raw(h, frame, 3u + len, generation);
}

// WO-218 A.1: a frame over send_frame's 1 KB (the batch's reply), head and body in one write.
bool send_big(HANDLE h, uint8_t type, const void* payload, size_t len, uint64_t generation = ~0ull) {
    if (generation == ~0ull) generation = g_connGen.load();
    if (len > 0xFFFF) return false;
    std::vector<BYTE> frame(3 + len);
    frame[0] = type;
    frame[1] = static_cast<BYTE>(len & 0xFF);
    frame[2] = static_cast<BYTE>((len >> 8) & 0xFF);
    if (len) std::memcpy(frame.data() + 3, payload, len);
    return enqueue_raw(h, frame.data(), frame.size(), generation);
}

// Producer ordering only: every protected send copies/appends to the outbox.
// The sole writer thread performs I/O without this lock or the queue mutex.
CRITICAL_SECTION g_write_lock;
bool             g_write_lock_ready = false;

void send_local_hit(const unsigned char guid[16], void* soul, float health_delta, float stamina_delta, bool died) {
    const uint64_t generation = g_connGen.load();
    if(p6::filter_sample(soul,guid,&health_delta,&stamina_delta))return; // one known missile contact has one typed route
    // WO-147: the sampler hands over the soul it measured (the old per-hit soul-list walk is gone), and a
    // stamina drop is kept only for the player's own blow (an NPC's swings and blocks cost it stamina too).
    const bool byPlayer = soul && hits::hit_by_player(soul, 1.5);
    if (!byPlayer) stamina_delta = 0.0f;
    if (health_delta <= 0.0f && stamina_delta <= 0.0f) return;   // a stamina drop nobody's blow explains
    // Log the detection before the connectivity check, so a missing agent looks
    // different from a missed hit.
    logf("PIPE: LocalHit %.2f st %.2f%s%s guid=%02X%02X%02X%02X-...%s",
         health_delta, stamina_delta, died ? " (fatal)" : "", byPlayer ? " by the player" : "",
         guid[3], guid[2], guid[1], guid[0],
         g_connected ? "" : "  [no agent attached, not sent]");
    if (!g_connected || g_pipe == INVALID_HANDLE_VALUE) return;
    // WO-86: the `died` bit the sampler has computed since WO-4 used to stop
    // right here -- the frame carried guid+stamina+health and nothing else, so
    // the agent could never tell a killing blow from a chip and no client ever
    // put an NPC death on the wire. Appended as a trailing byte: an agent that
    // predates it reads the first 24 bytes exactly as before.
    // WO-121: byte 25 -- the local player landed this hit (the combat-hit
    // chokepoint saw it within 1.5 s): the NPC's authority books the peer's
    // avatar as the attacker. An older agent reads 25 bytes and stops.
    unsigned char body[16 + 4 + 4 + 1 + 1];
    std::memcpy(body, guid, 16);
    std::memcpy(body + 16, &stamina_delta, 4);
    std::memcpy(body + 20, &health_delta, 4);
    body[24] = died ? 1 : 0;
    body[25] = byPlayer ? 1 : 0;
    EnterCriticalSection(&g_write_lock);
    const bool sent = send_frame(g_pipe, kLocalHit, body, sizeof(body), generation);
    const DWORD err = sent ? 0 : GetLastError();
    LeaveCriticalSection(&g_write_lock);
    // A failed write used to be indistinguishable from a delivered one, which is
    // how a deadlocked send looked like a working one for so long.
    if (!sent) logf("PIPE: LocalHit enqueue failed: %lu", err);
}

// WO-113: unsolicited respawn frames, written from the game thread under the
// same write lock as LocalHit. A missing agent is logged by respawn.cpp's own
// lines; here only a failed write is.
void send_unsolicited(uint8_t type, const void* body, uint16_t len, const char* what, uint64_t expectedConnection = 0) {
    const uint64_t generation = g_connGen.load();
    if (!g_connected || (expectedConnection && generation + 1 != expectedConnection) || g_pipe == INVALID_HANDLE_VALUE) return;
    EnterCriticalSection(&g_write_lock);
    const bool sent = send_frame(g_pipe, type, body, len, generation);
    const DWORD err = sent ? 0 : GetLastError();
    LeaveCriticalSection(&g_write_lock);
    if (!sent && what) logf("PIPE: %s enqueue failed: %lu", what, err);
}

// ---- WO-218 A.1: the pipe's batch (wo218_rules.h) -------------------------------------------------------------------------------
KCDMP_FAULT_CALL(g_siteBatchSub, "pipe::batch request");

double w218_now_us() {
    static double usPerTick = [] { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return 1e6 / static_cast<double>(f.QuadPart); }();
    LARGE_INTEGER c;
    QueryPerformanceCounter(&c);
    return static_cast<double>(c.QuadPart) * usPerTick;
}

std::mutex g_edgeMutex;
std::condition_variable g_edgeCv;
edgelanes::Queue g_edgeQueue;
edgelanes::PendingNotices g_edgeNotices;
std::atomic<uint64_t> g_edgeBusy{0};
rpmeasure::detail::Histogram g_edgeRt, g_edgeBulk; // Main thread only.

struct EdgeProbe {
    uint64_t connection = 0, scope = 0, lastRtFrame = 0;
    uint32_t nonce = 0, frames = 0, offeredFrames = 0;
    uint32_t rtAccepted = 0, bulkAccepted = 0, rt = 0, bulk = 0, busy = 0, rtBeforeBulk = 0;
    bool ordered = true;
    rpmeasure::detail::Histogram rtAge, bulkAge;
} g_edgeProbe;

int64_t edge_qpc() {
    LARGE_INTEGER q{};
    return QueryPerformanceCounter(&q) ? q.QuadPart : 0;
}

double edge_ms_per_tick() {
    static const double msPerTick = [] {
        LARGE_INTEGER frequency{};
        return QueryPerformanceFrequency(&frequency) && frequency.QuadPart > 0 ? 1000.0 / frequency.QuadPart : 0.0;
    }();
    return msPerTick;
}

void edge_observe(rpmeasure::detail::Histogram& histogram, int64_t firstByte) {
    if (firstByte <= 0) return;
    const double msPerTick = edge_ms_per_tick();
    const int64_t now = edge_qpc();
    uint32_t ms = 0;
    if (msPerTick > 0.0 && now >= firstByte &&
        rpmeasure::detail::rounded_measurement(static_cast<double>(now - firstByte) * msPerTick, ms))
        histogram.add(ms);
}

edgelanes::NoticeClock::time_point edge_deadline(int64_t firstByte) {
    const auto now = edgelanes::NoticeClock::now();
    const int64_t tick = edge_qpc();
    if (firstByte <= 0 || tick < firstByte) return now + edgelanes::kPendingAfter;
    const double elapsedMs = static_cast<double>(tick - firstByte) * edge_ms_per_tick();
    const double remainingMs = (std::max)(0.0, static_cast<double>(edgelanes::kPendingAfter.count()) - elapsedMs);
    return now + std::chrono::microseconds(static_cast<int64_t>(remainingMs * 1000.0));
}

bool edge_reply(HANDLE h, uint64_t generation, uint32_t id, edgelanes::Status status,
                const std::vector<uint8_t>* previous = nullptr, bool rt = false) {
    const auto n = previous && previous->size() >= 3 ? previous->size() - 3 : 0;
    const size_t size = edgelanes::kReplyHeader + n;
    if (size > 0xFFFF) return false;
    std::vector<uint8_t> frame(3 + size);
    frame[0] = edgelanes::kReply;
    frame[1] = static_cast<uint8_t>(size);
    frame[2] = static_cast<uint8_t>(size >> 8);
    edgelanes::put_u32(frame.data() + 3, id);
    frame[7] = static_cast<uint8_t>(status);
    frame[8] = previous ? (*previous)[0] : 0;
    if (n) std::memcpy(frame.data() + 9, previous->data() + 3, n);
    const Priority priority = status != edgelanes::Status::Completed ? Priority::Admission
                            : rt ? Priority::Realtime : Priority::Normal;
    return enqueue_raw(h, frame.data(), frame.size(), generation, priority);
}

void edge_notify_loop() {
    using namespace edgelanes;
    std::unique_lock<std::mutex> lock(g_edgeMutex);
    while (g_running) {
        const auto deadline = g_edgeNotices.next();
        if (!deadline) {
            g_edgeCv.wait(lock);
            continue;
        }
        const auto now = NoticeClock::now();
        if (*deadline > now) {
            // A Windows wait may round up to one scheduler tick. Use an
            // absolute deadline and a short requested wait for headroom.
            g_edgeCv.wait_until(lock, (std::min)(*deadline, now + kNoticeWaitSlice));
            continue;
        }
        const auto due = g_edgeNotices.take_due(now);
        if (!due || !g_connected || due->connection != g_connGen.load()) continue;
        // Serialize advisory enqueue with the terminal's accounting. The
        // outbox sends admission notices before completion replies.
        if (edge_reply(g_pipe.load(), due->connection, due->id, Status::Pending))
            g_edgeBusy.fetch_add(1, std::memory_order_relaxed);
    }
}

bool edge_finish(HANDLE h, uint64_t generation, uint32_t id, edgelanes::Status status,
                 const std::vector<uint8_t>* response = nullptr, bool rt = false) {
    {
        std::lock_guard<std::mutex> lock(g_edgeMutex);
        if (!g_edgeNotices.finish({generation, id})) return false;
    }
    return edge_reply(h, generation, id, status, response, rt);
}

bool edge_admit(HANDLE h, uint64_t generation, const pipecontrol::Frame& outer) {
    using namespace edgelanes;
    const uint32_t id = outer.body.size() >= 4 ? read_u32(outer.body.data()) : 0;
    const auto reject = [&](Status status) {
        {
            std::lock_guard<std::mutex> lock(g_edgeMutex);
            if (!id || g_edgeNotices.contains(id)) return false;
        }
        return edge_reply(h, generation, id, status);
    };
    Request request;
    if (!decode(outer, request)) return reject(Status::Invalid);
    const uint8_t nested = request.frame.type;
    const bool lifecycle = nested == kWo163 && !request.frame.body.empty() &&
                           (request.frame.body[0] == wo216::kOpLifecycle || request.frame.body[0] == loadsequence::kOp ||
                            request.frame.body[0] == pipecontrol::kEdgeCapabilities);
    const bool latest = nested == kSetPartner || nested == kReadBodyState || nested == kReadLocalState;
    const bool presentation = nested == kTimedAction || nested == kTimedPose || nested == kTimelineConfig ||
                              nested == kRemoteRelocation || nested == kCombatEvent || nested == kRangedHand;
    const bool bulk = nested == kProbe || nested == kCombatRow;
    if (lifecycle || (nested > kPinLabel && nested != kRawPose && !bulk && !presentation) ||
        (request.lane == Lane::Latest && !latest) ||
        ((nested == kRawPose || presentation) && request.lane != Lane::Realtime) || (bulk && request.lane != Lane::Bulk))
        return reject(Status::Unsupported);
    if (nested != kRawPose && !pipecontrol::complete_payload_allowed(request.frame))
        return reject(Status::Invalid);
    request.connection = generation;
    const auto deadline = edge_deadline(outer.readerQpc);
    bool accepted = false;
    uint32_t superseded = 0;
    {
        std::lock_guard<std::mutex> lock(g_edgeMutex);
        // A second reply on an active ID would change the result of the
        // original request. Close this malformed stream instead.
        if (g_edgeNotices.contains(id)) return false;
        accepted = g_edgeQueue.push(std::move(request), superseded);
        if (accepted) {
            if (superseded && !g_edgeNotices.finish({generation, superseded})) return false;
            g_edgeNotices.admit({generation, id}, deadline);
        }
    }
    if (!accepted) {
        const bool sent = edge_reply(h, generation, id, Status::Busy);
        if (sent) g_edgeBusy.fetch_add(1, std::memory_order_relaxed);
        return sent;
    }
    g_edgeCv.notify_one();
    return superseded == 0 || edge_reply(h, generation, superseded, Status::Superseded);
}

bool edge_probe_begin(uint32_t nonce, uint32_t frames, uint64_t generation, uint64_t observation) {
    char env[2]{};
    if (GetEnvironmentVariableA("KCDMP_TEST_LANES", env, sizeof env) != 1 || env[0] != '1' ||
        g_edgeProbe.nonce || !nonce || !frames || frames > 600 || generation != g_connGen.load() ||
        observation != wo216::lifecycle_observation_stamp()) return false;
    g_edgeProbe = {};
    g_edgeProbe.nonce = nonce;
    g_edgeProbe.frames = frames;
    g_edgeProbe.connection = generation;
    g_edgeProbe.scope = observation;
    return true;
}

void edge_probe_finish(bool valid) {
    auto& p = g_edgeProbe;
    const auto rt = p.rtAge.summary();
    const auto bulk = p.bulkAge.summary();
    logf("MP-LANES nonce=%u frames=%u rt_offered=%u bulk_offered=%u rt=%u bulk=%u busy=%u rt_before_bulk=%u "
         "ordered=%u rt_p95_ms=%u rt_max_ms=%u bulk_p95_ms=%u valid=%u",
         p.nonce, p.offeredFrames, p.offeredFrames * edgelanes::kRtPerFrame, p.offeredFrames * edgelanes::kBulkPerFrame,
         p.rt, p.bulk, p.busy, p.rtBeforeBulk, p.ordered ? 1u : 0u, rt.p95, rt.max, bulk.p95, valid ? 1u : 0u);
    p.nonce = 0;
}

void edge_probe_maybe_finish() {
    const auto& p = g_edgeProbe;
    if (p.nonce && p.offeredFrames == p.frames && p.rt == p.rtAccepted && p.bulk == p.bulkAccepted)
        edge_probe_finish(p.scope == wo216::lifecycle_observation_stamp() && p.connection == g_connGen.load() &&
                          g_connected && p.rtAge.summary().observed == p.rt && p.bulkAge.summary().observed == p.bulk);
}

void edge_probe_offer() {
    using namespace edgelanes;
    auto& p = g_edgeProbe;
    if (!p.nonce) return;
    if (p.connection != g_connGen.load() || p.scope != wo216::lifecycle_observation_stamp() || !g_connected) {
        {
            std::lock_guard<std::mutex> lock(g_edgeMutex);
            g_edgeQueue.clear_probe();
        }
        edge_probe_finish(false);
        return;
    }
    if (p.offeredFrames < p.frames) {
        const int64_t arrived = edge_qpc();
        std::lock_guard<std::mutex> lock(g_edgeMutex);
        const auto offer = [&](Lane lane, unsigned count, uint32_t& accepted) {
            for (unsigned i = 0; i < count; ++i) {
                Request item;
                item.probe = true;
                item.connection = p.connection;
                item.frame.readerQpc = arrived;
                item.id = accepted + 1;
                item.lane = lane;
                uint32_t superseded = 0;
                if (g_edgeQueue.push(std::move(item), superseded)) ++accepted;
                else ++p.busy;
            }
        };
        offer(Lane::Realtime, kRtPerFrame, p.rtAccepted);
        offer(Lane::Bulk, kBulkPerFrame, p.bulkAccepted);
        ++p.offeredFrames;
    }
    edge_probe_maybe_finish();
}

void edge_probe_work(const edgelanes::Request& request, bool rt) {
    auto& p = g_edgeProbe;
    if (!p.nonce) return;
    const uint64_t frame = main_thread::frame_count();
    if (rt) {
        edge_observe(p.rtAge, request.frame.readerQpc);
        p.ordered &= request.id == ++p.rt;
        p.lastRtFrame = frame;
    } else {
        edge_observe(p.bulkAge, request.frame.readerQpc);
        p.ordered &= request.id == ++p.bulk;
        if (p.lastRtFrame == frame) ++p.rtBeforeBulk;
    }
    edge_probe_maybe_finish();
}

using LoadAccess = loadsequence::Access;
constexpr uint8_t kLoadRefused = 20;
thread_local uint64_t t_loadStamp = 0;
thread_local LoadAccess t_loadAccess = LoadAccess::Read;

LoadAccess load_access(uint8_t type, const uint8_t* body, size_t n) {
    const uint8_t op = n ? body[0] : 0;
    switch (type) {
        case kApplyDamage: case kApplyDeath: case kSetFactionHostile: case kGhostSwing:
        case kAvatarEvent: case kAttributedDamage: case kApplyPvpHit: case kNpcHold:
        case kNpcSamples: case kLeashSample: case kSetPartner:
        case edgelanes::kRawPose: case edgelanes::kTimedPose: case edgelanes::kTimedAction:
        case edgelanes::kRemoteRelocation: case edgelanes::kCombatEvent: case edgelanes::kCombatRow: case edgelanes::kRangedHand:
            return LoadAccess::Live;
        case kJoinPlace: case kGhostIsolate: case kMirrorGrave:
            return LoadAccess::Setup;
        case kNpcBind:
            return op ? LoadAccess::Setup : LoadAccess::Control;
        case kSetSession: case kSetRespawn: case kJoinGuard: case kMotionConfig:
        case kHitsConfig: case kNpcConfig: case edgelanes::kTimelineConfig:
            return LoadAccess::Control;
        case kWo131:
            if (op == wo131::kOpCopyGuard) return n > 1 && body[1] >= wo131::kGuardKnockout ? LoadAccess::Live : LoadAccess::Setup;
            return op == wo131::kOpFollowHp || op == wo131::kOpPlayerCrouch ? LoadAccess::Live : LoadAccess::Control;
        case kWo132:
            return op == wo132::kOpEngage || op == wo132::kOpAvatarSwing || op == wo132::kOpHostThreat ||
                   op == wo132::kOpPlayerFight || op == wo132::kOpHandOver ? LoadAccess::Live : LoadAccess::Control;
        case kWo137:
            if (op == wo137::kOpJoinPort || op == wo137::kOpJoinScope) return LoadAccess::Setup;
            return op == wo137::kOpApply || op == wo137::kOpSetValue || op == wo137::kOpApplyExpected ||
                   op == wo137::kOpCheckpointPort || op == wo137::kOpCheckpointSet ? LoadAccess::Live : LoadAccess::Control;
        case kWo138:
            return LoadAccess::Control;
        case kWo139:
            return op == wo139::kOpPursue ? LoadAccess::Live : LoadAccess::Control;
        case kWo140:
            if (op == wo140::kOpCalendarFollow) {
                // Mode 2 arms the validated calendar follower before the
                // save command. Mode 0 clears it; neither applies a clock.
                if (n > 1 && (body[1] == 0 || body[1] == 2)) return LoadAccess::Control;
                if (n > 1 && body[1] == 3) return LoadAccess::Read;
                return LoadAccess::Setup;
            }
            return op == wo140::kOpPull ? LoadAccess::Live : LoadAccess::Control;
        case kWo141:
            return op == wo141::kOpApply || op == wo141::kOpShow || op == wo141::kOpSweep ? LoadAccess::Live : LoadAccess::Control;
        case kWo143:
            // Hands, gaits, one-shot, looks and minigame hold. Controls and
            // stream reset use their existing, separately acknowledged ops.
            return op == 2 || op == 3 || op == 4 || op == 8 || op == 9 ? LoadAccess::Live : LoadAccess::Control;
        case kWo147:
            return LoadAccess::Control;
        case kWo151:
            return op == wo151::kOpCopyFight ? LoadAccess::Live : LoadAccess::Control;
        case kWo163:
            if (dialogvote::typed(body, n)) return LoadAccess::Live;
            return op == wo163::kOpReplay || op == wo163::kOpSkirmishPair ||
                   op == wo173::kOpRealHit || op == wo197::kOpPair || op == wo197::kOpSyncGuard ||
                   op == wo197::kOpEnsureGuard || op == wo187::kOpOpponent || op == wo187::kOpGuardHold ||
                   op == wo200::kOpReplay || op == wo216::kOpRouteIn || op == bodyorder::kOpEscortGo ? LoadAccess::Live : LoadAccess::Control;
        default:
            return LoadAccess::Read;
    }
}

bool load_allows(uint8_t type, const uint8_t* body, size_t n, uint64_t stamp, LoadAccess access) {
    if (type == kWo163 && n && body[0] == wo178::kOpScopedSnapshot)
        return n == wo178::kScopedSnapshotBytes && body[25] <= 1 &&
            loadsequence::snapshot_allowed(stamp, loadsequence::read_le(body + 17, 8), body[25] == 1);
    if (type == kWo137 && n && (body[0] == wo137::kOpJoinPort || body[0] == wo137::kOpJoinScope))
        return n >= 9 && loadsequence::join_quest_allowed(stamp, loadsequence::read_le(body + n - 8, 8));
    if (!loadsequence::allows(stamp, access)) return false;
    // Off-main lifecycle control cannot be smuggled through Bulk/batches.
    if (type == kWo163 && n && body[0] == loadsequence::kOp) return false;
    // The old WO-151 join hold remains the actuator's direct caller only in
    // compatibility mode. The native sequence now owns the verified lease.
    return type != kWo151 || !n || body[0] != wo151::kOpJoinHold ||
           loadsequence::gate(loadsequence::stamp()) == loadsequence::Gate::Legacy;
}

struct PendingBatch {
    uint16_t id = 0;
    uint64_t gen = 0;
    uint64_t calendarEpoch = 0, loadStamp = 0;
    p6render::Stamp renderStamp;
    std::vector<uint8_t> raw;
    std::vector<wo218rules::Sub> subs;
    size_t next = 0;
    wo218rules::Reply reply;
};

std::mutex                                  g_bqMutex;
std::deque<std::shared_ptr<PendingBatch>>   g_bq;
std::atomic<bool>                           g_drainPosted{false};

// main thread only: what one frame's pipe turn served, and the drain's own time
struct W218Stats {
    wo218rules::FrameCount subs, singles;
    wo218rules::FrameBudget budget;
    double drainUsSum = 0, drainUsMax = 0, winStartUs = 0;
    unsigned drains = 0, carries = 0, batches = 0, faulted = 0, cut = 0, notBatchable = 0;
    size_t replyMax = 0;
} g_w218;
std::atomic<uint32_t> g_w218BatchesIn{0}, g_w218Malformed{0};

// WO-221 F.1: what each kind of request costs the main thread -- per (type, op) of a batch's requests, 10 s windows. The batch's
// budget lets one request run whatever it costs; this says which request that is.
struct SubCost { unsigned n = 0; double sumUs = 0, maxUs = 0; };
std::unordered_map<unsigned, SubCost> g_subCost;   // main thread
void w221_note_sub(uint8_t type, uint8_t op, double us) {
    SubCost& c = g_subCost[(static_cast<unsigned>(type) << 8) | op];
    ++c.n; c.sumUs += us; if (us > c.maxUs) c.maxUs = us;
}
void w221_log_subs(double windowS) {
    if (g_subCost.empty()) return;
    std::vector<std::pair<unsigned, SubCost>> v(g_subCost.begin(), g_subCost.end());
    std::sort(v.begin(), v.end(), [](const auto& a, const auto& b) { return a.second.sumUs > b.second.sumUs; });
    char buf[900];
    int n = std::snprintf(buf, sizeof buf, "WO221-PIPECOST window_s=%.1f by time (type/op n mean_us max_us):", windowS);
    for (size_t k = 0; k < v.size() && k < 8 && n > 0 && n < static_cast<int>(sizeof buf) - 60; ++k)
        n += std::snprintf(buf + n, sizeof buf - n, " 0x%02X/%u n=%u %.0f %.0f;", v[k].first >> 8, v[k].first & 0xFF, v[k].second.n,
                           v[k].second.sumUs / v[k].second.n, v[k].second.maxUs);
    std::sort(v.begin(), v.end(), [](const auto& a, const auto& b) { return a.second.maxUs > b.second.maxUs; });
    if (n > 0 && n < static_cast<int>(sizeof buf) - 80) n += std::snprintf(buf + n, sizeof buf - n, " | the largest single ones:");
    for (size_t k = 0; k < v.size() && k < 3 && n > 0 && n < static_cast<int>(sizeof buf) - 40; ++k)
        n += std::snprintf(buf + n, sizeof buf - n, " 0x%02X/%u %.0f us;", v[k].first >> 8, v[k].first & 0xFF, v[k].second.maxUs);
    logf("%s", buf);
    g_subCost.clear();
}

void w218_maybe_log(double now) {
    W218Stats& s = g_w218;
    if (s.winStartUs == 0) s.winStartUs = now;
    if (now - s.winStartUs < 10e6) return;
    // close the frames in progress (counted when the next frame starts)
    const unsigned subFrames = s.subs.frames + (s.subs.cur ? 1 : 0), sinFrames = s.singles.frames + (s.singles.cur ? 1 : 0);
    const unsigned subMax = s.subs.cur > s.subs.maxPerFrame ? s.subs.cur : s.subs.maxPerFrame;
    const unsigned sinMax = s.singles.cur > s.singles.maxPerFrame ? s.singles.cur : s.singles.maxPerFrame;
    logf("WO218-PIPE window_s=%.1f batches_in=%u batches_done=%u subs=%llu subs_frames=%u subs_per_frame_mean=%.2f subs_per_frame_max=%u "
         "singles=%llu singles_frames=%u singles_per_frame_mean=%.2f singles_per_frame_max=%u carry_frames=%u drains=%u drain_us_mean=%.0f "
         "drain_us_max=%.0f faulted=%u cut=%u not_batchable=%u malformed=%u reply_max=%zu",
         (now - s.winStartUs) / 1e6, g_w218BatchesIn.exchange(0), s.batches, s.subs.total, subFrames,
         subFrames ? static_cast<double>(s.subs.total) / subFrames : 0.0, subMax, s.singles.total, sinFrames,
         sinFrames ? static_cast<double>(s.singles.total) / sinFrames : 0.0, sinMax, s.carries, s.drains,
         s.drains ? s.drainUsSum / s.drains : 0.0, s.drainUsMax, s.faulted, s.cut, s.notBatchable, g_w218Malformed.exchange(0), s.replyMax);
    w221_log_subs((now - s.winStartUs) / 1e6);   // WO-221 F.1
    const unsigned long long keepSub = s.subs.frame, keepSin = s.singles.frame;
    s.subs.reset(); s.singles.reset();
    s.subs.frame = keepSub; s.singles.frame = keepSin;
    s.drainUsSum = s.drainUsMax = 0; s.drains = s.carries = s.batches = s.faulted = s.cut = s.notBatchable = 0; s.replyMax = 0;
    s.winStartUs = now;
}

// a single request's task ran on the main thread (run_sync_bounded)
bool w218_single_ready() {
    g_w218.budget.begin(main_thread::frame_count());
    return g_w218.budget.may_run();
}
void w218_note_single(double usedUs) {
    g_w218.singles.add(main_thread::frame_count(), 1);
    g_w218.budget.add(1, usedUs);
    w218_maybe_log(w218_now_us());
}

// Measure native acceptance on either pipe path. The request ID proves a
// submitted one-shot; this is the local receipt-to-request stage only.
void rp_note_ranged(const uint8_t* body, size_t len, const p6render::Stamp& stamp,
                    uint8_t reason, const uint8_t* reply, size_t replySize) {
    if (reason != wo143::kROk || replySize != sizeof(int32_t) || !p6render::ranged_shot(body, len)) return;
    int32_t requestId = -1;
    std::memcpy(&requestId, reply, sizeof requestId);
    if (requestId >= 0)
        rpmeasure::note_action(std::string_view(reinterpret_cast<const char*>(body + 2), body[1]), stamp.readTick);
}

// Only binding-sensitive operations consult the first-byte witness.
uint64_t reader_binding_limit(uint8_t type, uint8_t op, const p6render::Stamp& stamp) {
    if (!(type == kWo143 && (op == 4 || op == 8)) && !(type == kWo163 && (op == 133 || op == wo173::kOpRealHit))) return 0;
    return stamp.connection == observation_connection() &&
           stamp.generation == wo216::lifecycle_generation() && stamp.life == p4::life_edge_tick()
        ? stamp.bindingLimit : 0;
}

// One generic request, here on the main thread: the reply frame's body into rb (the exact bytes the single path sends, seq 0).
size_t w218_run_sub(uint8_t type, const uint8_t* body, size_t len, uint8_t* rb, size_t cap, bool* faulted, uint64_t calendarEpoch,const p6render::Stamp& renderStamp, uint64_t loadStamp) {
    *faulted = false;
    const uint8_t op = len ? body[0] : 0;
    if (cap < 4) return 0;
    if (!wo218rules::batchable(type)) { ++g_w218.notBatchable; return wo218rules::failure(rb, op, wo218rules::kReasonNotBatchable); }
    if (!load_allows(type, body, len, loadStamp, load_access(type, body, len)))
        return wo218rules::failure(rb, op, kLoadRefused);
    if (type == kWo163 && len >= 1) {   // WO-203B's own ops (no engine call, their own lock), as the single path tries them first
        size_t on = 0;
        uint8_t oreason = kcdmp::wo163::kRFailed;
        if (kcdmp::wo203::handle_off_main(body[0], body, len, rb + 4, cap - 4 > 512 ? 512 : cap - 4, &on, &oreason)) {
            if (on > 512) on = 0;
            rb[0] = oreason == kcdmp::wo163::kROk ? 1 : 0; rb[1] = 0; rb[2] = body[0]; rb[3] = oreason;
            return 4 + on;
        }
    }
    uint8_t reason = 5;
    size_t n = 0;
    const size_t pcap = cap - 4;
    const readerbinding::Scope bindingScope(reader_binding_limit(type, op, renderStamp),
            {renderStamp.connection,renderStamp.load,renderStamp.observation});
    const bool ok = fault::guarded(g_siteBatchSub, [&] {
        switch (type) {
            case kWo131: reason = kcdmp::wo131::handle(body, len, rb + 4, pcap < 256 ? pcap : 256, &n); break;
            case kWo132: reason = kcdmp::wo132::handle(body, len, rb + 4, pcap < 512 ? pcap : 512, &n); break;
            case kWo137: reason = kcdmp::wo137::handle(body, len, rb + 4, pcap < 1000 ? pcap : 1000, &n); break;
            case kWo138: reason = kcdmp::wo138::handle(body, len, rb + 4, pcap < 1000 ? pcap : 1000, &n); break;
            case kWo139: reason = kcdmp::wo139::handle(body, len, rb + 4, pcap < 300 ? pcap : 300, &n); break;
            case kWo140: reason = kcdmp::wo140::handle(body, len, rb + 4, pcap < 340 ? pcap : 340, &n, calendarEpoch); break;
            case kWo141: reason = kcdmp::wo141::handle(body, len, rb + 4, pcap < 420 ? pcap : 420, &n); break;
            case kWo143:
                if(!p6render::invoke(body,len,renderStamp,GetTickCount64(),wo216::lifecycle_generation(),p4::life_edge_tick(),wo216::lifecycle_gameplay(),[&]{reason=kcdmp::wo143::handle(body,len,rb+4,pcap<420?pcap:420,&n);})){reason=wo143::kRFailed;n=0;}
                rp_note_ranged(body, len, renderStamp, reason, rb + 4, n);
                break;
            case kWo147: reason = kcdmp::wo147::handle(body, len, rb + 4, pcap < 200 ? pcap : 200, &n); break;
            case kWo151: reason = kcdmp::wo151::handle(body, len, rb + 4, pcap < 200 ? pcap : 200, &n); break;
            case kWo163: reason = kcdmp::wo163::handle(body, len, rb + 4, pcap < 512 ? pcap : 512, &n); break;
            default: break;
        }
    });
    if (!ok) { *faulted = true; ++g_w218.faulted; return wo218rules::failure(rb, op, wo218rules::kReasonTaskFaulted); }
    if (n > pcap) n = 0;
    rb[0] = reason == 0 ? 1 : 0; rb[1] = 0; rb[2] = op; rb[3] = reason;
    return 4 + n;
}

void w218_post_drain();

// The main thread: the waiting batches in order, at most the frame's budget (at least one request a frame).
void w218_drain() {
    g_drainPosted.store(false);
    W218Stats& s = g_w218;
    const unsigned long long frame = main_thread::frame_count();
    const double t0 = w218_now_us();
    s.budget.begin(frame);
    int ran = 0;
    bool carry = false;
    static uint8_t rb[4 + 1024];
    for (;;) {
        std::shared_ptr<PendingBatch> b;
        {
            std::lock_guard<std::mutex> lock(g_bqMutex);
            if (g_bq.empty()) break;
            b = g_bq.front();
        }
        while (b->next < b->subs.size()) {
            if (b->gen != g_connGen.load()) { b->next = b->subs.size(); break; }
            if (!wo218rules::may_run(static_cast<int>(s.budget.ran) + ran, s.budget.spentUs + w218_now_us() - t0)) { carry = true; break; }
            const wo218rules::Sub& sub = b->subs[b->next];
            bool faulted = false;
            const double s0 = w218_now_us();
            const size_t n = w218_run_sub(sub.type, b->raw.data() + sub.off, sub.len, rb, sizeof rb, &faulted, b->calendarEpoch,b->renderStamp,b->loadStamp);
            w221_note_sub(sub.type, sub.len ? b->raw[sub.off] : 0, w218_now_us() - s0);   // WO-221 F.1
            b->reply.add(wo218rules::reply_type(sub.type), rb, n);
            ++b->next;
            ++ran;
        }
        if (carry) break;
        {
            std::lock_guard<std::mutex> lock(g_bqMutex);
            if (!g_bq.empty() && g_bq.front() == b) g_bq.pop_front();
        }
        ++s.batches;
        s.cut += static_cast<unsigned>(b->reply.cut);
        if (b->reply.b.size() > s.replyMax) s.replyMax = b->reply.b.size();
        if (b->gen == g_connGen.load() && g_connected && g_pipe != INVALID_HANDLE_VALUE) {
            EnterCriticalSection(&g_write_lock);
            const bool sent = send_big(g_pipe, wo218rules::kBatchReply, b->reply.b.data(), b->reply.b.size(), b->gen);
            LeaveCriticalSection(&g_write_lock);
            if (!sent) logf("PIPE: BatchReply enqueue failed: %lu", GetLastError());
        }
    }
    const double used = w218_now_us() - t0;
    s.budget.add(static_cast<unsigned>(ran), used);
    if (ran) {
        s.subs.add(frame, static_cast<unsigned>(ran));
        ++s.drains; s.drainUsSum += used; if (used > s.drainUsMax) s.drainUsMax = used;
    }
    if (carry) { ++s.carries; w218_post_drain(); }
    w218_maybe_log(w218_now_us());
}

void w218_post_drain() {
    if (!g_drainPosted.exchange(true)) main_thread::post([] { w218_drain(); });
}

// The pipe thread: a batch read -- parsed, queued for the main thread; a malformed one answered at once (ok 0, no requests).
void w218_on_batch(HANDLE h, const BYTE* body, uint16_t len,const p6render::Stamp& renderStamp, uint64_t loadStamp) {
    auto b = std::make_shared<PendingBatch>();
    b->raw.assign(body, body + len);
    if (!wo218rules::parse_batch(b->raw.data(), b->raw.size(), &b->id, &b->subs)) {
        g_w218Malformed.fetch_add(1);
        const BYTE fail[4] = {0, static_cast<BYTE>(len >= 1 ? body[0] : 0), static_cast<BYTE>(len >= 2 ? body[1] : 0), 0};
        EnterCriticalSection(&g_write_lock);
        send_frame(h, wo218rules::kBatchReply, fail, sizeof fail);
        LeaveCriticalSection(&g_write_lock);
        return;
    }
    b->gen = g_connGen.load();
    b->calendarEpoch = kcdmp::wo140::calendar_connection_epoch();
    b->renderStamp=renderStamp;
    b->loadStamp=loadStamp;
    b->reply.begin(b->id, static_cast<uint8_t>(b->subs.size()));
    g_w218BatchesIn.fetch_add(1);
    {
        std::lock_guard<std::mutex> lock(g_bqMutex);
        g_bq.push_back(std::move(b));
    }
    w218_post_drain();
}

void w218_on_disconnect() {
    g_connGen.fetch_add(1);
    std::lock_guard<std::mutex> lock(g_bqMutex);
    g_bq.clear();
}

void send_local_downed(bool on, respawn::Kind kind) {
    const BYTE body[2] = { static_cast<BYTE>(on ? 1 : 0), static_cast<BYTE>(kind) };
    logf("PIPE: LocalDowned on=%d kind=%u%s", on ? 1 : 0, static_cast<unsigned>(kind),
         g_connected ? "" : "  [no agent attached, not sent]");
    send_unsolicited(kLocalDowned, body, sizeof(body), "LocalDowned");
}

void send_local_respawned(float x, float y, float z, respawn::Kind reason) {
    BYTE body[13]{};
    std::memcpy(body + 0, &x, 4);
    std::memcpy(body + 4, &y, 4);
    std::memcpy(body + 8, &z, 4);
    body[12] = static_cast<BYTE>(reason);
    logf("PIPE: LocalRespawned (%.1f, %.1f, %.1f) reason=%u%s", x, y, z, static_cast<unsigned>(reason),
         g_connected ? "" : "  [no agent attached, not sent]");
    send_unsolicited(kLocalRespawned, body, sizeof(body), "LocalRespawned");
}

// WO-118: the native writer dropped a puppet on its own (main thread).
void send_npc_dropped(uint8_t reason, const char* name) {
    BYTE body[2 + 63]{};
    const size_t n = name ? std::strlen(name) : 0;
    if (n == 0 || n > 63) return;
    body[0] = reason;
    body[1] = static_cast<BYTE>(n);
    std::memcpy(body + 2, name, n);
    send_unsolicited(kNpcDropped, body, static_cast<uint16_t>(2 + n), "NpcDropped");
}

// WO-121: one committed action (main thread, motion::tick).
void send_local_action(uint8_t kind, uint8_t phase, int8_t ic, int8_t zone, int8_t type, uint8_t flags,
                       const uint8_t guid[16], uint32_t eid, const char* name, const uint8_t* altGuid) {
    BYTE body[27 + 63 + 16]{};
    const size_t n = name ? std::strlen(name) : 0;
    if (n > 63) return;
    body[0] = kind; body[1] = phase; body[2] = static_cast<BYTE>(ic); body[3] = static_cast<BYTE>(zone);
    body[4] = static_cast<BYTE>(type); body[5] = flags;
    std::memcpy(body + 6, guid, 16);
    std::memcpy(body + 22, &eid, 4);
    body[26] = static_cast<BYTE>(n);
    if (n) std::memcpy(body + 27, name, n);
    size_t len = 27 + n;
    if (altGuid) { std::memcpy(body + len, altGuid, 16); len += 16; }   // WO-163 (A1): the optional legacy-offset tail
    send_unsolicited(kLocalAction, body, static_cast<uint16_t>(len), "LocalAction");
}

// WO-121: the local player's hit on a peer's avatar (main thread, hits::tick).
void send_pvp_hit(uint32_t victimEid, float st, float hp, uint8_t flags, uint8_t material,
                  const wo155rules::Observation& observation, uint64_t connection) {
    const auto body = wo155rules::encode_notice(victimEid, st, hp, flags, material, observation);
    send_unsolicited(kPvpHitOut, body.data(), static_cast<uint16_t>(body.size()), nullptr, connection);
}

// WO-210 E.2: the local player's blow on a copy, filtered here (main thread, wo210_hit's tick): the LocalHit frame with no numbers and
// byte 26 "judge it there" -- an agent that predates it reads 26 bytes and drops it as a hit that carries nothing.
void send_wo210_hit(const void* body, uint16_t len) { send_unsolicited(kLocalHit, body, len, "LocalHit(E.2)"); }

// WO-132: an NPC's hit on an avatar (main thread, hits::tick).
void send_npc_avatar_hit(uint32_t victimEid, float st, float hp, uint32_t attackerEid, uint8_t flags, const char* name) {
    BYTE body[18 + 63]{};
    const size_t n = name ? std::strlen(name) : 0;
    if (n > 63) return;
    std::memcpy(body, &victimEid, 4);
    std::memcpy(body + 4, &st, 4);
    std::memcpy(body + 8, &hp, 4);
    std::memcpy(body + 12, &attackerEid, 4);
    body[16] = flags;
    body[17] = static_cast<BYTE>(n);
    if (n) std::memcpy(body + 18, name, n);
    send_unsolicited(kNpcAvatarHit, body, static_cast<uint16_t>(18 + n), "NpcAvatarHit");
}

// WO-132: a watched NPC's combat state (main thread, wo132::tick).
void send_npc_combat(const uint8_t* body, uint16_t len) { send_unsolicited(kNpcCombatOut, body, len, "NpcCombat"); }
// WO-137: one quest State change (wo137.h).
void send_quest_change(const uint8_t* body, uint16_t len) { send_unsolicited(kQuestChange, body, len, "QuestChange"); }
// WO-138: the native NPC rows (0xA0) and the world state (0xA1), main thread.
void send_wo138_frame(uint8_t type, const uint8_t* body, uint16_t len) {
    send_unsolicited(type, body, len, type == kNpcStreamOut ? "NpcStream" : type == kMenuOut ? "Menu" : "World");   // Menu: WO-184
}
// WO-139: a crime event from this machine (wo139.h), main thread.
void send_wo139_frame(const uint8_t* body, uint16_t len) { send_unsolicited(kCrimeOut, body, len, "Crime"); }
// WO-140: a held picker or a C_SkipTime edge (wo140.h), main thread.
void send_wo140_frame(const uint8_t* body, uint16_t len) { send_unsolicited(kSleepOut, body, len, "Sleep"); }
void send_wo141_frame(const uint8_t* body, uint16_t len) { send_unsolicited(kActivityOut, body, len, "Activity"); }
void send_wo143_frame(const uint8_t* body, uint16_t len) { send_unsolicited(kActivity2Out, body, len, "Activity2"); }

// WO-132: an engaged copy's local hit on the player was put back (main thread).
// WO-208 B: a copy's blow judged here (main thread)
void send_defence(uint32_t attackerEid, uint8_t outcome, float st, float hp) {
    BYTE body[13]{};
    std::memcpy(body, &attackerEid, 4);
    body[4] = outcome;
    std::memcpy(body + 5, &st, 4);
    std::memcpy(body + 9, &hp, 4);
    send_unsolicited(kDefenceOut, body, sizeof(body), "Defence");
}

void send_discarded(uint32_t attackerEid, float st, float hp) {
    BYTE body[12]{};
    std::memcpy(body, &attackerEid, 4);
    std::memcpy(body + 4, &st, 4);
    std::memcpy(body + 8, &hp, 4);
    send_unsolicited(kDiscardedHit, body, sizeof(body), "DiscardedHit");
}

// WO-118 Phase 5: a trace CSV was written (main thread).
void send_trace_done(uint32_t rows, const char* path) {
    BYTE body[4 + 1 + 255]{};
    size_t n = path ? std::strlen(path) : 0;
    if (n > 255) n = 255;
    std::memcpy(body, &rows, 4);
    body[4] = static_cast<BYTE>(n);
    if (n) std::memcpy(body + 5, path, n);
    send_unsolicited(kNpcTraceDone, body, static_cast<uint16_t>(5 + n), "NpcTraceDone");
}


void send_grave_list(HANDLE h, bool ok, uint8_t seq, const actions::GraveInfo* g, int n) {
    BYTE body[3 + kMaxGraveList * 20]{};
    body[0] = ok ? 1 : 0;
    body[1] = seq;
    if (n < 0) n = 0;
    if (n > kMaxGraveList) n = kMaxGraveList;
    body[2] = static_cast<BYTE>(n);
    for (int i = 0; i < n; ++i) {
        BYTE* p = body + 3 + i * 20;
        std::memcpy(p + 0, &g[i].id, 8);
        std::memcpy(p + 8, &g[i].x, 4);
        std::memcpy(p + 12, &g[i].y, 4);
        std::memcpy(p + 16, &g[i].z, 4);
    }
    EnterCriticalSection(&g_write_lock);
    send_frame(h, kGraveList, body, static_cast<uint16_t>(3 + n * 20));
    LeaveCriticalSection(&g_write_lock);
}

// WO-20 Phase 2 diagnostic reply. Not on the write-lock'd send path used by
// the async LocalHit thread -- this only ever runs from inside serve()'s own
// synchronous request/reply loop, same as send_result below.
void send_closure_info(HANDLE h, const kcdmp::luaintrospect::ClosureInfo& info) {
    BYTE body[1024];
    size_t o = 0;
    body[o++] = info.ok ? 1 : 0;
    std::memcpy(body + o, &info.nativeAddr, 8); o += 8;
    std::memcpy(body + o, &info.rva, 4); o += 4;

    auto put_str = [&](const std::string& s) {
        const uint8_t n = static_cast<uint8_t>(s.size() > 255 ? 255 : s.size());
        body[o++] = n;
        std::memcpy(body + o, s.data(), n); o += n;
    };
    put_str(info.moduleName);
    put_str(info.name);
    put_str(info.prologueHex);

    EnterCriticalSection(&g_write_lock);
    send_frame(h, kClosureInfo, body, static_cast<uint16_t>(o));
    LeaveCriticalSection(&g_write_lock);
}

// WO-100 Phase 4 item 3: the Result frame grows a third byte, a specific
// reason code (0 on success). Additive -- a pre-WO-100 agent reads body[0]
// and body[1] and never looks at body[2].
// WO-100.5 Phase 2. seq goes at body[1], exactly where the Result frame
// carries it, so the agent's sequence matching needs no special case.
void send_body_state(HANDLE h, bool ok, uint8_t seq,
                     const kcdmp::mannequin::BodyState& b) {
    // WO-100.5 Phase 3 appends the accepted-input block. Additive: an agent
    // that only knows the 8-byte form reads the first eight bytes and stops.
    BYTE body[13] = {
        static_cast<BYTE>(ok ? 1 : 0), seq,
        b.pace, b.dir, b.stance,
        static_cast<BYTE>(b.animSpeedCenti & 0xFF),
        static_cast<BYTE>((b.animSpeedCenti >> 8) & 0xFF),
        b.unknownTags,
        static_cast<BYTE>(b.haveCombat ? 1 : 0),
        static_cast<BYTE>(b.reqInputClass),
        static_cast<BYTE>(b.reqAtkZone),
        static_cast<BYTE>(b.atkType),
        b.reqPrepared,
    };
    EnterCriticalSection(&g_write_lock);
    send_frame(h, kBodyState, body, sizeof(body));
    LeaveCriticalSection(&g_write_lock);
}

// WO-102 Phase 1. Fixed 40 bytes whatever the verdict; seq at body[1] as
// every reply frame carries it. The body block reuses 0x85's byte order.
void send_local_state(HANDLE h, bool ok, uint8_t seq, const kcdmp::localstate::LocalState& s,
                      const kcdmp::motion::State2* st2 = nullptr) {
    BYTE body[kLocalStateLenV8]{};
    body[0] = ok ? 1 : 0;
    body[1] = seq;
    body[2] = s.refuse;
    std::memcpy(body + 3, &s.frame, 8);
    std::memcpy(body + 11, &s.x, 4);
    std::memcpy(body + 15, &s.y, 4);
    std::memcpy(body + 19, &s.z, 4);
    std::memcpy(body + 23, &s.rotZ, 4);
    body[27] = s.flags;
    body[28] = s.haveBody ? 1 : 0;
    const kcdmp::mannequin::BodyState& b = s.body;
    body[29] = b.pace; body[30] = b.dir; body[31] = b.stance;
    body[32] = static_cast<BYTE>(b.animSpeedCenti & 0xFF);
    body[33] = static_cast<BYTE>((b.animSpeedCenti >> 8) & 0xFF);
    body[34] = b.unknownTags;
    body[35] = b.haveCombat ? 1 : 0;
    body[36] = static_cast<BYTE>(b.reqInputClass);
    body[37] = static_cast<BYTE>(b.reqAtkZone);
    body[38] = static_cast<BYTE>(b.atkType);
    body[39] = b.reqPrepared;
    // WO-121: the v8 state block read in the same frame.
    body[40] = st2 ? 1 : 0;
    if (st2) std::memcpy(body + 41, st2, sizeof(*st2));
    EnterCriticalSection(&g_write_lock);
    send_frame(h, kLocalState, body, sizeof(body));
    LeaveCriticalSection(&g_write_lock);
}

// WO-102.5 Phase 2. Variable length, so this does NOT go through
// send_frame's fixed 1024-byte stack buffer -- a scan reply can run past
// that (npc_scan.h's kMaxReplyBytes budget is 8000). Built directly and
// written under the same write lock every other send_* uses.
void send_npc_scan_result(HANDLE h, bool ok, uint8_t seq, const kcdmp::npcscan::ScanResult& r) {
    std::vector<BYTE> frame;
    frame.reserve(3 + 18 + (ok ? r.entries.size() * 80 : 0));
    frame.resize(3);   // header filled in below once the payload length is known
    auto put = [&](const void* p, size_t n) {
        const BYTE* b = static_cast<const BYTE*>(p);
        frame.insert(frame.end(), b, b + n);
    };
    BYTE okB = ok ? 1 : 0, truncB = r.truncated ? 1 : 0;
    put(&okB, 1); put(&seq, 1); put(&r.refuse, 1); put(&truncB, 1);
    put(&r.totalWalked, 4); put(&r.nameRejects, 4);
    put(&r.droppedCount, 4);   // WO-103 Phase 1: how many more matched past the truncation point
    const uint16_t count = static_cast<uint16_t>(r.entries.size());
    put(&count, 2);
    for (const auto& e : r.entries) {
        const BYTE nameLen = static_cast<BYTE>(std::strlen(e.name));
        put(&nameLen, 1);
        put(e.name, nameLen);
        put(&e.x, 4); put(&e.y, 4); put(&e.z, 4); put(&e.yaw, 4);
        put(&e.isHorse, 1);
    }
    const size_t payloadLen = frame.size() - 3;
    frame[0] = kNpcScanResult;
    frame[1] = static_cast<BYTE>(payloadLen & 0xFF);
    frame[2] = static_cast<BYTE>((payloadLen >> 8) & 0xFF);
    EnterCriticalSection(&g_write_lock);
    enqueue_raw(h, frame.data(), frame.size(), g_connGen.load());
    LeaveCriticalSection(&g_write_lock);
}

// WO-127: 0x8F, one page of a leash sample (layout in pipe_server.h).
void send_leash_page(HANDLE h, bool ok, uint8_t seq, const kcdmp::leash::Result& r, uint16_t total, uint16_t offset) {
    std::vector<BYTE> frame;
    frame.reserve(3 + 40 + r.entries.size() * 64);
    frame.resize(3);
    auto put = [&](const void* p, size_t n) { const BYTE* b = static_cast<const BYTE*>(p); frame.insert(frame.end(), b, b + n); };
    BYTE okB = ok ? 1 : 0, n = static_cast<BYTE>(r.anchors);
    put(&okB, 1); put(&seq, 1); put(&r.refuse, 1); put(&n, 1);
    for (int i = 0; i < r.anchors; ++i) put(&r.town[i], 1);
    for (int i = 0; i < r.anchors; ++i) put(&r.interior[i], 1);
    put(&r.walked, 4); put(&r.frames, 4); put(&r.sampleUs, 4);
    const uint16_t count = static_cast<uint16_t>(r.entries.size());
    put(&total, 2); put(&offset, 2); put(&count, 2);
    for (const auto& e : r.entries) {
        put(&e.wuid, 8); put(&e.x, 4); put(&e.y, 4); put(&e.z, 4);
        put(&e.flags, 2); put(&e.brainState, 1); put(&e.brainMask, 1);
        put(&e.speedCms, 2); put(&e.streamAgeMs, 2);
        const BYTE nl = static_cast<BYTE>(std::strlen(e.name));
        put(&nl, 1); put(e.name, nl);
    }
    const size_t payloadLen = frame.size() - 3;
    frame[0] = kLeashReply;
    frame[1] = static_cast<BYTE>(payloadLen & 0xFF);
    frame[2] = static_cast<BYTE>((payloadLen >> 8) & 0xFF);
    EnterCriticalSection(&g_write_lock);
    enqueue_raw(h, frame.data(), frame.size(), g_connGen.load());
    LeaveCriticalSection(&g_write_lock);
}

void send_result(HANDLE h, bool ok, uint8_t seq, uint8_t reason = 0) {
    BYTE body[3] = { static_cast<BYTE>(ok ? 1 : 0), seq, reason };
    EnterCriticalSection(&g_write_lock);
    send_frame(h, kResult, body, 3);
    LeaveCriticalSection(&g_write_lock);
}

// WO-118: 0x89, the heartbeat's answer. Atomics only -- no main-thread hop.
void send_npc_status(HANDLE h, uint8_t seq) {
    const npcdrive::Status st = npcdrive::status();
    BYTE body[24]{};
    body[0] = 1; body[1] = seq; body[2] = st.armed; body[3] = st.nativeOn;
    std::memcpy(body + 4, &st.bound, 2);
    std::memcpy(body + 6, &st.writing, 2);
    std::memcpy(body + 8, &st.framesWritten, 4);
    std::memcpy(body + 12, &st.writes, 4);
    std::memcpy(body + 16, &st.drops, 4);
    std::memcpy(body + 20, &st.samples, 4);
    EnterCriticalSection(&g_write_lock);
    send_frame(h, kNpcStatusReply, body, sizeof(body));
    LeaveCriticalSection(&g_write_lock);
}

// WO-76 (docs/WO-75-audit-findings.md s1/s2; PR #1 merge message): run_sync
// deliberately waits UNBOUNDED once a queued task has started -- returning
// early there would invalidate references the caller's own lambda captured,
// the exact use-after-free PR #1 already fixed for run_sync's internal
// state. That is the right call for run_sync itself, but it means one hung
// frame (the game's main thread wedged) freezes this pipe's entire serve()
// loop forever: no timeout, no log line, the next request never read.
//
// Fixed here instead, one level up, with the identical shape PR #1 used --
// state with process lifetime behind a shared_ptr, so giving up on it can
// never dangle anything. The task is posted to the main thread with that
// state (WO-210 H.3: no longer through a helper thread per request); serve()
// waits on ITS OWN bounded timeout against the shared state. If that
// elapses, serve() logs it, replies failure, and goes back to reading the
// pipe; the posted task finishes whenever (or if) the game recovers --
// harmlessly, since nothing on the pipe thread still references it by then.
KCDMP_FAULT_CALL(g_sitePipeTask, "pipe::main-thread task");

template <typename T>
struct PipeSyncState {
    std::mutex mutex;
    std::condition_variable cv;
    bool done = false;
    bool ran = false;
    bool faulted = false;   // WO-110 R12: the task ran and faulted; `value` is default-constructed garbage
    bool started = false, cancelled = false;
    T value{};
};

// One reader thread per connection. The same incremental decoder owns bytes
// while serve() dispatches normal work and while a single waits on the game.
struct ReaderContext {
    HANDLE handle; uint64_t generation; pipecontrol::Reader reader; bool failed = false;
    ReaderContext(HANDLE h, uint64_t gen) : handle(h), generation(gen), reader(g_seq) {}
};
thread_local ReaderContext* t_reader = nullptr;
static_assert(pipecontrol::kGeneric == kWo163 && pipecontrol::kBatch == wo218rules::kBatch && pipecontrol::kSamples == kNpcSamples,
              "control decoder frame types must match the pipe protocol");
static_assert(pipecontrol::kLargePayload == kNpcSamplesMaxLen, "decoder must preserve the existing payload bound");

bool ingest(ReaderContext& input, const uint8_t* bytes, size_t n) {
    const bool ok = input.reader.feed(bytes, n, [&](const pipecontrol::Frame& f) {
        if (f.type == pipecontrol::kEdge) return edge_admit(input.handle, input.generation, f);
        if (f.body.size() == 1 && f.body[0] == pipecontrol::kEdgeCapabilities) {
            const BYTE caps[] = {1, f.sequence, pipecontrol::kEdgeCapabilities, 0, edgelanes::kVersion};
            return send_frame(input.handle, kWo163Reply, caps, sizeof caps, input.generation);
        }
        if (f.body[0] == loadsequence::kOp) {
            BYTE out[4 + loadsequence::kAckBytes]{0, f.sequence, loadsequence::kOp, 0};
            const bool ok = loadsequence::control(f.body.data(), f.body.size(), input.generation + 1, out + 4);
            out[0] = ok ? 1 : 0;
            out[3] = ok ? 0 : 5;
            return send_frame(input.handle, kWo163Reply, out, sizeof out, input.generation);
        }
        // The P1 latch is pure lifecycle state. Do not route any other
        // off-main op ahead of the normal FIFO, even if the registry allows it.
        BYTE out[4 + 512]{}; size_t used = 0; uint8_t reason = wo163::kRFailed;
        crash::note_pipe(f.type, f.body[0], static_cast<uint16_t>(f.body.size()));
        if (!wo203::handle_off_main(wo216::kOpLifecycle, f.body.data(), f.body.size(), out + 4, 512, &used, &reason) || used > 512) return false;
        out[0] = reason == wo163::kROk ? 1 : 0; out[1] = f.sequence; out[2] = wo216::kOpLifecycle; out[3] = reason;
        return send_frame(input.handle, kWo163Reply, out, static_cast<uint16_t>(4 + used), input.generation);
    },[](pipecontrol::Frame& f){
        f.loadStamp = loadsequence::stamp();
        f.readerTick=GetTickCount64();f.readerGeneration=wo216::lifecycle_generation();f.readerLife=p4::life_edge_tick();f.readerGameplay=wo216::lifecycle_gameplay();
        if (f.type == kAvatarEvent || f.type == kWo143 || f.type == kWo163 || f.type == wo218rules::kBatch)
            f.avatarBindingLimit = wo215::binding_watermark();
        if (f.type == kWo163 || f.type == wo218rules::kBatch) f.readerObservation = wo216::lifecycle_observation_stamp();
        if (f.type == kNpcSamples || f.type == pipecontrol::kEdge) {
            f.readerQpc = edge_qpc();
            f.readerObservation = wo216::lifecycle_observation_stamp();
        }
    });
    g_seq = input.reader.next_sequence();
    if (!ok) { input.failed = true; logf("PIPE: control reader rejected malformed/over-limit input, deferred overflow or failed ACK -- disconnecting"); }
    return ok;
}

// Peek only determines how many bytes are currently available; every one of
// those bytes may be consumed incrementally. Never wait for a complete frame.
// The 64 KiB turn bound also prevents a flooding peer from extending the 3.5 s
// single-request deadline forever. Reliable overflow fails the connection.
bool pump_control_available() {
    ReaderContext* input = t_reader;
    if (!input) return true;
    if (input->failed || input->generation != g_connGen.load() || !g_running) return false;
    size_t budget = 64 * 1024;
    while (budget) {
        DWORD available = 0;
        if (!PeekNamedPipe(input->handle, nullptr, 0, nullptr, &available, nullptr)) { input->failed = true; return false; }
        if (!available) return true;
        BYTE bytes[4096];
        DWORD take = available < sizeof bytes ? available : static_cast<DWORD>(sizeof bytes);
        if (take > budget) take = static_cast<DWORD>(budget);
        // This is the sole reader, and take <= the bytes Peek just observed.
        // No pending overlapped read exists while this pump runs.
        if (!read_all(input->handle, bytes, take) || !ingest(*input, bytes, take)) { input->failed = true; return false; }
        budget -= take;
    }
    return true;
}

bool next_normal_frame(ReaderContext& input, pipecontrol::Frame* frame) {
    while (!input.failed && g_running && input.generation == g_connGen.load()) {
        if (input.reader.pop(frame)) return true;
        if (!pump_control_available()) return false;
        if (input.reader.pop(frame)) return true;
        // Idle outer loop may block for one byte. Pump calls only consume known
        // available bytes and never enter this path while a main task is pending.
        BYTE byte = 0;
        if (!read_all(input.handle, &byte, 1) || !ingest(input, &byte, 1)) { input.failed = true; return false; }
    }
    return false;
}

// WO-110 R12: SHORTER than the agent's 5 s reply deadline (CombatPipe.cs
// ReplyDeadline). Both were 5 s, so when the game thread stalled the agent
// timed out first and the DLL's late failure reply then sat in the pipe as
// the answer to the NEXT command. Now the DLL gives up first and the agent
// receives an explicit Timeout/failure inside its own window.
constexpr unsigned kPipeSyncTimeoutMs = 3500;
constexpr uint8_t  kReasonTaskFaulted    = 17;   // mirrors PipeReason.TaskFaulted
constexpr uint8_t  kReasonUnknownCommand = 18;   // mirrors PipeReason.UnknownCommand
constexpr uint8_t  kReasonPvpProtectedConsumed = 21;   // mirrors PipeReason.PvpProtectedConsumed
constexpr uint8_t  kReasonPvpDispatchUnconfirmed = 22;
constexpr uint8_t  kReasonPvpRecipientRetired = 23;
constexpr uint8_t  kReasonPvpEffectObserved = 24;

// `work` must capture everything it needs BY VALUE: it can end up running
// well after this function has returned to its caller. Returns run_sync's
// own result (false = the frame never picked the task up) through outValue
// and the return value; a false return with no "timed out" log from the
// caller's usual pattern means THIS wait gave up, not run_sync's -- see the
// distinct log line below.
// `faultedOut` (WO-110 R12): set when the task ran but raised; the caller must
// then reply failure with kReasonTaskFaulted instead of `outValue`'s defaults
// -- an empty ScanResult with refuse=kOk would make the agent untrack every
// NPC, a default BodyState would report a body at rest.
template <typename T>
bool run_sync_bounded(const std::function<void(T&)>& work, const char* what, T& outValue,
                      bool* faultedOut = nullptr, bool* startedOut = nullptr) {
    if (t_edgeReply) {
        bool faulted = true;
        if (!loadsequence::allows(t_loadStamp, t_loadAccess)) return false;
        if (startedOut) *startedOut = true;
        try { faulted = !fault::guarded(g_sitePipeTask, [&] { work(outValue); }); }
        catch (...) { logf("PIPE: async %s raised a C++ exception on Main", what); }
        if (faultedOut) *faultedOut = faulted;
        return !faulted;
    }
    auto state = std::make_shared<PipeSyncState<T>>();
    const uint64_t generation = g_connGen.load();
    // WO-210 H.3: the task is posted to the main thread directly; serve() waits on the shared state, bounded. It used to be a detached
    // helper thread per request (its run_sync waited for the frame) -- one OS thread created and torn down for every pipe request, ~50 a
    // second on a host alone, and the host alone climbed ~50-85 MB/s with it. The guarantee is the same: nothing here references the
    // caller's frame (work is copied, state is shared), so a wait given up on can never dangle, and a task the frame runs late still lands.
    std::function<void(T&)> task = work;
    const auto loadStamp = t_loadStamp;
    const auto loadAccess = t_loadAccess;
    main_thread::post_when(&w218_single_ready, [state, task, generation, loadStamp, loadAccess] {
        {
            std::lock_guard<std::mutex> lock(state->mutex);
            if (state->cancelled || generation != g_connGen.load() || !loadsequence::allows(loadStamp, loadAccess)) {
                state->done = true; state->cv.notify_all(); return;
            }
            state->started = true;
        }
        const double started = w218_now_us();
        bool faulted = false;
        try {
            faulted = !fault::guarded(g_sitePipeTask, [&] { task(state->value); });
        } catch (...) {
            logf("PIPE: a task raised a C++ exception on the main thread -- swallowed");
            faulted = true;
        }
        w218_note_single(w218_now_us() - started);
        std::lock_guard<std::mutex> lock(state->mutex);
        state->ran = true;
        state->faulted = faulted;
        state->done = true;
        state->cv.notify_all();
    });

    std::unique_lock<std::mutex> lock(state->mutex);
    const auto waited = pipecontrol::wait_pumped(state->cv, lock, std::chrono::milliseconds(kPipeSyncTimeoutMs),
        [&] { return state->done; }, [&] { return pump_control_available() && generation == g_connGen.load() && g_running; });
    if (startedOut) *startedOut = state->started;
    if (waited != pipecontrol::Wait::Done) {
        if (!state->started) state->cancelled = true;
        lock.unlock();
        if (waited == pipecontrol::Wait::TimedOut)
            logf("PIPE: %s is still waiting on the main thread past %ums -- replying failure; pending work cancelled, running engine work retains safe ownership", what, kPipeSyncTimeoutMs);
        return false;
    }
    if (faultedOut) *faultedOut = state->faulted;
    if (state->faulted) logf("PIPE: %s FAULTED on the main thread -- replying failure, result discarded", what);
    outValue = state->value;
    return state->ran && !state->faulted;
}

struct DeathBody {
    combatactions::BodyProof actions{};
    void* soul = nullptr;
    uint64_t wuid = 0;
};

void* canonical_death_soul(void* soul) {
    if (void* canonical = soul ? buffs::as_c_soul(soul) : nullptr) return canonical;
    return soul;
}

struct DeathBackend {
    npcdeath::Scope scope;

    bool scope_current() const {
        return g_running && g_connected && scope.connection == g_connGen.load() && scope.lifecycle &&
            scope.lifecycle == wo216::lifecycle_generation() && wo216::lifecycle_gameplay() &&
            scope.playerLife == p4::life_edge_tick() && loadsequence::allows(scope.load, LoadAccess::Live);
    }

    DeathBody resolve(const npcdeath::Request& request) const {
        if (request.soul == npcdeath::Guid{}) return {};
        void* soul = canonical_death_soul(request.eid ? hits::soul_of_eid(request.eid) :
            rttr::tracked_soul_by_guid(request.soul.data()));
        if (!soul || soul == canonical_death_soul(rttr::read_player_soul())) return {};
        npcdeath::Guid liveGuid{};
        if (!rttr::soul_guid(soul, liveGuid.data()) || liveGuid != request.soul) return {};
        const uint64_t wuid = sctx::soul_wuid(soul);
        if (!wuid) return {};
        void* entity = request.eid ? engine::entity_by_id(request.eid) : wo141::x::entity_of(wuid);
        const uint32_t eid = entity ? engine::entity_id(entity) : 0;
        if (!eid || (request.eid && eid != request.eid) || hits::avatar_known(eid) || npcscan::body_kind(entity) < 0)
            return {};
        const auto proof = combatactions::observe_body(eid);
        if (!combatactions::detail::known_body(proof) || proof.entity != entity || proof.load != scope.load ||
            canonical_death_soul(hits::soul_of_eid(eid)) != soul || actions::entity_wuid(entity) != wuid)
            return {};
        return {proof, soul, wuid};
    }

    bool current(const DeathBody& body, const npcdeath::Request&, bool beforeApply) const {
        if (!scope_current() || !body.soul) return false;
        const uint32_t eid = body.actions.eid;
        auto proof = combatactions::observe_body(eid);
        if (!combatactions::detail::known_body(proof) || proof.eid != eid || proof.entity != body.actions.entity ||
            proof.actor != body.actions.actor || proof.lifecycle != body.actions.lifecycle || proof.load != body.actions.load ||
            canonical_death_soul(hits::soul_of_eid(eid)) != body.soul || sctx::soul_wuid(body.soul) != body.wuid)
            return false;
        // Death itself may release the combat component. The subsequent observation is read-only.
        return scope_current() && (!beforeApply || combatactions::detail::same_body(proof, body.actions));
    }

    npcdeath::Retirement retire(const DeathBody& body, uint64_t attempt) const {
        switch (combatactions::retire_for_body(body.actions, "remote-npc-death", attempt)) {
            case combatactions::ReleaseReceipt::Ready: return npcdeath::Retirement::Ready;
            case combatactions::ReleaseReceipt::Pending: return npcdeath::Retirement::Pending;
            case combatactions::ReleaseReceipt::Uncertain: return npcdeath::Retirement::Uncertain;
            case combatactions::ReleaseReceipt::Stale: return npcdeath::Retirement::Stale;
        }
        return npcdeath::Retirement::Uncertain;
    }

    bool ready(const DeathBody& body, uint64_t attempt) const { return combatactions::release_ready(body.actions, attempt); }
    bool abort(const DeathBody& body, uint64_t attempt) const { return combatactions::abort_release(body.actions, attempt); }

    npcdeath::Life life(const DeathBody& body) const {
        bool dead = false;
        if (!rttr::soul_bool(body.soul, "IsDead", &dead)) return npcdeath::Life::Unreadable;
        return dead ? npcdeath::Life::Dead : npcdeath::Life::Alive;
    }

    npcdeath::Preparation prepare(const DeathBody& body, const npcdeath::Request& request, uint64_t attempt) const {
        using Preparation = npcdeath::Preparation;
        const uint32_t eid = body.actions.eid;
        if (!current(body, request, true) || !ready(body, attempt)) return Preparation::Unchanged;
        // WO195 can remove engagement, wish and motion holds. From its first
        // call onward, a fault or refused readback cannot prove unchanged state.
        KCDMP_FAULT_CALL(site, "pipe::npc_death/prepare");
        try {
            return fault::guarded_or(site, Preparation::Uncertain, [&] {
                wo195::release(eid, "verified remote NPC death");
                if (!current(body, request, true) || !ready(body, attempt) || !hits::discard_from(eid, false))
                    return Preparation::Uncertain;
                uint8_t payload[]{wo131::kOpCopyGuard, wo131::kGuardOff, 0, 0, 0, 0};
                std::memcpy(payload + 2, &eid, sizeof eid);
                uint8_t guard[32]{};
                size_t used = 0;
                const auto result = wo131::handle(payload, sizeof payload, guard, sizeof guard, &used);
                return result == wo131::kROk && used == 1 && guard[0] == 1 ? Preparation::Ready : Preparation::Uncertain;
            });
        } catch (...) {
            report_tag(body, request, "prepare-exception");
            return Preparation::Uncertain;
        }
    }

    bool apply(const DeathBody& body, const npcdeath::Request& request) const {
        report_tag(body, request, "death-dispatched");
        // The confirmed Soul pointer is used once. An unreadable result never triggers a second invoke or a GUID re-lookup write.
        KCDMP_FAULT_CALL(site, "pipe::npc_death/TakeDamage");
        try {
            return fault::guarded_or(site, false, [&] {
                return rttr::apply_damage_soul_ex(body.soul, 0.0f, 100000.0f, nullptr, 1);
            });
        } catch (...) {
            report_tag(body, request, "apply-exception");
            return false;
        }
    }

    void confirm(const DeathBody& body, const npcdeath::Request& request) const {
        rttr::note_remote_death(request.soul.data(), body.soul);
        wo216::p5_copy_dead(body.actions.eid);
    }

    void report_tag(const DeathBody& body, const npcdeath::Request& request, const char* stage, const char* reason = nullptr) const {
        logf("MP-LANE2-H6 attempt=%llu eid=0x%X path=%s stage=%s lifecycle=%llu connection=%llu%s",
            static_cast<unsigned long long>(request.attempt), body.actions.eid ? body.actions.eid : request.eid,
            request.eid ? "named" : "guid", stage, static_cast<unsigned long long>(scope.lifecycle),
            static_cast<unsigned long long>(scope.connection), reason ? reason : body.soul ? "" :
                (request.eid ? " reason=named-binding-unproven" : " reason=guid-tracked-binding-unproven"));
    }

    void report(const DeathBody& body, const npcdeath::Request& request, npcdeath::Stage stage) const {
        switch (stage) {
            case npcdeath::Stage::ReleasePending: return report_tag(body, request, "release-pending");
            case npcdeath::Stage::ReleaseUncertain: return report_tag(body, request, "release-uncertain");
            case npcdeath::Stage::Ready: return report_tag(body, request, "ready");
            case npcdeath::Stage::PrepareUnchanged: return report_tag(body, request, "prepare-unchanged");
            case npcdeath::Stage::PrepareUncertain: return report_tag(body, request, "prepare-uncertain");
            case npcdeath::Stage::PrepareObservedDead: return report_tag(body, request, "prepare-observed-dead");
            case npcdeath::Stage::DeathPending: return report_tag(body, request, "death-pending");
            case npcdeath::Stage::Applied: return report_tag(body, request, "applied");
            case npcdeath::Stage::Uncertain: return report_tag(body, request, "uncertain");
            case npcdeath::Stage::Stale: return report_tag(body, request, "stale");
            case npcdeath::Stage::Aborted: return report_tag(body, request, "aborted-before-apply");
            case npcdeath::Stage::AbortedUnadmitted: return report_tag(body, request, "aborted-unadmitted", " reason=never-admitted");
            case npcdeath::Stage::ApplyUncertain: return report_tag(body, request, "apply-uncertain");
        }
    }
};

npcdeath::Attempts<DeathBody> g_npcDeaths;

// Admitted lane requests call the same handler on Main and capture only their direct reply.
void dispatch_frame(HANDLE h, uint64_t generation, const pipecontrol::Frame& incoming) {
        const uint8_t type = incoming.type;
        const uint16_t len = static_cast<uint16_t>(incoming.body.size());
        // Keep a non-null address for old handlers' zero-length branches.
        BYTE empty = 0; const BYTE* body = len ? incoming.body.data() : &empty;
        const uint8_t seq = incoming.sequence;
        crash::note_pipe(type, len ? body[0] : 0, len);
        const p6render::Stamp renderStamp{incoming.readerGeneration,incoming.readerLife,incoming.readerTick,incoming.readerGameplay,
                                          incoming.avatarBindingLimit,generation + 1,incoming.loadStamp,incoming.readerObservation};
        if (type == wo218rules::kBatch) { w218_on_batch(h, body, len, renderStamp, incoming.loadStamp); return; }
        t_loadStamp = incoming.loadStamp;
        t_loadAccess = load_access(type, body, len);
        if (!load_allows(type, body, len, incoming.loadStamp, t_loadAccess)) {
            if (wo218rules::batchable(type)) {
                const BYTE reply[]{0, seq, body[0], kLoadRefused};
                send_frame(h, wo218rules::reply_type(type), reply, sizeof reply, generation);
            } else if (type == kAttributedDamage || type == kLeashSample || type == kJoinPlace) {
                const BYTE reply[]{0, seq};
                const uint8_t replyType = type == kAttributedDamage ? kAttributedReply : type == kLeashSample ? kLeashReply : kJoinPlaceReply;
                send_frame(h, replyType, reply, sizeof reply, generation);
            } else if (type == kApplyDeath) send_result(h, false, seq, static_cast<uint8_t>(npcdeath::Receipt::Stale));
            else send_result(h, false, seq, kLoadRefused);
            return;
        }

        switch (type) {
            case kPing:
                send_frame(h, kPong, nullptr, 0);
                break;

            case kApplyDamage: {
                if (len != kApplyDamageLen) {
                    logf("PIPE: ApplyDamage wrong length %u", len);
                    send_result(h, false, seq);
                    break;
                }
                std::array<unsigned char, 16> guid;
                std::memcpy(guid.data(), body, 16);
                float stamina, health;
                std::memcpy(&stamina, body + 16, 4);
                std::memcpy(&health,  body + 20, 4);
                if (!std::isfinite(stamina) || !std::isfinite(health) || stamina < 0.0f || health < 0.0f) {
                    send_result(h, false, seq);
                    break;
                }
                const bool suppress = (body[24] & kFlagSuppressHitReaction) != 0;
                const bool nonLethal = (body[24] & kFlagNonLethal) != 0;   // WO-147

                // Onto the game's thread, and wait so the agent gets a truthful
                // result rather than an optimistic one.
                bool ok = false;
                bool faultedFlag = false;
                const bool ran = run_sync_bounded<bool>(
                    [guid, stamina, health, suppress, nonLethal](bool& result) {
                        void* targetSoul = rttr::find_soul_by_guid(guid.data());
                        if (targetSoul && p4::protected_player(targetSoul)) {
                            logf("T3-RECOVERY hit=PlayerHenry decision=protected_consumed applied_hp=0 applied_st=0");
                            result = true; return; // consume reliable order, never replay the hit after grace
                        }
                        void* canonicalTarget = canonical_death_soul(targetSoul);
                        if (!canonicalTarget) return;
                        const bool isPlayer = canonicalTarget == canonical_death_soul(rttr::read_player_soul());
                        if (nonLethal || !isPlayer) {
                            // WO-147: the field's fist-fight opponent died on the joiner's copy from the host's
                            // own non-fatal blow (9.35 on a copy the follow had just set to the host's 4.8).
                            // The host decides deaths: this damage stops 1 hp short.
                            void* s = targetSoul;
                            float cur = -1.0f, hp = 0.0f;
                            if (!rttr::soul_state(canonicalTarget, "health", &cur) || !npcdeath::nonlethal_health(health, cur, hp)) {
                                logf("PIPE: ApplyDamage non-lethal refused -- current target health unreadable");
                                return;
                            }
                            auto receipt = rttr::invoke_damage_soul(s, stamina, hp, nullptr, suppress ? 1 : -1);
                            if (suppress && receipt == rttr::DamageInvocation::NotInvoked)
                                receipt = rttr::invoke_damage_soul(s, stamina, hp, nullptr, -1);
                            result = receipt == rttr::DamageInvocation::Acknowledged;
                            if (result) rttr::note_remote_damage(guid.data(), hp);
                            if (hp != health) logf("PIPE: ApplyDamage non-lethal: %.2f of %.2f applied (health %.2f) -- the host decides deaths", hp, health, cur);
                            return;
                        }
                        result = rttr::apply_damage(guid.data(), stamina, health, suppress);
                        if (result) rttr::note_remote_damage(guid.data(), health);
                        // WO-132: a forwarded hit on the local player (player_henry's
                        // soul id) is never put back by a discard watch.
                        static const unsigned char kHenry[16] = {0xfb, 0xcf, 0x2d, 0x4c, 0xa1, 0xde, 0x63, 0x62, 0x72, 0xd7, 0xb3, 0x9f, 0x4d, 0xb2, 0xd8, 0xb5};
                        if (result && std::memcmp(guid.data(), kHenry, 16) == 0) { kcdmp::hits::note_player_damage(stamina, health); p4::note_damage(targetSoul, health, "PlayerHenry"); }
                    }, "ApplyDamage", ok, &faultedFlag);
                if (!ran) logf("PIPE: ApplyDamage timed out waiting for a frame");
                logf("PIPE: ApplyDamage stamina=%.2f health=%.2f -> %s",
                     stamina, health, ok ? "applied" : "soul not loaded / failed");
                send_result(h, ran && ok, seq, (ran && ok) ? 0 : (faultedFlag ? kReasonTaskFaulted : 0));
                break;
            }

            case kApplyDeath: {
                if ((len != kApplyDeathLen && len != kApplyDeathLen + 1) ||
                    (len == kApplyDeathLen + 1 && body[kApplyDeathLen] > static_cast<uint8_t>(npcdeath::Intent::AbortBeforeApply))) {
                    logf("PIPE: ApplyDeath refused an invalid request (length %u)", len);
                    send_result(h, false, seq, static_cast<uint8_t>(npcdeath::Receipt::Stale));
                    break;
                }
                npcdeath::Request request;
                std::memcpy(request.soul.data(), body, request.soul.size());
                std::memcpy(&request.eid, body + 16, sizeof request.eid);
                std::memcpy(&request.lifecycle, body + 20, sizeof request.lifecycle);
                std::memcpy(&request.attempt, body + 28, sizeof request.attempt);
                const auto intent = len == kApplyDeathLen ? npcdeath::Intent::Advance :
                    static_cast<npcdeath::Intent>(body[kApplyDeathLen]);
                const npcdeath::Scope scope{generation, renderStamp.generation, incoming.loadStamp, renderStamp.life};
                auto reply = npcdeath::Receipt::Uncertain;
                const bool ran = run_sync_bounded<npcdeath::Receipt>(
                    [request, scope, intent, gameplay = renderStamp.gameplay](npcdeath::Receipt& result) {
                        DeathBackend backend{scope};
                        result = gameplay ? g_npcDeaths.step(request, scope, backend, intent) : npcdeath::Receipt::Stale;
                    }, "ApplyDeath", reply);
                if (!ran) reply = npcdeath::Receipt::Uncertain; // the task may have entered the engine before the caller timed out
                send_result(h, reply == npcdeath::Receipt::Applied, seq, static_cast<uint8_t>(reply));
                break;
            }

            case kSetFactionHostile: {
                if (len != kSetFactionHostileLen) {
                    logf("PIPE: SetFactionHostile wrong length %u", len);
                    send_result(h, false, seq);
                    break;
                }
                std::array<unsigned char, 16> guid;
                std::memcpy(guid.data(), body, 16);
                const bool hostile = body[16] != 0;
                bool ok = false;
                bool faultedFlag = false;
                const bool ran = run_sync_bounded<bool>(
                    [guid, hostile](bool& result) { result = rttr::set_ghost_faction_hostile(guid.data(), hostile); },
                    "SetFactionHostile", ok, &faultedFlag);
                if (!ran) logf("PIPE: SetFactionHostile timed out waiting for a frame");
                logf("PIPE: SetFactionHostile hostile=%s -> %s",
                     hostile ? "true" : "false", ok ? "applied" : "ghost not loaded / failed");
                send_result(h, ran && ok, seq, (ran && ok) ? 0 : (faultedFlag ? kReasonTaskFaulted : 0));
                break;
            }

            case kGhostSwing: {
                if (len < kGhostSwingMinLen || len > kGhostSwingMaxLen) {
                    logf("PIPE: GhostSwing wrong length %u", len);
                    send_result(h, false, seq);
                    break;
                }
                uint32_t entityId = 0;
                std::memcpy(&entityId, body, 4);
                const size_t specLen = len - 4;
                std::string spec(reinterpret_cast<const char*>(body + 4), specLen);

                rttr::SwingResult res = rttr::SwingResult::Ok;
                const bool ran = run_sync_bounded<rttr::SwingResult>(
                    [entityId, spec, renderStamp](rttr::SwingResult& result) {
                        if (wo221::on(wo221::kBitRemoteCombat)) {
                            void* entity = engine::entity_by_id(entityId);
                            const char* name = entity ? engine::entity_name(entity) : nullptr;
                            uint8_t peer = 0;
                            if (name && rpmeasure::partner_id(name, peer)) {
                                result = rttr::SwingResult::OwnerOwns;
                                return;
                            }
                        }
                        if (kcdmp::wo209::row_attack(entityId, spec.c_str())) { result = rttr::SwingResult::Ok; return; }   // WO-209 B: the copy's own attack
                        // WO-216 F.4 / G: the owner plays the host's row on its copy (never "owner-owns"): poses for a fight with a player,
                        // npc_fights for a fight among the host's NPCs; reaction rows keep WO-214's own path below
                        if (kcdmp::wo208::probe_owned(entityId) && !kcdmp::wo214rules::reaction_row(spec.c_str()) &&
                            kcdmp::wo216::on(kcdmp::wo209::mirror_holds_player(entityId) ? kcdmp::wo216rules::kBitPoses : kcdmp::wo216rules::kBitNpcFights)) {
                            result = static_cast<rttr::SwingResult>(kcdmp::wo208::owner_play_row(entityId, spec.c_str()));
                            return;
                        }
                        // WO-208 A.1: one owner -- WO-214 D.1/D.2 (reaction_rows): the host's hit and death reactions play on an owned copy too
                        if (kcdmp::wo214rules::owner_refuses_row(kcdmp::wo208::probe_owned(entityId), kcdmp::wo214::on(kcdmp::wo214rules::kBitReactionRows), spec.c_str())) {
                            result = kcdmp::wo214::on(kcdmp::wo214rules::kBitReactionRows) ? rttr::SwingResult::OwnerOwns : rttr::SwingResult::QueueFaulted;
                            return;
                        }
                        if (kcdmp::wo208::probe_owned(entityId)) kcdmp::wo214::note_owned_reaction(kcdmp::wo214rules::death_row(spec.c_str()));
                        result = rttr::ghost_swing(entityId, spec.c_str());
                        if (result == rttr::SwingResult::Ok) {
                            kcdmp::wo187::note_move(entityId);   // WO-187 C2: the move's scope is watched
                            if (renderStamp.gameplay && renderStamp.generation == wo216::lifecycle_generation() &&
                                renderStamp.life == p4::life_edge_tick()) rpmeasure::note_action(entityId, renderStamp.readTick);
                        }
                    },
                    "GhostSwing", res);
                // A task that never ran is NOT the same failure as one that
                // ran and was refused -- WO-100 Phase 4 item 3. Report it as
                // its own code rather than folding it into the last one.
                if (!ran) {
                    logf("PIPE: GhostSwing timed out waiting for a frame");
                    res = rttr::SwingResult::Timeout;
                }
                const bool ok = (res == rttr::SwingResult::Ok);
                if (!ok) logf("PIPE: GhostSwing entity=%u -> %s", entityId, rttr::swing_result_name(res));
                send_result(h, ok, seq, static_cast<uint8_t>(res));
                break;
            }

            case kGhostIsolate: {
                if (len != kGhostIsolateLen) {
                    logf("PIPE: GhostIsolate wrong length %u", len);
                    send_result(h, false, seq);
                    break;
                }
                std::array<unsigned char, 16> guid;
                std::memcpy(guid.data(), body, 16);
                const bool on = body[16] != 0;
                bool ok = false;
                bool faultedFlag = false;
                const bool ran = run_sync_bounded<bool>(
                    [guid, on](bool& result) {
                        result = sctx::apply_isolation(guid.data(), on);
                        kcdmp::motion::identity(guid.data(), on);   // WO-154 2: its reaction contexts from spawn
                    },
                    "GhostIsolate", ok, &faultedFlag);
                if (!ran) logf("PIPE: GhostIsolate timed out waiting for a frame");
                logf("PIPE: GhostIsolate on=%s -> %s", on ? "true" : "false",
                     ok ? "all contexts in state" : "not fully applied (see SCTX lines)");
                send_result(h, ran && ok, seq, (ran && ok) ? 0 : (faultedFlag ? kReasonTaskFaulted : 0));
                break;
            }

            // WO-97: read-only probe of the quest concept tree. Runs on the
            // game's main thread like every other engine touch here, and
            // reports only through the native log -- the payload that matters
            // (root module names, node vs null) is many lines of text, not a
            // wire field. Result byte says whether the probe ran, not what it
            // found.
            // WO-100.5 Phase 2: the continuous body-state read. Read-only,
            // and deliberately silent -- the agent calls this at the position
            // stream's cadence, so a log line per sample would be a flood.
            // The ok byte carries every refusal; the agent counts them.
            case kReadBodyState: {
                kcdmp::mannequin::BodyState bs{};
                if (len != kReadBodyStateLen) {
                    logf("PIPE: ReadBodyState wrong length %u", len);
                    send_body_state(h, false, seq, bs);
                    break;
                }
                uint32_t entityId = 0;
                std::memcpy(&entityId, body, 4);
                const bool wantPlayer = (entityId == 0);
                // WO-110 R12: the lambda used to capture the stack `bs` by
                // reference; after a bounded-wait timeout it could run later and
                // write into a dead frame. The result now lives in the shared
                // state (process lifetime), captured by value only.
                struct BodyStateOut { bool ok = false; kcdmp::mannequin::BodyState bs{}; };
                BodyStateOut r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<BodyStateOut>(
                    [wantPlayer, entityId](BodyStateOut& out) {
                        out.ok = kcdmp::mannequin::read_body_state(wantPlayer, entityId, &out.bs);
                    }, "ReadBodyState", r, &faulted);
                if (faulted) r.bs = kcdmp::mannequin::BodyState{};
                send_body_state(h, ran && r.ok, seq, r.bs);
                break;
            }

            // WO-102 Phase 1: position + yaw + riding + body state from one
            // frame. Read-only and quiet, like 0x09: the refuse byte carries
            // every gate, the native log gets one line per verdict change.
            case kReadLocalState: {
                kcdmp::localstate::LocalState ls{};
                if (len != kReadLocalStateLen) {
                    logf("PIPE: ReadLocalState wrong length %u", len);
                    ls.refuse = kcdmp::localstate::kModuleMissing;
                    send_local_state(h, false, seq, ls);
                    break;
                }
                uint32_t entityId = 0;
                std::memcpy(&entityId, body, 4);
                if (entityId != 0) {
                    logf("PIPE: ReadLocalState entityId=%u refused -- only the player (0) is supported", entityId);
                    ls.refuse = kcdmp::localstate::kNoPlayerActor;
                    send_local_state(h, false, seq, ls);
                    break;
                }
                // WO-110 R12: by-value capture; result in the shared state (see ReadBodyState).
                struct LocalStateOut { bool ok = false; bool ok2 = false; kcdmp::localstate::LocalState ls{}; kcdmp::motion::State2 st2{}; };
                LocalStateOut r{};
                // WO-213 D.4: this frame's read, made by the frame hook while the agent asks -- answered here, without waiting a frame
                if (kcdmp::wo213::local_take(&r.ls, &r.ok, &r.st2, &r.ok2)) {
                    send_local_state(h, r.ok, seq, r.ls, r.ok2 ? &r.st2 : nullptr);
                    break;
                }
                bool faulted = false;
                const bool ran = run_sync_bounded<LocalStateOut>(
                    [](LocalStateOut& out) {
                        out.ok = kcdmp::localstate::read_local_state(&out.ls);
                        if (out.ok) out.ok2 = kcdmp::motion::read_local_state2(&out.st2, out.ls.rotZ);
                    },
                    "ReadLocalState", r, &faulted);
                if (faulted) { r.ls = kcdmp::localstate::LocalState{}; r.ls.refuse = kcdmp::localstate::kReadFaulted; r.ok2 = false; }
                send_local_state(h, ran && r.ok, seq, r.ls, r.ok2 ? &r.st2 : nullptr);
                break;
            }

            // WO-102.5 Phase 2: the batched native NPC scan (npc_scan.h).
            // Read-only and quiet like 0x0A: the reply's refuse/truncated
            // bytes carry every gate, one native log line per verdict change.
            case kScanNpcs: {
                kcdmp::npcscan::ScanResult sr{};
                if (len < kScanNpcsMinLen || len > kScanNpcsMaxLen) {
                    logf("PIPE: ScanNpcs wrong length %u", len);
                    sr.refuse = kcdmp::npcscan::kModuleMissing;
                    send_npc_scan_result(h, false, seq, sr);
                    break;
                }
                const uint8_t anchorCount = body[0];
                if (anchorCount < 1 || anchorCount > kScanNpcsAnchorMax ||
                    static_cast<int>(len) != 1 + 4 + anchorCount * 12) {
                    logf("PIPE: ScanNpcs anchorCount=%u inconsistent with len=%u", anchorCount, len);
                    sr.refuse = kcdmp::npcscan::kModuleMissing;
                    send_npc_scan_result(h, false, seq, sr);
                    break;
                }
                float radius = 0;
                std::memcpy(&radius, body + 1, 4);
                std::vector<kcdmp::npcscan::Anchor> anchors(anchorCount);
                for (int i = 0; i < anchorCount; ++i) {
                    std::memcpy(&anchors[i], body + 5 + i * 12, 12);
                }
                bool ok = false;
                bool faulted = false;
                const bool ran = run_sync_bounded<kcdmp::npcscan::ScanResult>(
                    [anchors, radius](kcdmp::npcscan::ScanResult& result) {
                        kcdmp::npcscan::scan(anchors.data(), static_cast<int>(anchors.size()), radius, &result);
                    }, "ScanNpcs", sr, &faulted);
                // WO-110 R12: a faulted or never-run scan must not reply an
                // empty result with refuse=kOk -- the agent would push an empty
                // set and the owner's rescan would untrack every NPC.
                if (faulted || !ran) {
                    sr = kcdmp::npcscan::ScanResult{};
                    sr.refuse = kcdmp::npcscan::kReadFaulted;
                }
                ok = ran && !faulted && sr.refuse == kcdmp::npcscan::kOk;
                if (!ran) logf("PIPE: ScanNpcs timed out waiting for a frame");
                send_npc_scan_result(h, ok, seq, sr);
                break;
            }

            // WO-113: session state and the respawn toggle. Atomic setters, so
            // no main-thread hop is needed; the tick picks them up.
            case kSetSession:
            case kSetRespawn: {
                if (len != 1) {
                    logf("PIPE: %s wrong length %u", type == kSetSession ? "SetSession" : "SetRespawn", len);
                    send_result(h, false, seq);
                    break;
                }
                const bool on = body[0] != 0;
                if (type == kSetSession) respawn::set_session(on, "agent");
                else respawn::set_enabled(on, "agent");
                send_result(h, true, seq);
                break;
            }

            // WO-114 Phase 2: the partner for the wake choice. Locked setter.
            case kSetPartner: {
                if (len != kSetPartnerLen) {
                    logf("PIPE: SetPartner wrong length %u", len);
                    send_result(h, false, seq);
                    break;
                }
                float x = 0, y = 0, z = 0, r = 0;
                std::memcpy(&x, body + 1, 4);
                std::memcpy(&y, body + 5, 4);
                std::memcpy(&z, body + 9, 4);
                std::memcpy(&r, body + 13, 4);
                p4::Context context;
                const bool decoded = p4rules::context(body + 17, len - 17, &context);
                const bool accepted = decoded && respawn::set_partner(body[0] != 0, x, y, z, r, context);
                send_result(h, accepted, seq);
                break;
            }

            case kMirrorGrave: {
                if (len != kMirrorGraveLen) {
                    logf("PIPE: MirrorGrave wrong length %u", len);
                    send_result(h, false, seq);
                    break;
                }
                const uint8_t op = body[0], owner = body[1];
                uint64_t id = 0;
                float x = 0, y = 0, z = 0;
                std::memcpy(&id, body + 2, 8);
                std::memcpy(&x, body + 10, 4);
                std::memcpy(&y, body + 14, 4);
                std::memcpy(&z, body + 18, 4);
                bool ok = false;
                bool faultedFlag = false;
                const bool ran = run_sync_bounded<bool>(
                    [op, owner, id, x, y, z](bool& result) {
                        if (op == 1) result = actions::mirror_add(owner, id, x, y, z);
                        else if (op == 0) result = actions::mirror_remove(owner, id);
                        else if (op == 3) result = actions::partner_pin(owner, x, y, z, static_cast<unsigned>(id & 0xFFu));   // WO-164 C2: a partner's pin set / moved; WO-171: the picture code rides the unused id field
                        else if (op == 4) result = actions::partner_pin_remove(owner);         // WO-164 C2: ... removed
                        else { actions::mirror_clear(owner); result = true; }
                    }, "MirrorGrave", ok, &faultedFlag);
                if (op != 3 || !(ran && ok))   // WO-164: a pin is set every 2 s -- its own lines say what changed
                logf("PIPE: MirrorGrave op=%u owner=%u id=0x%016llX -> %s", op, owner,
                     static_cast<unsigned long long>(id), (ran && ok) ? "applied" : "refused");
                send_result(h, ran && ok, seq, (ran && ok) ? 0 : (faultedFlag ? kReasonTaskFaulted : 0));
                break;
            }

            case kListGraves: {
                struct ListOut { int n = 0; actions::GraveInfo g[kMaxGraveList]{}; };
                ListOut r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<ListOut>(
                    [](ListOut& out) { out.n = actions::graves_list(out.g, kMaxGraveList); },
                    "ListGraves", r, &faulted);
                send_grave_list(h, ran && !faulted, seq, r.g, (ran && !faulted) ? r.n : 0);
                break;
            }

            // WO-118: the native per-frame writer (npc_drive.h). Samples,
            // holds, config and status never wait for a frame; only a bind
            // (engine reads) is marshalled onto the main thread.
            case kNpcSamples: {
                const uint8_t r = npcdrive::on_samples(body, len,
                    {incoming.readerQpc, {incoming.readerObservation, generation + 1}, incoming.loadStamp, incoming.readerLife});
                if (r != npcdrive::kOk) logf("PIPE: NpcSamples refused (%s, %u bytes)", npcdrive::reason_name(r), len);
                send_result(h, r == npcdrive::kOk, seq, r);
                break;
            }
            case edgelanes::kRawPose: {
                const uint8_t r = t_edgeReply ? npcdrive::on_raw_pose(body, len,
                    {incoming.readerQpc, {incoming.readerObservation, generation + 1}, incoming.loadStamp, incoming.readerLife}) : npcdrive::kBadRequest;
                send_result(h, r == npcdrive::kOk, seq, r);
                break;
            }
            case edgelanes::kTimedPose: {
                const uint8_t r = t_edgeReply ? npcdrive::on_timed_pose(body, len,
                    {incoming.readerQpc, {incoming.readerObservation, generation + 1}, incoming.loadStamp, incoming.readerLife}) : npcdrive::kBadRequest;
                send_result(h, r == npcdrive::kOk, seq, r);
                break;
            }
            case edgelanes::kTimelineConfig: {
                const uint8_t r = t_edgeReply && len == 1 && body[0] <= 1 ? npcdrive::configure_timeline(body[0]) : npcdrive::kBadRequest;
                if (r == npcdrive::kOk) timelineactions::configure(body[0] != 0);
                send_result(h, r == npcdrive::kOk, seq, r);
                break;
            }
            case edgelanes::kTimedAction: {
                const auto r = t_edgeReply ? timelineactions::submit(body, len,
                    {incoming.readerObservation, generation + 1, incoming.readerLife, incoming.loadStamp}, incoming.readerTick) : timelineactions::Invalid;
                send_result(h, r == timelineactions::Accepted, seq, static_cast<uint8_t>(r));
                break;
            }
            case edgelanes::kCombatRow:
            case edgelanes::kCombatEvent: {
                const timelineactions::Scope scope{incoming.readerObservation, generation + 1, incoming.readerLife, incoming.loadStamp};
                const auto result = !t_edgeReply ? timelineactions::Invalid :
                    (type == edgelanes::kCombatRow ? timelineactions::register_combat(body, len, scope) :
                                                   timelineactions::submit_combat(body, len, scope, incoming.readerTick));
                send_result(h, result == timelineactions::Accepted, seq, static_cast<uint8_t>(result));
                break;
            }
            case edgelanes::kRemoteRelocation: {
                const uint8_t r = t_edgeReply ? npcdrive::authorize_remote_relocation(body, len,
                    {incoming.readerQpc, {incoming.readerObservation, generation + 1}, incoming.loadStamp}) : npcdrive::kBadRequest;
                send_result(h, r == npcdrive::kOk, seq, r);
                break;
            }
            case edgelanes::kRangedHand: {
                using namespace timelineactions;
                const Scope scope{incoming.readerObservation, generation + 1, incoming.readerLife, incoming.loadStamp};
                const auto receipt = t_edgeReply ? handle_ranged_hand(body, len, scope) : HandObservation{};
                uint8_t out[kRangedHandReplySize]{static_cast<uint8_t>(receipt.result == Accepted), 0,
                    kRangedHandVersion, receipt.result, receipt.known};
                std::copy(receipt.left.begin(), receipt.left.end(), out + 5);
                std::copy(receipt.right.begin(), receipt.right.end(), out + 21);
                send_frame(h, edgelanes::typed_reply(type), out, sizeof out, generation);
                break;
            }
            case edgelanes::kProbe: {
                BYTE out[10]{};
                if (t_edgeReply && len == 9 && body[0] == 1) {
                    const uint32_t nonce = edgelanes::read_u32(body + 1);
                    const uint32_t frames = edgelanes::read_u32(body + 5);
                    out[0] = edge_probe_begin(nonce, frames, generation, incoming.readerObservation) ? 1 : 0;
                    edgelanes::put_u32(out + 2, nonce);
                    edgelanes::put_u32(out + 6, frames);
                }
                send_frame(h, edgelanes::typed_reply(type), out, sizeof out, generation);
                break;
            }
            case kNpcHold: {
                const uint8_t r = npcdrive::on_hold(body, len, incoming.loadStamp);
                send_result(h, r == npcdrive::kOk, seq, r);
                break;
            }
            case kNpcConfig: {
                const uint8_t r = npcdrive::on_config(body, len);
                send_result(h, r == npcdrive::kOk, seq, r);
                break;
            }
            case kNpcStatus:
                send_npc_status(h, seq);
                break;
            // ---- WO-121 -----------------------------------------------------
            case kMotionConfig: {
                const uint8_t r = kcdmp::motion::on_config(body, len);
                send_result(h, r == 0, seq, r);
                break;
            }
            case kAvatarEvent: {
                const uint8_t r = kcdmp::motion::on_avatar_event(body, len, incoming.avatarBindingLimit,
                    incoming.readerLife, incoming.readerGeneration, generation + 1);
                send_result(h, r == 0, seq, r);
                break;
            }
            case kHitsConfig: {
                const uint8_t r = kcdmp::hits::on_config(body, len);
                send_result(h, r == 0, seq, r);
                break;
            }
            case kAttributedDamage: {
                std::vector<uint8_t> copy(body, body + len);
                kcdmp::hits::AttribResult ar{};
                bool faulted = false;
                const bool ran = run_sync_bounded<kcdmp::hits::AttribResult>(
                    [copy](kcdmp::hits::AttribResult& out) { out = kcdmp::hits::apply_attributed(copy.data(), copy.size()); },
                    "AttributedDamage", ar, &faulted);
                if (!ran) { ar = kcdmp::hits::AttribResult{}; ar.reason = faulted ? 17 : 16; }
                BYTE rb[3 + 16]{};
                rb[0] = ar.ok ? 1 : 0; rb[1] = seq; rb[2] = ar.steps;
                std::memcpy(rb + 3, &ar.attackerWuid, 8);
                std::memcpy(rb + 11, &ar.victimWuid, 8);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kAttributedReply, rb, sizeof(rb));
                LeaveCriticalSection(&g_write_lock);
                logf("PIPE: AttributedDamage -> ok=%d steps=0x%X reason=%u", ar.ok ? 1 : 0, ar.steps, ar.reason);
                break;
            }
            case kApplyPvpHit: {
                std::vector<uint8_t> copy(body, body + len);
                using wo155rules::HitResult;
                HitResult outcome = HitResult::Refused;
                bool started = false;
                const wo155rules::Recipient recipient{
                    incoming.readerGeneration, incoming.readerLife, generation + 1, incoming.readerGameplay};
                const bool ran = run_sync_bounded<HitResult>(
                    [copy, recipient, readTick = incoming.readerTick, seq](HitResult& out) {
                        out = hits::apply_pvp_hit(copy.data(), copy.size(), recipient, readTick, seq);
                    }, "ApplyPvpHit", outcome, nullptr, &started);
                bool ok = false;
                uint8_t reason = 0;
                if (!ran) reason = started ? kReasonPvpDispatchUnconfirmed : 16;
                else switch (outcome) {
                    case HitResult::Acknowledged: ok = true; break;
                    case HitResult::ProtectedConsumed: ok = true; reason = kReasonPvpProtectedConsumed; break;
                    case HitResult::EffectObserved: ok = true; reason = kReasonPvpEffectObserved; break;
                    case HitResult::DispatchUnconfirmed: reason = kReasonPvpDispatchUnconfirmed; break;
                    case HitResult::RecipientRetired: reason = kReasonPvpRecipientRetired; break;
                    case HitResult::Refused: break;
                }
                const BYTE reply[]{static_cast<BYTE>(ok ? 1 : 0), seq, reason};
                send_frame(h, kResult, reply, sizeof reply, generation);
                break;
            }
            case kWo121Status: {
                char text[900]{};
                int n = kcdmp::motion::status_text(text, 520);
                if (n < 0) n = 0;
                if (n > 519) n = 519;
                text[n++] = ' ';
                int m = kcdmp::hits::status_text(text + n, static_cast<int>(sizeof(text)) - n);
                if (m > 0) n += m;
                if (n > static_cast<int>(sizeof(text)) - 1) n = static_cast<int>(sizeof(text)) - 1;
                BYTE rb[2 + sizeof(text)]{};
                rb[0] = 1; rb[1] = seq;
                std::memcpy(rb + 2, text, n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo121StatusReply, rb, static_cast<uint16_t>(2 + n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kNpcBind: {
                npcdrive::BindRequest req{};
                if (!npcdrive::parse_bind(body, len, &req)) {
                    logf("PIPE: NpcBind malformed (%u bytes)", len);
                    send_result(h, false, seq, npcdrive::kBadRequest);
                    break;
                }
                if (req.strict) {
                    req.readerLoad = incoming.loadStamp;
                    req.readerConnection = generation + 1;
                    struct BindReply { uint8_t reason = npcdrive::kFault; uint64_t receipt = 0; };
                    BindReply reply{};
                    const bool ran = run_sync_bounded<BindReply>(
                        [req](BindReply& out) { out.reason = npcdrive::bind_main(req, &out.receipt); },
                        "NpcBindStrict", reply);
                    BYTE rb[11]{static_cast<BYTE>(ran && reply.reason == npcdrive::kOk), seq,
                        ran ? reply.reason : static_cast<BYTE>(npcdrive::kFault)};
                    if (rb[0]) std::memcpy(rb + 3, &reply.receipt, 8);
                    send_frame(h, kResult, rb, sizeof rb, generation);
                    break;
                }
                uint8_t r = npcdrive::kFault;
                bool faulted = false;
                const bool ran = run_sync_bounded<uint8_t>(
                    [req](uint8_t& out) { out = npcdrive::bind_main(req); }, "NpcBind", r, &faulted);
                if (!ran) r = faulted ? static_cast<uint8_t>(npcdrive::kFault) : static_cast<uint8_t>(npcdrive::kDisarmed);
                send_result(h, ran && r == npcdrive::kOk, seq, r);
                break;
            }
            case kNpcTrace: {
                if (len < 4 || body[2] == 0 || static_cast<size_t>(3 + body[2]) != len || body[2] > 63) {
                    send_result(h, false, seq, 2);
                    break;
                }
                uint16_t secs = 0;
                std::memcpy(&secs, body, 2);
                char name[64]{};
                std::memcpy(name, body + 3, body[2]);
                const uint8_t r = npctrace::request(name, secs);
                logf("PIPE: NpcTrace %s %us -> %s", name, secs, r == 0 ? "queued" : "refused");
                send_result(h, r == 0, seq, r);
                break;
            }

            case kConceptProbe: {
                if (len > kConceptProbeMaxLen) {
                    logf("PIPE: ConceptProbe path too long (%u > %d)", len, kConceptProbeMaxLen);
                    send_result(h, false, seq);
                    break;
                }
                std::string path(reinterpret_cast<const char*>(body), len);
                // Local diagnostic subcommand; never dispatch a malformed probe to FindNode.
                if (path.rfind("!npcprov/", 0) == 0) {
                    std::string_view arg(path);
                    arg.remove_prefix(9);
                    auto slash = arg.find('/');
                    uint64_t guid = npcprov::parse_body(arg.substr(0, slash)), world = 0;
                    if (!guid || slash == arg.npos) { send_result(h, false, seq); break; }
                    arg.remove_prefix(slash + 1);
                    auto end = arg.data() + arg.size();
                    auto parsed = std::from_chars(arg.data(), end, world);
                    if (!world || parsed.ec != std::errc{} || parsed.ptr != end) { send_result(h, false, seq); break; }
                    bool ok = false;
                    const auto stamp = incoming.loadStamp;
                    const auto lifecycle = incoming.readerGeneration;
                    const bool ran = run_sync_bounded<bool>([=](bool& result) {
                        const auto& selection = npcprov::selected();
                        static unsigned attempts = 0; // Main only
                        if (selection.count != 1 || attempts >= 8) {
                            logf("MP-NPCPROV host-probe-refused reason=selection-or-budget");
                            return;
                        }
                        ++attempts;
                        auto current = [&] {
                            return g_connected && generation == g_connGen.load() && wo216::lifecycle_role() == 1 &&
                                wo216::lifecycle_generation() == lifecycle &&
                                loadsequence::gate(stamp) == loadsequence::Gate::Play &&
                                loadsequence::snapshot_allowed(stamp, world, false);
                        };
                        bool nameMatches = false;
                        auto id = npcprov::host_probe(guid, current, engine::entity_by_guid, engine::entity_guid,
                            [&](void* entity) {
                                const char* name = engine::entity_name(entity);
                                nameMatches = name && std::strcmp(name, selection.names[0]) == 0;
                                return engine::entity_id(entity);
                            }, engine::entity_by_id);
                        if (id && nameMatches) {
                            npcprov::record({selection.names[0], id, guid, 0, stamp, 1}, false, false, true);
                            result = true;
                        } else {
                            logf("MP-NPCPROV host-probe-refused world=%llu stamp=%llu role=%u",
                                 static_cast<unsigned long long>(world), static_cast<unsigned long long>(stamp),
                                 unsigned(wo216::lifecycle_role()));
                        }
                    }, "NpcHostProbe", ok);
                    send_result(h, ran && ok, seq);
                    break;
                }
                bool ok = false;
                bool faultedFlag = false;
                const bool ran = run_sync_bounded<bool>(
                    [path](bool& result) { result = conceptread::probe(path.c_str()); },
                    "ConceptProbe", ok, &faultedFlag);
                if (!ran) logf("PIPE: ConceptProbe timed out waiting for a frame");
                logf("PIPE: ConceptProbe(\"%s\") -> %s", path.c_str(),
                     ok ? "ran" : "failed (see CONCEPT lines)");
                send_result(h, ran && ok, seq, (ran && ok) ? 0 : (faultedFlag ? kReasonTaskFaulted : 0));
                break;
            }

            // WO-124: the joiner's placement beside the host (main thread).
            case kJoinPlace: {
                BYTE out[2 + 2 + 36 + 4]{};
                out[1] = seq;
                if (len != kJoinPlaceLen) {
                    logf("PIPE: JoinPlace wrong length %u", len);
                    EnterCriticalSection(&g_write_lock);
                    send_frame(h, kJoinPlaceReply, out, sizeof(out));
                    LeaveCriticalSection(&g_write_lock);
                    break;
                }
                float x = 0, y = 0, z = 0, dist = 0;
                std::memcpy(&x, body, 4); std::memcpy(&y, body + 4, 4); std::memcpy(&z, body + 8, 4); std::memcpy(&dist, body + 12, 4);
                p4::Context context;
                if (!p4rules::context(body + 16, len - 16, &context)) break;
                joinnative::PlaceReport r{};
                bool faultedFlag = false;
                const bool ran = run_sync_bounded<joinnative::PlaceReport>(
                    [x, y, z, dist, context](joinnative::PlaceReport& res) { res = joinnative::place(x, y, z, dist, context); },
                    "JoinPlace", r, &faultedFlag);
                out[0] = (ran && r.ok) ? 1 : 0;
                out[2] = r.snapped ? 1 : 0;
                out[3] = r.fallHeld ? 1 : 0;
                std::memcpy(out + 4, r.target, 12);
                std::memcpy(out + 16, r.before, 12);
                std::memcpy(out + 28, r.after, 12);
                std::memcpy(out + 40, &r.residual, 4);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kJoinPlaceReply, out, sizeof(out));
                LeaveCriticalSection(&g_write_lock);
                break;
            }

            // WO-124: the joiner's post-load check that the death guard is on.
            // Atomics / plain reads of the respawn module's state: no main-thread hop.
            case kJoinGuard: {
                BYTE out[5]{};
                out[0] = 1; out[1] = seq;
                out[2] = respawn::session_active() ? 1 : 0;
                out[3] = respawn::enabled() ? 1 : 0;
                out[4] = respawn::guard_applied() ? 1 : 0;
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kJoinGuardReply, out, sizeof(out));
                LeaveCriticalSection(&g_write_lock);
                break;
            }

            // WO-124: rescan the save list / is a file listed / what Continue loads.
            case kSaveList: {
                BYTE out[2 + 1 + 2 + 2 + 1 + 1 + 2 + 1 + 64]{};
                out[1] = seq;
                char name[64]{};
                const uint8_t nlen = len >= 3 ? body[2] : 0;
                if (len < 3 || nlen > 63 || len != 3u + nlen) {
                    logf("PIPE: SaveList wrong length %u", len);
                    EnterCriticalSection(&g_write_lock);
                    send_frame(h, kSaveListReply, out, 12);
                    LeaveCriticalSection(&g_write_lock);
                    break;
                }
                const uint8_t op = body[0];
                const int pl = static_cast<int8_t>(body[1]);
                std::memcpy(name, body + 3, nlen);
                savelist::Report r{};
                bool faultedFlag = false;
                std::string nm(name);
                const bool ran = run_sync_bounded<savelist::Report>(
                    [op, pl, nm](savelist::Report& res) {
                        res = savelist::query(op != 3, op == 2 ? -1 : pl, op == 2 ? nullptr : nm.c_str());
                    }, "SaveList", r, &faultedFlag);
                const bool ok = ran && r.ok;
                logf("PIPE: SaveList op=%u playline%d/%s -> %s listed=%d idx=%d count=%d current=%d continue=playline%d/%s",
                     op, pl, nlen ? name : "-", ok ? "ok" : (savelist::ready() ? "unreadable" : savelist::why_not()),
                     r.listed ? 1 : 0, r.idx, r.count, r.current, r.contPlayline, r.contName[0] ? r.contName : "-");
                out[0] = ok ? 1 : 0;
                out[2] = r.listed ? 1 : 0;
                const int16_t idx = static_cast<int16_t>(r.idx), cnt = static_cast<int16_t>(r.count), ci = static_cast<int16_t>(r.contIdx);
                std::memcpy(out + 3, &idx, 2);
                std::memcpy(out + 5, &cnt, 2);
                out[7] = static_cast<BYTE>(static_cast<int8_t>(r.current));
                out[8] = static_cast<BYTE>(static_cast<int8_t>(r.contPlayline));
                std::memcpy(out + 9, &ci, 2);
                const size_t cl = std::strlen(r.contName);
                out[11] = static_cast<BYTE>(cl);
                std::memcpy(out + 12, r.contName, cl);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kSaveListReply, out, static_cast<uint16_t>(12 + cl));
                LeaveCriticalSection(&g_write_lock);
                break;
            }

            case kResolveLuaClosure: {
                if (len != kResolveLuaClosureLen) {
                    logf("PIPE: ResolveLuaClosure wrong length %u", len);
                    kcdmp::luaintrospect::ClosureInfo empty;
                    send_closure_info(h, empty);
                    break;
                }
                uint64_t closureAddr = 0;
                std::memcpy(&closureAddr, body, 8);
                kcdmp::luaintrospect::ClosureInfo info;
                const bool ran = run_sync_bounded<kcdmp::luaintrospect::ClosureInfo>(
                    [closureAddr](kcdmp::luaintrospect::ClosureInfo& result) {
                        result = kcdmp::luaintrospect::resolve(closureAddr);
                    }, "ResolveLuaClosure", info);
                if (!ran) logf("PIPE: ResolveLuaClosure timed out waiting for a frame");
                send_closure_info(h, ran ? info : kcdmp::luaintrospect::ClosureInfo{});
                break;
            }

            // WO-127: the leash recorder (read-only; nothing runs unless the trace is on).
            case kWo131: {
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo131::kRFailed; uint8_t op = 0; uint8_t buf[256]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo131::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo131", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo131::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 256]{};
                rb[0] = (ran && r.reason == kcdmp::wo131::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo131Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo132: {
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo132::kRFailed; uint8_t op = 0; uint8_t buf[512]{}; size_t n = 0; };   // WO-136: the status carries wo136 too
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo132::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo132", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo132::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 512]{};
                rb[0] = (ran && r.reason == kcdmp::wo132::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo132Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo137: {
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo137::kRFailed; uint8_t op = 0; uint8_t buf[1000]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo137::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo137", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo137::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 1000]{};
                rb[0] = (ran && r.reason == kcdmp::wo137::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo137Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo138: {
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo138::kRFailed; uint8_t op = 0; uint8_t buf[1000]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo138::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo138", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo138::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 1000]{};
                rb[0] = (ran && r.reason == kcdmp::wo138::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo138Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo139: {
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo139::kRFailed; uint8_t op = 0; uint8_t buf[300]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo139::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo139", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo139::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 300]{};
                rb[0] = (ran && r.reason == kcdmp::wo139::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo139Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo140: {
                std::vector<uint8_t> copy(body, body + len);
                const uint64_t calendarEpoch = kcdmp::wo140::calendar_connection_epoch();
                struct R { uint8_t reason = kcdmp::wo140::kRFailed; uint8_t op = 0; uint8_t buf[340]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy, calendarEpoch](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo140::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n, calendarEpoch);
                    }, "Wo140", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo140::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 340]{};
                rb[0] = (ran && r.reason == kcdmp::wo140::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo140Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo141: {
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo141::kRFailed; uint8_t op = 0; uint8_t buf[420]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo141::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo141", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo141::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 420]{};
                rb[0] = (ran && r.reason == kcdmp::wo141::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo141Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo143: {
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo143::kRFailed; uint8_t op = 0; uint8_t buf[420]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy,renderStamp](R& out) {
                        const readerbinding::Scope bindingScope(reader_binding_limit(kWo143, copy.empty() ? 0 : copy[0], renderStamp));
                        out.op = copy.empty() ? 0 : copy[0];
                        if(!p6render::invoke(copy.data(),copy.size(),renderStamp,GetTickCount64(),wo216::lifecycle_generation(),p4::life_edge_tick(),wo216::lifecycle_gameplay(),[&]{out.reason=kcdmp::wo143::handle(copy.data(),copy.size(),out.buf,sizeof(out.buf),&out.n);})){out.reason=wo143::kRFailed;out.n=0;}
                        rp_note_ranged(copy.data(), copy.size(), renderStamp, out.reason, out.buf, out.n);
                    }, "Wo143", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo143::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 420]{};
                rb[0] = (ran && r.reason == kcdmp::wo143::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo143Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo147: {   // WO-147
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo147::kRFailed; uint8_t op = 0; uint8_t buf[200]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo147::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo147", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo147::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 200]{};
                rb[0] = (ran && r.reason == kcdmp::wo147::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo147Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kWo151: {   // WO-151: the safeguards' switches, the guard's live check
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo151::kRFailed; uint8_t op = 0; uint8_t buf[200]{}; size_t n = 0; };
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        out.reason = kcdmp::wo151::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo151", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo151::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + 200]{};
                rb[0] = (ran && r.reason == kcdmp::wo151::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo151Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kPinLabel: {   // WO-171: [owner:1][n:1][utf8 n<=31] -- a partner's name for its map pin's hover title
                if (len < 2 || len != static_cast<uint32_t>(2 + body[1]) || body[1] > 31) {
                    logf("PIPE: PinLabel wrong length %u", len);
                    send_result(h, false, seq);
                    break;
                }
                const uint8_t owner = body[0];
                std::vector<uint8_t> text(body + 2, body + 2 + body[1]);
                bool ok = false;
                bool faultedFlag = false;
                const bool ran = run_sync_bounded<bool>(
                    [owner, text](bool& result) { result = actions::partner_label(owner, text.data(), text.size()); },
                    "PinLabel", ok, &faultedFlag);
                send_result(h, ran && ok, seq, (ran && ok) ? 0 : (faultedFlag ? kReasonTaskFaulted : 0));
                break;
            }

            case kWo163: {   // WO-163: shared combat (the skirmish relation read; the probes' and the build's switches)
                {   // WO-203B: an op that runs here, on the reader thread (the conversation camera's samples: no engine call, its own lock)
                    BYTE ob[4 + 512]{};
                    size_t on = 0;
                    uint8_t oreason = kcdmp::wo163::kRFailed;
                    if (len >= 1 && kcdmp::wo203::handle_off_main(body[0], body, len, ob + 4, 512, &on, &oreason)) {
                        if (on > 512) on = 0;
                        ob[0] = oreason == kcdmp::wo163::kROk ? 1 : 0; ob[1] = seq; ob[2] = body[0]; ob[3] = oreason;
                        EnterCriticalSection(&g_write_lock);
                        send_frame(h, kWo163Reply, ob, static_cast<uint16_t>(4 + on));
                        LeaveCriticalSection(&g_write_lock);
                        break;
                    }
                }
                std::vector<uint8_t> copy(body, body + len);
                struct R { uint8_t reason = kcdmp::wo163::kRFailed; uint8_t op = 0; uint8_t buf[512]{}; size_t n = 0; };   // WO-166: wo166's status (~330 chars) was cut at 200
                R r{};
                bool faulted = false;
                const bool ran = run_sync_bounded<R>(
                    [copy,renderStamp](R& out) {
                        out.op = copy.empty() ? 0 : copy[0];
                        const readerbinding::Scope bindingScope(reader_binding_limit(kWo163, out.op, renderStamp),
                            {renderStamp.connection,renderStamp.load,renderStamp.observation});
                        out.reason = kcdmp::wo163::handle(copy.data(), copy.size(), out.buf, sizeof(out.buf), &out.n);
                    }, "Wo163", r, &faulted);
                if (!ran) { r.reason = faulted ? kReasonTaskFaulted : kcdmp::wo163::kRFailed; r.n = 0; r.op = len ? body[0] : 0; }
                BYTE rb[4 + sizeof r.buf]{};
                if (r.n > sizeof r.buf) r.n = 0;   // never past the buffer
                rb[0] = (ran && r.reason == kcdmp::wo163::kROk) ? 1 : 0; rb[1] = seq; rb[2] = r.op; rb[3] = r.reason;
                if (r.n) std::memcpy(rb + 4, r.buf, r.n);
                EnterCriticalSection(&g_write_lock);
                send_frame(h, kWo163Reply, rb, static_cast<uint16_t>(4 + r.n));
                LeaveCriticalSection(&g_write_lock);
                break;
            }
            case kLeashSample: {
                kcdmp::leash::Result page{};
                uint8_t n = len >= 5 ? body[4] : 0;
                if (n < 1 || n > kcdmp::leash::kMaxAnchors || static_cast<int>(len) != 4 + 1 + n * 12 + 2) {
                    logf("PIPE: LeashSample wrong length %u (anchors %u)", len, n);
                    send_leash_page(h, false, seq, page, 0, 0);
                    break;
                }
                float radius = 0; std::memcpy(&radius, body, 4);
                kcdmp::leash::Anchor anchors[kcdmp::leash::kMaxAnchors];
                for (int i = 0; i < n; ++i) std::memcpy(&anchors[i], body + 5 + i * 12, 12);
                uint16_t offset = 0; std::memcpy(&offset, body + 5 + n * 12, 2);
                bool ok = true;
                if (offset == 0) {
                    bool faulted = false, sampled = false;
                    const bool ran = run_sync_bounded<bool>(
                        [anchors, n, radius](bool& result) {
                            kcdmp::leash::Result r{};
                            result = kcdmp::leash::sample(anchors, n, radius, &r);
                        }, "LeashSample", sampled, &faulted);
                    ok = ran && !faulted && sampled;
                    if (!ran) logf("PIPE: LeashSample timed out waiting for a frame");
                }
                uint16_t total = 0;
                if (!ok || !kcdmp::leash::page(offset, kLeashPageBudget, &page, &total)) {
                    page.entries.clear();
                    send_leash_page(h, false, seq, page, 0, offset);
                    break;
                }
                send_leash_page(h, true, seq, page, total, offset);
                break;
            }

            default:
                // WO-110 R12: answered, not ignored -- an agent newer than this
                // DLL used to wait out its whole deadline for nothing.
                logf("PIPE: unknown frame type 0x%02X (%u bytes) -- replying failure/unknown-command", type, len);
                send_result(h, false, seq, kReasonUnknownCommand);
                break;
        }
}

uint8_t direct_reply_type(uint8_t request) {
    if (wo218rules::batchable(request)) return wo218rules::reply_type(request);
    if (const uint8_t reply = edgelanes::typed_reply(request)) return reply;
    switch (request) {
        case kPing: return kPong;
        case kResolveLuaClosure: return kClosureInfo;
        case kReadBodyState: return kBodyState;
        case kReadLocalState: return kLocalState;
        case kScanNpcs: return kNpcScanResult;
        case kListGraves: return kGraveList;
        case kNpcStatus: return kNpcStatusReply;
        case kAttributedDamage: return kAttributedReply;
        case kWo121Status: return kWo121StatusReply;
        case kJoinPlace: return kJoinPlaceReply;
        case kSaveList: return kSaveListReply;
        case kJoinGuard: return kJoinGuardReply;
        case kLeashSample: return kLeashReply;
        default: return kResult;
    }
}

void edge_dispatch(const edgelanes::Request& request, bool rt) {
    if (!g_connected || request.connection != g_connGen.load()) return;
    const HANDLE handle = g_pipe.load();
    if (handle == INVALID_HANDLE_VALUE) return;
    const uint8_t type = request.frame.type;
    const auto& body = request.frame.body;
    if (!load_allows(type, body.data(), body.size(), request.frame.loadStamp, load_access(type, body.data(), body.size()))) {
        edge_finish(handle, request.connection, request.id, edgelanes::Status::Invalid);
        return;
    }
    if (type != edgelanes::kRawPose && type != edgelanes::kTimedPose && type != edgelanes::kProbe)
        edge_observe(rt ? g_edgeRt : g_edgeBulk, request.frame.readerQpc);
    EdgeReplyCapture capture;
    capture.type = direct_reply_type(type);
    const auto previous = t_edgeReply;
    t_edgeReply = &capture;
    bool completed = false;
    try {
        completed = fault::guarded(g_sitePipeTask, [&] { dispatch_frame(handle, request.connection, request.frame); });
    } catch (...) {
        logf("PIPE: async dispatcher raised a C++ exception on Main");
    }
    t_edgeReply = previous;
    if (completed && !capture.frame.empty()) {
        edge_finish(handle, request.connection, request.id, edgelanes::Status::Completed, &capture.frame, rt);
        return;
    }
    logf("PIPE: async dispatch type=0x%02X produced no direct result; its outcome is uncertain", type);
    edge_finish(handle, request.connection, request.id, edgelanes::Status::Faulted);
}

void edge_drain(bool rt) {
    if (rt) edge_probe_offer();
    const double started = w218_now_us();
    for (unsigned served = 0; edgelanes::may_work(rt, served, w218_now_us() - started); ++served) {
        edgelanes::Request request;
        {
            std::lock_guard<std::mutex> lock(g_edgeMutex);
            if (!g_edgeQueue.pop(rt, request)) break;
        }
        if (request.probe) edge_probe_work(request, rt);
        else edge_dispatch(request, rt);
    }
}

// One connected agent, until it disconnects.
void serve(HANDLE h) {
    tx_connected(h);
    g_connected = true;
    p6::connection(true);
    logf("PIPE: agent connected");

    ReaderContext input(h, g_connGen.load());
    t_reader = &input;
    while (g_running && !input.failed) {
        pipecontrol::Frame incoming;
        if (!next_normal_frame(input, &incoming)) break;
        dispatch_frame(h, input.generation, incoming);
    }

    t_reader = nullptr;
    const bool legacyLoad = loadsequence::gate(loadsequence::stamp()) == loadsequence::Gate::Legacy;
    loadsequence::disconnected(input.generation + 1);
    g_connected = false;
    p6::connection(false);
    w218_on_disconnect();   // WO-218 A.1: a waiting batch's reply never reaches the next connection
    {
        std::lock_guard<std::mutex> lock(g_edgeMutex);
        g_edgeQueue.clear();
        g_edgeNotices.clear();
    }
    tx_disconnected(h);
    logf("PIPE: agent disconnected");
    // WO-118: no agent, no stream -- every native binding is dropped.
    npcdrive::on_pipe_closed();
    main_thread::post([] { wo215::release_escort_orders(); });
    main_thread::post([] { kcdmp::wo132::on_pipe_closed(); });   // WO-132: engaged copies let go (main-thread state)
    main_thread::post([] { kcdmp::motion::on_pipe_closed(); });  // WO-154 2: the avatars' identities go with the session
    main_thread::post([] { kcdmp::wo201::on_pipe_closed(); });   // WO-201: its session parts stand down
    main_thread::post([] { kcdmp::wo206::on_pipe_closed(); });   // WO-206: the digest sweep disarms, the probe stops
    kcdmp::wo137::on_disconnect();   // WO-137: no agent -- no quest frames, no HUD proxy
    kcdmp::wo138::on_pipe_closed(legacyLoad);  // WO-138: no agent -- the native sender, the pause gate and the hold go off
    kcdmp::wo166::on_pipe_closed();  // WO-166 C3: no agent -- the striking windows end (restored at the next tick)
    kcdmp::weather::on_pipe_closed();  // WO-151: no agent -- the weather gate opens
    kcdmp::wo139::on_pipe_closed();
    kcdmp::wo140::on_pipe_closed();  // WO-140: no agent -- the sleep gate off  // WO-139: no agent -- the trespass detector off
    kcdmp::main_thread::post([] { kcdmp::wo141::on_pipe_closed(); });   // WO-141: no agent -- no capture, no apply, every hold released
    kcdmp::main_thread::post([] { kcdmp::wo143::on_pipe_closed(); });   // WO-143: no agent -- hands, gaits, one-shots and looks off, what this DLL set undone
    kcdmp::main_thread::post([] { kcdmp::actions::reset_external_fade(); }); // only our external lease, on the engine thread
    // WO-113: no agent, no session -- the death guard stands down (vanilla).
    respawn::set_session(false, "pipe closed");
    // WO-114: no agent, no partner -- a death wakes by today's rule.
    respawn::set_partner(false, 0, 0, 0, 0);
}

void listen_loop() {
    while (g_running) {
        HANDLE h = CreateNamedPipeA(
            pipe_name(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            1,               // one agent per game
            64 * 1024, 64 * 1024,
            0, nullptr);
        if (h == INVALID_HANDLE_VALUE) {
            logf("PIPE: CreateNamedPipe failed: %lu", GetLastError());
            Sleep(1000);
            continue;
        }
        g_pipe = h;

        // Waits until an agent connects, or until stop() breaks it by connecting
        // to its own pipe. Overlapped now, so the wait is on the event rather
        // than inside the call.
        Op conn;
        BOOL ok = FALSE;
        if (conn.ov.hEvent) {
            if (ConnectNamedPipe(h, &conn.ov)) {
                ok = TRUE;
            } else {
                const DWORD err = GetLastError();
                if (err == ERROR_PIPE_CONNECTED) {
                    ok = TRUE;
                } else if (err == ERROR_IO_PENDING) {
                    DWORD ignored = 0;
                    ok = GetOverlappedResult(h, &conn.ov, &ignored, TRUE);
                } else {
                    logf("PIPE: ConnectNamedPipe failed: %lu", err);
                }
            }
        }
        if (ok && g_running) {
            serve(h);
        }

        DisconnectNamedPipe(h);
        CloseHandle(h);
        g_pipe = INVALID_HANDLE_VALUE;
    }
    logf("PIPE: listener stopped");
}

} // namespace

bool start() {
    if (!g_write_lock_ready) { InitializeCriticalSection(&g_write_lock); g_write_lock_ready = true; }
    if (g_running.exchange(true)) return true;

    // Outbound detection runs on the game thread every frame; the sampler
    // rate-limits itself. Posting a self-requeueing task keeps it going without
    // a second timer.
    main_thread::post_repeating("rttr::sample_health", [] {
        rttr::sample_health(&send_local_hit);
    });

    // WO-113: the respawn module's outbound events become pipe frames.
    respawn::Events ev{};
    ev.downed = &send_local_downed;
    ev.respawned = &send_local_respawned;
    // P5 replaces legacy 0x93 with one typed B0 route.
    p5::set_event([](const uint8_t* b,size_t n){if(n==43)send_unsolicited(0xB0,b,43,"DeathMarker");});
    respawn::set_events(ev);
    p6::set_event([](const uint8_t* b,size_t n){if(n==61)send_unsolicited(kLocalHit,b,61,"MeasuredMissileContact");});

    // WO-121: committed actions and friendly-fire hits become unsolicited frames.
    kcdmp::motion::set_action_callback(&send_local_action);
    kcdmp::hits::set_pvp_callback(&send_pvp_hit);
    // WO-132: NPC hits on avatars, watched NPCs' combat state, discarded copy hits.
    kcdmp::hits::set_npc_hit_callback(&send_npc_avatar_hit);
    kcdmp::hits::set_discard_callback(&send_discarded);
    kcdmp::hits::set_defence_callback(&send_defence);   // WO-208 B
    kcdmp::wo210hit::set_frame_callback(&send_wo210_hit);   // WO-210 E.2
    kcdmp::wo132::set_combat_callback(&send_npc_combat);
    // WO-137: quest State changes.
    kcdmp::wo137::set_send_callback(&send_quest_change);
    kcdmp::wo138::set_frame_callback(&send_wo138_frame);
    kcdmp::wo139::set_frame_callback(&send_wo139_frame);
    kcdmp::wo140::set_frame_callback(&send_wo140_frame);
    kcdmp::wo141::set_frame_callback(&send_wo141_frame);
    kcdmp::wo143::set_frame_callback(&send_wo143_frame);

    // WO-118: the native writer's and the trace's unsolicited frames.
    npcdrive::set_drop_callback(&send_npc_dropped);
    npctrace::set_done_callback(&send_trace_done);
    main_thread::set_frame_lanes([] { edge_drain(true); }, [] { edge_drain(false); });

    // The injected plugin has process lifetime. Detaching keeps DLL teardown
    // free of a blocking join under the Windows loader lock.
    std::thread(write_loop).detach();
    std::thread(edge_notify_loop).detach();
    std::thread(listen_loop).detach();
    logf("PIPE: listening on %s", pipe_name());
    return true;
}

void stop() {
    if (!g_running.exchange(false)) return;
    main_thread::set_frame_lanes(nullptr, nullptr);
    g_tx.cv.notify_all();
    {
        std::lock_guard<std::mutex> lock(g_edgeMutex);
        g_edgeNotices.clear();
    }
    g_edgeCv.notify_all();
    const HANDLE current = g_pipe.load();
    if (current != INVALID_HANDLE_VALUE) CancelIoEx(current, nullptr);
    // Unblock ConnectNamedPipe by connecting to it once.
    HANDLE poke = CreateFileA(pipe_name(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                              OPEN_EXISTING, 0, nullptr);
    if (poke != INVALID_HANDLE_VALUE) CloseHandle(poke);
}

bool connected() { return g_connected; }
uint64_t observation_connection() { return g_connected ? g_connGen.load() + 1 : 0; }

void queue_pvp_trace(const hits::PvpTrace& trace) {
    if (!g_running) return;
    // Telemetry must never wait on the writer or compete for an unbounded queue.
    std::unique_lock<std::mutex> lock(g_tx.mutex, std::try_to_lock);
    if (!lock || g_tx.pvpTraceCount == g_tx.pvpTraces.size()) {
        g_tx.pvpTraceDropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    const size_t tail = (g_tx.pvpTraceHead + g_tx.pvpTraceCount) % g_tx.pvpTraces.size();
    g_tx.pvpTraces[tail] = trace;
    ++g_tx.pvpTraceCount;
    g_tx.cv.notify_one();
}

void publish_pvp_life() {
    const uint64_t connection = observation_connection();
    if (!connection) return;
    const uint64_t proof = p4::pvp_life_proof();
    static uint64_t observedConnection = 0, observedProof = 0, retryAt = 0;
    static unsigned attempts = 0;
    static bool queued = false;
    if (observedConnection != connection || observedProof != proof) {
        observedConnection = connection;
        observedProof = proof;
        attempts = 0;
        queued = false;
    }
    if (queued || attempts >= 2 || (attempts && GetTickCount64() < retryAt)) return;
    ++attempts;
    queued = send_frame(g_pipe.load(), kPvpLifeOut, &proof, sizeof(proof), connection - 1);
    if (!queued) {
        const DWORD err = GetLastError();
        retryAt = GetTickCount64() + 100;
        logf("PIPE: PvpLife enqueue failed: %lu", err);
    }
}

} // namespace kcdmp::pipe

namespace kcdmp::edge {

Counts snapshot() {
    const auto rt = pipe::g_edgeRt.summary();
    const auto bulk = pipe::g_edgeBulk.summary();
    return {rt.p95, rt.max, bulk.p95, pipe::g_edgeBusy.load(std::memory_order_relaxed), rt.observed, bulk.observed};
}

void observe_rt(int64_t firstByteQpc) { pipe::edge_observe(pipe::g_edgeRt, firstByteQpc); }

} // namespace kcdmp::edge
