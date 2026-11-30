# Weapon part initialization and legacy refit guard

The deployed 2026-10-30 candidate introduces WeaponPartTable, WeaponPartData and WeaponPartInitialization. Real part affixes use MiniSkill 7 (current), 8 (pending) and 9 (special/progress); Attrs[3..5] are pending base attributes, never affix IDs. Signed raw attribute values and packed 16-bit point fields are preserved.

The explicitly local policy `local-uniform-three-attributes-one-affix-v1` generates all three configured base attributes uniformly inside their inclusive bounds, one uniformly selected normal affix, and inclusive uniform configured initial points. No charge, special or pending result is initially generated. Original probability parameters remain unproven and are not interpreted as recovered weights. Configuration references are checked against passive FightSkill entries.

Only unique quantity-one blank instances of known templates are eligible. Existing attributes, any skills, old pending records, initialization marks and ambiguous/malformed metadata prevent initialization. Per-account/instance/template/policy/configuration seeding stabilizes retries. Login preparation stages the entire batch and persists through SaveRequired before inventory publication; failure restores original field references and Extra node identity. Reward grants use the same initializer before returning new parts.

The prior 351/352 placeholder consumed generic material parts and wrote affix IDs into candidate attribute positions. It was removed. Both commands now explicitly fail without mutations; matching Lua callbacks show a repair-in-progress message and preserve the current UI state. The four refit operations are not restored, and old pending records are preserved. Tests asserting the invalid legacy model were replaced with mutation/charge guards.

Validation: 321 targeted server cases; 5 new and 7 prior client checks; 16 actual C# packet fixtures executed through the original ARM64 base-attribute and MiniSkill loops. Protobuf/list access and protected SchoolInt conversion are stubbed; this is not Unity or battle acceptance. A copied ui-review save initialized 30 parts and verified that only those fields and the initialization marker changed. No preview save was copied into live data.

Evidence: `restoration/reports/weapon-part-initialization-20261030`. Source is built from the last deployed isolated Game snapshot, not the root projects containing undeployed cooperative battle changes. Deployment backs up the latest saves and only replaces Game DLL/PDB and Lua. First real initialization is deferred until next login. Never overwrite newer saves when rolling back program resources.

Next: implement each refit operation's actual material/point/progress and native pending-state transaction, then verify the UI and battle behavior. Weapon calibration generation remains guarded until an effective affix pool is established; weapon template firing SKills are not that pool.
