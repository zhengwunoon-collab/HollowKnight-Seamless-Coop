using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Client.Entity.Action;
using Hkmp.Util;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker.Actions;
using Modding;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Save;

/// <summary>
/// Class that handles incoming save changes that have an immediate effect in the current scene for the local player.
/// E.g. breakable walls that also break in another scene, tollgates that are being paid, stag station being bought.
/// </summary>
internal partial class SaveChanges {
    // Adapted from HKMultiplayerMOD QuestNpcSync.CanRecheck, Recheck and
    // RecheckToggles (MIT, Yesid Robayo). Keep only the authored readers and
    // temporary actor of this qualified quest. Never restart a writer or dialogue.
    private bool _pendingQuestPresentation;
    private readonly HashSet<string> _storyChanges = new();

    internal void QueueStoryPresentation(string field) {
        _storyChanges.Add(field);
        QueueQuestPresentation();
    }

    // QuestNpcSync.NoteRemoval / KeepInsteadOfDestroy / RestoreRemoved (MIT).
    // Record the actual conversation reader and its native removal destination;
    // an unrelated NPC despawn, prefab or inactive pooled object isn't ours.
    private readonly Dictionary<PlayMakerFSM, string> _removalStates = new();
    private readonly HashSet<PlayMakerFSM> _parkedReaders = new();

    // Only return the campaign half of a native Journal predicate to
    // its actual world readers. Do not grant a kill or create a new branch.
    private static bool? WorldDefeat(GameObject reader, string field) {
        // The first Guardian and its rematch share a bestiary entry. In the
        // first room even the negative branch belongs to the battle loader.
        if (field == nameof(PlayerData.killedMegaBeamMiner) && reader.scene.name == BossRoster.GuardianRoom + "_boss")
            return SaveDataMapping.BattleCleared(SaveDataMapping.BattleKey(BossRoster.GuardianRoom));
        var outcome = field switch {
            nameof(PlayerData.killedInfectedKnight) when reader.scene.name == BossRoster.VesselRoom =>
                SaveDataMapping.VesselClear,
            nameof(PlayerData.killedHiveKnight) when reader.scene.name == BossRoster.HiveRoom =>
                SaveDataMapping.HiveClear,
            nameof(PlayerData.killedPaleLurker) when reader.scene.name == OrdinaryArenaScenes.LurkerRoom =>
                SaveDataMapping.LurkerClear,
            nameof(PlayerData.killedTraitorLord) when reader.scene.name is "Abyss_17" or "Town" or BossRoster.GardensRoom =>
                SaveDataMapping.BattleKey(BossRoster.GardensRoom),
            _ => null
        };
        if (SaveDataMapping.BattleCleared(outcome) ||
            field == nameof(PlayerData.killedGrimm) && reader.scene.name is BossRoster.Tent or "Town" &&
            PlayerData.instance.grimmChildLevel >= 3) return true;
        return null;
    }

    internal bool MansionPiece;

    internal void NoteBranchReader(On.HutongGames.PlayMaker.Actions.PlayerDataBoolTest.orig_OnEnter orig,
        PlayerDataBoolTest action) {
        // The grave was already complete at admission. Release only the native
        // loose pickup, never Xun's conversation, achievement or personal flag.
        if (MansionPiece && action.boolName?.Value == "xunRewardGiven" &&
            action.Fsm.GameObject.scene.name == "Room_Mansion" && action.Fsm.GameObject.name == "Heart Piece Folder" &&
            action.Fsm.Name == "Activate" && action.State.Name == "Check" &&
            PlayerData.instance.xunFlowerGiven && !PlayerData.instance.xunRewardGiven &&
            PlayerData.instance.maxHealthBase < 9 && !PlayerData.instance.heartPieceMax) {
            action.Fsm.Event(action.isTrue);
            action.Finish();
            return;
        }
        // The troupe's departure must not strand an existing owner's personal
        // notch. Town's native fallback still checks gotGrimmNotch and handles
        // pickup. Never fake a banishment for Divine, Nymm or other readers.
        if (action.boolName?.Value == "destroyedNightmareLantern" && action.Fsm.Name == "Divine Charm Return" &&
            action.Fsm.GameObject.name == "Charm Notch" && action.Fsm.GameObject.scene.name == "Town" &&
            PlayerData.instance.defeatedNightmareGrimm && PlayerData.instance.gotCharm_40) {
            action.Finish();
            return;
        }
        if (WorldDefeat(action.Fsm.GameObject, action.boolName?.Value) is { } cleared) {
            var result = cleared ? action.isTrue : action.isFalse;
            if (result != null) action.Fsm.Event(result);
            action.Finish();
            return;
        }
        if (action.Fsm.Owner is PlayMakerFSM owner &&
            (action.boolName?.Value == nameof(PlayerData.zoteRescuedBuzzer) && owner.FsmName == "Conversation Control" ||
             action.boolName?.Value == nameof(PlayerData.brettaRescued) && !PlayerData.instance.brettaRescued &&
             owner.gameObject.name == "Bretta Bench" && owner.FsmName == "Control")) {
            var sent = PlayerData.instance.GetBoolInternal(action.boolName.Value) ? action.isTrue : action.isFalse;
            var removal = action.State.Transitions.FirstOrDefault(t => sent != null && t.FsmEvent == sent &&
                owner.Fsm.GetState(t.ToState)?.Actions.Any(a => a is DestroySelf && a.Enabled) == true);
            if (removal != null) _removalStates[owner] = removal.ToState;
        }
        orig(action);
    }

    internal void KeepBranchReader(On.HutongGames.PlayMaker.Actions.DestroySelf.orig_OnEnter orig,
        DestroySelf action) {
        if (action.Fsm.Owner is PlayMakerFSM owner && action.Owner == owner.gameObject &&
            _removalStates.TryGetValue(owner, out var state) && action.State.Name == state) {
            _removalStates.Remove(owner);
            _parkedReaders.Add(owner);
            owner.gameObject.SetActive(false);
            action.Finish();
            return;
        }
        orig(action);
    }

    private static bool CityArrival => SceneData.instance?.FindMyState(new PersistentBoolData {
        sceneName = CampaignCityVisit.Key.SceneName, id = CampaignCityVisit.Key.Id
    })?.activated == true;

    // QuestNpcSync.RecheckToggles: project the campaign predicate onto only the
    // NPC's authored toggle. The map and every other native reader stay personal.
    internal void OnEnableVisitToggle(On.DeactivateIfPlayerdataTrue.orig_OnEnable orig, DeactivateIfPlayerdataTrue toggle) {
        if (ReturningToDefender(toggle.gameObject, toggle.boolName)) return;
        if (WorldDefeat(toggle.gameObject, toggle.boolName) is { } cleared) {
            if (cleared) toggle.gameObject.SetActive(false);
            return;
        }
        if (toggle.boolName == nameof(PlayerData.visitedRuins) && toggle.gameObject.name == "Zote Town" &&
            toggle.gameObject.scene.name == CampaignCityVisit.Key.SceneName) {
            if (CityArrival) toggle.gameObject.SetActive(false);
            return;
        }
        orig(toggle);
    }

