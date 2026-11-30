# Cooperative skill admission and staged output (2026-10-30)

Independent, undeployed candidate. No automatic lobby registration, skill execution, damage,
cooldown/use-count evaluation, rewards, reconnect or PvpFight pledge events are enabled.

## Native evidence and the local policy

The preserved ARM64 `LocalStatusCastSkill.Update` at 0x1a58fdc increments a team member's
move_syncVersion for skill **20068** (0x4e64), and main_syncVersion for other skills.
Reader at 0x1a581b4 uses GirlIndex to index the team-member list, and signed `b.ge` comparisons
when updating these two counters. The native Reader calls Cast **before** those comparisons;
this evidence establishes counter domains/bookkeeping, not an original-server deduplication rule.

This candidate's stricter local admission policy admits only SyncVersion values greater than
the trusted initial watermark for (peer, scene actor, main/move channel). Two ordinary skills
share the main channel. Different actors, peers and movement channels are independent. Values
remain signed; no wrap/reset is allowed inside one reservation. Initial counters are explicit
backend data, not inferred from an incoming request. Repeated/stale counters do not enqueue.
Native evidence remains in `reports/coop-skill-evidence-20261029-v2`, unchanged.

## Trusted bindings and ownership

`CoopSkillLoadout.Build` freezes a narrow tactical-skill allowlist from owned formation main
cards, CharacterCard templates, owned skill levels (existing missing-level fallback is 1), and
the presence of the tactical ID in FightSkillAim. Rejects missing/zero-count/duplicate instances,
duplicate girl/card/actor bindings, invalid levels, missing tables and incomplete bindings.
The scene backend supplies the explicit GirlIndex-to-main-card-GUID mapping and initial
counters; GirlIndex is not assumed to equal a girl's ID or a formation slot. Call while holding
the existing player lock. The returned records/allowlist are detached from mutable player data.
Full equipment/scene validation must still precede building a combat scene.

Only tactical IDs are granted by this Game helper. Movement, weapon and passive skills need
their own recovered scene rules. Core accepts a trusted backend's explicit allowlist, including
movement in isolated tests, without granting it to every card automatically.

The subsequent [base resource candidate](coop-skill-resources.md) reconciles all 8975 runtime
FightSkill records with the full existing text/JSON export and recovers base cooldown/count
arithmetic through bounded original instruction execution. Legacy SkillConfig file names are
not required for that table. Controller modifiers and actual target/distance/world checks still
remain. Aim-row presence is a configuration check, not proof a cast is legal in the current world.

## Admission transaction

ConfigureSkillAdmission is trusted-only, once before PermitLoading, for all reserved peers.
Authenticated LocalStatus field 7 is decoded, validated against that peer's bound actor and exact
owned skill level, and staged in a copied gate under the room lock. Invalid identity, malformed
data, input queue exhaustion or the local 128-request gate bound rejects the whole frame without
committing acknowledgements, outer versions, inner counters or partial requests. Valid skill
fields are routed to the gate, and other input fields stay in TakeInputs. Before configuration,
the previous raw transport behavior remains, because this feature is not enabled in live play.

PeekSkillRequest does not consume. StageSkillOutcome accepts only the head's opaque Guid ID and
matching skill/level/GirlIndex; optional CD must also match SyncVersion. Codec validation rejects
nonfinite output. The same staged outcome is idempotent and cannot be replaced. Clients have no
command to stage an outcome. A trusted scene evaluator must still calculate success/failure,
direction/range, cooldown and use count; test outcomes do not represent actual skill execution.

FlushSkillOutcome generates the next authoritative entity version under the same room lock,
publishes through acknowledgement-aware retention and only then removes the head request.
Result/cooldown/key/room backpressure and merged packet-budget failure leave the request and
staged outcome available for retry. No evaluator callback runs again. Counter/version exhaustion
is surfaced as an error, not treated as temporary capacity. Native result ordering is FIFO here.
There is no automatic evaluator, retry timer, durable queue or speculative world-state commit.
A future simulator must stage/commit its world changes consistently with this publication boundary.

Disconnect, unacknowledged-result expiry or reservation revocation stop access to pending work;
new reservations have fresh request IDs, so old outcomes cannot complete a new request.

## Validation

16 new Core cases and 9 new Game cases cover ownership/configuration snapshots, frozen data,
actual configured card IDs, channel separation, signed baselines, stale/duplicate input, whole-
batch rollback, capacity recovery, immutable staged outcomes, output backpressure, datagram
budget, version exhaustion, room recreation and real TCP/UDP admission/result/ack exchanges.
Existing budget assertions now recognize the explicit pressure exception types. Current candidate
validation runs all Core/Protocol tests plus Game cooperative/formation/pledge tests; do not relabel
the predecessor's full 2739-Game run as a current full-Game run.

Next: recover actual skill data/formulas and controller cooldown/use-count handling, build trusted
scene actors/targets, then implement pure staged world evaluation and commit. Only genuine battle
events may drive settlement/rewards and the eight PvpFight pledge conditions.
