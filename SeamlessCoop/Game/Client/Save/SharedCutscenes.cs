// Adapted from Yesid Robayo's HKMultiplayerMOD SharedCutscenes and DreamSync
// (MIT, see THIRD_PARTY.md). No shared skip votes or cross-room pulls.
using System;
using System.Collections.Generic;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using UnityEngine;
using NativeGameManager = global::GameManager;
using BeginSceneTransitionAction = HutongGames.PlayMaker.Actions.BeginSceneTransition;

namespace Hkmp.Game.Client.Save;

internal sealed class SharedCutscenes {
    private static readonly HashSet<string> SharedScenes = [
        "Cinematic_Ending_A", "Cinematic_Ending_B", "Cinematic_Ending_C",
        "Cinematic_Ending_D", "Cinematic_Ending_E",
        "End_Credits", "Cinematic_MrMushroom", "End_Game_Completion", "PermaDeath_Unlock"
    ];

    private readonly NetClient _net;
    private ulong _login;
    private readonly Entity.BossSpectator _boss;
    private bool _enteredEnding;
    private bool _following;
    private bool _watching;
    private bool _returning;
    private byte[] _pending;
    private NativeGameManager.SceneLoadInfo _entrance;

    internal SharedCutscenes(NetClient net, Entity.BossSpectator boss) {
        _net = net;
        _boss = boss;
    }

    internal bool Enabled => _login != 0;

    internal void Connect(ulong login) {
        if (login == 0) return;
        _login = login;
        On.GameManager.ChangeToScene += ChangeToScene;
        On.GameManager.BeginSceneTransition += BeginSceneTransition;
        On.CutsceneHelper.DoSceneLoad += AfterCutscene;
        On.JournalList.BuildEnemyList += BuildJournal;
    }

    internal void Disconnect() {
        if (_login == 0) return;
        On.GameManager.ChangeToScene -= ChangeToScene;
        On.GameManager.BeginSceneTransition -= BeginSceneTransition;
        On.CutsceneHelper.DoSceneLoad -= AfterCutscene;
        On.JournalList.BuildEnemyList -= BuildJournal;
        _returning = false;
        _login = 0;
        _watching = false;
        ClearScene();
    }

    internal void ClearScene(string scene = null) {
        _dreamControl = null;
        _cue = Finale.Guardian(scene, Finale.DreamEnter) != null ? Finale.DreamEnter : Finale.DreamWound;
        _seal = Finale.Guardian(scene, _cue);
        _sentCue = _receivedCue = false;
        _searchAt = 0;
        _enteredEnding = false;
        _entrance = null;
        _pending = null;
        _following = false;
        if (_watching && !SharedScenes.Contains(SceneUtil.GetCurrentSceneName())) _watching = false;
    }

    private void ChangeToScene(On.GameManager.orig_ChangeToScene orig, NativeGameManager gm,
        string scene, string gate, float delay) {
        // The native Dream Return FSM on each participant chooses D or E from
        // the Godseeker flower. No invitation or scene pull for this path.
        if (scene is "Cinematic_Ending_D" or "Cinematic_Ending_E" && _boss.LocalEpilogue)
            _watching = true;
        var branch = Array.IndexOf(Finale.Destinations, scene);
        if (branch <= 0 || !Propose(branch)) orig(gm, scene, gate, delay);
    }

    private void BeginSceneTransition(On.GameManager.orig_BeginSceneTransition orig, NativeGameManager gm,
        NativeGameManager.SceneLoadInfo info) {
        if (info?.SceneName == Finale.Dream && Propose(0)) {
            _entrance = info;
            return;
        }
        orig(gm, info);
    }

    private bool Propose(int branch) {
        var room = _net.UpdateManager.Room;
        if (_following || room.Generation == 0 || SceneUtil.GetCurrentSceneName() != Finale.Source(branch)) return false;
        _enteredEnding = branch > 0;
        if (_receivedCue && _enteredEnding && _pending != null) return true;
        _net.UpdateManager.SetSaveUpdate(Finale.Offer, Finale.Signal(_login, room, (byte) branch));
        return true;
    }

