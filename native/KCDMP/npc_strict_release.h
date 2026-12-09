// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include "npc_drive.h"

namespace kcdmp::npcdrive {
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