    // TimePasses runs when the first Knight gets up. Its departure
    // affects later visits, not a second Knight returning from that fight.
    private static bool ReturningToDefender(GameObject owner, string field) =>
        field == nameof(PlayerData.dungDefenderLeft) && owner.scene.name == DreamWake.Defender.Room &&
        global::GameManager.instance.GetEntryGateName() == "door_dreamReturn";

    // Preserve all other native checks, including hasDreamNail, clothInTown
    // and the corpse key's own Shiny Control.
    internal void OnEnableAfterDefeat(On.DeactivateIfPlayerdataFalse.orig_OnEnable orig, DeactivateIfPlayerdataFalse toggle) {
        if (ReturningToDefender(toggle.gameObject, toggle.boolName)) {
            toggle.gameObject.SetActive(false);
            return;
        }
        if (WorldDefeat(toggle.gameObject, toggle.boolName) is { } cleared) {
            if (!cleared) toggle.gameObject.SetActive(false);
        } else orig(toggle);
    }

    internal void QueueQuestPresentation() => _pendingQuestPresentation = true;

    internal void ClearQuestPresentation() {
        _storyChanges.Clear();
        _pendingQuestPresentation = false;
        _removalStates.Clear();
        _parkedReaders.Clear();
    }

    internal void RecheckQuestPresentation(EntityManager entities) {
        if (!_pendingQuestPresentation) return;
        var hero = HeroController.instance;
        var gm = global::GameManager.instance;
        if (!hero || !gm || hero.controlReqlinquished || gm.IsInSceneTransition) return;
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        if (!entities.IsSceneHostDetermined && scene.name is "Crossroads_01" or SaveDataMapping.Glade) return;
        _pendingQuestPresentation = false;
        var pd = PlayerData.instance;
        if (scene.name == SaveDataMapping.Glade && !entities.IsSceneHost) entities.PresentGlade(false);
        // A late follower has no local Chance roll. Preserve a sign broken
        // during this visit without replaying the hit or its camera shake.
        if (scene.name == "Crossroads_01" && !entities.IsSceneHost && pd.menderSignBroken) {
            var sign = GameObject.Find("Crossroads Sign Post")?.LocateMyFSM("Crossroads Sign Control");
            if (sign && sign.ActiveStateName == "Idle") sign.SetState("Permanent");
        }
        if (_storyChanges.Count != 0) {
            RecheckStory(scene);
            _storyChanges.Clear();
        }
        foreach (var owner in _parkedReaders.ToArray()) {
            if (owner && owner.gameObject.name == "Bretta Bench" && !pd.brettaRescued) continue;
            _parkedReaders.Remove(owner);
            if (!owner || owner.gameObject.scene != scene) continue;
            owner.gameObject.SetActive(true);
            if (!owner.gameObject.activeInHierarchy) continue;
            foreach (var reader in owner.GetComponents<PlayMakerFSM>()) {
                if (!reader.Fsm.RestartOnEnable && reader.ActiveStateName != reader.Fsm.StartState) {
                    reader.SetState(reader.Fsm.StartState);
                }
            }
        }
        if (scene.name == CampaignCityVisit.Key.SceneName && CityArrival) {
            var npc = GameObject.Find("Zote Town");
            if (npc) npc.SetActive(false);
        }
        if (scene.name != "Fungus1_20_v02" || !pd.zoteDead || pd.zoteDeathPos != 1) return;

        foreach (var fsm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>()) {
            if (!fsm || fsm.gameObject.scene != scene) continue;
            var go = fsm.gameObject;
            if (fsm.FsmName == "Zote Buzzer Control" ||
                fsm.FsmName == "Conversation Control" && go.name.StartsWith("Zote Buzzer Convo", System.StringComparison.Ordinal)) {
                // These two forms are created after the fight. Neither has a
                // cold-load predicate of its own.
                go.SetActive(false);
            } else if (fsm.FsmName == "FSM" && fsm.FsmVariables.FindFsmString("playerData bool")?.Value == "zoteDead") {
                if (!go.activeSelf && go.name == "Zote Death") {
                    // Native chose Deactivate on load. Enabling runs its own
                    // location/visibility checks, including the native skull hitbox.
                    go.SetActive(true);
                } else if (fsm.isActiveAndEnabled && go.name == "Giant Buzzer") {
                    fsm.SetState(fsm.Fsm.StartState);
                }
            }
        }
    }

    internal static PlayMakerFSM ShowArchiveGuide() {
        var pd = PlayerData.instance;
        if (!pd.defeatedMegaJelly || pd.monomonDefeated ||
            global::GameManager.instance.sceneName != BossRoster.ArchiveRoom) return null;

        var guide = GameObject.Find("Quirrel");
        if (!guide) return null;
        var actor = PlayMakerFSM.FindFsmOnGameObject(guide, "Control");
        if (actor && actor.ActiveStateName == "Leap Ready") actor.SendEvent("TANK INSPECT");
        return actor;
    }

    // Like KeyDoors.Replay (HKMultiplayerMOD, MIT), keep the authored sound
    // and animation chain. Only the committed world change can start it.
    // The observer never takes hero control, closes a dialogue or writes Set.
    private static bool ShowArchiveOpening() {
        // If a local conversation was running when the partner finished,
        // its own MONOMON WAKE has already completed this performance.
        var entry = GameObject.Find("Dream Enter");
        if (entry && PlayMakerFSM.FindFsmOnGameObject(entry, "Appear").ActiveStateName == "Wake") return true;
        if (!entry) return false;
        var actor = ShowArchiveGuide();
        if (!actor) return false;
        var talk = PlayMakerFSM.FindFsmOnGameObject(actor.gameObject, "Conversation Control");
        var prompt = PlayMakerFSM.FindFsmOnGameObject(actor.gameObject, "npc_control");
        if (talk.ActiveStateName != "Idle" || prompt.ActiveStateName is not ("Idle" or "In Range")) return false;
        actor.StartCoroutine(ShowMask(actor, talk, prompt));
        return true;
    }

    private static System.Collections.IEnumerator ShowMask(PlayMakerFSM actor, PlayMakerFSM talk, PlayMakerFSM prompt) {
        while (actor && actor.ActiveStateName is "Leap Pause" or "Leap In" or "Leaped In Pause") yield return null;
        if (!actor || actor.ActiveStateName != "Talk Active" || talk.ActiveStateName != "Idle") yield break;

        var exit = talk.GetState("Finish").Transitions.First(t => t.ToState == "Set");
        prompt.SetState("Off");
        exit.ToState = "Idle";
        exit.ToFsmState = talk.GetState("Idle");
        try {
            talk.SetState("Hold Anim");
            while (talk && talk.isActiveAndEnabled && talk.ActiveStateName != "Idle") yield return null;
        } finally {
            if (talk) {
                exit.ToState = "Set";
                exit.ToFsmState = talk.GetState("Set");
            }
            if (prompt && prompt.ActiveStateName == "Off") prompt.SetState("Idle");
        }
    }