    internal void Receive(byte[] signal) {
        if (signal is { Length: 23 } && signal[0] == Finale.CoreFocus &&
            SceneUtil.GetCurrentSceneName() == Finale.Core &&
            Finale.MatchesVisit(signal[..17], _login, _net.UpdateManager.Room)) {
            _focusSource = (BitConverter.ToUInt16(signal, 17), BitConverter.ToUInt32(signal, 19));
            _receivedCue = true;
            return;
        }
        if (_seal != null && Finale.MatchesVisit(signal, _login, _net.UpdateManager.Room) &&
            signal[0] == _cue && _seal == Finale.Guardian(SceneUtil.GetCurrentSceneName(), _cue)) {
            _receivedCue = true;
            return;
        }
        if (!_following && Finale.Matches(signal, _login, _net.UpdateManager.Room, SceneUtil.GetCurrentSceneName()))
            _pending = signal;
    }

    // DreamSync.FindDreamTransition / OnDreamEnter (HKMultiplayerMOD f982e76b, MIT).
    // The actual Dream Enter control owns the fade, dreamReturnScene, and each
    // Knight's native respawn setup. A cue never supplies a scene or moves a body.
    private PlayMakerFSM _dreamControl;
    private float _searchAt;
    private string _seal;
    private byte _cue;
    private bool _sentCue, _receivedCue;
    private (ushort Peer, uint Visit) _focusSource;

    private void UpdateGuardian() {
        var gm = NativeGameManager.instance;
        var hero = HeroController.instance;
        var pd = PlayerData.instance;
        var room = _net.UpdateManager.Room;
        if (room.Generation == 0 || !gm || gm.IsInSceneTransition || !hero || hero.cState.dead || pd == null) return;
        var entering = _cue == Finale.DreamEnter;
        var sealedHere = pd.GetBoolInternal(_seal);
        if (entering && (_sentCue || sealedHere)) return;
        if (!_dreamControl) {
            if (Time.unscaledTime < _searchAt) return;
            _searchAt = Time.unscaledTime + .25f;
            var target = GameObject.Find(entering ? "Dream Enter" : "Dreamer NPC");
            if (!target) return;
            _dreamControl = FSMUtility.LocateFSM(target, "Control");
            if (!_dreamControl) return;
        }
        if (!_dreamControl.isActiveAndEnabled) return;
        var state = _dreamControl.ActiveStateName;
        if (!_sentCue && !_receivedCue && !sealedHere &&
            (entering ? state is "Impact" or "Dream Box Down" : state is "Wound Start" or "Wound Idle")) {
            _sentCue = true;
            _net.UpdateManager.SetSaveUpdate(Finale.Offer, Finale.Signal(_login, room, _cue));
        }
        if (entering) {
            if (!_receivedCue || state != "Idle") return;
            _sentCue = true;
            if (!gm.isPaused && !pd.atBench && !hero.controlReqlinquished)
                _dreamControl.SendEvent("DREAM HIT");
            return;
        }
        // In these three non-Boss dreams there is no coordinated Boss return.
        // Anyone may start or stop their own focus. Start unattended playback
        // only once the campaign has actually accepted this specific seal.
        if (gm.isPaused) return;
        if ((_receivedCue || sealedHere) && state == "Detecting") {
            _dreamControl.SetState("Wound Start");
        } else if (sealedHere && state == "Wound Idle") {
            PlayMakerFSM.BroadcastEvent("DREAM FOCUS START");
        }
    }

