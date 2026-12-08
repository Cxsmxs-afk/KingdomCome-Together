# Mounted join and personal horse calls

## What the current build observes

Host preflight reads Henry's actual seat with IsMounted and GetHorse. The guest reads the existing join-bound rider and its current horse registration. MP-JOIN-HORSE v=1 records the local seat object's entity GUID suffix in WO-144 byte order. It emits no network message. Missing, invalid and zero keys cannot identify a saved record.

The offline horse-records command in tools/Read-SaveAnatomy.py takes the exact disposable offered and loaded files and their separately observed seat keys. It verifies both footers, scans every full and short soul record, refuses ambiguous matches and compares the complete matching records. Preserve both file SHA-256 values and join metadata. A host preflight sample may precede a dismount. A guest-side proxy may have its own GUID. Even identical file records do not prove a live seat at the save boundary or that there is only one corresponding guest entity.

The restart captures in tools/soul-identity-run1.csv and run2.csv used the same save. They did not exercise a host-to-guest join. See docs/NATIVE-PLUGIN-findings.md for the authored/runtime distinction and UI horse GUID churn. Save companion list 0x1160 describes ownership; a rider may occupy somebody else's horse (docs/WO-112-split-save.md, section 4.2).

## Separate ownership, mirrors and occupancy

The design reference is the independent vehicle call and owner-qualified network reference described at https://nightcoop.net/download and https://nightcoop.net/sdk-concepts. KCT uses its own code and authority.

* Personal ownership belongs to the host world's owner registry. WO-221 keeps one named horse per guest install key, while the local game's own record covers the host. Neither the registry name nor the current rider identifies the physical horse across machines.
* A future versioned horse reference needs a type, world-scoped authoritative owner and stable horse-instance identifier. Retire its binding on replacement or sale. A mirror may render that reference locally but cannot claim ownership, answer a local personal call or replace the caller's horse.
* Seat occupancy needs its own evidence tying a rider and the horse reference to the selected host, join, generation, save and snapshot. Local engine handles are valid only in the observing world and life. Cancellation, reload or a conflicting seat retires the observation.
* The existing WO-221 guest whistle resolves the owner's recorded name on the host and suppresses repeated calls while that name is en route. It uses movement requests and can reposition after a delay. Its return value is not an engine arrival receipt. Before reusing it with a network reference, resolve exactly one authoritative instance, exclude mirrors, and recheck ownership and binding before every delayed movement. Key repeat requests to the same owned instance and call lifetime.
* The join path publishes no personal ownership, call, spawn or seat command from this evidence. A mounted join still needs a correlated native save completion and an independently verified reconstruction of that exact seat before Ready.
