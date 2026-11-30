# Cooperative skill fields (candidate)

`CoopSkillFields.cs` extends the actor codec with three native variable-length
formats. These are codecs for client requests and trusted server output. They do
not grant skill ownership, validate team membership, execute skills, start cooldown
timers, apply damage or settle battles. The game app still does not enable the
candidate cooperative battle endpoint.

## Native layouts

Each field starts with an unsigned byte record count. There are no per-record
length prefixes or padding, and every body must end exactly after the last record.
All primitives are little endian. Direction and move-direction are float32 Vector2,
not Vector3. The 2D-to-world coordinate mapping belongs to the future simulation.

| Group/field | Native writer | Record payload in wire order | Bytes |
| --- | --- | --- | --- |
| Local 1/7 | LocalStatusCastSkill.Write, `0x1a579a0` | direction: vec2, skillId: i32, level: i32, range: f32, moveDirection: vec2, girlIndex: i32, syncVersion: i32 | 36 |
| Player 2/6 | PlayerStatusCastSkillResult.Write, `0x17e5adc` | direction: vec2, skillId: i32, level: i32, range: f32, moveDirection: vec2, girlIndex: i32, isSuccess: bool8, isAuto: bool8 | 34 |
| Player 2/11 | PlayerStatusCD.Write, `0x17e48d8` | dictionary skillId key: i32, skillCd: f32, currentUseCount: i32, girlIndex: i32, syncVersion: i32 | 20 |

The corresponding `Reader` functions are `0x1a581b4`, `0x17e5fd0`, and `0x17e4f3c`.
Field IDs are verified against the original Local/Player registration functions.
Metadata nested types confirm the named fields of SkillInfo, SkillResult and CDInfo.
Their per-record `Version`/`Version_` is internal bookkeeping; it is not transmitted.
Result EndTime and cooldown HasSend are also not transmitted. The outer status-field
version is a different uint32 value. Inner syncVersion remains signed int32.

No units are assigned to skillCd/range by this codec. Negative integer values and
finite, non-unit directions retain their wire meaning; their gameplay validity is
not inferred. girlIndex identifies a member of the owning player's team, not the
network peer index. Validate it against a trusted roster before accessing an actor.

## Limits and ownership

Skill value constructors take a bounded copy of their input collection. Their
entries are immutable records and the returned collections are read-only. More
than 254 entries, null records, duplicate cooldown dictionary keys, mismatched
count/length, nonfinite floats and noncanonical result booleans are rejected.
Repeated command/result skill IDs are allowed: a dictionary rule must not be
applied to a sequence of cast attempts. Empty lists are encoded as one zero byte.

The local 254-entry limit avoids an observed native edge case. In all three
writers, the count increments before checking the existing count against 254.
An attempted 255th eligible record leads to a declared count of 255 with only 254
records. Bounded original-machine-code execution reproduced this. The codec
rejects count 255 rather than emitting or accepting that malformed body. This is
a defensive local policy, not a claimed original-server gameplay setting.

## Integration boundary

`DecodeInput` preserves the existing transport-authenticated room/role/index, and
the transport still rejects client PlayerStatus results or cooldown states. A
decoded LocalStatus cast remains a request. The future backend must validate skill
configuration/level, trusted team ownership, targets, range, cooldown/use count,
inner syncVersion/deduplication and actual scene state before acting on it.

Native writers filter each internal record's Version against the recipient's
acknowledged entity version. These lists can therefore be **deltas**, rather than
complete current values. The codec alone does not solve their lifecycle rules.
The 2026-10-30 candidate adds [acknowledgement-aware retention](coop-skill-retention.md)
for result history and cooldown keys, with per-peer list generation, bounded
backpressure and fail-closed expiry. It remains undeployed and needs native-client
validation before enabling live repeated skill execution.

Tests publish isolated trusted result/CD batches to verify format, delivery and
acknowledgement. They do not demonstrate repeated-event retention or combat execution.

## Evidence and verification

The workspace extraction decoded 25 bounded methods fully, preserving originals.
Metadata nested records were read using their declaring type's nested-type indices.
Bounded ARM64 execution ran the three original Write functions in 15 scenarios:
empty, one record, stale-version filtering, 254 records, and the 255-count overflow.
Collection iteration/pruning, MemWrite primitives and the IFix-unpatched branch
are stubbed. Original per-record field accesses, ordering, version filtering and
count branches execute. This is not full Unity execution, device capture, actual
expiry pruning or original-server behavior.

`CoopSkillFieldTests.cs` adds 35 cases for literal payloads, all truncations, list
limits, owned collections, finite numeric components, canonical booleans, duplicate
cooldown keys, signed values, deterministic malformed samples, authority boundaries
and real TCP/UDP input/result/CD delivery with acknowledgements. Counts from fuzz
loops or native scenarios are not additional C# test cases.