    // HKMultiplayerMOD FsmStateSync.IsViewMask (MIT). Only the camera
    // crossed the local fog trigger. Leave its stored Activated bit alone.
    private static System.Collections.IEnumerator ShowDoor(CameraLockArea area, Vector3 door) {
        var mask = GameObject.Find("Infected_Parent/Remasker");
        var fog = mask
            ? mask.GetComponentsInChildren<Renderer>().Where(r => !r.forceRenderingOff).ToArray()
            : System.Array.Empty<Renderer>();
        // Same local aperture as BossSpectator / PartnerDarkness (MIT).
        var hero = HeroController.instance;
        var vignette = hero.vignette.transform;
        var origin = vignette.localPosition;
        try {
            foreach (var renderer in fog) renderer.forceRenderingOff = true;
            var offset = (Vector2)(door - hero.transform.position);
            vignette.position += (Vector3)offset;
            while (area && area.isActiveAndEnabled) yield return null;
        } finally {
            if (vignette) vignette.localPosition = origin;
            foreach (var renderer in fog) {
                if (renderer) renderer.forceRenderingOff = false;
            }
        }
    }

    // Adapted from QuestNpcSync.Recheck and RestoreRemoved (MIT, Yesid Robayo).
    // Re-evaluate cold readers after a snapshot. Only a live edge can
    // start a witness sequence. Never replay a reward or eligibility check.
    private void RecheckStory(UnityEngine.SceneManagement.Scene scene) {
        RecheckGodhome(scene);
        var archive = scene.name == BossRoster.ArchiveRoom && _storyChanges.Contains("summonedMonomon") &&
            PlayerData.instance.summonedMonomon && !PlayerData.instance.monomonDefeated;
        var refreshTank = archive && !ShowArchiveOpening();
        // Flower Greet activates these two children after accepting the gift.
        // A witness keeps their own flower, conversation and awakening stage.
        if (scene.name == "GG_Waterways" && _storyChanges.Contains("givenGodseekerFlower")) {
            var awake = GameObject.Find("Godseeker Awake");
            var flower = awake ? awake.transform.Find("Flower") : null;
            if (flower && !flower.gameObject.activeSelf) {
                flower.gameObject.SetActive(true);
                awake.transform.Find("Flower Appear")?.gameObject.SetActive(true);
            }
        }
        // QuestNpcSync.RecheckToggles. Re-evaluate only the paired sleeper
        // and greeting roots on this edge. Never restart a conversation or
        // re-open the visit after TimePasses has retired the Defender.
        if (scene.name == DreamWake.Defender.Room && _storyChanges.Contains("dungDefenderAwoken")) {
            foreach (var root in scene.GetRootGameObjects()) {
                if (root.GetComponent<DeactivateIfPlayerdataTrue>()?.boolName == "dungDefenderAwoken")
                    root.SetActive(false);
                if (root.GetComponent<DeactivateIfPlayerdataFalse>()?.boolName == "dungDefenderAwoken")
                    root.SetActive(true);
            }
        }
        if (scene.name == "Town" && (_storyChanges.Contains("troupeInTown") || _storyChanges.Contains("nymmInTown"))) {
            foreach (var root in scene.GetRootGameObjects()) {
                var flag = root.GetComponent<DeactivateIfPlayerdataFalse>()?.boolName;
                if (flag is "troupeInTown" or "nymmInTown" && _storyChanges.Contains(flag))
                    root.SetActive(PlayerData.instance.GetBoolInternal(flag));
            }
        }
        // These two barriers run DeactivateIfPlayerdataTrue only on enable.
        // Match the opposite side only. The switch side animates its own gate.
        var blocker = scene.name switch {
            "Deepnest_26" when _storyChanges.Contains("deepnest26b_switch") => "Toll Gate",
            "Crossroads_33" when _storyChanges.Contains("shamanPillar") => "sliding_wall",
            _ => null
        };
        if (blocker != null && GameObject.Find(blocker) is { } gate && gate.scene == scene &&
            gate.GetComponent<DeactivateIfPlayerdataTrue>() is { } toggle &&
            _storyChanges.Contains(toggle.boolName) && PlayerData.instance.GetBoolInternal(toggle.boolName))
            gate.SetActive(false);

        var prince = scene.name == DreamWake.Prince.Room && _storyChanges.Contains("greyPrinceDefeats");
        foreach (var fsm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>()) {
            if (!fsm || fsm.gameObject.scene != scene || !fsm.enabled) continue;
            var go = fsm.gameObject;
            if (scene.name == "Ruins1_23" && _storyChanges.Contains("brokenMageWindow") &&
                go.name == "Quake Window Glass" && fsm.FsmName == "Control" && fsm.ActiveStateName == "Check") {
                // Preserve the native brokenMageWindowGlass second-stage test.
                Restart(fsm);
                continue;
            }
            // The first crossing only arms the floor. A live collapse must
            // run Break (debris, shake and collision), not the cold removal.
            if (fsm.FsmName == "Break" && fsm.ActiveStateName == "Detect" &&
                _storyChanges.Contains(nameof(PlayerData.deepnestBridgeCollapsed)) &&
                go.name == "Fungus Break Floor" && go.activeInHierarchy) {
                fsm.SetState("Break");
                continue;
            }
            // A remote slash can reach the web while the local Hero Range
            // test cancels it. The committed rescue still owns the fall.
            if (fsm.FsmName == "Cut Down" && fsm.ActiveStateName is "Idle" or "Cancel Frame" &&
                _storyChanges.Contains(nameof(PlayerData.zoteRescuedDeepnest)) &&
                go.name == "Zote Deepnest" && go.activeInHierarchy) {
                fsm.SetState("Cut");
                continue;
            }
            // The Prince's entrance, statue and candles share this native
            // Pause -> Check reader. Leave Award Orbs and Bretta's writer alone.
            if (prince && fsm.FsmName == "FSM" &&
                fsm.FsmVariables.FindFsmString("PD Int Name")?.Value == "greyPrinceDefeats") {
                if (!go.activeSelf) go.SetActive(true);
                else if (fsm.ActiveStateName == "Check") Restart(fsm);
                continue;
            }
            // All four Dirtmouth buildings have the same cold open/closed
            // reader. Restart only the one whose native key just changed.
            if (scene.name == "Town" && fsm.FsmName == "Check Opened" && fsm.ActiveStateName == "Closed" &&
                fsm.Fsm.GetState("Init").Actions.Any(a => a is PlayerDataBoolTest test && a.Enabled &&
                    _storyChanges.Contains(test.boolName.Value))) {
                Restart(fsm);
                continue;
            }
            // PartyAbilities.RoomFsms identifies this native reader. Begin at the
            // already committed opening, without lending the witness a Brand.
            if (_storyChanges.Contains("savedCloth") && scene.name == "Abyss_17" && go.name == "Cloth NPC Tramway") {
                // Inactive originals remain children of Cloth Enemies on a replica.
                // Continue from native SAFE. The companion destroy-on-load FSM
                // is only for a later visit, never restart it during this rescue.
                if (fsm.FsmName == "Emerge" && fsm.ActiveStateName is "Check" or "Submerged")
                    fsm.SetState("Get Children");
                continue;
            }
            // The shortcut checks the shared visit only on entry. Let its native
            // Check -> Destroy also retire the attached scenery in a loaded room.
            if (_storyChanges.Contains("whitePalaceSecretRoomVisited") && go.name == "Secret Entrance Blocker" &&
                fsm.FsmName == "FSM" && fsm.ActiveStateName == "Check") {
                Restart(fsm);
                continue;
            }
            // Each gate evaluates one or two orb prerequisites on entry.
            // Reuse that check if a Knight activates an orb while we wait here.
            if (fsm.FsmName == "Control" && fsm.ActiveStateName == "Idle" &&
                go.name.StartsWith("White Palace Gate", System.StringComparison.Ordinal) &&
                (_storyChanges.Contains(fsm.FsmVariables.FindFsmString("PD Bool")?.Value) ||
                 _storyChanges.Contains(fsm.FsmVariables.FindFsmString("PD Bool 2")?.Value))) {
                Restart(fsm);
                continue;
            }
            if (_storyChanges.Contains("abyssGateOpened") && scene.name == "Abyss_06_Core" &&
                go.name == "abyss_door" && fsm.FsmName == "Control" && fsm.ActiveStateName is "Check" or "Ready") {
                fsm.SetState("Open Pause");
                continue;
            }
            // The native cold reader requires BOTH the shared opening and a
            // personal equipped charm. Only an eligible live witness sees the break.
            if (_storyChanges.Contains("openedBlackEggPath") && scene.name == "Abyss_06_Core" &&
                PlayerData.instance.equippedCharm_36 && go.name == "Floor Opening Animation" &&
                fsm.FsmName == "Control" && fsm.ActiveStateName == "Detect") {
                fsm.SendEvent("ENTER");
                continue;
            }
            // The plinth tests the activator's native Lifeblood. Opening is shared,
            // but a Knight who already took the Core keeps both Got Charm states.
            if (_storyChanges.Contains("blueVineDoor") && scene.name == "Abyss_06_Core" &&
                fsm.FsmName == "Control" && !PlayerData.instance.gotCharm_9) {
                if (go.name == "Blue Plinth" && fsm.ActiveStateName is not ("Completed" or "Open Door"))
                    fsm.SetState("Completed");
                if (go.name == "Blue Door" && fsm.ActiveStateName == "Init") fsm.SetState("Open");
            }
            // Native tank readers, not the player's conversation or dream transition.
            // Re-enter Idle only on the observer who missed the live reveal.
            if (refreshTank) {
                if (fsm.FsmName == "Appear" && fsm.ActiveStateName == "Idle" &&
                    go.name is "Monomon" or "Dream Enter") Restart(fsm);
                if (fsm.FsmName == "FSM" && fsm.ActiveStateName == "Check" &&
                    go.name is "Soul Tendrils" or "Soul 1" or "Soul 2") Restart(fsm);
                if (go.name == "Shield" && fsm.FsmName == "FSM" && fsm.ActiveStateName == "Upped")
                    fsm.SendEvent("DOWN");
            }
            if (fsm.FsmName == "Activate Infected" && _storyChanges.Contains("crossroadsInfected") &&
                fsm.FsmVariables.FindFsmString("PD Bool Name")?.Value == "crossroadsInfected") {
                Restart(fsm);
                continue;
            }

            // The transition trigger is a separate root from divine_tent.
            // An already loaded door otherwise wins the same Up press as the return.
            if (scene.name == BossRoster.Tent) {
                if (_storyChanges.Contains("metGrimm") && fsm.FsmName == "Initial Scene" &&
                    fsm.ActiveStateName == "Meet Ready") fsm.SetState("Absent");
                if (_storyChanges.Contains("grimmChildLevel")) {
                    var level = PlayerData.instance.grimmChildLevel;
                    if (level == 2 && fsm.FsmName == "Initial Scene" && fsm.ActiveStateName == "1st Ready")
                        fsm.SetState("Absent");
                    // Reopen the NPC, not the battle. The native End 2 owns
                    // the Journal triplet and achievement, never a spectator cue.
                    if (level == 3 && go.name == "Defeated NPC" && fsm.FsmName == "Conversation Control" &&
                        fsm.ActiveStateName == "Inactive" && !PlayerData.instance.killedGrimm &&
                        !PlayerData.instance.destroyedNightmareLantern &&
                        SaveDataMapping.BattleCleared(SaveDataMapping.GrimmAudience))
                        fsm.SendEvent("GRIMM DEFEATED");
                    if (level == 3 && go.name == "Grimm Holder" && fsm.ActiveStateName == "Grimm Killed?")
                        fsm.SendEvent("CHEST APPEAR");
                }
            }
            if (scene.name == "Cliffs_06") {
                // A witness can arrive between strikes. Let the authored chain
                // handle light, sound and release. Never restart a live chain.
                if (go.activeInHierarchy && _storyChanges.Contains("nightmareLanternLit") &&
                    fsm.FsmName == "grimm_brazier" && fsm.ActiveStateName is "Idle" or "Level 1" &&
                    !PlayerData.instance.destroyedNightmareLantern)
                    fsm.SetState("Spark");
                if (_storyChanges.Contains("brummBrokeBrazier") && go.name == "Brumm Lantern NPV" &&
                    fsm.FsmName == "Conversation Control" && fsm.ActiveStateName == "Idle" &&
                    !PlayerData.instance.destroyedNightmareLantern)
                    fsm.SetState("Antic");
                if (_storyChanges.Contains("destroyedNightmareLantern") && go.activeInHierarchy) {
                    if (fsm.FsmName == "Lantern Destroy") fsm.SendEvent("LANTERN DESTROY");
                    // Preserve the listener's movement and personal achievements.
                    if (fsm.FsmName == "grimm_brazier" && fsm.ActiveStateName is "Activated" or "Idle C" or "Level 2")
                        go.SetActive(false);
                }
            }
            if (_storyChanges.Contains("destroyedNightmareLantern") &&
                (scene.name == "Town" && go.name == "room_divine" && fsm.FsmName == "Door Control" ||
                 scene.name == "Grimm_Divine" && go.name == "Divine NPC" && fsm.FsmName == "Conversation Control")) {
                go.SetActive(false);
                continue;
            }
            if (scene.name == "Town" && (
                _storyChanges.Contains("destroyedNightmareLantern") && go.name == "divine_tent" &&
                fsm.FsmName == "FSM" && fsm.ActiveStateName == "Check" ||
                fsm.FsmName == "Divine Charm Return" && fsm.ActiveStateName == "Inactive" &&
                (_storyChanges.Contains("destroyedNightmareLantern") ||
                 go.name == "Charm Notch" && _storyChanges.Contains("defeatedNightmareGrimm")))) {
                Restart(fsm);
                continue;
            }
            if (_storyChanges.Contains("grubsCollected") && scene.name == "Crossroads_38" &&
                fsm.FsmName == "King Control" && fsm.ActiveStateName is "Alone" or "All Given") {
                Restart(fsm);
                continue;
            }
            if (_storyChanges.Contains("gladeDoorOpened") && scene.name == "RestingGrounds_05" &&
                go.name == "grave_door" && fsm.FsmName == "deactivate" && fsm.ActiveStateName == "Check") {
                Restart(fsm);
                continue;
            }
            if (scene.name == "Room_temple") {
                if (go.name == "Final Boss Door" && fsm.FsmName == "Control" &&
                    fsm.ActiveStateName is "Idle" or "Ready") {
                    // HKMultiplayerMOD FsmStateSync.ZoneOnlyEncounters (MIT).
                    // A live opening reaches Ready only on a witness of this
                    // visit. Let the authored sequence drive the door and hero.
                    if (_storyChanges.Contains("openedBlackEggDoor") && fsm.ActiveStateName == "Ready") {
                        fsm.SendEvent("ENTER");
                        // The entrance is outside the lock's trigger. Use the
                        // same area without moving the Knight. End disables
                        // it, releasing the lock through CameraLockArea.
                        var area = go.GetComponentInChildren<CameraLockArea>();
                        if (area) {
                            global::GameManager.instance.cameraCtrl.LockToArea(area);
                            fsm.StartCoroutine(ShowDoor(area, go.transform.position));
                        }
                        continue;
                    }
                    // Idle disabled the entrance. Ready and Opened assume the
                    // authored active child and only change its collider.
                    if (PlayerData.instance.guardiansDefeated == 3)
                        go.transform.Find("door1")?.gameObject.SetActive(true);
                    Restart(fsm);
                }
                if (go.name == "Hornet Black Egg NPC" && fsm.FsmName == "Conversation Control" &&
                    fsm.ActiveStateName is "Absent" or "Inactive") {
                    go.SetActive(true);
                    Restart(fsm);
                }
            }
            if (fsm.FsmName is not ("FSM" or "destroy" or "Leave if not saved") ||
                fsm.FsmVariables.FindFsmString("playerData bool")?.Value is not { } field ||
                !_storyChanges.Contains(field)) continue;
            // Check -> DEACTIVATE hides the owner and clears ActiveStateName.
            // Let the native reader start again when its prerequisite arrives,
            // including the corpse and Journal prompts after infection.
            if (!go.activeSelf && PlayerData.instance.GetBoolInternal(field) &&
                fsm.Fsm.GetState("Check")?.Actions.Any(a => a is PlayerDataBoolTest test &&
                    a.Enabled && test.boolName.Value == field && test.isFalse?.Name == "DEACTIVATE") == true) {
                go.SetActive(true);
                continue;
            }
            // The other FSM on these visitors checks departure on re-entry.
            if (field is "tisoEncounteredTown" or "tisoEncounteredBench" or "tisoEncounteredLake" or "zoteRescuedDeepnest")
                continue;
            if (!go.activeSelf && fsm.ActiveStateName == "Deactivate") go.SetActive(true);
            Restart(fsm);
        }

        static void Restart(PlayMakerFSM fsm) {
            if (!fsm.gameObject.activeInHierarchy || fsm.Fsm == null) return;
            var inner = fsm.Fsm;
            HutongGames.PlayMaker.FsmExecutionStack.PushFsm(inner);
            try {
                inner.SetState(inner.StartState);
                inner.UpdateStateChanges();
            } finally {
                HutongGames.PlayMaker.FsmExecutionStack.PopFsm();
            }
        }
    }

