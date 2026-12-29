using System.Linq;
using Hkmp.Util;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using UnityEngine.SceneManagement;
using HutongGames.PlayMaker.Actions;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    private ushort _principalId;
    private CombatArea _nativeWake;

    // Battle Scene owns the sequence. Only the principal's simulation is
    // replicated. Each Knight retains their own colliders and camera lock.
    private void BindNativeBattle(string room, Scene main, Scene content) {
        var additive = room is BossRoster.GardensRoom or BossRoster.CollectorRoom;
        if (additive == (main == content) || SaveDataMapping.BattleCleared(SaveDataMapping.BattleKey(room))) return;
        var (actor, control) = room switch {
            BossRoster.ChargerRoom => ("Mega Moss Charger", null),
            BossRoster.BuzzerRoom => ("Giant Buzzer", null),
            BossRoster.GardensRoom => ("Mantis Traitor Lord", "Battle Control"),
            BossRoster.CollectorRoom => ("Jar Collector", "Control"),
            BossRoster.NoskRoom => ("Mimic Spider", "Battle Scene"),
            BossRoster.HiveRoom => ("Hive Knight", "Control"),
            BossRoster.GruzRoom => ("Giant Fly", "Battle Control"),
            _ => ("Mawlek Body", "Battle Control")
        };
        var roots = content.GetRootGameObjects();
        var body = roots.SelectMany(r => r.GetComponentsInChildren<HealthManager>(true)).FirstOrDefault(h => h.name == actor);
        var battle = roots.SelectMany(r => r.GetComponentsInChildren<PlayMakerFSM>(true))
            .FirstOrDefault(f => f.name == "Battle Scene" && f.FsmName == control);
        if (!body || control != null && !battle) return;
        if (control == null && (PlayerData.instance.GetBool(BossRoster.ClearFlag(room)) ||
            room == BossRoster.BuzzerRoom && PlayerData.instance.zoteDead)) return;
        var local = additive ? roots.Concat(main.GetRootGameObjects()).ToArray() : roots;
        var gates = local.SelectMany(r => r.GetComponentsInChildren<PlayMakerFSM>(true))
            .Where(f => f.FsmName == "BG Control").ToArray();
        var open = BossRoster.OpenBattle(room);
        Collider2D region = battle ? battle.GetComponent<Collider2D>() : null;
        if (room == BossRoster.BuzzerRoom) {
            _rangeControl = roots.SelectMany(r => r.GetComponentsInChildren<PlayMakerFSM>(true))
                .FirstOrDefault(f => f.FsmName == "Attack Range Detect" && f.name == "Buzzer Range");
            if (!_rangeControl) return;
            region = _rangeControl.GetComponent<Collider2D>();
        }
        if (!region) {
            var name = room switch {
                BossRoster.MawlekRoom => "CameraLockArea B",
                BossRoster.ChargerRoom => "CameraLockArea (2)",
                _ => "CameraLockArea"
            };
            region = roots.SelectMany(r => r.GetComponentsInChildren<BoxCollider2D>(true))
                .Where(b => b.name == name).OrderBy(b => (b.transform.position - body.transform.position).sqrMagnitude)
                .FirstOrDefault();
        }
        if (!region || !open && gates.Length == 0) return;
        _content = content;
        _singleRoom = room;
        _starter = battle;
        _openGates = open ? System.Array.Empty<PlayMakerFSM>() : gates;
        _area = new CombatArea(region, _openGates, body.transform.position, true);
        LocateNativeActor(body.gameObject);
        if (!additive) _rematch = new ArenaRetry(new[] { body.transform });
    }

    // A terminal world receipt may arrive after Init has already read false.
    // Replay only the waiting controller's native saved branch. Admitted
    // fighters and active death sequences keep their normal victory path.
    internal bool RestoreWaitingBattle(PersistentItemKey key) {
        if (_client.UpdateManager.Admitted ||
            key.SceneName != UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ||
            key != SaveDataMapping.BattleKey(key.SceneName)) return false;
        var controller = key.SceneName switch {
            BossRoster.GuardianRoom or BossRoster.EnragedRoom => _guardianBattle,
            BossRoster.MawlekRoom or BossRoster.GruzRoom => _starter,
            _ => null
        };
        if (!controller || controller.ActiveStateName != "Detect" ||
            SaveChanges.FindActivatedState(controller) is not { } saved) return false;
        controller.FsmVariables.GetFsmBool("Activated").Value = true;
        controller.SetState(saved);
        _finished = true;
        Bars.Clear();
        return true;
    }

    private void LocateNativeActor(GameObject actor) {
        _combat = actor.LocateMyFSM(_singleRoom switch {
            BossRoster.ChargerRoom => "Mossy Control",
            BossRoster.BuzzerRoom => "Big Buzzer",
            BossRoster.GardensRoom => "Mantis",
            BossRoster.MawlekRoom => "Mawlek Control",
            BossRoster.NoskRoom => "Mimic Spider",
            BossRoster.GruzRoom => "Big Fly Control",
            _ => "Control"
        });
        // The wake zone belongs to the original body. Its disabled replica
        // cannot receive OnTriggerEnter, so use its authored footprint.
        var zone = _singleRoom switch {
            BossRoster.MawlekRoom => "Alert Range New",
            BossRoster.NoskRoom => PlayerData.instance.encounteredMimicSpider ? "Alert Range Encountered" : "Alert Range",
            BossRoster.GruzRoom => "Battle Range",
            _ => null
        };
        if (zone != null && actor.GetComponentsInChildren<Collider2D>(true).FirstOrDefault(c => c.name == zone) is { } trigger)
            _nativeWake = new CombatArea(trigger, System.Array.Empty<PlayMakerFSM>(), actor.transform.position);
    }

    private void FinishScriptedBattle() {
        if (!_combat || !_starter || _starter.ActiveStateName != "End") return;
        PlayMakerFSM death;
        string state, key;
        if (_singleRoom == BossRoster.GardensRoom && PlayerData.instance.clothKilled) {
            // As in HKMultiplayerMOD FsmStateSync, Cloth Fighter is separate
            // from the boss. A late Land missed the original CLOTH DESTROY.
            var fighter = _starter.GetComponentsInChildren<PlayMakerFSM>(true)
                .FirstOrDefault(f => f.name == "Cloth Fighter" && f.FsmName == "Control");
            if (fighter && fighter.ActiveStateName == "Land") fighter.SendEvent("CLOTH DESTROY");
            (death, state, key) = (_combat, "Journal", "TraitorLord");
        } else if (_singleRoom == BossRoster.CollectorRoom) {
            (death, state, key) = (_combat.gameObject.LocateMyFSM("Death"), "Set Data", "JarCollector");
        } else return;

        // Cloth leaves for everyone. Only participants can acquire the Journal
        // receipt used by CheckAllAchievements on the next bench save.
        if (!death || !_liveVictory || !DefeatParticipant(_client.UpdateManager.Room, _localPeer()) ||
            PlayerData.instance.GetBool("killed" + key)) return;
        foreach (var action in death.Fsm.GetState(state).Actions) {
            if (!action.Enabled) continue;
            if (action is SetPlayerDataBool b && (b.boolName.Value == "killed" + key || b.boolName.Value == "newData" + key) ||
                action is SetPlayerDataInt i && i.intName.Value == "kills" + key) action.OnEnter();
        }
    }

    private CreateObject _releaseCaptive;

    // A room baseline contains current combat state, not the earlier one-shot Unfurl event.
    // Use the inactive authored actor as the drop point, not the moving replica.
    private void RestoreCaptive() {
        if (_singleRoom != BossRoster.BuzzerRoom || !_combat || _releaseCaptive == null ||
            _releaseCaptive.storeObject.Value || PlayerData.instance.zoteRescuedBuzzer || PlayerData.instance.zoteDead) return;
        var drop = _releaseCaptive;
        var captive = Object.Instantiate(drop.gameObject.Value, _combat.transform.position + drop.position.Value,
            Quaternion.Euler(drop.rotation.Value));
        drop.storeObject.Value = captive;
        _combat.FsmVariables.FindFsmGameObject("Zote").Value = captive;
    }

    private PlayMakerFSM _rangeControl;

    private void UpdateOpenBattle(bool host) {
        if (_attempt?.Activated == true || host && _principal?.IsTerminal == true) {
            if (host && _attempt?.Activated != true) Publish(true);
            _finished = true;
            return;
        }
        if (!_combat) return;
        var state = _combat.ActiveStateName;
        // Wake and the first strike belong to the native actor, separately
        // from the area in which a Knight participates in the fight.
        var started = host && !string.IsNullOrEmpty(state) &&
            state is not ("Init" or "Hanging" or "Sleep" or "Pause");
        if (!started && !ActiveAttempt && _attempt is not { Members.Length: > 0, Activated: false }) return;
        var hero = HeroController.instance;
        var body = hero && !hero.cState.dead && !global::GameManager.instance.IsInSceneTransition
            ? hero.GetComponent<Collider2D>() : null;
        if (!_client.UpdateManager.Admitted && _area.Contains(body)) AdmitInside();
        if (started && _principal != null && (_attempt == null || _attempt.Members.Length == 0)) Publish(false);
        if (host && _rangeControl && _rangeControl.ActiveStateName == "Detecting") {
            var present = _area.Contains(body) || _players.Any(p => _area.Contains(p.LiveBody));
            if (_rangeControl.FsmVariables.FindFsmBool("In Alert Range").Value != present)
                _rangeControl.SendEvent(present ? "COLLIDE ENTER" : "COLLIDE EXIT");
        }
    }

    private void UpdateNativeBattle(bool host) {
        if (BossRoster.OpenBattle(_singleRoom)) {
            UpdateOpenBattle(host);
            return;
        }
        var ended = _starter && _starter.ActiveStateName is "Open" or "End";
        if (host && ended && _principal is { AtZero: true, IsTerminal: false }) {
            _principal.FinishScriptedDeath();
            return;
        }
        if (_attempt?.Activated == true || host && ended && _principal?.IsTerminal == true) {
            if (!host) FinishScriptedBattle();
            if (host && _attempt?.Activated != true) Publish(true);
            _finished = true;
            OpenTrackedGates();
            return;
        }
        if (!_starter) return;
        var state = _starter.ActiveStateName;
        var hero = HeroController.instance;
        var body = hero && !hero.cState.dead && !global::GameManager.instance.IsInSceneTransition
            ? hero.GetComponent<Collider2D>() : null;
        // A hit-activated sleeper has a separate proximity guard. The
        // simulation must see any live Knight actually inside the native
        // Battle Range, even when the room writer is elsewhere.
        if (host && _singleRoom == BossRoster.GruzRoom && _combat && state == "Detect" &&
            _nativeWake != null && _combat.ActiveStateName is "Invincible" or "Sleep") {
            var present = _nativeWake.Contains(body) || _players.Any(p => _nativeWake.Contains(p.LiveBody));
            if (present != (_combat.ActiveStateName == "Sleep")) _combat.SendEvent(present ? "HERO ENTER" : "HERO EXIT");
        }
        var started = state is "Start" or "Music" or "Start Pause" or "Droppers" or "Hive Knight" or
            "Pause 3" or "Wave 1" or "Wave 2" or "Wave 3" or "Cloth Activate" or "Battle" ||
            _singleRoom == BossRoster.NoskRoom && state == "Idle";
        if (!_client.UpdateManager.Admitted && _area.Contains(body) &&
            (started || ActiveAttempt || _attempt is { Members.Length: > 0, Activated: false } || _singleRoom != BossRoster.GruzRoom && _nativeWake?.OverlapsFootprint(body) == true))
            AdmitInside();

        if (ActiveAttempt) {
            // Only the authored entrance event. No remote input, warps or
            // spawning a second active actor for a late participant.
            if (_singleRoom is BossRoster.GardensRoom or BossRoster.CollectorRoom && state == "Init")
                _starter.SendEvent("HIT");
            if (_singleRoom == BossRoster.HiveRoom && state == "Idle") _starter.SendEvent("WAKE");
            if (_singleRoom is BossRoster.MawlekRoom or BossRoster.GruzRoom && state == "Detect") {
                if (host && _combat && _combat.ActiveStateName == "Dormant") _combat.SendEvent("WAKE");
                else if (!host) _starter.SendEvent("START");
            }
            if (_singleRoom == BossRoster.NoskRoom && state is "Init" or "Encountered") {
                if (host && _combat && _combat.ActiveStateName is "Hollow Idle" or "Encountered")
                    _combat.SendEvent(state == "Init" ? "TRANSFORM" : "WAKE");
                else if (!host) _starter.SendEvent("BATTLE START");
            }
        }
        if (host && (started || ActiveAttempt) && _principal != null &&
            (_attempt == null || _attempt.Members.Length == 0)) Publish(false);
    }
}
