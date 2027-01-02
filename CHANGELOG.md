# Release history

[简体中文](CHANGELOG.zh-CN.md) · [Downloads](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases)

These are public Windows builds. Everyone in a session should use the same version. Dates use UTC.

## [v0.5.0-rc.38](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.38) · Public beta

This update simplifies IP invitations, restores missed campaign access and personal pickups, and fixes several combat synchronization issues. Please update the whole party, especially before the Trial of the Fool or Nightmare King Grimm.

### Invite a teammate

- **Host** · Open IP Direct Connect → Create Room. Enter a nickname and keep port 26950 unless you need a different one. Select your campaign. Pause, open Teammates → Invitation, check the address and copy the invitation. Send it privately. You can still host over Steam and IP together.
- **Guest** · Open IP Direct Connect → Join Room. Enter a nickname, paste the full invitation, check the destination and press Connect. Pasting alone will never connect you. Recent rooms do not store room codes.
- **If paste is unavailable or a teammate uses an older build**, ask the host to send the address, connection port and room code privately. Expand manual entry on the Join screen, fill in all three fields and press Connect. Keep the code and the full invitation private.
- With several adapters, choose a network your teammates can reach. Virtual LAN users must join the same network. For port forwarding or SakuraFrp, use UDP and paste the external host and port together on the invitation screen, for example `play.example.org:31000`. The external port can differ from the listening port. An invitation cannot establish a network route.

### Teammate travel and character switching

- When the host enables travel, you can travel to a running or jumping teammate if there is safe ground nearby. You can also regroup in eligible boss rooms after the campaign has cleared them.
- Swinging at empty air or standing near enemies no longer counts as combat. Wait three seconds after taking damage while exploring. You can request travel or switch characters from a bench. Your character stands up first. Boss fights, enclosed challenges, duels and death spectating still block these actions. Carrying a Delicate Flower still prevents travel.
- Fixed Hornet attacking behind the Teammates menu. The menu and switch shortcut use the same checks and explain why an action is unavailable.

### Campaigns, fragments and personal rewards

- Qualifying shared victories count towards Godhome access even when different teammates defeat different Warrior Dreams. For older campaigns, have the host load the save, rejoin and check the door. Journal kills, achievements and Essence remain personal. Pantheon Five still requires your own Void Heart.
- A stale personal record can no longer hide campaign victories such as Broken Vessel. Lost Kin remains a separate Dream encounter.
- Fixed interrupted Mask Shard and Vessel Fragment pickups being recorded too early in some cases. Return to the original location if an earlier save on the same branch can confirm the interruption. Progress matching uses eligible sources. Missing capacity alone does not grant a reward. Keep your campaign and backups. No restart from scratch or manual save editing is required.
- Once enough grubs have been rescued, visit Grubfather yourself for an eligible Mask Shard, Grubsong or Grubberfly’s Elegy. After a successful flower delivery, check the Grey Mourner’s home. Visit Grimm’s tent for Grimmchild while the quest permits. Buy your own Fragile Charms and pay Divine for upgrades.
- Fixed Jiji sometimes failing to summon your Shade after you gave away Geo. Rejoin and check the Shade marker and your remaining Rancid Eggs. If the Shade is already in Jiji’s room, recover it there. A Shade recovered with a teammate’s help will stay gone.

### Combat, spectating and connections

- Reduced enemy snapbacks from out-of-order positions and buildup of stale positions when Steam temporarily refuses sends. Attacks, damage, room changes and saves retain their delivery guarantees. These changes were tested under controlled local network conditions. Routing, packet loss and frame stalls can still affect Steam play between different PCs.
- Fixed Garpedes appearing early, missing their wave or snapping back to the entrance when control of the Trial of the Fool changes hands.
- Late arrivals now see the flames from Nightmare King Grimm’s dashes and take damage on contact. Fixed the same Fire Bat hit costing one player a mask and another two. An older client controlling the fight may still omit the trail.
- Fixed dead spectators being picked to take over combat simulation, downed bodies waking enemies, and a black screen when rejoining after a Dream Boss wipe while away. Cross-room views show more independent projectiles but may still miss details in complex rooms.
- Fixed occasional placeholder text during boss introductions. When switching to Hornet, a conflicting tool shortcut now yields to movement bound to L. Switch characters again after changing bindings in game.
- Connection messages distinguish invalid invitations from interruptions during admission. If combat stalls or teammates disappear, both players should export diagnostics immediately and note the room and who entered first. Export again after a disconnect. For missing fragments, both players should export while connected after a normal room change.

### Installation and updates