    // HKMultiplayerMOD FsmStateSync.PrepareCopy (MIT, Yesid Robayo). A remote
    // nail is outside local Hero Range. Keep Shatter's FREE and debris actions.
    // OnProgressIncrement suppresses just the duplicated PlayerData increment.
    internal static void FreeGrub(PlayMakerFSM fsm) {
        if (!fsm || fsm.FsmName != "Bottle Control" || fsm.FsmVariables.GetFsmBool("Activated").Value) return;
        if (fsm.ActiveStateName != "Idle") {
            RestoreSharedActivation(fsm);
            return;
        }
        var heroRange = fsm.FsmVariables.FindFsmBool("Hero Range");
        if (heroRange != null) heroRange.Value = true;
        fsm.SendEvent("NAIL HIT");
    }

    // Adapted from HKMultiplayerMOD SceneObjectSync.FindActivatedState / Activate (MIT).
    // Use the authored cold-load branch, which updates linked objects without replaying the nail hit.
    public static void RestoreSharedActivation(PlayMakerFSM fsm) {
        if (!fsm || fsm.Fsm.ActiveState is not { } active) {
            return;
        }

        var activated = fsm.FsmVariables.FindFsmBool("Activated");
        if (activated.Value) {
            return;
        }

        // A live crusher switch must send OPEN. ACTIVATE is the cold-load
        // animation snap and can leave its mid-stroke damage trigger enabled.
        // The composite mining floors use two native broadcasts to break the planks
        // and their child colliders. The startup Activated branch only removes the root.
        if (fsm.FsmName == "Detect Quake") {
            if (active.Name == "Hit Pause") return;
            if (active.Name is "Detect" or "Check Quake") {
                fsm.SetState("Quake Hit");
                return;
            }
        }

        // As in FsmStateSync.PrepareCopy (MIT), the remote hitter
        // satisfied Hero Range. Reuse the native terminal path, including
        // the opposite room's world flag. Don't fake three more nail hits.
        if (fsm.FsmName == "break_floor" && SaveDataMapping.IsOneWayWall(fsm.name) &&
            active.Name is "Idle" or "Hit 1" or "Hit 2") {
            fsm.SetState("PlayerData");
            return;
        }

        // FsmStateSync.IsBreakableTemplate (MIT). Replay the native finish
        // once, including the uncover broadcast and removal of the solid wall.
        if (fsm.FsmName == "breakable_wall_v2" && SaveDataMapping.IsBreakableWall(fsm.name)) {
            if (active.Name is "Pause Frame" or "PD Bool?" or "Break" or "Destroy" or "Activated") return;
            if (active.Name is "Idle" or "Check If Nail" or "Check Direction" or "Hit" ||
                active.Name.StartsWith("Hit ", System.StringComparison.Ordinal) ||
                active.Name.StartsWith("Return ", System.StringComparison.Ordinal)) {
                fsm.SetState("Pause Frame");
                return;
            }
        }

        if (active.Name == "Idle" && fsm.FsmName == "Switch Control" &&
            SaveDataMapping.IsMechanicalLever(fsm.name)) {
            fsm.SetState("Hit");
            return;
        }
        activated.Value = true;
        if (active.Transitions.Length == 0) {
            return;
        }

        var destination = FindActivatedState(fsm);
        if (destination != null && active.Name != destination) {
            fsm.SetState(destination);
        }
    }