    // DreamSync.StartCloakDream (HKMultiplayerMOD af1e0ef0, MIT). A returning
    // Knight can have missed the scene entirely. BossLoader omits the whole
    // Hornet scene after victory, so restore only the native story trigger.
    private float _nextCloakCheck;
    private void StartCloakDream() {
        _nextCloakCheck = Time.unscaledTime + .25f;
        if (SceneUtil.GetCurrentSceneName() != BossRoster.HornetRoom) return;
        var hero = HeroController.instance;
        var pd = PlayerData.instance;
        var gm = NativeGameManager.instance;
        if (!hero || pd == null || !gm || gm.isPaused || gm.IsInSceneTransition || hero.cState.dead ||
            hero.controlReqlinquished || !pd.hasDash || pd.dreamerScene1 || !pd.hornet1Defeated) return;
        var zone = GameObject.Find("Dream Scene Activate");
        if (zone) {
            var fsm = zone.GetComponent<PlayMakerFSM>();
            if (fsm && fsm.ActiveStateName == "Idle") fsm.SendEvent("ENTER");
            return;
        }
        const string scene = "Fungus1_04_boss", trigger = "Dreamer Scene 1";
        if (UnityEngine.SceneManagement.SceneManager.GetSceneByName(scene).isLoaded) return;
        var dream = GameObject.Find(trigger);
        if (!dream) {
            dream = UnityEngine.Object.Instantiate(HkmpMod.PreloadedObjects[scene][trigger]);
            dream.name = trigger;
            dream.GetComponent<Collider2D>().enabled = false;
            dream.SetActive(true);
            return;
        }
        // Enable after Pause -> Init -> Idle. An earlier edge can be lost.
        if (dream.GetComponent<PlayMakerFSM>().ActiveStateName == "Idle")
            dream.GetComponent<Collider2D>().enabled = true;
    }

    // HKMultiplayerMOD FsmStateSync: Boss Corpse / Corpse (MIT). Idle
    // distance checks are local. Ramp Up follows the last cancellable
    // Focus state. Only the native ChangeToScene can select an ending.
    private void UpdateCore(PlayMakerFSM corpse) {
        if (_sentCue || !corpse.isActiveAndEnabled) return;
        var room = _net.UpdateManager.Room;
        var state = corpse.ActiveStateName;
        if (state == "Ramp Up" && room.Generation != 0) {
            _sentCue = true;
            if (!_receivedCue)
                _net.UpdateManager.SetSaveUpdate(Finale.Offer, Finale.Signal(_login, room, Finale.CoreFocus));
            return;
        }
        if (!_receivedCue || state is not ("Idle" or "Away")) return;
        var gm = NativeGameManager.instance;
        var hero = HeroController.instance;
        if (!gm || !hero || gm.isPaused || gm.IsInSceneTransition || hero.cState.dead || hero.controlReqlinquished) return;

        _sentCue = true;
        hero.RelinquishControl();
        // Away has no Focus edge. Follow the actor without moving the Knight.
        _boss.ShowFocus(corpse, _focusSource, state == "Away");
        if (state == "Away") corpse.SetState("Suck Pause");
        PlayMakerFSM.BroadcastEvent("DREAM FOCUS START");
    }

    internal void Update() {
        if (Enabled && _seal != null) UpdateGuardian();
        var corpse = _boss.FallenKnight;
        if (Enabled && corpse) UpdateCore(corpse);
        if (Enabled && Time.unscaledTime >= _nextCloakCheck) StartCloakDream();
        // HKMultiplayerMOD SharedCutscenes.OnPull. Retain the accepted branch,
        // but let this Knight complete the native attack sequence first.
        if (_pending == null) return;
        var gm = NativeGameManager.instance;
        var hero = HeroController.instance;
        if (!gm || !hero || gm.isPaused || gm.IsInSceneTransition) return;
        var signal = _pending;
        if (!Finale.Matches(signal, _login, _net.UpdateManager.Room, SceneUtil.GetCurrentSceneName())) {
            _pending = null;
            return;
        }
        if (corpse && _receivedCue && _sentCue && !_enteredEnding) return;
        if (_boss.LocalEpilogue && !_enteredEnding) {
            if (_boss.DeadFinalist) _boss.EndingOffered = true;
            if (!_boss.EndingOffered || _boss.DeadFinalist) return;
        }
        if (hero.cState.dead && (signal[0] != 0 || !_boss.FollowIntoDream())) return;
        _pending = null;
        _following = true;
        if (signal[0] == 0) {
            if (_entrance != null) gm.BeginSceneTransition(_entrance);
            else EnterDream(gm, hero);
            return;
        }
        _watching = true;
        // All three terminal CallMethodProper actions have these authored arguments.
        gm.ChangeToScene(Finale.Destinations[signal[0]], "door1", 0f);
    }

