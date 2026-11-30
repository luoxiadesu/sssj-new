# Weapon part relationships and plan names (2026-10-30)

Equip, unequip and plan-name updates now save before publishing success. Failed saves restore
the original inlay references, slot values, ownership and extra-state node/key presence. The
handlers share the player lock with weapon operations. Moving a selected part clears stale
references to it; replacing a stale old-part reference preserves that part's actual other owner.

Requests require positive JSON uint GUIDs, unique quantity-one instances and explicit boolean
or numeric 0/1 load flags. Valid uint GUIDs above the signed-int range remain usable. Rename
requests require an integer plan ID and string name. The complete name dictionary is returned;
the matching client fix accepts an empty dictionary so the final saved name can be cleared.
LuaCall 348/350 error callbacks no longer overwrite local names or run a success refresh.

PartsAffixRow.LevelOf follows the original first-matching closed ranges and preserves empty
level slots. All 2266 configured boundary inputs match bounded native execution. Four packet
reader scenarios independently establish type7 original affixes, type8 pending affixes, type9
special state and pending-base-attribute indexing. These experiments use documented managed
list/protobuf stubs and do not establish Unity battle effects.

The legacy refit generator is not restored by this change. Attrs indices 3..5 are pending
base-attribute positions, not normal affix IDs. Its four operations still need correct materials,
native pending fields and separate application/confirmation semantics. All 30 audited real
parts currently have no attribute/skill records; this patch neither rolls nor migrates them.
Calibration generation remains disabled until a valid independent pool and effects exist.

Validation: 228 weapon cases, 7 Lua client checks, 2266 native range inputs and 4 native packet
scenarios. No complete Game suite rerun in this batch. Only Game DLL/PDB and two Lua TextAssets
were replaced; App/Core/Protocol, all seven real save files, mobile APK and undeployed co-op
candidates were preserved. Deployment and rollback receipts are under
restoration/reports/weapon-parts-transactions-20261030.
