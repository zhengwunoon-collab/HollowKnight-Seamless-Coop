using System.Collections.Generic;
using System.Linq;
using HutongGames.PlayMaker.Actions;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client.Entity;

// Keep the authored wave groups before their summon actions detach or consume children.
// The battle controller, local gate/camera and unrelated scene objects keep their identity.
internal sealed class ArenaRetry {
    private sealed class Source {
        internal Transform Root, Parent, Template;
        internal Transform[] Originals;
        internal readonly Dictionary<int, ushort> Bindings = new();
        internal readonly Dictionary<int, ushort?> Corpses = new();
        internal bool Wave;
        internal int Cage = -1;
        internal string CageFsm;
        internal Source CageGroup;
        internal GameObject Battle;
    }

    private readonly List<Source> _sources = new();
    private readonly GameObject _storage = new("HKMP arena sources");
    private readonly HashSet<GameObject> _corpses = new();
    internal readonly HashSet<ushort> WaveIds = new();

    internal IEnumerable<HealthManager> WaveActors => _sources.Where(s => s.Wave)
        .SelectMany(s => s.Originals).Where(t => t).Select(t => t.GetComponent<HealthManager>()).Where(h => h);

    internal ArenaRetry(IEnumerable<Transform> actors) {
        _storage.SetActive(false);
        foreach (var actor in actors) Capture(actor, true);
    }

    internal ArenaRetry(PlayMakerFSM battle, bool guardGroup = false) {
        _storage.SetActive(false);
        var actions = battle.FsmStates.SelectMany(s => s.Actions).ToArray();
        // The manual guard is a direct child resolved by name instead of
        // FindChild. Keep the same ownership test before its Wake detaches it.
        var children = actions.OfType<FindChild>().Select(a => a.storeResult.Value)
            .Concat(actions.OfType<FindGameObject>().Select(a => a.store.Value))
            .Where(g => g && g.transform.parent == battle.transform &&
                (guardGroup || battle.Fsm.GetState(g.name) != null ||
                 actions.OfType<GetRandomChild>().Any(a => battle.Fsm.GetOwnerDefaultTarget(a.gameObject) == g)))
            .Distinct();
        foreach (var group in children) {
            // A wave may consist entirely of emitters. Its initial CreateObject
            // prepares a captive before the controller ever broadcasts SPAWN.
            var emitters = group.GetComponentsInChildren<PlayMakerFSM>(true).Where(f =>
                f.Fsm.StartState == "Instantiate" && f.Fsm.GetState("Instantiate").Actions.Any(a => a is CreateObject) &&
                f.FsmStates.Any(s => s.Actions.Any(a => a is SetBattleScene))).ToArray();
            if (emitters.Length == 0 && !group.GetComponentInChildren<HealthManager>(true)) continue;
            Capture(group.transform, true);
            foreach (var emitter in emitters) {
                var actor = EntityManager.PrepareCage(emitter, battle.gameObject);
                BindCage(emitter, actor, battle.gameObject);
            }
        }
        // Some controllers assign their own Battle Scene reference to authored enemy FSMs
        // outside the controller hierarchy. Only those explicit bindings belong to the attempt.
        foreach (var actor in actions.OfType<SetFsmGameObject>().Where(a => a.setValue.Value == battle.gameObject)
                     .Select(a => battle.Fsm.GetOwnerDefaultTarget(a.gameObject)).Where(g => g &&
                         g.GetComponent<HealthManager>() && !OwnsSource(g.transform)).Distinct())
            Capture(actor.transform, true);
        // Native GetRandomChild can borrow an existing scene-owned death-reset slot.
        foreach (var root in battle.gameObject.scene.GetRootGameObjects()) {
            if (root == _storage) continue;
            foreach (var hp in root.GetComponentsInChildren<HealthManager>(true)) {
                if (hp.transform.IsChildOf(battle.transform) || _sources.Any(s => s.Root == hp.transform)) continue;
                // Some single-guard rooms serialize the controller directly
                // on HealthManager rather than populating a wave in Init.
                if (Component.HealthManagerComponent.NativeBattle(hp) == battle.gameObject)
                    Capture(hp.transform, true);
                else if (hp.GetComponents<PlayMakerFSM>().Any(f => f.FsmStates.Any(s =>
                        s.Actions.Any(a => a is SetHealthManagerReset)))) Capture(hp.transform, false);
            }
        }
    }

    // Trial cages belong to the controller, ordinary emitters to individual
    // waves. Their products are detached roots. Reuse the original slots on retry.
    internal void BindCage(PlayMakerFSM cage, GameObject actor, GameObject battle = null) {
        var group = _sources.FirstOrDefault(s => s.Wave && s.Root && cage.transform.IsChildOf(s.Root));
        if (group == null) return;
        _sources.Add(new Source {
            Root = actor.transform, Cage = System.Array.IndexOf(group.Originals, cage.transform),
            CageGroup = group, CageFsm = cage.FsmName, Battle = battle,
            Originals = actor.GetComponentsInChildren<Transform>(true), Wave = true
        });
    }

    private void Capture(Transform root, bool wave) {
        var template = Object.Instantiate(root.gameObject, _storage.transform, false);
        template.name = root.name;
        RestoreWakeTargets(root, template);
        _sources.Add(new Source { Root = root, Parent = root.parent, Template = template.transform,
            Originals = root.GetComponentsInChildren<Transform>(true), Wave = wave });
    }

