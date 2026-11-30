# Cooperative base cooldown and charge resources (2026-10-30)

Independent candidate only. These are base configuration values and a pure preview model, not
world execution, a scene evaluator, controller buffs, rewards or enabled cooperative combat.

## Exact configuration source

`assets/_game/settinggen/skill/fightskill.asset` in the preserved decrypted setting bundle is a
FileFightSkillBaseInfo MonoBehaviour, path_id -2354412945776433620. The metadata-guided parser
consumed all 1,462,544 serialized bytes and reconciled all 8,975 records/fields with the existing
`extracted/objects/FightSkill.json` and `extracted/setting/FightSkill.txt`. No setting file was
rewritten. The text export was already complete; the first few rows are sample skills, and
cannot be used to infer that the rest of the table is missing. Legacy SkillConfig file names
are not necessary for loading this exported runtime table.

FightSkillTable reads SkillId, CD and UseCount strictly, rejects missing/empty/duplicate/malformed
configuration, and owns the cooldown arrays. In this source there are 8,063 empty curves, 890
constants, one four-element curve and 21 ten-element curves; all nonconstant curves are strictly
increasing level/value pairs. Maximum use counts are 1, 2, 3 or 6. Malformed/odd/unordered pairs
are rejected locally instead of copying undefined/divide-by-zero behavior. Maximum count is
clamped to at least 1, matching the original accessor. Base profiles bind only a trusted owned
allowlist and do not extend it with other skills.

## Original arithmetic

Bounded ARM64 execution uses the exact int-array ArrValue2IntbyLevel overload at 0x18c8fa8
(another overload has the same name and parameter count). Empty/null or level below 1 returns
0; one element is constant. Other curves interpolate/extrapolate in double from successive
level/value points, beginning at (0,0), and convert to int32 by truncating toward zero. Exact
level points return the configured integer. The candidate also saturates extreme values like
ARM64 FCVTZS; malformed curves are rejected before evaluation.

SchoolTools.Int2Time at 0x18c8880 multiplies the int converted to float32 by the decoded float32
constant **0.05** at 0x3abf230. SkillData.GetSkillCD at 0x18da92c calls the curve evaluator and
this conversion. Thus a constant CD [300] gives 15 seconds before controller modifiers.

GetSkillCD with a real controller also calls DamageCompent.GetSkillCdRate and handles tactical
rate/flat reductions with a minimum of 1 in a particular branch. Those effect rules, special
states and skill replacement are not implemented here. The no-controller base return is not
that minimum-1 branch and may be zero. Callers must not label base CD as final effective CD.

## Pure charge previews

CoopSkillChargeState is immutable, keyed/owned by its future scene caller. It accepts monotonic
finite float32 battle time, never changes system time, and returns a new candidate state from
TryUse. The caller supplies each cast's trusted effective cooldown explicitly. No world or
transport state changes, automatic successful result, or player save writes occur.

Native RecordSkillUseCount/GetSkillUseCount decrement available count, retain per-use durations
and share a recharge base. Full availability resets the base to the current battle time when
spending again: idle time cannot be banked. Recovery scans **all** pending durations. When
now >= base + duration, one count is restored, base advances by that duration and that entry
is removed. It continues scanning even if an earlier long duration is not due. A later shorter
duration can therefore mature first when cooldowns differ. This is not a parallel timer for
every cast, nor a FIFO queue that stops on its first unexpired item.

Example from original instruction execution: spend durations 10,20,5 at t=0,1,2 with capacity 3.
At t=4.99 count is 0. Reading at 9.99 matures the 5-duration entry, count becomes 1 and base 5;
at t=15 count becomes 2/base 15, at t=35 count becomes 3/base 35. Jumping directly from t=2 to
t=10 instead expires the first entry and leaves durations 20,5 with base 10. Observation schedule
can affect the pending order for unequal durations; a future scene must keep its tick sequence
and commit returned Advance states, not discard previews and assume observations mutated them.
Fixed-duration casts recharge
sequentially as expected. A full multi-charge native GetCurrCD reports base CD when its pending
list is empty; a full single-charge one reports 0. ToNativeCooldown preserves this wire detail
and the caller's signed sync counter, while RechargeRemaining is 0 for an empty queue.

The local maximum is 64 charges to bound previews; current original data max is 6. Rejects
nonfinite/negative durations, backward/nonfinite time and overflowing deadlines. Previewing a
cast does not spend the original state; the future scene transaction must retain its preview
with the staged outcome and commit consistently with successful publication.

## Evidence and limits

The native probes decode 27 controller/aim methods, 4 skill access/update methods and 6 value
methods, each fully within known method bounds. These sets overlap; do not sum them as unique
methods. Primitive native verification runs 22 scenarios; charge verification runs 4 scenarios
containing 19 steps. IFix-unpatched checks, dictionaries/lists, Unity time/config/null predicates
and initialized-object setup are explicit stubs. Original curve/conversion/count/loop instructions
execute. This is not Unity, device, original-server or full effect-modifier validation.

28 new C# cases cover literal native curve expectations, full table/card references, malformed
configuration, pure previews, exact boundaries, variable-duration recovery, idle/zero duration,
invalid time and native cooldown wire roundtrip. The final candidate runs all Core/Protocol and
related cooperative/formation/pledge/resource Game tests; full Game regression is not claimed.

Evidence and isolated source/candidate/tests: `reports/coop-cooldown-20261030`; native disassembly
sets: `coop-cooldown-evidence-20261030-v2`, `coop-skill-formula-evidence-20261030-v2` and
`coop-skill-values-evidence-20261030-v2`. Source, constants and receipts are hash recorded.

Next: controller/effect cooldown modifiers, trusted target/range and scene checks, and a scene
transaction joining this resource preview to actual skill effects and staged output publication.
Actual battle start, damage, settlement/rewards, reconnect and 8 PvpFight pledge events remain.