Back up your co-op saves first. On GitHub rc.37, use **Seamless Co-op → Mod updates → Download update → Quit and install** from the title screen. Close the game before a manual install. GitHub Windows builds retain signed updates for the core and enabled Hornet components. First-time Hornet setup requires the full Setup installer and a local Silksong installation. Regular Knights do not need Silksong.

Campaign format, boss health scaling and personal Void Heart requirements are unchanged. Thanks to Jakob Hellermann and the contributors to [Hornet in Hallownest](https://github.com/jakobhellermann/hkmod-HornetInHallownest). Licenses and third-party notices are included.

## [v0.5.0-rc.37](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.37) · Public beta

### Keep playing when the host is away

1. Save and allow progress to sync. The host pauses and opens **Teammates → Ready check → Copy campaign**, chooses an online teammate, checks the campaign and time, and confirms.
2. The recipient opens the same page and confirms an empty slot. Wait for the save to finish before leaving the session. The recipient can then host the copy independently. Everyone rejoins with their usual identity.
3. The two campaigns progress independently. To hand the campaign back, send the latest copy to another empty slot. No saves are overwritten or merged. Only share with someone you trust.

The copy includes shared progress and committed personal records, including those of offline members. Individual rewards, death penalties and challenge eligibility stay with their owners. Progress matching stops at Kingsoul. Each player must still earn Void Heart personally. Players with a local character from an earlier test version should join the original campaign and save it once before copying.

### Optional playable Hornet

The Knight remains the default. Windows builds include the optional [Hornet in Hallownest](https://github.com/jakobhellermann/hkmod-HornetInHallownest) 0.8.0 component by jakobhellermann and contributors.

- To play as Hornet, install Hollow Knight and Silksong locally. Exit the game and remove a standalone copy of the character mod according to its instructions. Use full Setup from your channel and select Hornet. If prompted, select the folder containing Hollow Knight Silksong.exe. Resources are read locally. If prompted after initial preparation, close and reopen the game.
- Stand up from the bench, pause somewhere safe and choose **Teammates → Ready check → Play as Hornet**. Wait for combat, death, spectating or room transitions to finish before switching. Equipment and cocoon balances follow each player. A synced cocoon can travel with the campaign copy. Normal death penalties still apply.
- Players without Silksong can join as the Knight. If local resources are unavailable, a teammate playing as Hornet appears as a Knight labeled “Hornet”. Game assets are never sent between players.
- This version improves remote melee, projectiles, high-damage skills and damage over time. It also addresses missing enemies when retrying Gruz Mother after a wipe. Some weapons and effects may still look different across clients.

### Updating

GitHub users can update the core in game and continue receiving core updates. Use full Setup once to add Hornet. The new updater can also update an installed component. Knight-only players need no extra installation.

Nexus remains offline. Update manually with a full package from the same channel and keep your selection. Uninstall with the original installer before switching channels. Use full Setup to repair or remove the optional character.

Update the whole party before using the new features. The experimental macOS package requires manual updates and has not been tested on Mac hardware.

The co-op menu and Setup include feedback details. If something goes wrong, have both players export diagnostics under Help and Feedback. Include the time, characters and host role. Keep room codes, credentials and personal save folders private.


## [v0.5.0-rc.36](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.36) · Public beta

**Please update everyone in the party.** With Wayward Compass equipped or party map positions forced on, older builds could send invalid coordinates in the Shade Cloak room. Teammates could disappear and spectating could stop working before anyone picked up the ability. The connection could then time out. Map markers now hide when a room has no usable map position and return when coordinates become available. Other causes of timeouts remain under investigation.

### Match an online teammate

When the host enables progress matching, sit at a bench and open Match Teammate Progress in the party menu. Even the host can choose a guest. Choose one teammate per visit to the selection screen, review your gains and confirm. The other player can keep exploring. Neither character gives up any progress.

- The seven default groups cover Nail upgrades and Arts, movement, spells, Masks and Soul, eligible charms, charm notches and basic permanent items.
- Maps and navigation, Tram Pass, advanced Dream abilities, and White Fragments and Kingsoul are separate options, off by default. Opposite fragments combine. Matching a fragment or Kingsoul always requires extra confirmation, even after Select All.
- **Kingsoul does not grant Void Heart.** Equip Kingsoul and complete the Birthplace memory yourself. Shared completion of the first four Pantheons cannot replace personal qualification for the fifth.
- You can match the Awoken Dream Nail at zero Essence. Matching leaves your Essence balance, Dreamgate destination, Geo, consumables, achievements and challenge medals alone.

### Returning campaigns and personal rewards

- New members inherit cleared campaign encounters and shared routes before matching. Improved consistency at the Crystal Guardian bench and Brooding Mawlek arena.
- Eligible newcomers can bring the Dream Nail to each settled Warrior Dream grave and personally claim its Essence once. The fight stays cleared. Ambiguous historical claims are not automatically paid again.
- **Visit Grubhome in person for Grubsong and Grubberfly’s Elegy.** Eligible players, including hosts, can collect missing charms from Grubfather after the relevant milestones. They are excluded from ordinary charm matching. Past Geo rewards stay settled. Grimm-related rewards still respect the story branch.
- Improved fragment, notch, matched pickup and respawn records. Restoring the host’s last paid Nail grade could previously block a guest’s next save. If Shade Cloak never reached the host before a disconnect, check your character after everyone updates and revisit the original pickup if needed.

### Multiplayer and combat

- Improved transitions, stationary teammate positions, reconnection and recovery of the pause-menu entry. Bad local movement, enemy and combat samples are less likely to interrupt other updates. Enemies that resize and then turn around now retain their size for late arrivals.
- Direct connection retries no longer overlap the title. Improved retries when Steam temporarily cannot send messages. Local reports help distinguish missing messages, unreadable updates and incomplete saves.
- Fixed premature barriers and a failure to join Hornet Sentinel mid-throw. Fixed missing Boss bars when enabling them after entering a room.
- Fixed a Colosseum entrance fault that could prevent Nail attacks. Improved Tram boarding and exits, dream returns, interrupted Shade recovery and spectator restoration across Pantheon transitions.
- Fixed a mix-up between ground respawns and bench records in some older saves. Recovery uses the player's own records where available. Improved progress recovery during the Absolute Radiance climb.
- Setup checks the cross-room spectator index more thoroughly. If spectating still fails, repair with the full package from the same channel. If a teammate disappears, save a diagnostic report immediately and another after the timeout.
- Fixed a Pantheon menu lock when another player started while your selection screen was open. Review the active bindings and select Begin again to join.
- Improved synchronization of White Defender’s thrown projectiles and the smaller balls from his underground attacks.

### GitHub updates

On GitHub rc.30 and rc.35, open Seamless Co-op → Mod updates on the title screen, download the update and choose Quit and install. If your build already shows rc.36, exit the game and use the full installer from the same channel. Use a full package for a new installation or repair. Close the game and back up your co-op profile first.

## [v0.5.0-rc.35](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.35) · 2026-12-27 · Public beta

Back up each co-op profile and update the whole group. GitHub rc.30 supports updating directly from the title screen.

- Fixed a case where a Shade did not appear because the room received its record before the native prefab was ready. Recovery requires an existing personal Shade record.
- Improved platforms, void rise and climb checkpoints when control of Radiance or Absolute Radiance changes hands. Living players returning during the climb can use an established checkpoint.
- Fixed a server listener that could remain active when closing a room during connection. Improved catch-up in rooms with a long history of spawned enemies and objects. Update the whole party for best results.
- Idle title-screen checks retry after 15 and 60 seconds on network failure. Verified notices can be cached for up to 72 hours per channel. Mixed-version parties can also see reminders. An older host receives a room-wide chat message in the sender’s language. Turning off automatic checks stops you sending these reminders. Notifications do not install updates. The fallback page carries signed version information only.
- Improved late entry and post-fight dialogue for Hornet Sentinel. After a Failed Champion wipe, players outside the arena can take over a fresh attempt. Addressed missing Dream Boss bars, overlapping spectator prompts and revival position drift.
- Fixed pursuit and firing targets diverging in some ranged enemies, firing after a target disappears and some hidden contact hazards in Soul Sanctum.
- Improved Broken Vessel exits, Dung Defender pump and cross-room switch propagation, vine platforms and achievement eligibility for participants. Recovery relies on an existing defeat or switch record. A teammate’s progress alone cannot restore personal rewards.
- On direct connections between supporting builds, out-of-order room data can be reassembled to reduce enemy loading delays. Local diagnostics now record Shade Cloak acquisition, timeouts, departures and reconnection events. Reports are never uploaded automatically.
- Fixed some cross-room spectator textures. Setup checks local scene data and diagnostics detect empty or missing indexes. Installation checks guard against replacing the wrong version when files are missing. Connection messages distinguish mod, game, add-on and room code problems.

We still need reports on peers disconnecting during Shade Cloak acquisition, instant death on Failed Champion re-entry, invisible Mistakes and actual Steam achievement unlocks. After a disconnect, have each player save a report with Diagnostics.exe. Note the time, who took Shade Cloak, who disconnected first and how you connected. Keep raw logs, saves and room codes private.

## [v0.5.0-rc.30](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.30) · 2026-12-22 · Public beta

Back up your co-op profiles and update together. On GitHub rc.29, update from the title screen.

- Fixed a timeout that could disconnect a guest after the connection had already recovered.

## [v0.5.0-rc.29](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.29) · 2026-12-22 · Public beta

Back up your co-op profiles and update together. On GitHub rc.28, update from the title screen.

- In Deepnest, either player can wake a Corpse Creeper. Once it wakes, teammates can hit it and take contact damage.
- Some enemies could ignore a nearby teammate or keep chasing a fallen host. They now check for living Knights in range.
- Fixed an invisible obstacle left behind when a player left the False Knight fight during a knockdown. The gates now open after victory for a teammate who returned after breaking through the wall.

## [v0.5.0-rc.28](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.28) · 2026-12-21 · Public beta

Back up your profiles and update as a group. GitHub rc.27 can update from the title screen. If you used a private rc.28 build, run `Setup.exe` from the full public ZIP.

- Take on the Hall of Gods and Pantheons together or split into separate challenges. Late arrivals inherit the current Pantheon bindings. Hall of Gods medals are personal.
- Bosses keep moving when a teammate takes a hit. The injured Knight still reacts and recoils. Fixed enemies losing their targets after the host dies and Greenpath plants missing teammates.
- Rejoining a fight restores participation and spectator status. Fixed getting stuck when the party wipes during entry and having to reopen the statue menu after returning.
- All online players must agree before entering the Nightmare King fight, banishing the Grimm Troupe or giving the Delicate Flower to the Godseeker.
- New identities are saved before connecting so a crash before the first normal exit is less likely to leave a guest starting over. Previously lost identities cannot be restored automatically.
- Fixed garbled teammate sprites after Shape of Unn, the Nailsmith dialogue freezing after catching up to the Pure Nail, and keyboard rebinding getting stuck on a held key.
- Improved handling of lost or reordered packets to reduce unexpected disconnects.

## [v0.5.0-rc.27](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.27) · 2026-12-20 · Public beta

- Use **Start Game** to read and save original slots. Earlier solo saves remain selectable separately, even with matching slot numbers.
- Co-op campaigns stay separate. Choose **Copy a vanilla save** in an empty co-op slot to leave the original and backups untouched.
- Use the **Teammate transparency** slider in **Personal settings** (0–80%, default 0%). Only your view changes. Names and skill effects stay visible.
- Setup reuses matching dependencies. It asks before backing up and replacing files such as Mono.Cecil.dll and restores them on uninstall.
- Reports show Steam delivery quality per connection and distinguish it from packet loss. Connection routing is unchanged.

GitHub rc.26 can update from the title screen. Download the full Setup ZIP for the new installer or standalone diagnostics.

## [v0.5.0-rc.26](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.26) · 2026-12-20 · Public beta

- Fixed a black screen and sideways drift after travelling to a teammate in another room. Travel now checks both Knights' current state, including whether they have finished fighting. Stand up before travelling.
- Smoothed teammate and enemy movement during repeated gaps in Steam updates. Cross-room spectating now follows movement more smoothly.
- Hosts can set extra Boss HP per additional player from 35% to 150% in Hosting options. The default is 100%. Changing it preserves the remaining health fraction. Native hit and combo stagger thresholds follow the same scaling.
- Available updates are easier to spot on the title screen and in the co-op menu. Everyone in a session needs the same build.

## [v0.5.0-rc.25](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.25) · 2026-12-20 · Public beta

**Updating from rc.24?** Close the game and run the [full Setup](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download/v0.5.0-rc.25/SeamlessCoop-Setup-0.5.0-rc.25.zip) once. Select the existing installation and choose **Update**. Keep a separate backup of your co-op profile.

- The title screen can now check GitHub for beta and stable releases. You can opt out of betas or disable checks. Downloading and installing each need confirmation. The updater verifies the signed manifest and only downloads changed libraries.
- Hosts can enable teammate teleport for a campaign. It starts off. Both players must be safe, and the destination can be an unvisited room.
- A personal gold arrow can mark your Knight. Signals from another room show a direction when possible, even without a map or Compass.
- A marker helps locate your Shade in the same room. Recovering the last nearby Shade through a teammate now clears lingering Shade music.
- Death spectating follows the survivor's camera and lighting more closely. Cross-room views show more scenery. Some effects and layers can still differ.

[Compare rc.24 and rc.25](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/compare/v0.5.0-rc.24...v0.5.0-rc.25)

## [v0.5.0-rc.24](https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/tag/v0.5.0-rc.24) · 2026-12-17 · First public beta

- Up to six Knights can join through private Steam invitations or a direct connection.
- The host keeps the campaign. Each Knight retains their own equipment, exploration and personal progression.
- Shared encounters, spectating in supported rooms, map tools, four animated signals, optional friendly knockback and practice matches.
- Eleven game languages, offline installation and local diagnostics. This build has no online updater.
