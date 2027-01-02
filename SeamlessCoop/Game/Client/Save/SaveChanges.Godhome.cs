using System;
using System.Linq;
using Modding;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Hkmp.Game.Client.Save;

internal partial class SaveChanges {
    // A non-participant can already be standing by a door when another
    // party finishes. Refresh only its native readers on the committed edge,
    // after the existing presentation queue releases control.
    private void RecheckGodhome(Scene scene) {
        var access = _storyChanges.Any(Server.Save.ServerSaveData.IsCampaignStatue);
        if (scene.name == "GG_Workshop" &&
            (access || SaveDataMapping.Instance.BossStatueCompletionVariables.Any(_storyChanges.Contains))) {
            foreach (var statue in UnityEngine.Object.FindObjectsByType<BossStatue>(FindObjectsSortMode.None)) {
                if (statue.gameObject.scene != scene || statue.hasNoTiers) continue;
                // Refresh just the enabled sets. Invoking BossStatue.Start a
                // second time would subscribe a second light trigger.
                if (statue.bossScene && _storyChanges.Contains(statue.bossScene.name) && statue.StatueState.isUnlocked) {
                    foreach (var obj in statue.disableIfLocked) if (obj) obj.SetActive(true);
                    foreach (var obj in statue.enableIfLocked) if (obj) obj.SetActive(false);
                    if (statue.statueDisplay && !statue.UsingDreamVersion) statue.statueDisplay.SetActive(true);
                }
                if (statue.dreamBossScene && _storyChanges.Contains(statue.dreamBossScene.name) &&
                    statue.DreamStatueState.isUnlocked)
                    statue.GetComponentInChildren<IBossStatueToggle>()?.SetState(true);
                if (_storyChanges.Contains(statue.statueStatePD)) {
                    var plaque = statue.HasDreamVersion ? statue.altPlaqueL : statue.regularPlaque;
                    if (plaque) plaque.SetDisplay(BossStatueTrophyPlaque.GetDisplayType(statue.StatueState));
                }
                if (statue.HasDreamVersion && _storyChanges.Contains(statue.dreamStatueStatePD) && statue.altPlaqueR)
                    statue.altPlaqueR.SetDisplay(BossStatueTrophyPlaque.GetDisplayType(statue.DreamStatueState));
            }
        }
        var doors = SaveDataMapping.Instance.BossSequenceDoorCompletionVariables;
        var progress = doors.Any(_storyChanges.Contains);
        var blue = _storyChanges.Contains(nameof(PlayerData.blueRoomActivated));
        if (!progress && !access && !Array.Exists(SaveDataMapping.GodhomeUnlocks, _storyChanges.Contains)) return;
        var pd = PlayerData.instance;
        if (progress || access) {
            foreach (var icon in UnityEngine.Object.FindObjectsByType<GodfinderGateIconManager>(FindObjectsSortMode.None))
                if (icon.isActiveAndEnabled) ReflectionHelper.CallMethod(icon, "OnEnable");
        }
        if (scene.name is not ("GG_Atrium" or "GG_Atrium_Roof" or "GG_Blue_Room" or "GG_Spa")) return;
        foreach (var root in scene.GetRootGameObjects()) {
            if (progress)
                foreach (var display in root.GetComponentsInChildren<BossSequenceBindingsDisplay>())
                    ReflectionHelper.CallMethod(display, "Start");
            if (blue) {
                foreach (var toggle in root.GetComponentsInChildren<DeactivateIfPlayerdataFalse>(true))
                    if (toggle.boolName == nameof(PlayerData.blueRoomActivated)) toggle.gameObject.SetActive(true);
                foreach (var toggle in root.GetComponentsInChildren<DeactivateIfPlayerdataTrue>(true)) {
                    if (toggle.boolName != nameof(PlayerData.blueRoomActivated)) continue;
                    var reactor = toggle.gameObject.LocateMyFSM("Dream React");
                    if (!reactor || reactor.ActiveStateName == "Idle") toggle.gameObject.SetActive(false);
                }
            }
            if (scene.name == "GG_Spa" && progress && pd.blueRoomActivated) {
                // The native 8/12/16 checks set the amount on this cocoon.
                // Never reactivate a spent source or spawn another drop.
                foreach (var cocoon in root.GetComponentsInChildren<HealthCocoon>()) {
                    if (ReflectionHelper.GetField<HealthCocoon, bool>(cocoon, "activated")) continue;
                    var reader = cocoon.GetComponentsInParent<PlayMakerFSM>()
                        .FirstOrDefault(fsm => fsm.gameObject.name == "blue stuff" && fsm.FsmName == "FSM");
                    if (reader && reader.ActiveStateName is "Set Amount" or "Inert") reader.SetState("Get Bindings");
                }
            }
            if (progress && scene.name == "GG_Atrium_Roof" && root.name == "Land of Storms Doors" &&
                !pd.killedGodseekerMask) {
                // Deactivate disables its own object, including the transition.
                // Find it through the parent and let OnEnable run the native checks.
                var secret = root.transform.Find("GG_secret_door");
                BossSequenceBindingsDisplay.CountBindings(out var total, out var completed);
                if (secret && !secret.gameObject.activeSelf && completed == total)
                    secret.gameObject.SetActive(true);
            }
            if (scene.name is not ("GG_Atrium" or "GG_Atrium_Roof")) continue;
            if (progress || access && scene.name == "GG_Atrium") {
                foreach (var door in root.GetComponentsInChildren<BossSequenceDoor>()) {
                    if (!_storyChanges.Contains(door.playerDataString) &&
                        (!access || scene.name != "GG_Atrium" || door.CurrentCompletion.unlocked ||
                         door.CurrentCompletion.canUnlock || !door.bossSequence || !door.bossSequence.IsUnlocked())) continue;
                    if (pd.GetVariableInternal<BossSequenceDoor.Completion>(door.playerDataString).unlocked)
                        ReflectionHelper.SetField(door, "doUnlockSequence", false);
                    ReflectionHelper.CallMethod(door, "Start");
                }
            }
            if (scene.name == "GG_Atrium") {
                if (progress || _storyChanges.Contains(nameof(PlayerData.blueRoomDoorUnlocked)))
                    foreach (var blueDoor in root.GetComponentsInChildren<BossSequenceBindingsDoor>())
                        ReflectionHelper.CallMethod(blueDoor, "Start");
                if (_storyChanges.Contains(nameof(PlayerData.bossDoorCageUnlocked)))
                    foreach (var cage in root.GetComponentsInChildren<BossDoorCage>()) cage.gameObject.SetActive(false);
            }
        }
        if (scene.name == "GG_Atrium") {
            // The roof reads cached CurrentCompletion, so run it after all doors.
            foreach (var roof in UnityEngine.Object.FindObjectsByType<BossDoorTargetLock>(FindObjectsSortMode.None)) {
                if (roof.gameObject.scene != scene) continue;
                if (_storyChanges.Contains(nameof(PlayerData.finalBossDoorUnlocked)) ||
                    progress && !pd.finalBossDoorUnlocked && roof.targets.Any(t =>
                        t.indicator && t.door && t.indicator.activeSelf != t.door.CurrentCompletion.completed))
                    ReflectionHelper.CallMethod(roof, "Start");
            }
        }
    }
}