    internal static string FindActivatedState(PlayMakerFSM fsm) {
        string fallback = null;
        foreach (var state in fsm.FsmStates) {
            foreach (var action in state.Actions) {
                if (action is not BoolTest test || test.boolVariable?.Name != "Activated" || test.isTrue == null) {
                    continue;
                }

                foreach (var transition in state.Transitions) {
                    if (transition.FsmEvent == test.isTrue && !string.IsNullOrEmpty(transition.ToState)) {
                        if (state.Name == fsm.Fsm.StartState) {
                            return transition.ToState;
                        }

                        fallback ??= transition.ToState;
                    }
                }
            }
        }

        return fallback;
    }

    // The live M13 change arrives during Glow, before Flowers. Use only the
    // grave's authored effects. Replaying its conversation would take control,
    // animate this Knight, and write the two quest flags a second time.
    private static IEnumerator ShowGrave(PlayMakerFSM grave) {
        void Show<T>(string state) where T : HutongGames.PlayMaker.FsmStateAction {
            if (grave.GetFirstAction<T>(state) is { Enabled: true } cue)
                EntityFsmActions.ApplyNetworkDataFromAction(null, cue);
        }

        float Hold(string state) => grave.GetFirstAction<Wait>(state).time.Value;

        Show<ActivateGameObject>("Glow");
        yield return new WaitForSeconds(Hold("Glow"));
        Show<ActivateAllChildren>("Flowers");
        yield return new WaitForSeconds(Hold("Flowers"));

        Show<PlayParticleEmitter>("Ghost Appear");
        Show<SendEventByName>("Ghost Appear");
        // The next wait begins when the carrier's Collect animation completes.
        // Read the clip length without installing a callback on the witness.
        var play = grave.GetFirstAction<Tk2dPlayAnimationWithEvents>("Ghost Appear");
        var clip = HeroController.instance.GetComponent<tk2dSpriteAnimator>().GetClipByName(play.clipName.Value);
        yield return new WaitForSeconds(Hold("Look Up") + (clip == null ? 0f : clip.frames.Length / clip.fps));

        Show<Tk2dPlayAnimation>("Bow");
        yield return new WaitForSeconds(Hold("Bow"));
        Show<SendEventByName>("Ghost Down");
        Show<StopParticleEmitter>("Ghost Down");
    }

