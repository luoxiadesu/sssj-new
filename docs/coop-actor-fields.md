# Cooperative actor fields (candidate)

`CoopActorFieldCodec` adds typed, owned values on top of the native status packet.
It does not start the game transport or admit battles from the lobby. Inputs are
requests; decoding them does not approve movement, cast skills, apply damage or
decide victory. No costs, rewards, player saves or pledge events are changed.

## Recovered subset

Group dispatch is from `Online.MessageSyncStatus.Process` at `0x1a6d464`, jump
table `0x3d2da38`: group 0 selects DamageStatus, group 1 selects the sender's
LocalStatus, group 2 selects PlayerStatus. Room/global groups remain unsupported
by this actor codec. Field IDs are from `StatusRegister.CreateDamageStatus`
(`0x19b0090`), `CreateLocalStatus` (`0x19b0970`) and `CreatePlayerStatus`
(`0x19b0578`). Each corresponding `Write`/`Reader` pair was inspected.

| Group | Field | Meaning | Payload |
| --- | --- | --- | --- |
| 0 Damage | 1 | Movement direction | x, y, z: float32 |
| 0 Damage | 3 | Authoritative position | x, y, z: float32 |
| 0 Damage | 4 | Rotation | x, y, z, w: float32 quaternion |
| 0 Damage | 5 | Current HP | int32 |
| 1 Local | 1 | Movement direction request | x, y, z: float32 |
| 1 Local | 2 | Aim / attack request | x, y, z: float32, attacking: bool8 |
| 1 Local | 3 | Auto-controller request | bool8 |
| 1 Local | 4 | Auto-skill request | uint32 |
| 1 Local | 5 | Stationary automatic aim request | bool8 |
| 1 Local | 6 | Client base information | graphics: int32, battle group: int32, hardware: UTF-8 string |
| 1 Local | 7 | Skill-cast requests | byte count, 36-byte records |
| 1 Local | 8 | Observed-player request | byte |
| 1 Local | 10 | Skip-CG request | state: int32, player: byte |
| 1 Local | 11 | Predicted position report | x, y, z: float32 |
| 1 Local | 12 | Emotion input | int16 (preserves all 16 wire bits) |
| 2 Player | 1 | Shield | current: float32, maximum: int32 |
| 2 Player | 2 | Online state | byte |
| 2 Player | 3 | Processed client version | uint32 |
| 2 Player | 6 | Skill-cast results | byte count, 34-byte records |
| 2 Player | 11 | Skill cooldown updates | byte count, 20-byte records |

These 20 recovered fields include the three variable-length formats described in
[cooperative skill fields](coop-skill-fields.md). Skill-list serialization is not
skill execution or a per-peer event-retention policy.

All primitives are little endian. `MemWrite` constructs a `System.IO.BinaryWriter`
at `0x1a5c2cc`. String lengths are 7-bit encoded UTF-8 byte counts. There is no
additional length prefix inside fixed fields. Position's in-memory `hasSync`
flag is not serialized. HP is an integer; it is not a float, and neither an HP
maximum nor a death/victory flag is appended. Damage entity IDs are damage-object
indices; they are not automatically interchangeable with player ticket indices.

## Use and validation

- `Decode` and `Encode` convert entire status packets using immutable value records.
- `DecodeField` and `EncodeField` convert a single known field. Its numeric ID
  belongs to its group; the same field ID in another group has another shape.
- `DecodeInput` accepts a `CoopAuthenticatedInput` obtained from `TakeInputs`.
  It preserves room/role/index identity, checks LocalStatus ownership, and rejects
  SkipCG values naming another player. It does not authenticate arbitrary callers.
- The queue and publication paths remain separate. The typed codec is opt-in;
  the existing transport still handles opaque fields. A future simulation must
  explicitly invoke the codec and validate gameplay before calling `PublishState`.

Unknown fields raise `NotSupportedException`; they are not guessed, skipped or
partially interpreted. LocalStatus CastSkill field 7 and PlayerStatus result/CD
fields are now supported by `CoopSkillFields.cs`.
The future backend must define how to handle such inputs before enabling battles.
Changed typed fields require nonzero versions. Full packet encoding checks duplicate
IDs and wire budgets; the existing snapshot layer still enforces version advance,
ownership, per-peer acknowledgements and room limits.

Local validation rejects nonfinite float components, noncanonical boolean bytes,
incorrect or trailing lengths, malformed string prefixes and invalid UTF-8.
These are defensive policies, not recovered gameplay rules. Vectors are neither
normalized nor accepted as movement, quaternions are not repaired, integer ranges
are preserved, and map bounds, speed, target ownership, skill configuration and
cooldown validation remain the simulation's responsibility.

## Evidence and tests

The workspace read-only extraction decoded 107 native methods completely with
per-4096-byte-page XOR selection. A separate bounded ARM64 execution of 17 original
field `Write` methods reproduced the literal byte fixtures used by the C# tests.
MemWrite primitive helpers and the unpatched IFix check are stubbed in that
verification; it is not Unity execution or device packet capture.

`CoopActorFieldTests.cs` includes 47 cases: independent literal payloads for all
17 fields, a nested envelope fixture, truncated/overlong inputs, unsupported
schemas, float and string validation, ticket identity and embedded-player checks,
and actual TCP/UDP input-to-queue plus trusted HP-state publication/acknowledgement.
Client position is explicitly tested to produce no authoritative output.

Full combat still needs per-peer skill-event retention and acknowledgement-aware
list generation, actor and enemy construction, movement/scene validation, skills,
damage rules, start/end, settlement, rewards,
native reconnect and the eight formal PvpFight pledge links. This candidate does
not change live gameplay or constitute user acceptance.