    // Both the trial puppet and the retry template can be cloned between
    // AwakenChildren.Awake and Start. Restore the targets before the clone's
    // own Awake samples them, or all dormant Garpedes launch on admission.
    internal static void RestoreWakeTargets(Transform root, GameObject template) {
        var wakes = root.GetComponentsInChildren<AwakenChildren>(true);
        var copies = template.GetComponentsInChildren<AwakenChildren>(true);
        for (var i = 0; i < wakes.Length; i++) {
            var states = Modding.ReflectionHelper.GetField<AwakenChildren, bool[]>(wakes[i], "activeState");
            if (states == null) continue;
            var targets = Modding.ReflectionHelper.GetField<AwakenChildren, List<GameObject>>(copies[i], "awakenTarget");
            for (var j = 0; j < states.Length; j++) {
                if (!states[j] && targets[j] && targets[j].transform.IsChildOf(template.transform))
                    targets[j].SetActive(false);
            }
        }
    }

    internal bool OwnsSource(Transform emitter) => _sources.Any(source =>
        source.Wave && source.Root && emitter.IsChildOf(source.Root));

    // Other waves have authored summon triggers too. Only the emitters
    // actually bound to a detached actor have a separate network release.
    internal bool IsPreparedSummon(Transform emitter) => _sources.Any(source =>
        source.Battle && source.CageGroup.Originals[source.Cage] == emitter);

    internal bool IsTemplate(GameObject obj) => obj.transform.IsChildOf(_storage.transform);

    internal void Bind(Dictionary<ushort, Entity> entities) {
        var ids = entities.Values.Where(e => e.Object.Host).ToDictionary(e => e.Object.Host, e => e.Id);
        foreach (var source in _sources) {
            for (var i = 0; i < source.Originals.Length; i++) {
                var obj = source.Originals[i].gameObject;
                if (ids.TryGetValue(obj, out var id)) {
                    source.Bindings[i] = id;
                    if (source.Wave) {
                        WaveIds.Add(id);
                        entities[id].Health?.SetEncounterMember(true);
                    }
                }
                if (source.Wave && obj.TryGetComponent<EnemyDeathEffects>(out var effects)) {
                    var corpse = Modding.ReflectionHelper.GetField<EnemyDeathEffects, GameObject>(effects, "corpse");
                    if (corpse) {
                        _corpses.Add(corpse);
                        source.Corpses[i] = ids.TryGetValue(corpse, out var corpseId) ? corpseId : null;
                        if (source.Corpses[i].HasValue) WaveIds.Add(corpseId);
                    }
                }
            }
        }
    }

    internal void Rebuild(HashSet<ushort> retired, Dictionary<ushort, Entity> entities,
        OrdinaryTargets targets, bool host) {
        retired.UnionWith(WaveIds);
        foreach (var id in retired) {
            if (!entities.TryGetValue(id, out var entity)) continue;
            // The native Unfurl action creates the captive outside the
            // boss hierarchy. Re-arm its source with no fallen duplicate.
            if (entity.Type == EntityType.VengeflyKing) {
                foreach (var side in new[] { entity.Object.Host, entity.Object.Client }) {
                    if (!side) continue;
                    var control = side.LocateMyFSM("Big Buzzer");
                    if (control) Retire(control.FsmVariables.FindFsmGameObject("Zote")?.Value);
                }
            }
            entity.RetireDetachedParts(true);
            targets.Unbind(entity);
            entity.Destroy();
            Retire(entity.Object.Client);
            Retire(entity.Object.Host);
            entities.Remove(id);
        }
        foreach (var corpse in _corpses) Retire(corpse);
        _corpses.Clear();
        foreach (var source in _sources) {
            if (!source.Wave && !source.Bindings.Values.Any(retired.Contains)) continue;
            if (source.Root) {
                source.Root.SetParent(_storage.transform, true);
                Retire(source.Root.gameObject);
            }
            GameObject fresh;
            if (source.Cage < 0) {
                fresh = Object.Instantiate(source.Template.gameObject, _storage.transform, false);
                fresh.name = source.Template.name;
            } else {
                var cage = source.CageGroup.Originals[source.Cage].gameObject.LocateMyFSM(source.CageFsm);
                fresh = EntityManager.PrepareCage(cage, source.Battle);
            }
            var objects = fresh.GetComponentsInChildren<Transform>(true);
            source.Root = fresh.transform;
            source.Originals = objects;
            source.Root.SetParent(source.Parent, false);
            var bindings = source.Bindings.ToDictionary(p => objects[p.Key].gameObject, p => p.Value);
            foreach (var pair in source.Corpses) {
                var effects = objects[pair.Key].GetComponent<EnemyDeathEffects>();
                effects.PreInstantiate();
                var corpse = Modding.ReflectionHelper.GetField<EnemyDeathEffects, GameObject>(effects, "corpse");
                if (corpse) {
                    _corpses.Add(corpse);
                    if (pair.Value.HasValue) bindings[corpse] = pair.Value.Value;
                }
            }
            foreach (var pair in bindings) {
                if (entities.ContainsKey(pair.Value)) continue;
                // The rebuilt HealthManager needs the leased health path before
                // the arena replaces its old actor set. Its wave ID already exists.
                var rebuilt = new EntityProcessor {
                    GameObject = pair.Key, ReplacementIds = bindings, EncounterSpawn = WaveIds.Contains(pair.Value)
                }.Process();
                foreach (var entity in rebuilt.Entities) {
                    if (host) entity.InitializeHost();
                    else entity.InitializeClient();
                }
            }
        }
    }

    private static void Retire(GameObject obj) {
        if (!obj) return;
        obj.SetActive(false);
        Object.Destroy(obj);
    }

    internal void Dispose() => Object.Destroy(_storage);
}
