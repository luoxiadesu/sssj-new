# Part attribute rewrite

Deployed 2026-10-30: generation 351/nType=4, optional special selection 352/nType=2, then attribute selection 352/nType=3. Other three refit generators and unverified weapon calibration generation remain guarded.

WeaponPartRewrite.cs validates unique positive GUIDs, quantity-one instances, current native fields, configuration, locks, material/currency balances and pending state. RewriteItem defines material points; ItemList defines part-coin points/progress. Mixed part/coin consumption is atomic. Consuming equipped parts clears all weapon references while preserving other slots. SaveRequired precedes publication; failures restore original lists, counts, inventory order/instances, inlay values/references, currency and Extra node identity.

Pending attribute fields and packed special candidates use WeaponPartData. Per-target persisted versions in weaponPartRewriteV1 are synchronized on login through a syncOnly 351 reply. Generation carries nBaseVersion, selection carries nCandidateVersion. Pending retries do not spend/reroll; stale packets cannot spend again or resolve a later candidate. Same-choice confirmation retries are accepted, conflicting choices rejected. A special candidate must be resolved before attributes.

Explicit local policy local-uniform-rewrite-special-v1: inclusive uniform attribute ranges; remainOrgPlus retains current positive values; a full special meter yields one uniformly selected template special candidate, resets to zero and discards overflow. The special may equal the current one. These server rules/probabilities are local, not a recovered original distribution. Per-account/GUID/next-version/configuration seeding stabilizes retries after failed persistence.

Five Lua scripts add revision handling, correct rewrite cost display, avoid duplicate minus signs and clear the missing-old-special description. Actual Store.Comfirm/CheckItem and both candidate UI methods run under Lua tests with explicit Unity stubs. The original prefab has Item4/Lock inactive; no prefab changes were needed.

Validation: 344 targeted server cases, 7 new and 12 prior Lua checks; 64 real C# pending/resolved packet fixtures executed through bounded ARM64 AddOriginal loops. Managed lists, protobuf accessors and opaque SchoolInt conversion are stubbed. No Unity or battle acceptance, and no full business-suite rerun. Deployment preserves the latest seven save files and App/Core/Protocol; it replaces only reviewed Game DLL/PDB and Lua. Evidence: restoration/reports/weapon-part-rewrite-20261030.

Next: implement normal overwrite, second-affix activation and charging separately. Keep real saves and existing candidates; never deploy the root source projects containing unrelated cooperative battle candidates, and never roll back newer saves with an older backup.
