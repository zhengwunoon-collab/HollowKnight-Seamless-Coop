using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using UnityEngine.SceneManagement;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    private string _singleRoom;
    private PlayMakerFSM _starter, _passage;
    private Component.HealthManagerComponent _principal;

    // Keep the local battle trigger separate from the simulated actor. Dung and
    // Flukemarm arrive in additive scenes. The Vessel lives in the main room.
    internal void BindSingle(string room, Scene content) {
        if (!_client.UpdateManager.BossRetry) return;
        var main = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        if (WarriorEssence.Field(room) is { } field) {
            BindWarrior(room, main, content, field);
            return;
        }
        if (BossRoster.NativeBattle(room)) {
            BindNativeBattle(room, main, content);
            return;
        }
        var name = room switch {
            BossRoster.DefenderRoom => "Dung Defender",
            BossRoster.ArchiveRoom => "Mega Jellyfish",
            BossRoster.MotherRoom => "Fluke Mother",
            _ => "IK Control"
        };
        var actor = content.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<PlayMakerFSM>(true))
            .FirstOrDefault(f => f.FsmName == name);
        if (!actor) return;
        var archive = room == BossRoster.ArchiveRoom;
        var local = (archive ? content : main).GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<PlayMakerFSM>(true)).ToArray();
        var vessel = room == BossRoster.VesselRoom;
        _starter = archive ? local.FirstOrDefault(f => f.name == "Battle Scene" && f.FsmName == "Control") :
            local.FirstOrDefault(f => f.FsmName == (vessel ? "Battle Start" : "Battle Scene"));
        // With no gates the authored darkness volume encloses the whole nest,
        // leaving the access tunnel outside. It also works before its FSM starts.
        var region = room == BossRoster.MotherRoom
            ? local.FirstOrDefault(f => f.FsmName == "Darkness Region") : _starter;
        if (!region || !region.TryGetComponent<Collider2D>(out var trigger)) return;
        _content = content;
        _singleRoom = room;
        _combat = actor;
        _openGates = local.Where(f => f.FsmName == "BG Control").ToArray();
        _area = new CombatArea(trigger, _openGates, actor.transform.position);
        if (!vessel) return;
        LocateVessel(actor);
        _passage = local.FirstOrDefault(f => f.name == "infected_door" && f.FsmName == "Control");
        _rematch = new ArenaRetry(new[] { actor.transform });
    }

    // As for the Guardian, use the authored approach even on the replica.
    // Rewake Range sees unfiltered trigger contacts as the body is rebuilt.
    private void LocateVessel(PlayMakerFSM actor) {
        _combat = actor;
        var range = actor.transform.Find("Rewake Range").GetComponent<Collider2D>();
        _wakeZone = new CombatArea(range, [], actor.transform.position);
    }

    private void ClearSingle() {
        _warriorStarted = false;
        _ghost = null;
        _ghostField = null;
        _warriorFolder = null;
        _singleRoom = null;
        _principal = null;
        _ascent = null;
        _nativeWake = null;
        _rangeControl = null;
        _releaseCaptive = null;
        _starter = _passage = _climbDetector = null;
        EndingOffered = false;
    }

    private void UpdateSingle(bool host) {
        if (_finished) return;
        if (BossRoster.Warrior(_singleRoom)) {
            UpdateWarrior(host);
            return;
        }
        if (BossRoster.NativeBattle(_singleRoom)) {
            UpdateNativeBattle(host);
            return;
        }
        var vessel = _singleRoom == BossRoster.VesselRoom;
        var archive = _singleRoom == BossRoster.ArchiveRoom;
        var nest = _singleRoom == BossRoster.MotherRoom;
        // A cleared Vessel room can be loaded again after the door's authored
        // Burst state has gone. The encounter flag survives that reload, so
        // use it to reopen the exit even though the sleeping actor is not
        // terminal any more.
        var cleared = vessel && SaveDataMapping.BattleCleared(SaveDataMapping.VesselClear);
        if (_attempt?.Activated == true || cleared || host && _principal?.IsTerminal == true &&
            (vessel ? _passage && _passage.ActiveStateName == "Burst" :
                PlayerData.instance.GetBool(BossRoster.ClearFlag(_singleRoom)) &&
                (!archive || _starter && _starter.ActiveStateName == "End"))) {
            if (host && _attempt?.Activated != true) Publish(true);
            _finished = true;
            OpenTrackedGates();
            if (_passage && _passage.ActiveStateName == "Idle") _passage.SendEvent("IK GATE OPEN");
            if (cleared) Logger.Info($"[Sealed] Vessel exit reopened from clear flag; host={host}, passage={_passage?.ActiveStateName}");
            return;
        }

        var touched = archive ? _starter && _starter.ActiveStateName == "Start" : nest ? host && _combat && _combat.ActiveStateName is
                "Roar Start" or "Roar" or "Rage" or "Check Spawn" or "Select Point" or "Spawn" :
            _starter && _starter.ActiveStateName is "Battle Start" or "Dung Start" or "State 1";
        var hero = HeroController.instance;
        if (!_client.UpdateManager.Admitted && hero && !hero.cState.dead &&
            !global::GameManager.instance.IsInSceneTransition &&
            hero.TryGetComponent(out Collider2D body) && _area.Contains(body) &&
            (touched || ActiveAttempt || nest && _attempt is { Members.Length: > 0, Activated: false } ||
             vessel && PlayerData.instance.infectedKnightEncountered && _wakeZone.OverlapsFootprint(body)))
            AdmitInside();
        // The ceiling hatch starts open (Init). A late entrant never
        // replayed the native room trigger, so close it only after admission.
        if (archive && ActiveAttempt && _client.UpdateManager.Admitted)
            foreach (var gate in _openGates)
                if (gate && gate.ActiveStateName == "Init") gate.SendEvent("BG CLOSE");
        if (!host || !_combat) return;
        if (ActiveAttempt && _starter) {
            if (vessel && _starter.ActiveStateName == "Detect") _starter.SendEvent("HIT");
            if (vessel && _combat.ActiveStateName == "Waiting") _combat.SendEvent("BATTLE START");
            if (!vessel && _starter.ActiveStateName == "Idle") _starter.SendEvent("ENTER");
        }
        if ((ActiveAttempt || touched && nest) && Members.Count > 0 &&
            (_attempt == null || _attempt.Members.Length == 0)) Publish(false);
    }
}
