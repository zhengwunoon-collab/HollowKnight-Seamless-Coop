using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    private const string FinalImpact = "Final Impact";
    private const string ChainProgress = "Chains";
    private PlayMakerFSM[] _chains;
    private int? _chainHistory;
    private PlayMakerFSM _climbDetector;
    private GameObject _openingPlatforms;
    private Component.HazardRespawnComponent _ascent;
    private bool _carryingDeath;
    internal bool EndingOffered { get; set; }
    internal bool DeadFinalist => _roster is { Dead: true } && _roster.Room == _client.UpdateManager.Room;
    internal bool FollowIntoDream() {
        if (_singleRoom != Finale.Core || !_client.UpdateManager.Admitted || !DeadFinalist) return false;
        _carryingDeath = true;
        return true;
    }

    // HKMultiplayerMOD FinalBossRoom (MIT). A replica detaches its own
    // corpse. The authored child under the dormant original never runs.
    internal PlayMakerFSM FallenKnight {
        get {
            if (_singleRoom != Finale.Core || !_finished) return null;
            if (_passage && _passage.isActiveAndEnabled) return _passage;
            var body = GameObject.Find("Boss Corpse");
            _passage = body ? body.LocateMyFSM("Corpse") : null;
            return _passage;
        }
    }

    internal void ShowFocus(PlayMakerFSM corpse, (ushort Peer, uint Visit) source, bool distant) {
        var actor = LivingPlayer(source);
        if (actor != null) {
            // Same targeting inputs as OrdinaryTargets, limited to the two
            // visual states. Do not redirect control messages or global Hero.
            // The actor stands still during Focus. Keep its point even if
            // the remote representation is released before playback ends.
            var point = new GameObject("Focus Point");
            point.transform.position = actor.PlayerObject.transform.position;
            var target = new FsmGameObject { Value = point };
            foreach (var state in corpse.FsmStates) {
                if (state.Name is not ("Sucking" or "Suck Flashing")) continue;
                foreach (var action in state.Actions) {
                    switch (action) {
                        case FaceObject face when face.objectB.Name == "Hero":
                            face.objectB = target;
                            break;
                        case GetAngleToTarget2D angle when angle.target.Name == "Hero":
                            angle.target = target;
                            break;
                        case GetPosition position when position.gameObject.GameObject.Name == "Hero":
                            position.gameObject.GameObject = target;
                            break;
                    }
                }
            }
        }
        var gm = global::GameManager.instance;
        if (distant) gm.StartCoroutine(FollowCorpse(gm.cameraCtrl.camTarget, corpse));
    }

    internal bool LocalEpilogue => _finished && (_singleRoom == Finale.Dream ||
        _singleRoom == "GG_Radiance" && _attempt?.State == FinalImpact);

    internal void BindFinale(Scene scene) {
        if (!_client.UpdateManager.BossRetry) return;
        var core = scene.name == Finale.Core;
        var fsms = scene.GetRootGameObjects().SelectMany(o => o.GetComponentsInChildren<PlayMakerFSM>(true)).ToArray();
        var actor = fsms.FirstOrDefault(f => f.name == (core ? "Hollow Knight Boss" : scene.name == "GG_Radiance" ? "Absolute Radiance" : "Radiance") &&
            f.FsmName == "Control");
        var intro = fsms.FirstOrDefault(f => f.name == "Boss Control" && f.FsmName == (core ? "Battle Start" : "Control"));
        if (!actor || !intro) return;
        _content = scene;
        _singleRoom = scene.name;
        _starter = intro;
        _openingPlatforms = scene.name == Finale.Dream ? intro.FsmVariables.FindFsmGameObject("Plats Init")?.Value : null;
        _combat = actor;
        if (core) {
            // HKMultiplayerMOD FsmStateSync.IsHollowKnightChain (MIT).
            // Exclude the two decorative final_chain_break FSMs.
            _chains = fsms.Where(f => f.FsmName == "Control" &&
                    f.name.StartsWith("hollow_knight_chain_base", StringComparison.Ordinal))
                .OrderBy(f => f.transform.position.x).ToArray();
            _passage = fsms.First(f => f.name == "Boss Corpse" && f.FsmName == "Corpse");
            var gate = fsms.First(f => f.name == "Gate" && f.FsmName == "Control");
            _area = new CombatArea(gate.GetComponentsInChildren<BoxCollider2D>(true).First(c => !c.isTrigger),
                intro.GetComponent<BoxCollider2D>().bounds.center);
        } else {
            _climbDetector = fsms.First(f => f.name == "Phase2 Detector" && f.FsmName == "Detect");
            _challenge = fsms.FirstOrDefault(f => f.name == "Challenge Prompt Radiant" && f.FsmName == "Challenge Start");
        }
    }

    // Four authored breakables, one byte of native Hits each. Only the
    // room simulator publishes. No permanent flag until vanilla unlocks it.
    private void UpdateChains(bool host) {
        if (_attempt?.State == "Fight Start") return;
        var remaining = 0;
        for (var i = 0; i < _chains.Length; i++) {
            var chain = _chains[i];
            if (chain.ActiveStateName is "" or "Pause" or "Init") return;
            var hits = chain.FsmVariables.GetFsmInt("Hits");
            var shift = i * 8;
            if (hits.Value > 0 && _chainHistory is { } history) {
                var saved = (history >> shift) & 255;
                hits.Value = Mathf.Min(hits.Value, saved);
                if (hits.Value == 0) {
                    // Retire a previously broken base without replaying a
                    // flash, freeze or shake. Let Boss Control count it once.
                    chain.SetState("Disable");
                    _starter.SendEvent("CHAIN BREAK");
                }
            }
            // Live hits already use the original nail triggers on both
            // copies. Correct a missed break, never subtract a hit twice.
            if (hits.Value > 0 && _attempt?.State == ChainProgress && ((_attempt.Remaining >> shift) & 255) == 0) {
                hits.Value = 0;
                chain.SetState("Break");
            }
            remaining |= hits.Value << shift;
        }
        _chainHistory = null;
        if (host && (_attempt?.State != ChainProgress || remaining != _attempt.Remaining))
            Publish(false, ChainProgress, remaining);
    }

    // Adapted from HKMultiplayerMOD FinalBossRoom.SkipIntro (MIT). Only a
    // late copy of the intro is retired. A live intro keeps its native timing.
    private void RetireFinalChains() {
        _starter.SetState("Fight Start");
        var chains = _starter.FsmVariables.FindFsmGameObject("Final Chains")?.Value;
        if (chains) chains.SetActive(false);
        foreach (var chain in _chains)
            if (chain.ActiveStateName != "Disable") chain.SetState("Disable");
    }

    // HKMultiplayerMOD EnemySync.StartFinale and BringHeroToFinale (MIT).
    // Only the scripted ending is local. Keep shared combat through the last hit.
    internal void ReleaseFinale(Dictionary<ushort, Entity> entities, OrdinaryTargets targets, bool host) {
        if (!_combat || _principal == null || !entities.TryGetValue(_principalId, out var actor)) return;
        void Release(Entity part) {
            targets.Unbind(part);
            entities.Remove(part.Id);
            EntityProcessor.LocalSlots.Add(part.Id);
            if (!host) part.MakeHost();
            part.Destroy();
            if (part.Object.Client) UnityEngine.Object.Destroy(part.Object.Client);
        }
        // Ball Tween animates the original Abyss Pit, not its network copy.
        var pit = entities.Values.FirstOrDefault(e => e.Type == EntityType.RadianceAbyss);
        if (pit != null) Release(pit);
        Release(actor);
        var hero = HeroController.instance;
        // The native abyss overlay reads the hero, even while the camera follows
        // a survivor. The hidden death rig must clear it too. No living controls
        // or collision are restored here.
        // A spectator has no attack input. Do not prompt for one in
        // either epilogue. The main campaign follows its committed
        // cinematic, while the Pantheon must still run its native ending.
        if (DeadFinalist) {
            foreach (var action in _combat.FsmStates.First(s => s.Name == "First Idle").Actions)
                if (action is HutongGames.PlayMaker.Actions.ListenForAttack or
                    HutongGames.PlayMaker.Actions.SendEventByName) action.Enabled = false;
        }
        if (hero && hero.transform.position.y < _combat.transform.position.y - 15f) {
            Transform top = null;
            foreach (var marker in UnityEngine.Object.FindObjectsByType<HazardRespawnMarker>(
                         FindObjectsInactive.Include, FindObjectsSortMode.None)) {
                var parent = marker.transform.parent;
                if (parent && parent.parent && parent.parent.name == "Ascend Respawns" &&
                    marker.gameObject.scene == _content && (!top || marker.transform.position.y > top.position.y))
                    top = marker.transform;
            }
            if (top) {
                if (!DeadFinalist) hero.SetHazardRespawn(top.position, hero.cState.facingRight);
                hero.transform.position = new Vector3(top.position.x, top.position.y, hero.transform.position.z);
                hero.GetComponent<Rigidbody2D>().velocity = Vector2.zero;
            }
        }
        if (!host) _combat.SetState(FinalImpact);
    }

    // Promotion restores Control without its one-shot actions. Once both
    // originals are live, resume the absolute pit tween and arm the detector.
    // The new roster can arrive later. Only a real entrant can trigger RISE.
    internal void ResumeRadianceRise() {
        if (_singleRoom is not (Finale.Dream or "GG_Radiance") || _finished || _attempt?.Activated == true ||
            !_combat || !_combat.isActiveAndEnabled) return;
        _ascent?.RestoreRiseZones();
        if (_combat.ActiveStateName != "Abyss Up" ||
            !_climbDetector || _climbDetector.gameObject.activeSelf) return;
        foreach (var action in _combat.Fsm.ActiveState.Actions)
            if (action.Enabled && action is iTweenMoveTo or ActivateGameObject) action.OnEnter();
    }

    // Both ascents use the same physical detector and the same irreversible
    // nail trigger. The rest of either ending runs on each participant's FSM.
    private bool UpdateRadiance(bool host) {
        if (_ascent is { ArrivalPending: true } && _starter &&
            _starter.ActiveStateName is "Battle Start" or "Refight" &&
            ActiveAttempt && _client.UpdateManager.Admitted)
            _ascent.FinishArrival(!DeadFinalist && !_carryingDeath);
        if (host && _climbDetector && _climbDetector.ActiveStateName == "State 1" &&
            _combat.ActiveStateName == "Abyss Up" && ActiveAttempt) {
            var box = _climbDetector.GetComponent<Collider2D>();
            foreach (var survivor in _roster.Survivors) {
                var peer = LivingPlayer(survivor);
                if (peer == null || !peer.PlayerObject || !box.OverlapPoint(peer.PlayerObject.transform.position))
                    continue;
                _climbDetector.SendEvent("ENTER");
                break;
            }
        }
        // The last platform can also end Ascend Cast in this very frame.
        // Use the lifetime of the native rise zones, not the attack state.
        if (host && ActiveAttempt && _ascent is { CanRaise: true }) {
            foreach (var survivor in _roster.Survivors) {
                if (LivingPlayer(survivor) is { } peer) _ascent.ObserveClimber(peer.LiveBody);
            }
        }
        if (host ? _combat.ActiveStateName is FinalImpact or "Knight Pull" or "Knight Break Antic" : _attempt?.State == FinalImpact) {
            if (host) Publish(true, FinalImpact);
            _finished = true;
            return true;
        }
        return false;
    }

    private void UpdateFinale(bool host) {
        if (!_starter || _finished) return;
        var hero = HeroController.instance;
        if (!hero || global::GameManager.instance.IsInSceneTransition) return;
        var core = _singleRoom == Finale.Core;
        var state = _starter.ActiveStateName;
        // Setup can broadcast APPEAR while the platform originals are disabled
        // awaiting room authority. Only the initial approach is needed here.
        if (host && _openingPlatforms && state == "Setup" && !ActiveAttempt) {
            foreach (var platform in _openingPlatforms.GetComponentsInChildren<PlayMakerFSM>()) {
                if (platform.FsmName == "radiant_plat" && platform.ActiveStateName == "Out")
                    platform.SendEvent("APPEAR");
            }
            _openingPlatforms = null;
        }
        if (core && state == "Idle") UpdateChains(host);
        var waiting = core ? state is "Idle" or "Revisit" : state == "Setup";
        var started = core ? state is "Free Pause" or "Roar Antic" or "Roar" or "Fight Start" :
            state is "Challenge Pause" or "Sun Antic" or "Refight" or "Battle Start";
        // The room simulator can still be outside the physical gate. A
        // participant who actually triggered the native intro wakes it.
        if (waiting && ActiveAttempt) {
            if (core) {
                if (state == "Revisit" && _attempt?.State != "Fight Start") _starter.SendEvent("ENTER");
                else if (_attempt?.State == "Fight Start") RetireFinalChains();
            } else {
                RestoreChallenge();
                _starter.SendEvent(_attempt?.State is "Battle Start" or "Refight" ? "REFIGHT" : "CHALLENGE");
            }
        }
        if (!_carryingDeath && !DeadFinalist && !hero.cState.dead && !_client.UpdateManager.Admitted && (started || ActiveAttempt) &&
            (!core || _area.Contains(hero.GetComponent<Collider2D>()))) AdmitInside();
        if (!core) {
            if (UpdateRadiance(host)) return;
        } else if (_attempt?.Activated == true || host && _passage && _passage.isActiveAndEnabled &&
                   _passage.ActiveStateName is "Away" or "Idle" or "Prompt?" or "Suck Pause" or "Sucking") {
            // Phase Control / Die deactivates the actor without HealthManager.Die.
            // The corpse releases combat after Blow, before optional absorption.
            if (host) Publish(true);
            else if (_client.UpdateManager.Admitted && _combat) {
                var phase = _combat.gameObject.LocateMyFSM("Phase Control");
                foreach (var action in phase.FsmStates.First(s => s.Name == "Die").Actions)
                    if (action.Enabled && action is HutongGames.PlayMaker.Actions.SetPlayerDataBool or
                        HutongGames.PlayMaker.Actions.SetPlayerDataInt) action.OnEnter();
            }
            _finished = true;
            return;
        }
        if (host && _principal != null && state is "Fight Start" or "Battle Start" or "Refight" &&
            _attempt?.State != state) Publish(false);
    }
}