    // DreamSync.FindDreamTransition, LeaveEvent and OnDreamEnter. Prefer the
    // native entry flash and relinquish sequence when this Knight has the entry.
    private static void EnterDream(NativeGameManager gm, HeroController hero) {
        var entry = GameObject.Find("Dream Enter");
        var fsm = entry ? FSMUtility.LocateFSM(entry, "Control") : null;
        PlayerData.instance.SetString("dreamReturnScene", "none");
        if (!hero.cState.dead && fsm && fsm.isActiveAndEnabled && fsm.ActiveStateName == "Idle") {
            foreach (var state in fsm.FsmStates) {
                foreach (var action in state.Actions) {
                    if (action is not BeginSceneTransitionAction transition || !transition.Enabled ||
                        transition.sceneName.Value != Finale.Dream ||
                        transition.visualization.Value is not NativeGameManager.SceneLoadVisualizations.Dream) continue;
                    foreach (var exit in fsm.Fsm.ActiveState.Transitions) {
                        if (exit.ToState == "Idle" || exit.EventName == "FINISHED") continue;
                        // Promotion disables the Hollow Knight replica during Dream
                        // Box Down. Keep its Dream Enter child alive for the native
                        // fade, wait and Change Scene on this accepted departure.
                        entry.transform.SetParent(null, true);
                        fsm.SendEvent(exit.EventName);
                        return;
                    }
                }
            }
        }

        // A participant may lack the local Hornet interaction. Do not copy the
        // initiator's Void Heart or let this become a new ending prerequisite.
        hero.RelinquishControl();
        gm.BeginSceneTransition(new NativeGameManager.SceneLoadInfo {
            SceneName = Finale.Dream, EntryGateName = "door1",
            Visualization = NativeGameManager.SceneLoadVisualizations.Dream,
            PreventCameraFadeOut = true, AlwaysUnloadUnusedAssets = false
        });
    }

    // ContinueGame normally starts with a fresh HUD. The in-session return
    // retains the populated list. Building it again increments the old itemCount
    // into a new fixed-size array. Refresh the existing native entries instead.
    private void BuildJournal(On.JournalList.orig_BuildEnemyList orig, JournalList journal) {
        if (_returning && journal.GetItemCount() >= 0) journal.UpdateEnemyList();
        else orig(journal);
        _returning = false;
    }

    // SharedCutscenes.RedirectAfterCutscene. Preserve credits, the native
    // Mushroom predicate, completion and any first Steel Soul unlock screen.
    private void AfterCutscene(On.CutsceneHelper.orig_DoSceneLoad orig, CutsceneHelper helper) {
        var gm = NativeGameManager.instance;
        if (!_watching || !gm || !SharedScenes.Contains(SceneUtil.GetCurrentSceneName())) {
            orig(helper);
            return;
        }
        switch (helper.nextSceneType) {
            case CutsceneHelper.NextScene.EndCredits:
            case CutsceneHelper.NextScene.MrMushroomUnlock:
            case CutsceneHelper.NextScene.GameCompletionScreen:
            case CutsceneHelper.NextScene.PermaDeathUnlock when gm.GetStatusRecordInt("RecPermadeathMode") == 0:
            case CutsceneHelper.NextScene.SpecifyScene when SharedScenes.Contains(helper.nextScene):
                orig(helper);
                return;
            default:
                _watching = false;
                _returning = true;
                gm.ContinueGame();
                return;
        }
    }
}
