using System.Linq;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using HutongGames.PlayMaker.Actions;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    private bool _warriorStarted;
    private float? _warriorCue;
    private PlayMakerFSM _ghost;
    private string _ghostField;
    internal Save.AbsentEssence Essence;
    private GameObject _warriorFolder;

    // The main room owns the camera and gates. Some NPCs and their dormant
    // fighter are in an additive scene. A challenge, not room entry, starts it.
    private void BindWarrior(string room, Scene main, Scene content, string field) {
        if (content.name != WarriorEssence.Warriors[field].Scenes.Last()) return;
        _ghost = Speaker(content);
        _ghostField = field;
        if (PlayerData.instance.GetInt(field) != 0) return;
        var roots = content.GetRootGameObjects();
        var folder = roots.FirstOrDefault(g => g.name == "Warrior");
        var body = folder ? folder.GetComponentInChildren<HealthManager>(true) : null;
        var speaker = _ghost;
        if (!body || !speaker) return;
        var local = main.GetRootGameObjects();
        var box = local.SelectMany(g => g.GetComponentsInChildren<BoxCollider2D>(true))
            .Where(b => b.name.StartsWith("CameraLockArea") && CombatArea.Encloses(b, speaker.transform.position))
            // Adjacent cameras reuse one prefab with different world scales.
            .OrderBy(b => CombatArea.Extent(b).size.sqrMagnitude).FirstOrDefault();
        if (!box) return;
        _content = content;
        _singleRoom = room;
        _openGates = local.SelectMany(g => g.GetComponentsInChildren<PlayMakerFSM>(true))
            .Where(f => f.name.StartsWith("Dream Gate") && f.FsmName == "Control").ToArray();
        _area = new CombatArea(box, _openGates, body.transform.position, true);
        LocateWarrior(body.gameObject, speaker);
        if (main == content) _rematch = new ArenaRetry(new[] { folder.transform, speaker.transform });
    }

    private static PlayMakerFSM Speaker(Scene content) => content.GetRootGameObjects()
        .FirstOrDefault(g => g.name == "Ghost Warrior NPC")?.LocateMyFSM("Conversation Control");

    private void LocateWarrior(GameObject body, PlayMakerFSM speaker) {
        _starter = _ghost = speaker;
        _warriorFolder = body.transform.parent.gameObject;
        _combat = body.LocateMyFSM("Movement") ?? body.LocateMyFSM("Control");
        _warriorStarted = false;
        _warriorCue = null;
    }

    internal bool WarriorAction(HutongGames.PlayMaker.Fsm fsm) => BossRoster.Warrior(_singleRoom) && _starter && _starter.Fsm == fsm;

    internal bool WarriorActivation(ActivateAllChildren action, bool host) {
        if (!WarriorAction(action.Fsm)) return false;
        // The NPC's scene-wide FindGameObject may still see the previous
        // additive Warrior folder during a transition. Resolve by this visit.
        if (host && !_finished && _warriorFolder) {
            action.gameObject.Value = _warriorFolder;
            return false;
        }
        action.Finish();
        return true;
    }

    // The shared absorption is a T54 receipt, never a second native Get.
    // Play only the original ghost's departure. Skip the speaker's look-up,
    // hero reaction, resource HUD, control, camera shake and personal writes.
    private void ObserveAbsorption() {
        if (!_ghost || _ghost.ActiveStateName != "Idle" ||
            PlayerData.instance.GetInt(_ghostField) != WarriorEssence.Absorbed ||
            Essence?.PersonalGrave(_ghostField) == true) return;
        var ghost = _ghost;
        _ghost = null;
        var glow = ghost.GetState("Vanish Glow");
        var burst = ghost.GetState("Vanish Burst");
        glow.Transitions = ghost.GetState("Anim End 3").Transitions;
        burst.Transitions = System.Array.Empty<HutongGames.PlayMaker.FsmTransition>();
        foreach (var state in new[] { glow, burst })
            state.Actions = state.Actions.Where(a => a is not SetFsmBool &&
                (a is not SendEventByName send || send.sendEvent.Value is "NPC CONTROL OFF" or "DOWN")).ToArray();
        ghost.SetState(glow.Name);
    }

    // Both agreeing to the NPC's challenge and striking with the Dream Nail
    // enter Ready. Neither sight of a ghost nor an ordinary conversation does.
    internal void WarriorStart(HutongGames.PlayMaker.Fsm fsm) {
        if (_finished || _warriorStarted || !WarriorAction(fsm)) return;
        _warriorStarted = true;
        JoinWarrior();
    }

    private void JoinWarrior() {
        var hero = HeroController.instance;
        if (_client.UpdateManager.Admitted || !hero || hero.cState.dead ||
            global::GameManager.instance.IsInSceneTransition || !_area.Contains(hero.GetComponent<Collider2D>())) return;
        AdmitInside();
        foreach (var gate in _openGates) if (gate) gate.SendEvent("DREAM GATE CLOSE");
    }

    private void UpdateWarrior(bool host) {
        if (_attempt?.Activated == true ||
            host && _principal?.IsTerminal == true && _attempt is { Members.Length: > 0 }) {
            if (host && _attempt?.Activated != true) Publish(true);
            _finished = true;
            OpenTrackedGates();
            return;
        }
        if (!ActiveAttempt) return;
        JoinWarrior();
        // Run the original fight presentation once per visit. Only the room
        // simulator may actually awaken the dormant combat entities.
        if (!_warriorStarted && _starter) {
            if (!_starter.gameObject.activeSelf) {
                // A personal prerequisite can disable the whole speaker
                // (lantern). Never re-enable its prompts, light or rewards.
                // Honour the authored cue on a peer's accepted challenge.
                _warriorCue ??= Time.time + _starter.GetFirstAction<Wait>("Ready").time.Value;
                if (host && Time.time >= _warriorCue.Value && _combat) {
                    _warriorStarted = true;
                    _combat.gameObject.SetActive(true);
                }
            } else if (_starter.ActiveStateName is "Idle" or "Inert") {
                _starter.SetState("Ready");
            }
        }
        if (host && _warriorStarted && _principal != null && _attempt is not { Members.Length: > 0 })
            Publish(false, "Start Fight");
    }
}
