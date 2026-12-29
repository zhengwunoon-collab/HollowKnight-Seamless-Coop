using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    private PlayMakerFSM _guardianBattle;
    private ArenaRetry _rematch;
    private Component.HealthManagerComponent _guardianHealth;
    private bool Guardian => _guardianBattle;

    internal bool IsTemplate(GameObject obj) => _rematch?.IsTemplate(obj) == true;

    internal void BindGuardian(Scene content) {
        if (!_client.UpdateManager.BossRetry) return;
        var main = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        if (SaveDataMapping.BattleCleared(SaveDataMapping.BattleKey(main.name))) return;
        var actors = content.GetRootGameObjects().SelectMany(root =>
            root.GetComponentsInChildren<PlayMakerFSM>(true)).ToArray();
        var battle = actors.FirstOrDefault(f => f.FsmName == "Battle Scene");
        var miner = actors.FirstOrDefault(f => f.FsmName == "Beam Miner");
        if (!battle || !miner) return;
        _content = content;
        _guardianBattle = battle;
        _openGates = main.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<PlayMakerFSM>(true))
            .Where(f => f.FsmName == "BG Control").ToArray();
        LocateGuardian(miner);
        // Mines_32 has no additive subscene. Never unload or reset its live room.
        if (content == main)
            _rematch = new ArenaRetry(actors.Where(f => f == miner || f.FsmName == "Laser Bug Mega")
                .Select(f => f.transform));
    }

    private void LocateGuardian(PlayMakerFSM miner) {
        _combat = miner;
        var range = miner.transform.Find("Hero Range").GetComponent<Collider2D>();
        _area = new CombatArea(range, _openGates, miner.transform.position);
        _wakeZone = new CombatArea(range, System.Array.Empty<PlayMakerFSM>(), miner.transform.position);
    }

    internal void BindRematch(Dictionary<ushort, Entity> entities, Scene scene) {
        if (_rematch == null && !BossRoster.Repeatable(_singleRoom)) return;
        _rematch?.Bind(entities);
        BindMembers(scene, entities.Values);
    }

    private void UpdateGuardian(bool host) {
        if (_finished || _guardianBattle.ActiveStateName == "Activate") return;
        if (_guardianBattle.ActiveStateName == BossRoster.GuardianEnd && _guardianHealth?.IsTerminal == true) {
            if (host) Publish(true);
            _finished = true;
            OpenTrackedGates();
            return;
        }
        var hero = HeroController.instance;
        var awake = ActiveAttempt || _attempt is { Members.Length: > 0, Activated: false } ||
            host && _combat && _combat.ActiveStateName is "Wake" or "Battle Init" or "Roar Start" or "Roar";
        if (hero && !hero.cState.dead && !global::GameManager.instance.IsInSceneTransition &&
            !_client.UpdateManager.Admitted && _area.Contains(hero.GetComponent<Collider2D>()) &&
            (awake || _rematch != null && _wakeZone.OverlapsFootprint(hero.GetComponent<Collider2D>())))
            AdmitInside();
        if (!host || !_combat || !awake) return;
        if (_rematch != null && !ActiveAttempt) return;
        if (_rematch != null && _combat.ActiveStateName == "Hero Range?")
            _combat.SendEvent("ATTACK");
        if (Members.Count > 0 && (_attempt == null || _attempt.Members.Length == 0)) Publish(false);
    }
}