    /// <summary>
    /// Apply a change in player data from a save update for the given name immediately. This checks whether
    /// the local player is in a scene where the changes in player data have an effect on the environment.
    /// For example, a breakable wall that also opens up in another scene or a stag station being bought.
    /// </summary>
    /// <param name="name">The name of the PlayerData entry.</param>
    /// <param name="live">False for bootstraps and restored state.</param>
    public void ApplyPlayerDataSaveChange(string name, bool live) {
        Logger.Debug($"ApplyPlayerData for name: {name}");

        // If we receive the dash from a save update, we need to also set the 'canDash' boolean to ensure that
        // the input for dashing is accepted
        if (name == "hasDash") {
            PlayerData.instance.SetBool("canDash", true);
            return;
        }
        
        var currentScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;

        if (currentScene == "Waterways_07" && name == nameof(PlayerData.waterwaysAcidDrained) &&
            PlayerData.instance.waterwaysAcidDrained) {
            // This native reader only checks on entry. Replay its own decision
            // for an already loaded room, including the paired collision swap.
            var tank = GameObject.Find("acid water tank")?.LocateMyFSM("FSM");
            if (tank && tank.ActiveStateName == "Check") tank.SetState("Pause");
            return;
        }
        if (currentScene == "Crossroads_01" && name == "menderSignBroken") {
            var sign = GameObject.Find("Crossroads Sign Post");
            if (!sign || sign.LocateMyFSM("FSM") is not { ActiveStateName: "Idle" } hit) return;
            if (PlayerData.instance.menderSignBroken) hit.SendEvent("BREAK");
            // On simultaneous entry the former visit's flag can precede
            // Chance. Undo the native Permanent display and its SetCollider.
            else if (PlayerData.instance.menderState < 2 &&
                     sign.LocateMyFSM("Crossroads Sign Control") is { ActiveStateName: "Permanent" } reader) {
                reader.SetState("Mended");
                sign.GetComponent<Collider2D>().enabled = true;
            }
            return;
        }
        if (currentScene == "Crossroads_10" && name is "falseKnightWallBroken" or "falseKnightWallRepaired") {
            var wall = GameObject.Find("Fk Break Wall")?.LocateMyFSM("Control");
            var pd = PlayerData.instance;
            var expected = pd.falseKnightWallRepaired || pd.shamanPillar ? "Repaired" : pd.falseKnightWallBroken ? "Broken" : null;
            if (wall != null && expected != null && wall.ActiveStateName != expected) {
                var previous = wall.ActiveStateName;
                wall.SetState("Check State");
                // Both native load branches disable Initial. On a live peer a
                // different representation may already have been selected.
                if (wall.ActiveStateName == expected && previous is "Repaired" or "Breakable" or "Broken") {
                    wall.transform.Find(previous).gameObject.SetActive(false);
                }
            }
            return;
        }
        
        if (name == "crossroadsMawlekWall" && currentScene == "Crossroads_33") {
            GameObject breakWall = null;
            PlayMakerFSM breakWallFsm = null;
            PlayMakerFSM fullWallFsm = null;

            var found = 0;
            
            var fsms = Object.FindObjectsOfType<PlayMakerFSM>(true);
            foreach (var fsm in fsms) {
                if (fsm.Fsm.Name.Equals("playerdata_activation")) {
                    if (fsm.name.Equals("break_wall_left")) {
                        breakWall = fsm.gameObject;
                        breakWallFsm = fsm;

                        found++;
                        if (found == 2) {
                            break;
                        }
                    } else if (fsm.name.Equals("full_wall_left")) {
                        fullWallFsm = fsm;

                        found++;
                        if (found == 2) {
                            break;
                        }
                    }
                }
            }

            if (found < 2) {
                Logger.Error("Could not find breakable wall objects for 'crossroadsMawlekWall' player data change");
                return;
            }

            // Activate the breakWall object and set variable and state in the FSM
            breakWall!.SetActive(true);
            breakWallFsm.FsmVariables.GetFsmBool("Activate").Value = true;
            breakWallFsm.SetState("Check Activation");
            
            // Disable the full wall
            fullWallFsm!.SetState("Check Activation");
            return;
        }

        if (NailEconomy.Station(currentScene)?.Opened == name) {
            var go = GameObject.Find("Station Bell");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("Stag Bell");
            // A native payment (including the second concurrent confirmation)
            // is already playing this sequence. Only wake a waiting station.
            if (fsm == null || fsm.ActiveStateName is "Yes" or "Pause Before Box Drop" or "Box Disappear Anim" or
                "Open Grate" or "Bell Up Pause" or "Bell Up" or "Opened") {
                return;
            }

            // Add additional actions from different states to ensure the player gets control back if they are already
            // in the FSM flow
            if (IsInTollMachineDialogue(fsm.Fsm.ActiveStateName)) {
                var action1 = fsm.GetFirstAction<CallMethodProper>("Yes");
                fsm.InsertAction("Box Disappear Anim", action1, 0);
                var action2 = fsm.GetFirstAction<Tk2dPlayAnimationWithEvents>("Yes");
                action2.animationCompleteEvent = null;
                fsm.InsertAction("Box Disappear Anim", action2, 0);
                var action3 = fsm.GetFirstAction<SendEventByName>("Yes");
                fsm.InsertAction("Box Disappear Anim", action3, 0);
                var action4 = fsm.GetFirstAction<CallMethodProper>("Pause Before Box Drop");
                fsm.InsertAction("Box Disappear Anim", action4, 0);
                var action5 = fsm.GetFirstAction<SetPlayerDataBool>("Pause Before Box Drop");
                fsm.InsertAction("Box Disappear Anim", action5, 0);
                var action6 = fsm.GetAction<CallMethodProper>("Pause Before Box Drop", 2);
                fsm.InsertAction("Box Disappear Anim", action6, 0);

                HideDialogueBox();
            }

            fsm.SetState("Box Disappear Anim");
            return;
        }

        if (NailEconomy.BenchIn(currentScene)?.Opened == name) {
            var go = GameObject.Find(NailEconomy.BenchMachine);
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM(NailEconomy.BenchMachine);
            if (fsm == null) {
                return;
            }

            // Add additional actions from different states to ensure the player gets control back if they are already
            // in the FSM flow
            if (IsInTollMachineDialogue(fsm.Fsm.ActiveStateName)) {
                var action1 = fsm.GetFirstAction<Tk2dPlayAnimationWithEvents>("Yes");
                action1.animationCompleteEvent = null;
                fsm.InsertAction("Box Down", action1, 0);
                var action2 = fsm.GetFirstAction<SendEventByName>("Yes");
                fsm.InsertAction("Box Down", action2, 0);
                var action3 = fsm.GetFirstAction<CallMethodProper>("Pause Before Box Drop");
                fsm.InsertAction("Box Down", action3, 0);
                var action4 = fsm.GetFirstAction<SetPlayerDataBool>("Pause Before Box Drop");
                fsm.InsertAction("Box Down", action4, 0);
                var action5 = fsm.GetAction<CallMethodProper>("Pause Before Box Drop", 3);
                fsm.InsertAction("Box Down", action5, 0);

                HideDialogueBox();
            }

            fsm.SetState("Box Down");
            return;
        }

        if (name == "openedRestingGrounds02" && currentScene == "RestingGrounds_02") {
            var go = GameObject.Find("Bottom Gate Collider");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("FSM");
            if (fsm == null) {
                return;
            }

            fsm.SetState("Destroy");
            return;
        }

        if (name == "waterwaysGate" && currentScene == "Fungus2_23") {
            var go = GameObject.Find("Waterways Gate");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("Gate Control");
            if (fsm == null) {
                return;
            }

            fsm.SetState("Destroy");
            return;
        }

        if (name == "deepnestWall") {
            GameObject go = null;
            if (currentScene == "Deepnest_01") {
                go = GameObject.Find("Breakable Wall");
            } else if (currentScene == "Fungus2_20") {
                go = GameObject.Find("Breakable Wall Waterways");
            }

            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("breakable_wall_v2");
            if (fsm == null) {
                return;
            }

            RestoreSharedActivation(fsm);
            return;
        }

        // The exit-side Check runs only once at startup. Its Destroy
        // branch removes the authored blocker and reveals any linked exit.
        var opposite = (currentScene, name) switch {
            ("Abyss_01", "dungDefenderWallBroken") => "dung_defender_wall",
            ("Ruins2_10b", "bathHouseWall") => "elev_break wall",
            ("Fungus3_02", "oneWayArchive") => "One Way Wall Exit",
            ("Ruins2_10", "restingGroundsCryptWall") => "wall_unbroken",
            ("Deepnest_East_03", "outskirtsWall") => "deep_east_break_wall",
            _ => null
        };
        if (opposite != null && PlayerData.instance.GetBoolInternal(name)) {
            var exit = GameObject.Find(opposite)?.LocateMyFSM("FSM");
            if (exit && exit.ActiveStateName == "Check") exit.SetState("Destroy");
            // Both versions of this passage also hide a separate walkable
            // ledge on first load. The gate's Destroy only hides the blocker.
            if (name is "dungDefenderWallBroken" or "bathHouseWall")
                UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                    .FirstOrDefault(go => go.name == "dung_defender_wall_broken")?.SetActive(true);
            return;
        }

        if (name == "openedGardensStagStation" && currentScene == "Fungus3_13") {
            var go = GameObject.Find("royal_garden_slide_door");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("FSM");
            if (fsm == null) {
                return;
            }

            fsm.SetState("Destroy");
            return;
        }

        if (name == "openedCityGate" && currentScene == "Fungus2_21") {
            var go = GameObject.Find("City Gate Control");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("Conversation Control");
            if (fsm == null) {
                return;
            }
            
            string[] inDialogueStateNames = [
                "Hero Anim", "Key?", "Box Up YN", "Send Text", "Box Up", "No Key"
            ];
            if (inDialogueStateNames.Contains(fsm.Fsm.ActiveStateName)) {
                var action1 = fsm.GetFirstAction<SendEventByName>("Yes");
                fsm.InsertAction("Activate", action1, 0);
                
                HideDialogueBox();
            }
            
            fsm.RemoveFirstAction<SetPlayerDataBool>("Activate");
            fsm.RemoveFirstAction<SetPlayerDataBool>("Activate");

            fsm.SetState("Activate");
            return;
        }

        if (name == "openedWaterwaysManhole" && currentScene == "Ruins1_05b") {
            var go = GameObject.Find("Waterways Machine");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("Conversation Control");
            if (fsm == null) {
                return;
            }

            string[] inDialogueStateNames = [
                "Hero Anim", "Key?", "Box Up YN", "Send Text", "Box Up", "No Key"
            ];
            if (inDialogueStateNames.Contains(fsm.Fsm.ActiveStateName)) {
                var action1 = fsm.GetFirstAction<SendEventByName>("Yes");
                fsm.InsertAction("Activate", action1, 0);
                
                HideDialogueBox();
            }

            fsm.RemoveFirstAction<SetPlayerDataInt>("Activate");
            fsm.RemoveFirstAction<SetPlayerDataBool>("Activate");
            fsm.RemoveFirstAction<SetPlayerDataBool>("Activate");
            
            fsm.SetState("Activate");
            return;
        }

        if (name == "xunFlowerGiven" && currentScene == "Fungus3_49") {
            if (!PlayerData.instance.xunFlowerGiven) return;
            var grave = GameObject.Find("Mantis Grave/Inspect Region")?.LocateMyFSM("Conversation Control");
            if (live && grave && grave.isActiveAndEnabled) {
                // Concurrent carriers already have their own performance.
                if (grave.ActiveStateName == "Idle") {
                    grave.StartCoroutine(ShowGrave(grave));
                    return;
                }
                if (grave.ActiveStateName is "Kneel" or "Glow" or "Flowers") return;
            }
            // Loading the committed result never replays a delivery.
            foreach (var reader in Resources.FindObjectsOfTypeAll<PlayMakerFSM>()) {
                if (reader && reader.gameObject.scene.name == currentScene && reader.name == "flower_white stay" &&
                    reader.FsmName == "FSM") reader.gameObject.SetActive(true);
            }
            return;
        }

        if (name == "openedMageDoor_v2" && currentScene == "Ruins1_31") {
            var go = GameObject.Find("Mage Door");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("Conversation Control");
            if (fsm == null) {
                return;
            }
            
            string[] inDialogueStateNames = [
                "Hero Anim", "Check Key", "Box Up YN", "Send Text", "Box Up", "No Key"
            ];
            if (inDialogueStateNames.Contains(fsm.Fsm.ActiveStateName)) {
                HideDialogueBox();
            } else {
                fsm.RemoveFirstAction<Tk2dPlayAnimationWithEvents>("Yes");
            }
            
            fsm.RemoveFirstAction<SetPlayerDataBool>("Yes");

            fsm.SetState("Yes");
            return;
        }

        if (name == NailEconomy.CityLift.Opened && currentScene == NailEconomy.CityLift.Scene) {
            var machine = GameObject.Find(NailEconomy.LiftMachine);
            var fsm = machine ? machine.LocateMyFSM("Toll Machine") : null;
            if (!fsm || fsm.ActiveStateName is "Yes" or "Face Hero" or "Send Message" or
                "Pause Before Box Drop" or "Box Disappear Anim" or "Toll Gate Opened") return;

            if (IsInTollMachineDialogue(fsm.ActiveStateName)) {
                HideDialogueBox();
                fsm.GetFirstAction<SendEventByName>("Yes").OnEnter();
            }

            // HKMultiplayerMOD QuestNpcSync.CallPaidLift (MIT). Use the original local
            // TOLL LIFT PAY target. Do not replay a second purchase on the recipient.
            fsm.GetFirstAction<SendEventByName>("Send Message").OnEnter();
            fsm.SetState("Box Disappear Anim");
            return;
        }

        if (name == "nightmareLanternAppeared" && currentScene == "Cliffs_06") {
            var go = GameObject.Find("Sycophant Dream");
            var fsm = go ? go.LocateMyFSM("Activate Lantern") : null;
            if (fsm && fsm.ActiveStateName == "Idle") fsm.SetState("Impact");
        }
    }

