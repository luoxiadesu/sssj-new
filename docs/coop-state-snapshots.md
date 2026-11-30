# Cooperative state snapshots (candidate)

The game app still does not start the cooperative transport endpoint or admit lobby battles.
This layer lets a future trusted simulation backend publish native state fields after all peers
have loaded. It does not simulate actors, enemies, skills, damage or scene triggers, and does
not settle battles, consume resources, grant rewards or advance pledge tasks.

`CoopTransportRooms.PublishState(roomId, packet)` accepts authoritative groups 0, 2, 3 and 4.
Group 1 remains authenticated client LocalStatus input. Field data is opaque: the future
simulation backend must supply the correct native field schema. Never feed `TakeInputs`
directly into `PublishState`.

The optional [actor field codec](coop-actor-fields.md) now interprets 17 recovered
Local/Player/Damage fields, including movement/aim requests, authoritative position,
rotation, HP and shield. Unknown fields remain unsupported. The transport does not
automatically invoke the codec or approve any client state as authoritative output.

The packet encoder matches `Online.MessageSyncStatus.Sync`. The native entity identifier is
`(group << 26) | entity`, confirmed in `Online.StatusEntity.GetStatusId` at ARM64 0x19ac5e0.
Version reports use message 14: count byte followed by signed entity ID and unsigned version.
Native `MessageSyncStatus.Process` acknowledges the maximum field version of an entity.
Consequently every backend update must use nonzero field versions greater than the previous
entity maximum. Versions cannot wrap; exhausted entities require a new reservation.

Publishing merges changed fields into an owned snapshot. `PendingState` encodes fields newer
than each peer's acknowledgement into separate message 28 frames; the trusted server uses
subject index 0, with target identity in the status body. This routing choice still needs
real-client verification. `CoopTransportServer.SendPendingStateAsync` sends those frames over
the existing bound TCP or UDP endpoint. The owning backend must schedule retries: no background
simulation or resend timer is enabled. Unacknowledged fields are offered again on each call.

Acknowledgements cannot exceed that peer's offered watermark or name unknown entities.
Old reports do not decrease acknowledgements. The whole incoming frame is validated before
applying acknowledgements, including input queue capacity. Transport failure interrupts the
reservation. Interruption and expiry stop output, and revocation discards state and tickets.

Player skill results/cooldowns now use acknowledgement-aware retention instead of opaque
replacement; see [skill retention](coop-skill-retention.md) for expiry and backpressure policies.

Local resource limits, not recovered original-server settings: 256 entities, 1 MiB of stored
state plus charged skill history per room, 60,000 encoded bytes per entity (fits a UDP datagram with frame headers),
and at most 255 fields per entity. Rejected updates leave prior state intact. Removal/reuse
of entities within a reservation, native reconnect, simulation and gameplay remain future work.

`CoopStateTests.cs` covers independent literal wire bytes, field ownership, lost-packet resend,
per-peer acknowledgement, deltas, version/size limits, atomic invalid-frame rejection,
input backpressure, isolation and actual TCP/UDP state/acknowledgement exchanges.
