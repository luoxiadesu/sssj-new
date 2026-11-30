# Cooperative skill output retention (2026-10-30)

Candidate only. No simulation, live deployment, player migration or native reconnect is enabled.
`PublishState` remains trusted backend output; clients cannot publish results or cooldowns.

For PlayerStatus field 6, each result retains its publishing field version and creation time.
`PendingState` includes only records newer than the destination peer's acknowledged entity
version, preserving batch order and duplicate skill IDs. A lost packet is offered again;
late acknowledgements exclude the corresponding records from subsequent frames. An empty
delta does not delete unconfirmed events. Other fields keep their original versions, so an
ordinary update does not republish confirmed results under a higher version. The native
client still owns packet duplicate/out-of-order handling; this does not establish Unity
execution or exactly-once playback on a real device.

Field 11 is state: merge cooldown deltas by the native SkillId dictionary key. A later
value replaces the same key, including zero cooldown/use count. Other keys remain pending
until confirmed. Entries are filtered by each destination's acknowledgement and emitted
in key order. Inner signed SyncVersion is payload, never the transport acknowledgement.
Empty deltas are not dictionary clears; explicit removal/reuse still needs a future protocol.

History is pruned only through the minimum acknowledgement across all reserved peers.
Pruning occurs under the room lock before expiry checks. Whole-frame validation and input
backpressure still precede acknowledgement commit. Publishing stages a copy of skill history
and ordinary fields, validates the merged resend size and room budget, then commits together.

Local defensive policies (not original-server gameplay settings):

- At most 254 unconfirmed result records and 254 pending cooldown keys per entity, so every
  recipient delta fits the recovered single-list count. No pagination can skip a result
  below an acknowledged entity watermark. Overflow rejects the entire publication; the
  future simulator must retain that output and retry after confirmations, or interrupt.
- Every merged recipient packet must fit 60,000 bytes. The existing 1 MiB room accounting
  includes stored packet bytes plus an additional 64 bytes/result and 48 bytes/cooldown
  history charge. The charge is a budget unit, not a precise CLR heap measurement.
- An unconfirmed result aged **30 seconds** interrupts the room on the next room operation.
  It is never silently dropped before sending a newer entity watermark. New results and
  retries do not refresh the old record's timer. Pending output and queued input stop;
  Snapshot exposes Interrupted, and later client commands are rejected. A native interruption
  notification/recovery UI is not implemented. Cooldown state has no event expiry timer.
- Revocation/reservation expiry discards histories with the room. No disk persistence or
  reconnect baseline is promised. Versions remain nonzero and cannot wrap.

`CoopSkillRetentionTests.cs` adds 14 cases, including real TCP/UDP resends, late acknowledgements,
different peer progress, empty deltas, repeated skill IDs, cooldown coalescing, atomic malformed
and capacity rejection, capacity recovery, the exact expiry boundary and reservation isolation.
The generic field-count test now supplies valid empty lists for the two typed skill fields.
These tests use independent rooms and simulated clocks; they do not operate the user's game.

The next 2026-10-30 candidate adds [skill admission and staged output](coop-skill-admission.md),
including trusted loadout bindings, inner counter deduplication and retained output retries.
It does not execute combat or validate actual cooldown/range formulas.

Next: integrate a trusted authoritative simulation with output backpressure handling, skill
configuration/ownership checks and input SyncVersion deduplication before actual execution;
then scene/actor movement, damage, start/settlement/rewards and native reconnection. The eight
PvpFight pledge events still require genuine cooperative battle events.