    /// <summary>
    /// Apply a change in persistent values from a save update for the given name immediately. This checks whether
    /// the local player is in a scene where the changes in player data have an effect on the environment.
    /// For example, a breakable wall that also opens up in another scene or a stag station being bought.
    /// </summary>
    /// <param name="itemKey">The persistent item key containing the ID and scene name of the changed object.</param>
    public void ApplyPersistentValueSaveChange(PersistentItemKey itemKey) {
        Logger.Debug($"ApplyPersistent for item data: {itemKey}");

        var currentScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        
        if (currentScene == itemKey.SceneName && NailEconomy.IsTerminal(currentScene, itemKey.Id)) {
            var machine = GameObject.Find(itemKey.Id);
            var fsm = machine ? machine.LocateMyFSM("Toll Machine") : null;
            if (!fsm || fsm.ActiveStateName is "Activated" or "Yes" or "Pause Before Box Drop" or
                "Box Disappear Anim" or "Open Auto" or "Open Gates" or "Toll Gate Opened") return;

            // The other terminal can be in its own prompt. Release just this
            // machine's question with the native cancellation and movement
            // actions. Never run Yes again on the payer's acknowledgement.
            if (IsInTollMachineDialogue(fsm.ActiveStateName)) {
                if (fsm.ActiveStateName is "Send Text" or "Box Up") {
                    HideDialogueBox();
                    fsm.GetFirstAction<SendEventByName>("No").OnEnter();
                }
                foreach (var action in fsm.GetState("Regain Control").Actions)
                    if (action.Enabled) action.OnEnter();
            }

            fsm.SetState("Box Disappear Anim");
            return;
        }

        if (itemKey.Id == "Collapser Tute 01" && itemKey.SceneName == "Tutorial_01" && currentScene == "Tutorial_01") {
            var go = GameObject.Find("Collapser Tute 01");
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("collapse tute");
            fsm.RemoveFirstAction<SendMessage>("Force Hard Landing");
            fsm.SetState("Crumble");
            return;
        }

        if (itemKey.Id.StartsWith("Collapser Small") && itemKey.SceneName == currentScene) {
            var go = GameObject.Find(itemKey.Id);
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("collapse small");
            if (fsm == null) {
                return;
            }

            fsm.SetState("Split");
            return;
        }

        if (itemKey.Id.StartsWith("Quake Floor") && itemKey.SceneName == currentScene) {
            var go = GameObject.Find(itemKey.Id);
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("quake_floor");
            if (fsm == null) {
                return;
            }

            fsm.SetState("Audio");
        }

        if (itemKey.Id == "Bone Gate" && itemKey.SceneName == currentScene) {
            var go = GameObject.Find(itemKey.Id);
            if (go == null) {
                return;
            }

            var fsm = go.LocateMyFSM("Bone Gate");
            if (fsm == null) {
                return;
            }

            fsm.SetState("Open Audio");
        }
    }

