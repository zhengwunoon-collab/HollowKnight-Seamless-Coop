// Adapted from HKMultiplayerMOD f982e76b (MIT, Yesid Robayo). See THIRD_PARTY.md.
using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Packet.Data;
using UnityEngine.SceneManagement;
using UnityEngine;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    // The final victory deactivates the entrance before the Knight gets
    // up. PlayMaker removes disabled objects from both the broadcast and
    // FindFsmOnGameObject. Deliver the native event only to the missed
    // listener. Its Check owns eligibility and its Award owns the receipt.
    internal void DeliverDreamWake() {
        if (!_client.UpdateManager.BossRetry) return;
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        var wake = DreamWake.Both.FirstOrDefault(w => w.Room == scene.name);
        if (wake == null) return;

        var root = scene.GetRootGameObjects().FirstOrDefault(o => o.name == wake.Entrance && !o.activeSelf);
        if (!root) return;
        var award = root.GetComponents<PlayMakerFSM>().FirstOrDefault(f => f.FsmName == "Award Orbs");
        if (!award) return;
        if (!award.Fsm.Initialized) award.Fsm.Init(award);
        // The sleeper never starts. The statue starts, then StopAndReset
        // clears its state but leaves Started true. Both need a fresh Idle.
        award.Fsm.Start();
        award.SendEvent("DREAM WAKE");
    }

    // The rematches use the same roster and death flow as the troupe. Only
    // the final actor is terminal (the Tyrant has two distinct HealthManagers).
    internal void BindDream(Scene scene) {
        if (!_client.UpdateManager.BossRetry) return;
        var roots = scene.GetRootGameObjects();
        var fsms = roots.SelectMany(o => o.GetComponentsInChildren<PlayMakerFSM>(true)).ToArray();
        PlayMakerFSM Find(string name, string fsm) => fsms.FirstOrDefault(f => f.name == name && f.FsmName == fsm);
        var (boss, trigger, camera) = scene.name switch {
            BossRoster.Champion => (Find("False Knight Dream", "FalseyControl"),
                Find("Battle Scene", "Battle Control"), "CameraLockArea B"),
            BossRoster.Tyrant => (Find("Dream Mage Lord Phase2", "Mage Lord 2"),
                Find("Dream Mage Lord", "Mage Lord"), "CameraLockArea B"),
            // The Vessel's Battle Start destroys itself once killedInfectedKnight
            // is set. The active Lost Kin has its own Rewake Range and IK Control.
            BossRoster.Kin => (Find("Lost Kin", "IK Control"), null, "CameraLockArea B2"),
            BossRoster.White => (Find("White Defender", "Dung Defender"),
                Find("Battle Scene", "Battle Scene"), "CameraLockArea (1)"),
            BossRoster.Prince => (Find("Grey Prince", "Control"), Find("Audience", "Battle Control"), "CamLock Battle"),
            _ => (null, null, null)
        };
        if (scene.name == BossRoster.Kin) trigger = boss;
        if (!boss || !trigger) return;
        var bounds = roots.SelectMany(o => o.GetComponentsInChildren<CameraLockArea>(true))
            .FirstOrDefault(a => a.name == camera &&
                (scene.name != BossRoster.Tyrant || a.transform.IsChildOf(trigger.transform)));
        if (!bounds) return;
        _content = scene;
        _singleRoom = scene.name;
        // A Knight can wait on the upper ledge while the sole fighter wipes.
        // The main scene stays loaded. Retain the authored body and head
        // before any battle signal so a later lease cannot promote stale AI.
        if (scene.name == BossRoster.Champion) _rematch = new ArenaRetry(new[] { boss.transform });
        _combat = boss;
        _starter = trigger;
        _openGates = fsms.Where(f => f.FsmName == "BG Control" ||
            f.FsmName == "Control" && f.name is "Dream Gate" or "Dream Gate (1)").ToArray();
        // The Champion and Tyrant cameras start above a grounded Knight's
        // centre. Keep the gate planes and use the native trigger's height.
        var span = scene.name switch {
            BossRoster.Champion => trigger.GetComponent<BoxCollider2D>(),
            BossRoster.Tyrant => trigger.transform.Find("Start Range").GetComponent<BoxCollider2D>(),
            _ => bounds.GetComponent<BoxCollider2D>()
        };
        _area = new CombatArea(span, _openGates, bounds.transform.position);
        if (_singleRoom == BossRoster.Kin) LocateVessel(boss);
        else if (_singleRoom == BossRoster.Tyrant) {
            _second = boss;
            _window = Find("mage_window", "Break");
            BindLowerFloor(roots);
            _wakeZone = new CombatArea(span, [], trigger.transform.position);
        }
    }

    private void UpdateDream(bool host) {
        if (_finished) return;
        if (_attempt?.Activated == true || host && _attempt is { Members.Length: > 0 } &&
            (_principal?.IsTerminal == true || _singleRoom == BossRoster.Champion &&
                PlayerData.instance.falseKnightDreamDefeated)) {
            if (host && _attempt?.Activated != true) Publish(true);
            _finished = true;
            return;
        }

        var hero = HeroController.instance;
        if (!hero || global::GameManager.instance.IsInSceneTransition) return;
        var body = hero.GetComponent<Collider2D>();
        var state = _starter ? _starter.ActiveStateName : null;
        var collapsed = _singleRoom == BossRoster.Tyrant && _window && _window.ActiveStateName == "Break";
        if (collapsed && host && ActiveAttempt) WakeLowerFloor();
        var started = _singleRoom switch {
            BossRoster.Champion => state is "Start" or "Start 2",
            BossRoster.Kin or BossRoster.Tyrant => _wakeZone.OverlapsFootprint(body),
            BossRoster.White => state is "Battle Start" or "Dung Start",
            BossRoster.Prince => state == "Zote Start",
            _ => false
        };
        if (!hero.cState.dead && !_client.UpdateManager.Admitted &&
            (started || ActiveAttempt) && (_area.Contains(body) ||
                collapsed && _lowerFloor.OverlapsFootprint(body))) {
            AdmitInside();
            foreach (var gate in _openGates)
                if (gate && gate.FsmName == "Control") gate.SendEvent("DREAM GATE CLOSE");
        }

        if (!host || !ActiveAttempt || !_combat || Members.Count == 0 || _attempt is { Members.Length: > 0 }) return;
        // Run only the original wake signal. Never reset a live actor on a
        // late admission or a host change, and leave the waking exit to the game.
        switch (_singleRoom) {
            case BossRoster.Champion when state == "Detect": _starter.SendEvent("START"); break;
            case BossRoster.Kin when _combat.ActiveStateName == "Waiting": _combat.SendEvent("BATTLE START"); break;
            case BossRoster.Tyrant when state == "Sleep": _starter.SendEvent("WAKE"); break;
            case BossRoster.White when state == "Idle": _starter.SendEvent("ENTER"); break;
            case BossRoster.Prince when _combat.ActiveStateName == "Dormant": _combat.SendEvent("ZOTE APPEAR"); break;
        }
        Publish(false, "Battle Start");
    }

    // Revive.ApplyHiddenState and RestoreVisibleState. The existing spectator
    // scope owns colliders and camera. Leave waking to the native return scene.
    private readonly List<Renderer> _hiddenRenderers = new();

    private void HideDreamKnight(HeroController hero) {
        if (!hero.controlReqlinquished) {
            hero.RelinquishControl();
        }

        hero.IgnoreInput();
        hero.cState.dead = true;
        hero.hero_state = GlobalEnums.ActorStates.no_input;

        hero.AffectedByGravity(false);
        var body = hero.GetComponent<Rigidbody2D>();
        if (body != null) {
#if HK_UNITY6
            body.linearVelocity = Vector2.zero;
#else
            body.velocity = Vector2.zero;
#endif
            body.bodyType = RigidbodyType2D.Kinematic;
        }

        foreach (var renderer in hero.GetComponentsInChildren<Renderer>(true)) {
            if (!renderer.forceRenderingOff && renderer != hero.heroLight && renderer != hero.vignette) {
                renderer.forceRenderingOff = true;
                _hiddenRenderers.Add(renderer);
            }
        }

        if (PlayerData.instance != null) {
            PlayerData.instance.isInvincible = true;
        }
    }

    private void ShowDreamKnight(HeroController hero, bool invincible) {
        foreach (var renderer in _hiddenRenderers) {
            if (renderer != null) {
                renderer.forceRenderingOff = false;
            }
        }

        _hiddenRenderers.Clear();
        var body = hero.GetComponent<Rigidbody2D>();
        if (body != null) {
            body.bodyType = RigidbodyType2D.Dynamic;
#if HK_UNITY6
            body.linearVelocity = Vector2.zero;
#else
            body.velocity = Vector2.zero;
#endif
        }
        hero.cState.dead = false;
        hero.AffectedByGravity(true);
        PlayerData.instance.isInvincible = invincible;
    }
}
