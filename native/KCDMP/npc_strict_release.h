// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include "npc_drive.h"

namespace kcdmp::npcdrive {
// Shared entry gate for bind, repeated bind and unbind on Main.
inline bool binding_request_admitted(const BindRequest& request, uint64_t activeReceipt) {
    return !activeReceipt || (request.strict && !request.on);
}

// The diagnostic latch belongs to the current bound puppet, on Main.
template<class Report>
bool admit_bound_request(const BindRequest& req, uint64_t receipt, bool& reported, Report report) {
    if (binding_request_admitted(req, receipt)) return true;
    if (!reported) {
        reported = true;
        report("strict-binding-active");
    }
    return false;
}

// Main-thread decision, after the reader's connection/load check in bind_main.
template<class Body, class Resolve, class Living, class Drop>
Reason strict_release(const BindRequest& req, const Body* p, Resolve resolve, Living living, Drop drop) {
    if (!p || !req.receipt || p->receipt != req.receipt || p->receiptLoad != req.readerLoad ||
        p->receiptConnection != req.readerConnection || p->eid != req.eid ||
        !p->ent || resolve(req.eid) != p->ent || !living(p->ent)) return kEntityGone;
    if (p->pendingDrop != kOk && !(p->pendingDrop == kUnbound && p->strictReleasePending)) return kOwnerBusy;
    return drop() ? kOk : kOwnerBusy;
}
}