    /// <summary>
    /// Whether the local player is currently in a toll machine dialogue prompt that has claimed control of the
    /// character.
    /// </summary>
    /// <param name="currentStateName">The name of the current state of the dialogue FSM.</param>
    /// <returns>true if the player is in dialogue, false otherwise.</returns>
    private bool IsInTollMachineDialogue(string currentStateName) {
        string[] outOfDialogueStateNames = [
            "Out Of Range", "In Range", "Can Inspect?", "Cancel Frame", "Pause", "Activated?", "Paid?", "Get Price", "Init", 
            "Regain Control"
        ];

        return !outOfDialogueStateNames.Contains(currentStateName);
    }

    /// <summary>
    /// Hide the currently active dialogue box by setting the state of the 'Dialogue Page Control' FSM of the 'Text YN'
    /// game object. Needs to be amended if this method should also hide dialogue boxes of other dialogue types.
    /// </summary>
    private void HideDialogueBox() {
        var gc = GameCameras.instance;
        if (gc == null) {
            Logger.Warn("Could not find GameCameras instance");
            return;
        }

        var hudCamera = gc.hudCamera;
        if (hudCamera == null) {
            Logger.Warn("Could not find hudCamera");
            return;
        }

        var dialogManager = hudCamera.gameObject.FindGameObjectInChildren("DialogueManager");
        if (dialogManager == null) {
            Logger.Warn("Could not find dialogueManager");
            return;
        }

        void HideDialogueObject(string objectName, string heroDmgState) {
            var obj = dialogManager.FindGameObjectInChildren(objectName);
            if (obj != null) {
                var dialogueBox = obj.GetComponent<DialogueBox>();
                if (dialogueBox == null) {
                    Logger.Warn($"Could not find {objectName} DialogueBox");
                    return;
                }

                var hidden = ReflectionHelper.GetField<DialogueBox, bool>(dialogueBox, "hidden");
                if (hidden) {
                    return;
                }
            
                var pageControlFsm = obj.LocateMyFSM("Dialogue Page Control");
                if (pageControlFsm == null) {
                    Logger.Warn($"Could not find {objectName} DialoguePageControl FSM");
                    return;
                }
                pageControlFsm.SetState(heroDmgState);
            }
        }
        
        HideDialogueObject("Text YN", "Hero Damaged");
        HideDialogueObject("Text", "Pause");
    }
}
