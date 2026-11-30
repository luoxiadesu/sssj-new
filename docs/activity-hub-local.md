# Local activity hub

Scope: activities 149 (paid escort), 20 (matrix), 8 (energy), 1 (daily sign), and 83 (anniversary). The user explicitly requested one-click successful purchase for paid modules in this screen. Escort activation is local, free, persisted and idempotent; it never invokes the payment SDK. Other store/payment flows are unchanged.

ActivityHubTable validates the original comma-separated GDPL reward lists, all 15 escort days, 7 matrix reward groups and 7 anniversary tiers. ActivityHubFeature handles 386/387, matrix NormalActivityGetAward and HalfYearFestivalGetAward. Task groups/fields match the client, including packed two-bit escort flags. Distinct observed Beijing game days, with a 04:00 reset, advance escort eligibility without inventing offline logins or resetting existing history.

SignUpFeature and EnergyGetFeature use an injectable clock and required persistence, explicit failure replies, year-aware resets and online refresh. Valid existing monthly-card daily benefits come from item 14-2-1-1 configuration; no new monthly-card purchase or renewal is introduced. In-game resign costs and energy windows remain configured.

ActivityMutation snapshots affected player/reward state and restores original item/girl identities, fields, inventory ordering, dictionaries, Extra root identity and GUID allocation on failure. Publish rewards/tasks/success only after SaveRequired. Matrix rewards recheck actual achievement progress and authoritative unlocks; a client-supplied unlock is not completion proof. Current-state matrix conditions are derived from stored chapter/cafe/girl/level state; historical counters are preserved rather than fabricated.

Five Lua objects fix the escort button, callback errors, open-view refresh, all-tier festival display/reward callbacks and the monthly energy icon component. No UI automation or actual payment is needed for deployment.

Evidence: restoration/reports/activity-hub-20261030. 404 targeted server cases, 10 new and 19 prior Lua checks pass; a copied real save completes escort day one, all matrix reward groups and all anniversary tiers in an isolated temporary directory. This is not Unity acceptance or a full business-suite rerun.

Deployed at 2026-10-30 20:04 after the user confirmed exit. Latest seven save files match the deployment backup; Game and canonical/device Lua match the tested candidate, and App/Core/Protocol remain unchanged. Receipts: deployment.json and post-deployment-verification.json. The game was not launched or closed by the assistant. For future updates, wait for user exit, confirm no Android process or established game connection, back up the latest saves, then deploy only reviewed Game DLL/PDB and Lua with deploy_activity_hub_20261030.ps1. Never overwrite later player progress from an older backup, and never publish the root projects containing undeployed cooperative code.
