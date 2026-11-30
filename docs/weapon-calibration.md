# Weapon calibration restoration (2026-10-30)

## Corrected generation policy: unverified pools are disabled

Native evidence now separates template SKills from passive slots: get_Skills reads template
offset 0x168, and get_SkillLevel reads the weapon's enhancement level. RefreshLevelInfo also
overwrites passive level slot 0 with breakthrough+1, including weapons without fixed skills.
The template firing IDs must therefore not be used as an established random-affix pool.

WeaponCalibrationTable.Row.CanGenerate defaults to false for every real resource row. There
is currently no validated calibration-pool loader that can enable it. New requests fail before
random draws, costs, persistence and inventory changes. Recognizable paid pending results still
support replay and keep/take selection; existing complete skill lists and levels are preserved.
Reward/login initialization now supplies only missing fixed skills and stops adding firing IDs.
No save migration, deletion or automatic refund is performed by this correction.

Transaction unit tests explicitly enable synthetic pools to retain coverage of costs, save
failures and rollback. Those test-only assignments are not evidence for a valid production pool.
Real-resource tests cover all 140 disabled rows and retention of older paid choices. The PC
panel explains the unavailable pool, disables new generation, and keeps saved choice controls.
Original affix identity, levels, descriptions and actual battle effects remain to be restored
together before generation can reopen. This correction does not revoke the user's permission
to use local probabilities; it rejects an invalid interpretation of the skill data.

See restoration/reports/weapon-pool-guard-20261030 and the Chinese report
restoration/reports/武器校准词条来源纠正与扣费保护_2026-10-30.md for receipts and native-test limits.

## Acceptance correction: missing descriptions (11:15)

The configured SKills IDs are firing skills, not an established original random-affix pool.
All 160 distinct IDs lack standalone names in the original 117404-key language asset. The
local level-reroll implementation must not be described as recovered original random affixes,
and its effect on actual combat has not been verified. The user's accepted local random policy
does not establish either of those facts. Existing IDs, levels and pending choices are preserved.

The PC client now keeps valid original tooltips and explicitly displays the actual ID/level
and a missing-description notice otherwise, instead of an English placeholder or stale tooltip.
The panel explains that this local policy preserves IDs and only rerolls levels. This is display
error handling, not recovery of missing effect descriptions. Fifteen Lua checks passed; Unity
visual acceptance remains pending. The deployed Lua hash is
2953b037bb08d8e3e0c628d17de6a1a72f1b4f4a50dda14638b70d0b1d178f4a.
See restoration/reports/weapon-calibration-20261030/description-fix/deployment.json and
restoration/reports/武器校准描述显示修复_2026-10-30.md for evidence and scope.

User requested weapon fixes and explicitly selected a usable local random policy while original
calibration probabilities are unavailable. This candidate restores the retired calibration UI
entry and its transaction; it is not evidence for original-server random probabilities.

## Policy and preserved state

Confirmed original UI costs: 3 items (7,8,1,4) and 2500 gold (currency 2) per generation.
Weapon.txt contains fixed PassiveSkill1/2 and SKills lists. This local restoration uses SKills
as its allowed additional-skill set, preserving configured order, with initial level 1 and
independent uniform 1..10 levels per generation. Repeating the same level is possible; no forced
upgrade or guaranteed different result. SKills is a local candidate-set choice, not proof it was
the original calibration pool. The original FixedSkillList is empty and no calibration weight
table has been established. The local 1..10 range matches the UI's five full/half level markers.

WeaponCalibrationTable keeps fixed and additional slots separate. All 140 exported weapon rows
fit 1..2 additional slots and at most 4 type-2 entries, within the native WeaponItem capacity 5.
Type 4 carries pending calibration entries; type 2 carries adopted passives. Main skill, fixed
skill IDs/levels, enhancements, breakthrough, locks, sockets, parts and unrelated item fields
are preserved. Only additional levels reroll. Native ctor and AddWeapon evidence records the
five-entry arrays, fixed-skill initialization and type-2/type-4 dispatch.

Normal RewardService weapon grants now initialize missing configured skill slots, and the login
prepare hook supplies missing slots in existing known weapons before the full inventory snapshot.
It preserves present fixed levels and complete additional state; inconsistent or unfamiliar
existing layouts/pending data are not silently rewritten. This is a local missing-data repair,
not reconstruction of historical random results. Required-save failure rolls back changed lists.

## Transactions and retry boundaries

WeaponFeature serializes its six operations on the player lock. Generation validates a strict
positive uint JSON guid, owned quantity-one weapon, configuration, available unlocked/unowned
material stacks and gold before changing anything. It stages type-4 candidates, deducts costs,
requires a successful atomic save and then pushes money/material/weapon snapshots before success.
Failure restores exact item order/counts, original skill-list reference and gold, and returns error.
Split material stacks are supported; only exhausted instances are removed.

An existing valid pending generation is resent with no charge or reroll, including after restart.
Keep-old drops only pending entries. Take-new replaces only additional type-2 entries, preserving
the fixed prefix and unrelated skills. Both choices require save before publishing. Invalid
selection/guid/state cannot mutate data. Repeated choice on an already-cleared result is a no-op.
Pending paid outcomes cannot be consumed as enhancement/breakthrough material or decomposed.

The legacy protocol contains only guid and selection, no generation/request token. Therefore it
cannot distinguish an arbitrarily delayed generation from an intentional new generation after a
previous choice, or an old choice arriving during a later generation. Guarantees above apply to
the pending phase/cleared-result retries, not cross-generation exactly-once network semantics.
The current UI serializes these steps. No invented claim of absolute replay protection is made.

## Client

Current UI_WeaponStrong has Item1 details, Item2 enhance, Item3 breakthrough and Item4 parts refit;
the old calibration panel still exists with 290 prefab nodes but has no active tab listener.
The staged script clones Item1 into Item5, labels it 校准/Calibrate, and opens the existing real
panel while preserving Item4. It respects calibration unlocks and read-only chat/preview state.
The additional tab is created once and reuses the original toggle group/layout. Two fixed skills
previously produced panel index 3 into a two-panel array; it now maps additional slots to 1/2.

The candidate Lua changes one TextAsset among 834 objects; other 833 raw object hashes match.
Six Lua tests run actual helper/index code and whole-script syntax, not Unity rendering. Native
prefab inspection confirms the target paths, GridLayoutGroup, ToggleGroup and old calibration
panel. Layout and animations still require user observation after deployment. No game UI is
operated automatically; resource loading does not count as visual acceptance.

## Build, tests and deployment

The deployable Game is built from the last deployed head-touch Game source baseline. The two
modified existing source files match that baseline before changes. Only WeaponFeature,
WeaponCalibration/WeaponCalibrationTable and RewardService families differ in normalized IL;
the 11499-entry comparison finds no unrelated changes. References are the current live Core
and Protocol, not the dirty cooperative candidate. App/Core/Protocol must remain unchanged.

Evidence/source/tests/candidate: reports/weapon-calibration-20261030. Complete Game regression,
candidate dependency hashes and six Lua cases gate deployment via audit.json. Deploy only after
the user ends battle and exits the game. Back up program/resources and current saves, replace
only Game DLL/PDB and staged Lua, verify health and preserved data. Rollback restores program
and resources only, never old player data over new progress. Mobile APK is not changed by this
PC patch; its private Lua/login differences require a separate phone integration.
