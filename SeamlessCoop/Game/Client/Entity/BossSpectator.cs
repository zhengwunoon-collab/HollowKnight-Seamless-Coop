using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Menu;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Client;
using Hkmp.Ui;
using Hkmp.Util;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using Modding;
using UnityEngine;
using UnityEngine.SceneManagement;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    private readonly NetClient _client;
    private readonly SpectatorHud _spectatorHud;
    private readonly System.Func<OrdinaryArena> _arena;
    private readonly IEnumerable<ClientPlayerData> _players;
    private Collider2D _entry;
    private CombatArea _area;
    private PlayMakerFSM _battle;
    private PlayMakerFSM _localIntro;
    private PlayMakerFSM _sentinelScene;
    private PlayMakerFSM _combat;
    private bool _hornetKilled;
    private PlayMakerFSM _wounded;
    private float _followUntil, _nextLanding;
    private bool Sentinel => _content.name == BossRoster.SentinelRoom + "_boss";
    private bool Hornet => Sentinel || _content.name == BossRoster.HornetRoom + "_boss";
    private bool Watchers => _content.name == BossRoster.WatcherRoom + "_boss";
    private bool Lords => _content.name == BossRoster.LordsRoom + "_boss";
    private readonly List<BoxCollider2D> _cage = new();
    private PlayMakerFSM _challenge, _exitGate;
    private PlayMakerFSM _lordsController;
    private readonly List<Component.HealthManagerComponent> _subLords = new();

    internal bool LocalIntroTrigger(Trigger2dEvent action, Collider2D body) {
        var intro = _localIntro && action.Fsm == _localIntro.Fsm;
        var refight = Hornet && action.Fsm.GameObject.name == "Refight Range";
        if (!intro && !refight) return true;
        if (!_client.UpdateManager.Admitted && (ActiveAttempt ||
            refight && _area != null && !_area.Contains(body))) return false;
        var hero = body.GetComponentInParent<HeroController>();
        if (!hero || hero != HeroController.instance || hero.cState.dead) return false;
        if (refight && action.sendEvent?.Name == "ENTER" && !PlayerData.instance.GetBool(Sentinel ? BossRoster.SentinelClear : BossRoster.HornetClear) &&
            (Sentinel ? PlayerData.instance.encounteredHornet : PlayerData.instance.GetInt("hornetGreenpath") >= 4) && !_localIntro && !_client.UpdateManager.Admitted) {
            AdmitInside();
        }
        return true;
    }

    internal bool HornetSignal(SendEventByName action, bool host) {
        if (Sentinel && !host && _wounded && action.Owner.transform.IsChildOf(_wounded.transform) &&
            action.sendEvent.Value == BossRoster.SentinelDialogue && _client.UpdateManager.Admitted) {
            _client.UpdateManager.AddRoomCommand(new EncounterProgress {
                Room = _client.UpdateManager.Room, RetryLease = RetryLease,
                Revision = checked((_attempt?.Revision ?? 0) + 1), State = BossRoster.SentinelDialogue
            });
        }
        if (!Hornet || action.Fsm.Name != "Control" || !action.Owner.name.StartsWith(Sentinel ? "Corpse Hornet Outskirts" : "Corpse Hornet 1")) return false;
        if (action.State.Name == "Blow" && action.sendEvent.Value == "HORNET KILLED") {
            if (Sentinel) {
                _wounded = action.Owner.LocateMyFSM("Control");
                _followUntil = Time.unscaledTime + CorpseFollowSeconds;
                _nextLanding = 0f;
            }
            _hornetKilled = true;
            return true;
        }
        if (action.State.Name != "End" || action.sendEvent.Value != "HORNET LEAVE" || _finished) return false;
        _finished = true;
        OpenTrackedGates();
        if (host) Publish(true);
        Logger.Info("[Boss] Hornet completed native retreat");
        return true;
    }

    // HKMultiplayerMOD EnemySync.CorpseFollows / OwnLogic (MIT). The
    // released actor inherits its slot for a short time, not its combat
    // animation. Launch faces each local Hero. Mirror its horizontal
    // impulse only when facing away from the simulation's launch. Keep
    // the native floor, vertical motion, conversation and departure.
    private const float CorpseFollowSeconds = 5f;

    internal void FollowLanding(EntityUpdate update) {
        if (!_wounded || update.Id != _principalId || Time.unscaledTime >= _followUntil ||
            _wounded.ActiveStateName is not ("In Air" or "Land" or "Can Talk") ||
            !update.UpdateTypes.Contains(EntityUpdateType.Position) ||
            !update.UpdateTypes.Contains(EntityUpdateType.Scale) || !update.Scale.xFlipped ||
            !float.IsFinite(update.Position.X)) return;
        var body = _wounded.transform;
        var scale = body.localScale;
        var turn = scale.x > 0 != update.Scale.xPos;
        if (_wounded.ActiveStateName == "In Air") {
            if (!turn) return;
            var motion = body.GetComponent<Rigidbody2D>();
#if HK_UNITY6
            var velocity = motion.linearVelocity;
            motion.linearVelocity = new Vector2(-velocity.x, velocity.y);
#else
            var velocity = motion.velocity;
            motion.velocity = new Vector2(-velocity.x, velocity.y);
#endif
        }
        if (turn) {
            scale.x = -scale.x;
            body.localScale = scale;
        }
        var position = body.position;
        position.x = update.Position.X;
        body.position = position;
    }

    internal bool IntroWake(SendEventByName action) {
        if (!_localIntro || action.Fsm != _localIntro.Fsm || action.sendEvent.Value !=
            (Sentinel ? "BATTLE START" : "WAKE")) return false;
        // Sentinel's earlier WAKE only activates the scene during dialogue.
        // The native intro can broadcast BG CLOSE before the combat cue admits its
        // initiator. Complete that player's local closure on admission.
        AdmitInside();
        action.Finish();
        return true;
    }
    private GameObject _lastBossTarget;
    private FsmGameObject[] _heroReaders;
    private BossRoster _roster;
    private bool _finished;
    private uint? _confirmedVictory;
    internal void Confirm(EncounterProgress progress, bool live) {
        if (progress is { Activated: true, Remaining: 0 }) {
            _confirmedVictory = progress.RetryLease;
            if (live && progress.RetryLease == RetryLease) {
                _liveVictory = true;
                CompleteAchievement();
            }
        } else if (progress != null && _confirmedVictory < progress.RetryLease) _confirmedVictory = null;
    }

    private EncounterProgress _attempt;
    internal bool ActiveEncounter => _attempt is { Activated: true, Remaining: > 0 };
    private readonly System.Func<ushort> _localPeer;
    private readonly List<Component.HealthManagerComponent> _damageParts = new();
    internal bool ScoresTargets => _client.UpdateManager.BossTargeting;
    internal void TrackDamage(Component.HealthManagerComponent part) {
        part.Encounter = this;
        _damageParts.Add(part);
    }

    internal bool Participant(ushort peer, uint visit) {
        var room = _client.UpdateManager.Room;
        return _roster != null && _roster.Room.Generation == room.Generation && _roster.Room.Visit == room.Visit &&
            _roster.Room.Lease >= RetryLease && _roster.Survivors.Contains((peer, visit));
    }

    internal (ushort Peer, uint Visit)? DamageOwner(int attacker) {
        var peer = attacker == -1 ? _localPeer() : (ushort)attacker;
        if (_roster != null)
            foreach (var survivor in _roster.Survivors)
                if (survivor.Peer == peer && Participant(peer, survivor.Visit)) return survivor;
        return null;
    }

    internal float RecentPoints(ushort peer, uint visit) =>
        _damageParts.Sum(part => part.History?.Points((peer, visit)) ?? 0f);

    internal uint RetryLease => _attempt?.RetryLease ?? 0;
    internal readonly HashSet<ushort> Members = new();
    private readonly Dictionary<string, ushort> _slots = new();
    private readonly HashSet<GameObject> _effects = new();
    private Scene _content;
    private PlayMakerFSM[] _openGates;
    private SendEventByName _deferredClose;
    private bool _remoteStart;
    private bool _trackingTrail;

    // The replica can dispatch the native close through a different FSM
    // instance. Guard the receiving gates as well as the original sender.
    internal bool DeferGate(HutongGames.PlayMaker.Fsm fsm, FsmEvent evt, FsmEventData data) {
        // Refight Wake broadcasts WAKE as well as BG CLOSE. The former raises
        // separate solid walls and a camera lock in the main scene. Preserve
        // the local Knight's own Point cutscene before combat admission.
        if (evt.Name == "WAKE" && _sentinelScene && fsm == _sentinelScene.Fsm &&
            !_client.UpdateManager.Admitted && (!_localIntro || _localIntro.ActiveStateName != "Point")) return true;
        // Only a live participant in this attempt may wake an automatic fight.
        if (_rematch != null && _combat && fsm == _combat.Fsm &&
            (evt.Name == "ATTACK" && _combat.ActiveStateName == "Hero Range?" ||
             evt.Name == "BATTLE START" && _singleRoom == BossRoster.VesselRoom &&
             _combat.ActiveStateName == "Waiting")) return !ActiveAttempt;
        // Only the actor locking the Knight inside its arena may interrupt
        // controls. Keep the native ROAR EXIT and all non-arena events.
        if (_entryPlatform && evt.Name == "ROAR ENTER" && fsm.Name == "Roar Lock" &&
            fsm.GameObject == HeroController.instance.gameObject) return true;
        if (evt.Name == "ROAR ENTER" && fsm.Name == "Roar Lock" && _area != null && ActiveAttempt &&
            !_client.UpdateManager.Admitted && HeroController.instance is { } hero &&
            hero && fsm.GameObject == hero.gameObject && !hero.cState.dead &&
            hero.GetComponent<Collider2D>() is { isActiveAndEnabled: true } body && !_area.Contains(body))
            return true;
        // An Inert ghost skipped Set Convos. A party battle may wake the
        // fighter but must not reveal a hollow prompt or allow absorption
        // without the original Knight's Dream Nail.
        if (evt.Name == "GHOST DEFEAT" && _ghost && fsm.GameObject == _ghost.gameObject &&
            !PlayerData.instance.GetBool("hasDreamNail")) return true;
        if (evt.Name == "DREAM GATE CLOSE" && (BossRoster.DreamRematch(_singleRoom) || BossRoster.Warrior(_singleRoom)) &&
            !_client.UpdateManager.Admitted && _openGates.Any(gate => gate && gate.Fsm == fsm)) return true;
        if (evt.Name != "BG CLOSE" || _client.UpdateManager.Admitted || _openGates == null ||
            !_openGates.Any(gate => gate && gate.Fsm == fsm)) return false;

        // Adapted from HKMultiplayerMOD FsmStateSync f982e76b (MIT).
        // Preserve local one-way triggers behind the Knight. An encounter
        // broadcast cannot close the whole approach on a late arrival.
        var sender = data != null ? data.SentByFsm : HutongGames.PlayMaker.Fsm.EventData?.SentByFsm;
        return sender == null || sender.Name != "Close" || !sender.GameObject ||
            !sender.GameObject.name.StartsWith("Gate Closer", System.StringComparison.Ordinal);
    }

    internal bool DeferClose(SendEventByName action) {
        if (action.sendEvent.Value != "BG CLOSE") return false;
        if (_combat && action.Fsm == _combat.Fsm && !_client.UpdateManager.Admitted) {
            action.Finish();
            return true;
        }
        if (!_remoteStart || action.Fsm != _battle.Fsm) return false;
        _deferredClose = action;
        action.Finish();
        return true;
    }

    internal void TrailUpdate(On.HutongGames.PlayMaker.Actions.SpawnObjectFromGlobalPoolOverTimeV2.orig_OnUpdate orig,
        SpawnObjectFromGlobalPoolOverTimeV2 action) {
        var previous = _trackingTrail;
        _trackingTrail = _effects.Contains(action.Owner);
        try { orig(action); } finally { _trackingTrail = previous; }
    }

    internal GameObject PoolSpawn(On.ObjectPool.orig_Spawn_GameObject_Transform_Vector3_Quaternion orig,
        GameObject prefab, Transform parent, Vector3 position, Quaternion rotation) {
        var instance = orig(prefab, parent, position, rotation);
        ObservationClient.Instance?.Partners.Pets.OnPoolSpawn(prefab, instance);
        ObservationClient.Instance?.TrackShot(instance);
        if (_trackingTrail && instance) _effects.Add(instance);
        return instance;
    }

    private static string AuthoredPath(Transform node) =>
        node.parent ? AuthoredPath(node.parent) + "/" + node.name : node.name;

    internal Dictionary<GameObject, ushort> ReplacementSlots(Scene content) {
        if (content == _content && Watchers) return WatcherSlots();
        if (content != _content || _slots.Count == 0) return null;
        return content.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true))
            .Where(t => _slots.ContainsKey(AuthoredPath(t))).ToDictionary(t => t.gameObject, t => _slots[AuthoredPath(t)]);
    }

    internal bool OwnsAuthoredActor(GameObject actor) => _battle && actor.transform.IsChildOf(_battle.transform) ||
        BossRoster.Warrior(_singleRoom) && (_combat && _combat.gameObject == actor ||
            _rematch?.OwnsSource(actor.transform) == true);

    internal void BindMembers(Scene content, IEnumerable<Entity> entities) {
        if (content != _content || !_client.UpdateManager.BossRetry) return;
        foreach (var entity in entities.Where(e => e.Object.Host && e.Object.Host.scene == content)) {
            if (_trial != null && _rematch != null && !_rematch.WaveIds.Contains(entity.Id)) continue;
            if (_singleRoom != null) {
                if (_combat && entity.Object.Host == _combat.gameObject && entity.Health != null) {
                    _principal = entity.Health;
                    _principalId = entity.Id;
                    _ascent = entity.Ascent;
                    if (_singleRoom == BossRoster.BuzzerRoom)
                        _releaseCaptive = entity.Object.Client.LocateMyFSM("Big Buzzer")
                            .GetFirstAction<CreateObject>("Unfurl");
                }
                else if (BossRoster.NativeBattle(_singleRoom) && content == UnityEngine.SceneManagement.SceneManager.GetActiveScene() &&
                    !_rematch.OwnsSource(entity.Object.Host.transform)) continue;
                else if (_singleRoom == BossRoster.VesselRoom && entity.Type != EntityType.BrokenVesselCorpse) continue;
            }
            if (Guardian) {
                if (entity.Type is EntityType.CrystalGuardian or EntityType.EnragedGuardian) _guardianHealth = entity.Health;
                else if (entity.Type != EntityType.CrystalGuardianLaser) continue;
            }
            if (entity.Type == EntityType.MantisLord && entity.Object.Host.transform.parent.name == "Battle Sub") {
                var group = entity.Object.Host.transform.parent;
                _lordsController = group.parent.gameObject.LocateMyFSM("Battle Control");
                _subLords.Add(entity.Health);
            }
            if (Sentinel && entity.Type == EntityType.Hornet) _principalId = entity.Id;
            if (Watchers && entity.Type == EntityType.WatcherKnight) _watchers[entity.Id] = entity;
            if (Lords && entity.Type == EntityType.MantisLordCage) {
                foreach (var side in new[] { entity.Object.Host, entity.Object.Client }) {
                    var walls = side.transform.Find("Colliders");
                    if (walls) _cage.AddRange(walls.GetComponents<BoxCollider2D>());
                }
            }
            _slots[AuthoredPath(entity.Object.Host.transform)] = entity.Id;
            Members.Add(entity.Id);
        }
    }

    internal void TrackShot(ushort emitter, GameObject shot) {
        if (Members.Contains(emitter)) _effects.Add(shot);
    }
    internal void Recycled(GameObject shot) => _effects.Remove(shot);

    private void OpenTrackedGates() {
        if (_openGates == null) return;
        foreach (var gate in _openGates)
            if (gate && gate.ActiveStateName is not ("Opened" or "Open" or "Quick Open"))
                gate.SendEvent(BossRoster.Warrior(_singleRoom) ? "DREAM GATE OPEN" : "BG OPEN");
    }

    // A departing simulator can transfer the room before anyone has entered
    // the new fight. There is no active attack or stunned head to resume.
    internal void PreparePromotion(Dictionary<ushort, Entity> entities, OrdinaryTargets targets) {
        if (_singleRoom == BossRoster.Champion && _rematch != null && !_finished &&
            _attempt is { RetryLease: > 0, Activated: false, Members.Length: 0 } && !ActiveAttempt) {
            Bars.Clear();
            _damageParts.Clear();
            RebuildChampion(entities, targets, true);
        }
    }

    private void RebuildChampion(Dictionary<ushort, Entity> entities, OrdinaryTargets targets, bool host) {
        // The encounter inventory also contains scene-owned emitters.
        // Only replace the captured hierarchy, including its detached terrain.
        _rematch.Rebuild(new HashSet<ushort>(), entities, targets, host);
        _combat = _rematch.WaveActors.First(h => h.name == "False Knight Dream").gameObject.LocateMyFSM("FalseyControl");
        if (_starter && _starter.ActiveStateName != "Detect") _starter.SetState("Detect");
        BindMembers(_content, entities.Values);
    }

    internal void Restart(EncounterProgress progress, Dictionary<ushort, Entity> entities, OrdinaryTargets targets, bool host) {
        var content = _content;
        // RetryArena has already validated a newer retry lease. Its revision
        // can tie a local Publish still in flight when the last Knight fell.
        _attempt = progress;
        // ShowDreamKnight restores the body before native travel. Keep the
        // defeated visit out of the new roster, even on an active trigger.
        // A living Knight still approaching a dream must remain eligible.
        if (_killCounter || (BossRoster.DreamRematch(_singleRoom) || _singleRoom == BossRoster.Nightmare) &&
            HeroController.instance && HeroController.instance.cState.dead) _finished = true;
        _roster = null;
        _liveVictory = _awardSent = false;
        _damageParts.Clear();
        _cage.Clear();
        _lordsController = null;
        _subLords.Clear();
        _watchers.Clear();
        _challenge = _exitGate = null;
        if (!content.IsValid() || !content.isLoaded) return;
        // A main room must only reset its captured actors. Never unload its
        // gameplay scene, even when a late snapshot arrived before binding.
        if (_rematch == null && content == UnityEngine.SceneManagement.SceneManager.GetActiveScene()) return;
        if (_sentinelScene && _sentinelScene.ActiveStateName == "Active") _sentinelScene.SendEvent("BATTLE END");
        _battle = null;
        _localIntro = null;
        _combat = null;
        ClearSanctum();
        _hornetKilled = false;
        _wounded = null;
        _entry = null;
        // The Vessel trigger and gate stay in the live room across retries.
        // Only additive encounters and rebuilt Guardian ranges replace their bounds.
        if (_rematch == null) _area = null;
        // The defeated simulator can still author updates on the new lease
        // until native dream travel completes. Reset its actors as well, but
        // never send another admission from the departing Knight.
        if (!BossRoster.DreamRematch(_singleRoom)) _finished = false;
        _lastBossTarget = null;
        Bars.Clear();
        foreach (var shot in _effects.ToArray()) if (shot && shot.activeInHierarchy) shot.Recycle();
        _effects.Clear();
        if (_rematch != null) {
            // Only undo the battle closure. The authored Quick/Double Close
            // gate to the shard stays shut until the native victory broadcast.
            if (_trial != null) {
                ResetTrial(entities, targets, host);
                return;
            }
            foreach (var gate in _openGates)
                if (gate && gate.ActiveStateName == "Close 2") gate.SendEvent("BG OPEN");
            if (BossRoster.Warrior(_singleRoom)) OpenTrackedGates();
            if (_singleRoom == BossRoster.Champion) {
                RebuildChampion(entities, targets, host);
                return;
            }
            _rematch.Rebuild(new HashSet<ushort>(Members), entities, targets, host);
            var body = _rematch.WaveActors.Single().gameObject;
            if (_singleRoom == BossRoster.VesselRoom) {
                LocateVessel(body.LocateMyFSM("IK Control"));
                if (_starter) _starter.SetState("Detect");
            } else if (BossRoster.Warrior(_singleRoom)) {
                LocateWarrior(body, Speaker(content));
            } else if (BossRoster.NativeBattle(_singleRoom)) {
                LocateNativeActor(body);
                if (_starter) {
                    var detect = _singleRoom is BossRoster.GruzRoom or BossRoster.MawlekRoom;
                    // The native controller can mark the battle before the adds
                    // are cleared. A validated retry must also reset what the
                    // controller will persist on exit, not just the live actor.
                    if (detect && !progress.Activated &&
                        _starter.FsmVariables.FindFsmBool("Activated") is { Value: true } activated &&
                        SaveDataMapping.BattleFlags.TryGetValue(SaveDataMapping.BattleKey(_singleRoom), out var field) &&
                        !PlayerData.instance.GetBoolInternal(field) &&
                        _starter.TryGetComponent<PersistentBoolItem>(out var persistence)) {
                        activated.Value = false;
                        persistence.SaveState();
                    }
                    _starter.SetState(detect ? "Detect" : "Init");
                }
            } else LocateGuardian(body.LocateMyFSM("Beam Miner"));
            BindMembers(content, entities.Values);
            return;
        }
        if (_starter && _singleRoom == BossRoster.DefenderRoom) _starter.SetState("Idle");
        if (_starter && _singleRoom == BossRoster.Tent) {
            _starter.enabled = true;
            _starter.SetState("Init");
        }
        ClearSingle();
        _guardianHealth = null;
        _guardianBattle = null;
        foreach (var id in Members) {
            if (!entities.TryGetValue(id, out var entity)) continue;
            targets.Unbind(entity);
            entity.RetireDetachedParts(true);
            entity.Destroy();
            if (entity.Object.Client) {
                entity.Object.Client.SetActive(false);
                Object.Destroy(entity.Object.Client);
            }
            entities.Remove(id);
        }
        Members.Clear();
        foreach (var root in content.GetRootGameObjects()) root.SetActive(false);
        var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        var visit = _client.UpdateManager.Room.Visit;
        OpenTrackedGates();
        _openGates = null;
        _deferredClose = null;
        var name = content.name;
        UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(content).completed += _ => {
            if (_client.IsConnected && active == UnityEngine.SceneManagement.SceneManager.GetActiveScene() &&
                visit == _client.UpdateManager.Room.Visit && (WarriorEssence.Field(active.name) is { } field
                    ? PlayerData.instance.GetInt(field) == 0 : active.name == BossRoster.Tent
                    ? PlayerData.instance.grimmChildLevel == 2 : SaveDataMapping.BattleKey(active.name) is { } key
                    ? !SaveDataMapping.BattleCleared(key) : !PlayerData.instance.GetBool(BossRoster.ClearFlag(active.name))))
                UnityEngine.SceneManagement.SceneManager.LoadSceneAsync(name, LoadSceneMode.Additive);
        };
        Logger.Info($"[Boss] rearm native scene={name} retry={RetryLease} registered={_slots.Count}");
    }

    internal void Observe(EncounterProgress progress, bool arriving = false) {
        if (arriving && progress is { Activated: false, State: ChainProgress })
            _chainHistory = progress.Remaining;
        if (arriving && progress is { Activated: false, Members.Length: > 0 }) {
            RestoreCaptive();
            _ascent?.PrepareArrival();
            if (_killCounter && progress.Remaining > 0) _joinedOrdeal = true;
        }
        if (progress != null && (_attempt == null || progress.Revision > _attempt.Revision)) _attempt = progress;
    }

    internal void Publish(bool completed, string phase = null, int remaining = 0) {
        if ((!_battle && !_combat && !_godhome && !((Hornet || Sanctum || Guardian || _singleRoom != null) && completed)) || _attempt?.Activated == true || !_client.UpdateManager.BossRetry) return;
        var state = phase ?? ((Guardian || _singleRoom != null) && completed ? BossRoster.GuardianEnd :
            BossRoster.Repeatable(_singleRoom) && _starter ? _starter.ActiveStateName :
            Sanctum && completed ? BossRoster.SoulEnd : Hornet && completed ? BossRoster.HornetRetreat :
            BossRoster.NativeBattle(_singleRoom) && _starter ? _starter.ActiveStateName : (_battle ? _battle : _combat).ActiveStateName);
        if (string.IsNullOrEmpty(state)) return;
        _attempt = new EncounterProgress { Room = _client.UpdateManager.Room, RetryLease = RetryLease,
            Revision = checked((_attempt?.Revision ?? 0) + 1), State = state, Remaining = remaining,
            Members = !BossRoster.NativeBattle(_singleRoom) || _principal == null ? Members.ToArray() : Members.OrderBy(id => id != _principalId).ToArray(),
            Activated = completed };
        _client.UpdateManager.AddRoomCommand(_attempt);
    }
    internal BossHealthBars Bars { get; } = new();

    internal BossSpectator(NetClient client, IEnumerable<ClientPlayerData> players, System.Func<ushort> localPeer, System.Func<OrdinaryArena> arena, Keybinds keybinds) {
        _spectatorHud = new SpectatorHud(keybinds);
        _arena = arena;
        _localPeer = localPeer;
        _client = client;
        _players = players;
    }

    internal void Bind(string room, Scene content) {
        if (!_client.UpdateManager.BossParticipants || !BossRoster.SupportsAdmission(room) || content.name != room + "_boss") return;
        if (room == BossRoster.Tent) {
            BindTroupe(room, content);
            return;
        }
        if (BossRoster.SingleBoss(room)) {
            BindSingle(room, content);
            return;
        }
        if (room == BossRoster.GuardianRoom) {
            BindGuardian(content);
            return;
        }
        if (room == BossRoster.SoulRoom) {
            BindSanctum(content);
            return;
        }
        if (BossRoster.HornetFight(room)) {
            if (!_client.UpdateManager.HornetAdmission) return;
            var fsms = content.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<PlayMakerFSM>(true)).ToArray();
            _localIntro = fsms.FirstOrDefault(fsm => fsm.FsmName == "Encounter" && fsm.FsmStates.Any(state => state.Name == "Start Fight"));
            _combat = fsms.FirstOrDefault(fsm => fsm.FsmName == "Control" && fsm.FsmStates.Any(state => state.Name == "Refight Ready"));
            if (!_combat) return;
            _content = content;
            var mainFsms = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<PlayMakerFSM>(true)).ToArray();
            _openGates = mainFsms.Where(fsm => fsm.FsmName == "BG Control").ToArray();
            if (Sentinel) _sentinelScene = mainFsms.FirstOrDefault(fsm => fsm.name == "Battle Scene" && fsm.FsmName == "FSM");
            var region = _localIntro ? _localIntro.GetComponent<Collider2D>() :
                fsms.FirstOrDefault(fsm => fsm.name == "Refight Range")?.GetComponent<Collider2D>();
            _area = new CombatArea(region, _openGates, _combat.transform.position);
            return;
        }
        var battle = content.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<PlayMakerFSM>(true))
            .FirstOrDefault(f => f.FsmName == "Battle Control");
        if (!battle) return;
        _content = content;
        _battle = battle;
        if (room == BossRoster.LordsRoom) {
            var cage = battle.transform.Find("mantis_cage_down");
            var prompt = battle.transform.Find("Challenge Prompt");
            _challenge = prompt.gameObject.LocateMyFSM("Challenge Start");
            var gate = GameObject.Find("deepnest_mantis_gate");
            if (gate) _exitGate = gate.LocateMyFSM("Gate Control");
            var walls = cage.Find("Colliders").GetComponents<BoxCollider2D>();
            var control = cage.gameObject.LocateMyFSM("Cage Control");
            var travel = control.ActiveStateName == "Idle" ?
                control.GetFirstAction<iTweenMoveBy>("Descend").vector.Value : Vector3.zero;
            _area = new CombatArea(walls, prompt.position, travel);
            Logger.Info($"[Boss] cage start={control.ActiveStateName} position={cage.position} travel={travel}");
            return;
        }
        _entry = battle.GetComponent<Collider2D>();
        if (Watchers) {
            _openGates = content.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<PlayMakerFSM>(true))
                .Where(f => f.FsmName == "BG Control").ToArray();
            _chandelier = GameObject.Find("chandelier")?.LocateMyFSM("Control");
            _area = new CombatArea(_entry, _openGates, battle.transform.position);
            return;
        }
        _heroReaders = battle.GetComponentsInChildren<PlayMakerFSM>(true)
            .Select(f => f.FsmVariables.FindFsmGameObject("Hero")).Where(v => v != null).ToArray();
    }

    private bool ActiveAttempt => !_finished && !_hornetKilled && _roster is { Survivors.Length: > 0 } &&
        _roster.Room == _client.UpdateManager.Room;

    // A confirmed live encounter supersedes its local intro. A second Knight
    // can have started reading just before the first Knight finished. Like
    // HKMultiplayerMOD FsmStateSync (MIT), release only the interrupted box.
    // Do not wait for the room or replay the leap, wake or combat trigger.
    private void RetireIntro(HeroController hero) {
        if (!_localIntro || !_localIntro.isActiveAndEnabled ||
            _localIntro.FsmVariables.FindFsmGameObject("Boss") is not { } link ||
            link.Value && link.Value != _combat.gameObject) return;
        var state = _localIntro.ActiveStateName;
        if (state is "Pause" or "Init" or "Destroy") return;
        if (state is "Point" or "Box Up" or "Dialogue" or "Box Down" or
            "Box Down 2" or "Turn" or "Idle Pause" or "Blizzard Start" or "Box Up 2" or "Dialogue 2") {
            if (state is "Dialogue" or "Dialogue 2") EntityManager.CancelDialoguePage();
            // Cancel can already have taken CONVO_FINISH to Box Down. Run
            // only the native release actions, not their outgoing transitions.
            if (_localIntro.ActiveStateName is "Box Up" or "Dialogue" or "Box Up 2" or "Dialogue 2")
                _localIntro.SetState("Box Down");
            if (hero && !hero.cState.dead && PlayerData.instance.health > 0) {
                foreach (var action in _localIntro.GetState("Set Hero Active").Actions)
                    if (action.Enabled) action.OnEnter();
            }
        }
        // Retain the native rematch scenery (wind and snow in Kingdom's
        // Edge). Keep the trigger alive but disabled for the arena bounds.
        foreach (var action in _localIntro.GetState("Destroy").Actions)
            if (action.Enabled && action is not DestroySelf) action.OnEnter();
        _localIntro.gameObject.SetActive(false);
    }

    private void JoinActiveFight() {
        if (!ActiveAttempt || _area == null) return;
        var hero = HeroController.instance;
        RetireIntro(hero);
        if (_client.UpdateManager.Admitted || !hero || hero.cState.dead ||
            global::GameManager.instance.IsInSceneTransition || !_area.Contains(hero.GetComponent<Collider2D>())) return;
        AdmitInside();
    }

    private void AdmitInside() {
        _client.UpdateManager.AdmitToArena();
        if (_sentinelScene && _sentinelScene.ActiveStateName == "Inactive" && _client.UpdateManager.Admitted)
            _sentinelScene.SendEvent("WAKE");
        if (_deferredClose != null) {
            _deferredClose.OnEnter();
            _deferredClose = null;
        } else if (_openGates != null) {
            foreach (var gate in _openGates)
                if (gate && (gate.ActiveStateName is "Opened" or "Quick Open" or "Open" ||
                    (Sentinel || BossRoster.NativeBattle(_singleRoom)) && gate.ActiveStateName is "Init" or "Ini")) gate.SendEvent("BG CLOSE");
        }
    }

    private bool VictoryReady => _finished && (Hornet || Lords || Watchers || Sanctum || Guardian || _singleRoom != null ||
        _battle && _battle.ActiveStateName == "End" && PlayerData.instance.falseKnightDefeated);

    // HKMultiplayerMOD FsmStateSync.CloseChallengePrompts (MIT). A late entrant
    // has the live actors but missed the initial, deliberately transient challenge.
    private void RestoreChallenge() {
        if (_challenge && _challenge.ActiveStateName is "Idle 2" or "In Range" or "In Range Turns") {
            var trigger = _challenge.GetComponent<Collider2D>();
            if (trigger && trigger.enabled) {
                trigger.enabled = false;
                var arrow = _challenge.FsmVariables.FindFsmGameObject("Prompt")?.Value;
                if (arrow) arrow.GetComponent<PlayMakerFSM>()?.SendEvent("DOWN");
                if (_challenge.ActiveStateName != "Idle 2") _challenge.SetState("Idle 2");
            }
        }
        // Replay only the receiver state. Broadcasting MLORD CHALLENGE here
        // would restart the throne sequence and steal control from the entrant.
        if (_exitGate && _exitGate.ActiveStateName == "Idle") _exitGate.SetState("Challenge");
    }

    // Cold snapshots hide dead actors without playing their death events. The
    // native counter covers only Battle Sub (two Lords or three Sisters).
    // Leave RETURN, the bow and the arena exit to its ordered comparisons.
    internal void RestoreBattleCount() {
        if (!_lordsController) return;
        var remaining = _lordsController.FsmVariables.GetFsmInt("Battle Enemies");
        var alive = _subLords.Count(part => !part.IsTerminal);
        if (remaining.Value <= alive) return;
        remaining.Value = alive;
        if (alive == 0 && _lordsController.ActiveStateName == "Idle") _lordsController.SendEvent("KILL1");
    }

    internal void Update(bool host) {
        ReportVitals();
        if (_ghost) ObserveAbsorption();
        // The world clear precedes the final native corpse animation. Retire the HUD
        // immediately; the battle FSM still owns its gates and terminal action.
        if (_battle && !Lords && !Watchers && PlayerData.instance.falseKnightDefeated) Bars.Clear();
        else Bars.Update(host, !_finished && !_hornetKilled && _client.UpdateManager.Admitted, ShowingSpectatorControls);
        var arena = _arena();
        if (_client.UpdateManager.VictoryRevival && _client.UpdateManager.Admitted &&
            HeroController.instance && !HeroController.instance.cState.dead &&
            _confirmedVictory == (arena?.AttemptLease ?? RetryLease) &&
            (arena?.VictoryReady ?? VictoryReady))
            _client.UpdateManager.ResetArenaParticipation();
        if (_godhome) {
            UpdateGodhome(host);
            return;
        }
        if (_trial != null) {
            UpdateTrial(host);
            return;
        }
        if (BossRoster.DreamRematch(_singleRoom)) {
            UpdateDream(host);
            return;
        }
        if (BossRoster.Troupe(_singleRoom)) {
            UpdateTroupe(host);
            return;
        }
        if (_singleRoom is Finale.Core or Finale.Dream) {
            UpdateFinale(host);
            return;
        }
        if (_singleRoom != null) {
            UpdateSingle(host);
            return;
        }
        if (Guardian) {
            UpdateGuardian(host);
            return;
        }
        if (Sanctum) {
            UpdateSanctum(host);
            return;
        }
        if (host && _wounded && Time.unscaledTime < _followUntil && Time.unscaledTime >= _nextLanding &&
            _wounded.ActiveStateName is "In Air" or "Land" or "Can Talk") {
            _nextLanding = Time.unscaledTime + 0.15f;
            var corpse = _wounded.transform;
            var updates = _client.UpdateManager;
            updates.UpdateEntityPosition(_principalId, new Hkmp.Math.Vector2(corpse.position.x, corpse.position.y));
            updates.UpdateEntityScale(_principalId, new EntityUpdate.ScaleData {
                origin = true, x = true, xFlipped = true, xScale = corpse.localScale.x
            });
        }
        // Replay the native retreat on idle copies, never skip an in-progress local conversation.
        if (Sentinel && !_finished && _wounded && _wounded.ActiveStateName == "Can Talk" &&
            _attempt?.State is BossRoster.SentinelDialogue or BossRoster.HornetRetreat &&
            !_wounded.GetComponentsInChildren<PlayMakerFSM>().Any(f => f.FsmName == "Conversation Control" &&
                f.ActiveStateName is not ("Idle" or "End")))
            _wounded.SendEvent(BossRoster.SentinelDialogue);
        if (_combat && host && _roster is { Survivors.Length: > 0 } present &&
            present.Room == _client.UpdateManager.Room && _combat.ActiveStateName is "Inert" or "Refight Ready") {
            // The caller of Start Fight can be a guest. Persist its native
            // rematch flag on the simulator at the same boundary.
            if (Sentinel && _combat.ActiveStateName == "Inert")
                PlayerData.instance.SetBool(nameof(PlayerData.encounteredHornet), true);
            _combat.SendEvent(Sentinel && _combat.ActiveStateName == "Inert" ? "BATTLE START" : "WAKE");
        }
        if (_combat && host && _client.UpdateManager.BossRetry && !_hornetKilled &&
            _roster is { Survivors.Length: > 0 } && Members.Count != 0 &&
            (_attempt == null || _attempt.Members.Length == 0)) Publish(false);
        JoinActiveFight();
        if (!_battle) return;
        if (Watchers) {
            UpdateWatchers(host);
            return;
        }
        if (Lords) {
            if (ActiveAttempt && _cage.Any(wall => wall && wall.isActiveAndEnabled)) RestoreChallenge();
            // Only the local Knight may enter through an already descended cage.
            // Never turn off the shared collider used by the native fight.
            var knight = HeroController.instance;
            if (knight && knight.TryGetComponent<Collider2D>(out var knightBody) && knightBody.isActiveAndEnabled) {
                var outside = !_client.UpdateManager.Admitted && !_finished;
                foreach (var wall in _cage)
                    if (wall && wall.isActiveAndEnabled && Physics2D.GetIgnoreCollision(knightBody, wall) != outside)
                        Physics2D.IgnoreCollision(knightBody, wall, outside);
            }
            if (host && ActiveAttempt && Members.Count != 0 && (_attempt == null || _attempt.Members.Length == 0))
                Publish(false);
            if (!_finished && _battle.ActiveStateName == BossRoster.LordsEnd &&
                _battle.FsmVariables.GetFsmInt("Battle Enemies").Value == 0 && PlayerData.instance.defeatedMantisLords) {
                _finished = true;
                if (_exitGate && _exitGate.ActiveStateName == "Challenge") _exitGate.SendEvent("MLORD GATE OPEN");
                if (host) Publish(true);
            }
            return;
        }
        if (host && _client.UpdateManager.BossRetry && Members.Count != 0 &&
            (_attempt == null || _attempt.Members.Length == 0) && !string.IsNullOrEmpty(_battle.ActiveStateName)) Publish(false);
        var hero = HeroController.instance;
        if (_client.UpdateManager.BossRetry && _battle.ActiveStateName == "Detect") {
            _openGates ??= UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(g => g.GetComponentsInChildren<PlayMakerFSM>(true))
                .Where(g => g.FsmName == "BG Control" && g.ActiveStateName == "Opened").ToArray();
            _area ??= new CombatArea(_entry, _openGates, _battle.transform.position);
            JoinActiveFight();
            if (host && !_client.UpdateManager.Admitted && _roster is { Survivors.Length: > 0 } current &&
                current.Room == _client.UpdateManager.Room) {
                _remoteStart = true;
                try { _battle.SendEvent("START"); } finally { _remoteStart = false; }
            }
        }
        if (!ScoresTargets && host && hero && _roster is { } roster && (hero.cState.dead && roster.Dead ||
            _client.UpdateManager.BossRetry && !_client.UpdateManager.Admitted) &&
            roster.Room == _client.UpdateManager.Room && roster.Survivors.Length == 1) {
            var sole = LivingPlayer(roster.Survivors[0]);
            if (sole != null) {
                foreach (var reader in _heroReaders)
                    if (reader.Value == hero.gameObject || (_lastBossTarget && reader.Value == _lastBossTarget))
                        reader.Value = sole.PlayerObject;
                _lastBossTarget = sole.PlayerObject;
            }
        }
        if (ActiveAttempt || !_entry || !_entry.enabled || !hero || hero.cState.dead || _client.UpdateManager.Admitted) return;
        var body = hero.GetComponent<Collider2D>();
        // Detect can already have broadcast BG CLOSE before this frame's
        // admission. Close the local gates just as for a late arrival.
        if (body && body.isActiveAndEnabled && _entry.Distance(body).isOverlapped) AdmitInside();
    }

    private ClientPlayerData LivingPlayer((ushort Peer, uint Visit) key) =>
        _players.FirstOrDefault(p => p.Id == key.Peer && p.RoomVisit == key.Visit && p.LiveBody);

    internal bool Apply(BossRoster roster) {
        if (_roster != null && roster.Room == _roster.Room && roster.Revision <= _roster.Revision) return false;
        _roster = roster;
        CompleteAchievement();
        if (roster.Dead && !_carryingDeath && _return == null && !_client.UpdateManager.Admitted &&
            HeroController.instance && !HeroController.instance.cState.dead &&
            roster.Room == _client.UpdateManager.Room && _confirmedVictory == null)
            ResumeSpectator(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        Logger.Info($"[Boss] roster visit={roster.Room.Visit} lease={roster.Room.Lease} rev={roster.Revision} dead={roster.Dead} living={roster.Survivors.Length}");
        return true;
    }

    internal bool Finished(EntityType type) =>
        _finished && _singleRoom == null && type is EntityType.FalseKnight or EntityType.FalseKnightHead ||
        _hornetKilled && type == EntityType.Hornet;

    internal void Finish(bool replica) {
        if (!_battle || _finished) return;
        _finished = true;
        Bars.Clear();
        // On the simulator the native shell decrements its parent's battle counter.
        // The replica receives the final shell death action on a detached object.
        if (_battle.ActiveStateName == "Detect") {
            // A returning Knight can miss START but still have gates closed by
            // the broken wall. Detect ignores END. The terminal shell event
            // authorizes the native cleanup without replaying the encounter.
            _battle.SetState("End Wait");
        } else if (replica && _battle.ActiveStateName is "Start" or "Kill Zombies") {
            _battle.SendEvent("END");
        }
        Logger.Info($"[Boss] final death delivered replica={replica} battle={_battle.ActiveStateName}");
    }

    internal void Clear() {
        EndMatchView();
        StopWatching();
        Bars.Clear();
        _cage.Clear();
        _lordsController = null;
        _subLords.Clear();
        _watchers.Clear();
        _challenge = _exitGate = null;
        _deferredClose = null;
        _openGates = null;
        _confirmedVictory = null;
        _liveVictory = _awardSent = false;
        _rematch?.Dispose();
        _rematch = null;
        ClearGodhome();
        ClearSingle();
        _guardianHealth = null;
        _guardianBattle = null;
        _trial = null;
        _mimicBottle = null;
        _bottleBroken = false;
        _trialGate = null;
        _trialCentre = null;
        _trialEntered = false;
        _content = default;
        _localIntro = null;
        _sentinelScene = null;
        _combat = null;
        ClearSanctum();
        _hornetKilled = false;
        _wounded = null;
        _slots.Clear();
        _damageParts.Clear();
        _effects.Clear();
        _attempt = null;
        _chains = null;
        _chainHistory = null;
        Members.Clear();
        _finished = false;
        _battle = null;
        _lastBossTarget = null;
        _entry = null;
        _area = null;
        _roster = null;
        _heroReaders = null;
    }

    // Revive.FindStanding (HKMultiplayerMOD, MIT) prefers a live, same-room
    // survivor. Use the existing M12 selector for both views, with separate
    // eligibility. A living camera never enters the death coroutine.
    private ClientPlayerData SelectTarget(IEnumerable<ClientPlayerData> eligible, GameObject following, bool paused,
        ClientPlayerData watching = null) {
        var current = eligible.FirstOrDefault(p => watching == null ? p.PlayerObject == following : p == watching);
        if (current == null) return eligible.FirstOrDefault();
        if (paused || UiManager.InternalChatBox.IsOpen) return current;
        var direction = _spectatorHud.ReadDirection();
        if (direction == 0) return current;
        var ordered = eligible.OrderBy(p => p.Id).ToArray();
        var index = System.Array.IndexOf(ordered, current);
        return ordered[(index + direction + ordered.Length) % ordered.Length];
    }

    private static void Follow(CameraTarget target, Transform actor) =>
        ReflectionHelper.SetField(target, "heroTransform", actor);

    // A distant participant has never entered the corpse's camera trigger.
    // Follow the actual performance within the existing arena camera bounds.
    private static IEnumerator FollowCorpse(CameraTarget target, PlayMakerFSM corpse) {
        var original = ReflectionHelper.GetField<CameraTarget, Transform>(target, "heroTransform");
        var hero = HeroController.instance;
        var vignette = hero.vignette.transform;
        var origin = vignette.localPosition;
        try {
            Follow(target, corpse.transform);
            vignette.position += (Vector3) (Vector2) (corpse.transform.position - hero.transform.position);
            while (target && corpse && corpse.isActiveAndEnabled && !global::GameManager.instance.IsInSceneTransition)
                yield return null;
        } finally {
            if (target && original) Follow(target, original);
            if (vignette) vignette.localPosition = origin;
        }
    }

    internal ClientPlayerData Watching { get; private set; }
    internal bool ShowingSpectatorControls => _spectatorHud.Visible;
    internal bool Resolved => _confirmedVictory == (_arena()?.AttemptLease ?? RetryLease) && !LocalParticipation;
    // Includes the interval before the roster arrives and the death handoff even with no HUD.
    internal bool LocalParticipation => _client.UpdateManager.Admitted || _carryingDeath;
    private CameraTarget _view;
    private Transform _originalFollow;
    private CameraLockArea[] _cameraAreas;
    private ViewLighting _lighting;

    // HKMultiplayerMOD PartnerDarkness.Update (MIT). Move the two purely
    // visual children, never the colliders, the real Knight or a camera lock.
    // The installed Knight has two distinct, renderer-only light children.
    // SceneManager controls the linear light. The vivid halo is separate.
    internal static SpriteRenderer Halo(HeroController hero) =>
        hero.transform.Find("white_light_donut")?.GetComponent<SpriteRenderer>();

    private struct ViewLighting {
        private readonly Transform _shade, _glow, _halo, _hero;
        private readonly Vector3 _shadeAt, _glowAt, _haloAt;
        private readonly List<(Collider2D Zone, int Level)> _regions;
        private readonly FsmInt _level;
        private readonly int _roomLevel;
        private readonly float _normal, _bright;
        private Vector3? _previous, _applied;
        private readonly PlayMakerFSM _lamp;
        private readonly Vector3 _recovered;
        private Vector3? _deathScale;

        internal ViewLighting(HeroController hero, bool death = false) : this() {
            _hero = hero.transform;
            _shade = hero.vignette ? hero.vignette.transform : null;
            _glow = hero.heroLight ? hero.heroLight.transform : null;
            _halo = Halo(hero)?.transform;
            _haloAt = _halo ? _halo.localPosition : default;
            _shadeAt = _shade ? _shade.localPosition : default;
            _glowAt = _glow ? _glow.localPosition : default;
            if (_glow && death) {
                _lamp = FSMUtility.LocateFSM(_glow.gameObject, "HeroLight Control");
                if (_lamp) _recovered = _lamp.FsmStates.FirstOrDefault(s => s.Name == "Recover")?.Actions
                    .OfType<iTweenScaleTo>().FirstOrDefault()?.vectorScale.Value ?? default;
            }
            if (!_shade || !global::GameManager.instance.sm) return;

            // A dead Knight exits the native lighting trigger even while their
            // target is in it. Read the authored normal and bright radii only.
            // Never send a trigger, change lantern state or open up a dark room.
            _roomLevel = global::GameManager.instance.sm.darknessLevel;
            if (_roomLevel is not (-1 or 0)) return;
            var fsm = FSMUtility.LocateFSM(_shade.gameObject, "Darkness Control");
            if (!fsm) return;
            _level = fsm.FsmVariables.FindFsmInt("Darkness Level");
            float Radius(string state) => fsm.FsmStates.FirstOrDefault(s => s.Name == state)?.Actions
                .OfType<SetVector3XYZ>().FirstOrDefault()?.x.Value ?? 0;
            _bright = Radius("Dark -1");
            _normal = Radius("Normal");
            if (_level == null || _normal <= 0 || _bright <= _normal) return;
            foreach (var region in PlayMakerFSM.FsmList) {
                if (!region || region.FsmName != "Darkness Region" ||
                    region.gameObject.scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene() ||
                    !region.TryGetComponent<Collider2D>(out var zone) ||
                    region.FsmVariables.FindFsmInt("Darkness") is not { } darkness) continue;
                _regions ??= new();
                _regions.Add((zone, darkness.Value));
            }
        }

        internal void Offset(Vector2? following = null) {
            var delta = following.GetValueOrDefault();
            if (_shade && _shade.parent) _shade.localPosition = _shadeAt + _shade.parent.InverseTransformVector(delta);
            if (_glow && _glow.parent) _glow.localPosition = _glowAt + _glow.parent.InverseTransformVector(delta);
            if (_halo && _halo.parent) _halo.localPosition = _haloAt + _halo.parent.InverseTransformVector(delta);
            // Death leaves the lamp at half size. Borrow the native Recover
            // transform during viewing only, without entering that FSM state.
            if (_lamp && _glow && _lamp.ActiveStateName == "Death" && _recovered.x > 0) {
                if (_glow.localScale != _recovered) _deathScale = _glow.localScale;
                if (following.HasValue) _glow.localScale = _recovered;
                else if (_deathScale.HasValue) _glow.localScale = _deathScale.Value;
            }
            if (!_shade || _regions == null) return;
            if (_previous.HasValue && _shade.localScale == _applied) _shade.localScale = _previous.Value;
            _previous = _applied = null;
            if (!_hero || !following.HasValue || _level.Value is not (-1 or 0)) return;
            var level = _roomLevel;
            foreach (var (zone, inside) in _regions) {
                if (zone && zone.isActiveAndEnabled && zone.OverlapPoint((Vector2) _hero.position + delta)) {
                    level = inside;
                    break;
                }
            }
            if (level == _level.Value || level is not (-1 or 0)) return;
            _previous = _shade.localScale;
            _shade.localScale = Vector3.one * (level == -1 ? _bright : _normal);
            _applied = _shade.localScale;
        }
    }

    // Adapted from Revive.UpdateSpectatorCamera (HKMultiplayerMOD af1e0ef0, MIT).
    // Only change native camera locks. Never send trigger events for the Knight.
    private static bool Contains(CameraLockArea area, Vector2 point) =>
        area && area.isActiveAndEnabled && area.TryGetComponent<Collider2D>(out var box) &&
        box.isActiveAndEnabled && box.OverlapPoint(point);

    internal void LockToArea(On.CameraController.orig_LockToArea orig, CameraController camera, CameraLockArea area) {
        // Native OnTriggerStay2D keeps requesting the body's own lock.
        var target = _matchTarget ?? Watching;
        if (target == null || camera.camTarget != _view || !target.PlayerObject ||
            Contains(area, target.PlayerObject.transform.position)) orig(camera, area);
    }

    private void UpdateCameraAreas(CameraController camera, Vector2 point, CameraLockArea[] areas = null) {
        var locks = camera.lockZoneList;
        for (var i = locks.Count - 1; i >= 0; i--) {
            var area = locks[i];
            if (area && !Contains(area, point)) camera.ReleaseLock(area);
        }
        foreach (var area in areas ?? _cameraAreas)
            if (Contains(area, point) && !locks.Contains(area)) camera.LockToArea(area);
    }

    // A missing stream can outlive its publisher in the connected roster.
    // Try each connection once until a replacement actually renders.
    private readonly HashSet<ClientPlayerData> _lostViews = new();

    internal bool CanWatch(ClientPlayerData player) => player.IsInLocalScene
        ? player.LiveBody : !_lostViews.Contains(player) && ObservationClient.Instance?.Available == true;

    internal bool Watch(ClientPlayerData player) {
        var gm = global::GameManager.instance;
        var hero = HeroController.instance;
        if (_matchView || !_client.IsConnected || !gm || !gm.isPaused || gm.IsInSceneTransition ||
            !hero || hero.cState.dead || hero.cState.transitioning || !_players.Contains(player) || !CanWatch(player))
            return false;

        if (Watching == player) StopWatching();
        else {
            if (Watching == null) CaptureView(gm, hero);
            Watching = player;
        }
        gm.StartCoroutine(gm.PauseGameToggle());
        UpdateWatch();
        return true;
    }

    internal void UpdateWatch() {
        if (Watching == null) return;
        var gm = global::GameManager.instance;
        var hero = HeroController.instance;
        if (!_client.IsConnected || !gm || gm.IsInSceneTransition || !hero || hero.cState.dead ||
            hero.cState.transitioning || !_view || gm.cameraCtrl.camTarget != _view ||
            !gm.isPaused && !UiManager.InternalChatBox.IsOpen && _spectatorHud.ExitPressed) {
            StopWatching();
            return;
        }
        var next = SelectTarget(_players.Where(CanWatch), Watching.PlayerObject, gm.isPaused, Watching);
        if (next == null) {
            StopWatching();
            return;
        }
        Watching = next;
        if (!next.IsInLocalScene) {
            Follow(_view, _originalFollow);
            UpdateCameraAreas(gm.cameraCtrl, hero.transform.position);
            _lighting.Offset();
            var status = ObservationClient.Instance.Present(next, hero);
            if (status == ObservationClient.ViewStatus.Live) _lostViews.Clear();
            if (status == ObservationClient.ViewStatus.Lost) {
                _lostViews.Add(next);
                var replacement = _players.FirstOrDefault(CanWatch);
                if (replacement != null) {
                    ObservationClient.Instance.Stop();
                    Watching = replacement;
                    return;
                }
            }
            if (status is ObservationClient.ViewStatus.Lost or ObservationClient.ViewStatus.Unsupported) {
                StopWatching();
                UiManager.InternalChatBox.AddMessage(UiManager.Label("watchUnavailable"));
                return;
            }
            UiManager.InternalChatBox.SetWatching(!gm.isPaused);
            if (gm.isPaused) _spectatorHud.Hide();
            else _spectatorHud.Show(next.Username, true);
            return;
        }
        _lostViews.Clear();
        ObservationClient.Instance?.Stop();
        FollowLocal(gm, hero, next, true);
    }

    private void CaptureView(global::GameManager gm, HeroController hero) {
        _view = gm.cameraCtrl.camTarget;
        _originalFollow = ReflectionHelper.GetField<CameraTarget, Transform>(_view, "heroTransform");
        _lighting = new ViewLighting(hero);
        _cameraAreas = FindCameraAreas();
    }

    private static CameraLockArea[] FindCameraAreas() {
#if HK_UNITY6
        return Object.FindObjectsByType<CameraLockArea>(FindObjectsInactive.Include, FindObjectsSortMode.None);
#else
        return Object.FindObjectsOfType<CameraLockArea>(true);
#endif
    }

    private void FollowLocal(global::GameManager gm, HeroController hero, ClientPlayerData next, bool voluntary) {
        Follow(_view, next.PlayerObject.transform);
        var position = next.PlayerObject.transform.position;
        UpdateCameraAreas(gm.cameraCtrl, position);
        _lighting.Offset(position - hero.transform.position);
        UiManager.InternalChatBox.SetWatching(!gm.isPaused);
        if (gm.isPaused) _spectatorHud.Hide();
        else _spectatorHud.Show(next.Username, voluntary);
    }

    internal void StopWatching() {
        if (Watching == null) return;
        _lostViews.Clear();
        ObservationClient.Instance?.Stop();
        Watching = null;
        ReleaseView();
    }

    private void ReleaseView(bool restoreTarget = true) {
        if (restoreTarget && _view) Follow(_view, _originalFollow);
        _lighting.Offset();
        _lighting = default;
        var gm = global::GameManager.instance;
        if (restoreTarget && _view && _originalFollow && gm && !gm.IsInSceneTransition && gm.cameraCtrl &&
            gm.cameraCtrl.camTarget == _view)
            UpdateCameraAreas(gm.cameraCtrl, _originalFollow.position);
        _cameraAreas = null;
        _view = null;
        _originalFollow = null;
        UiManager.InternalChatBox.SetWatching(false);
        _spectatorHud.Hide();
    }

    // GroundBelow / InHazard, adapted from HKMultiplayerMOD Revive (MIT). The native
    // collider is disabled during spectating, so use its authored box and transform.
    internal static Vector3? SafeGround(HeroController hero, Vector3 origin) {
        var box = hero.GetComponent<BoxCollider2D>();
        if (!box) return null;
        var terrain = LayerMask.GetMask("Terrain");
        var floor = Physics2D.Raycast(origin, Vector2.down, Mathf.Infinity, terrain);
        if (!floor.collider || floor.collider.isTrigger) return null;
        var scale = box.transform.lossyScale;
        var size = new Vector2(box.size.x * Mathf.Abs(scale.x), box.size.y * Mathf.Abs(scale.y));
        var center = floor.point + Vector2.up * (size.y * .5f + .02f);
        foreach (var other in Physics2D.OverlapBoxAll(center, size * .98f, 0f)) {
            if (!other.isTrigger && (terrain & (1 << other.gameObject.layer)) != 0 ||
                other.TryGetComponent<DamageHero>(out var hazard) && hazard.isActiveAndEnabled) return null;
        }
        return new Vector3(center.x - box.offset.x * scale.x, center.y - box.offset.y * scale.y, origin.z);
    }

    // Advance the original coroutine through death notification and the native save.
    // Its next continuation starts the fade and bench respawn.
    internal IEnumerator PlayerDead(On.GameManager.orig_PlayerDead orig, global::GameManager manager, float wait) =>
        ObserveDeath(orig(manager, wait), manager, false);

    // Native non-real deaths activate heroDeathPrefab and bypass GameManager.PlayerDead.
    // Keep the original enumerator deferred for a failed attempt. Never generate
    // a real death, Shade, Steel Soul loss or one-mask field revival for a dream.
    internal IEnumerator HeroDie(On.HeroController.orig_Die orig, HeroController hero) {
        var native = orig(hero);
        if (!_client.IsConnected || !_client.UpdateManager.VictoryRevival || !_client.UpdateManager.Admitted ||
            !BossRoster.DreamBattle(_singleRoom) || hero.cState.dead || _finished) return native;
        var manager = global::GameManager.instance;
        return manager.GetCurrentMapZone() is "DREAM_WORLD" or "GODS_GLORY"
            ? ObserveDeath(native, manager, true) : native;
    }

    private IEnumerator ObserveDeath(IEnumerator native, global::GameManager manager, bool dream) {
        var resuming = native == null;
        StopWatching();
        var arena = _client.UpdateManager.VictoryRevival ? _arena() : null;
        if (!resuming && ((!_battle && !_combat && !Sanctum && !Guardian && _singleRoom == null && arena == null) || (_battle && (_battle.ActiveStateName == "End" ||
            !_client.UpdateManager.VictoryRevival && _battle.ActiveStateName is "End Wait" or "Activate")) ||
            arena?.VictoryReady == true || !_client.UpdateManager.Admitted)) {
            while (native.MoveNext()) yield return native.Current;
            yield break;
        }
        var room = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        var stamp = _client.UpdateManager.Room;
        var retry = arena?.AttemptLease ?? RetryLease;
        var camera = manager.cameraCtrl;
        var target = camera.camTarget;
        var cameraMode = camera.mode;
        // Native death can already have frozen the camera target while the controller
        // still owns its lock. Follow the survivor within those same authored bounds.
        var followMode = cameraMode == CameraController.CameraMode.LOCKED
            ? CameraTarget.TargetMode.LOCK_ZONE : CameraTarget.TargetMode.FOLLOW_HERO;
        var originalFollow = ReflectionHelper.GetField<CameraTarget, Transform>(target, "heroTransform");
        if (!dream && !resuming && !native.MoveNext()) yield break;
        var initialWait = dream || resuming ? null : native.Current;
        var hero = HeroController.instance;
        var dreamExit = false;
        var pantheon = dream && _godhome && BossSequenceController.IsInSequence &&
            !BossSequenceController.IsLastBossScene;
        var wasInvincible = PlayerData.instance.isInvincible;
        if (dream || resuming) {
            if (!resuming) _client.UpdateManager.SetDeath();
            HideDreamKnight(hero);
        }
        var bodies = hero.GetComponentsInChildren<Collider2D>().Where(b => b.enabled).ToArray();
        foreach (var body in bodies) body.enabled = false;
        var lighting = new ViewLighting(hero, true);
        CameraLockArea[] deathAreas = null;
        GameObject following = null;
        Vector3? victorySpot = null;
        var epilogue = false;
        // Native control can return while the dead Knight has no colliders.
        // Keep the visit's origin, then test its current terrain at victory.
        var deathOrigin = hero.transform.position;
        try {
            UiManager.InternalChatBox.SetWatching(true);
            yield return initialWait;
            while (_client.IsConnected) {
                var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                if (_carryingDeath) {
                    if (active.name == Finale.Core || manager.IsInSceneTransition) {
                        yield return null;
                        continue;
                    }
                    if (active.name != Finale.Dream) break;
                    if (!manager.HasFinishedEnteringScene || _client.UpdateManager.Room.Visit == stamp.Visit ||
                        !DeadFinalist) {
                        yield return null;
                        continue;
                    }
                    lighting.Offset();
                    lighting = new ViewLighting(hero, true);
                    deathAreas = null;
                    room = active;
                    deathOrigin = hero.transform.position;
                    stamp = _client.UpdateManager.Room;
                    retry = RetryLease;
                    _carryingDeath = false;
                    following = null;
                    // The normal entry refills a zero-health Knight. This is still
                    // the same death and must not create a second damage event.
                    PlayerData.instance.health = 0;
                    // RelinquishControl short-circuits while dead. Native entry
                    // can also have restored input before restoring the body.
                    hero.RelinquishControl();
                    hero.IgnoreInput();
                    hero.cState.dead = true;
                    var motion = hero.GetComponent<Rigidbody2D>();
                    motion.velocity = Vector2.zero;
                    motion.bodyType = RigidbodyType2D.Kinematic;
                    hero.GetComponent<MeshRenderer>().enabled = false;
                    foreach (var body in bodies) if (body) body.enabled = false;
                    cameraMode = CameraController.CameraMode.FOLLOWING;
                    followMode = CameraTarget.TargetMode.FOLLOW_HERO;
                    Logger.Info($"[M12] spectator continued scene={room.name} visit={stamp.Visit}");
                }
                if (room != active || stamp.Visit != _client.UpdateManager.Room.Visit) break;
                if (_client.UpdateManager.BossRetry && (arena?.AttemptLease ?? RetryLease) > retry) break;
                if (_roster is { Dead: true } current && current.Room == _client.UpdateManager.Room) {
                    var complete = arena?.VictoryReady ?? VictoryReady;
                    if (dream && complete && _confirmedVictory == retry) {
                        dreamExit = true;
                        if (manager.IsInSceneTransition) break;
                        // The group has landed Final Impact. Only feed the
                        // epilogue's two input waits on the defeated seat.
                        // Keep the native hit sequence, door result and D/E
                        // choice. No Hero action or revival in this room.
                        if (_singleRoom == "GG_Radiance" && LocalEpilogue && _combat &&
                            _combat.ActiveStateName is "First Idle" or "Attack Idle")
                            _combat.SendEvent("SLASH");
                    } else if (_client.UpdateManager.VictoryRevival && _confirmedVictory == retry && complete && !manager.IsInSceneTransition) {
                        if (LocalEpilogue) {
                            // The living participants complete Knight Split themselves.
                            // A spectator follows their committed cinematic.
                            if (EndingOffered) {
                                epilogue = true;
                                break;
                            }
                        } else {
                            victorySpot = SafeGround(hero, deathOrigin);
                            if (victorySpot == null && following) victorySpot = SafeGround(hero, following.transform.position);
                            if (victorySpot.HasValue) break;
                        }
                    }
                    if (current.Survivors.Length == 0 && _confirmedVictory != retry &&
                        (room.name != Finale.Dream || _attempt != null)) break;
                    var eligible = _players.Where(p => p.LiveBody && current.Survivors.Contains((p.Id, p.RoomVisit)));
                    var survivor = SelectTarget(eligible, following, manager.isPaused);
                    if (survivor != null && !manager.isPaused) _spectatorHud.Show(survivor.Username);
                    else _spectatorHud.Hide();
                    if (survivor != null && following != survivor.PlayerObject) {
                        following = survivor.PlayerObject;
                        Follow(target, following.transform);
                        target.mode = followMode;
                        camera.SetMode(cameraMode);
                        Logger.Info($"[Boss] spectator peer={survivor.Id} visit={survivor.RoomVisit} lease={current.Room.Lease}");
                    } else if (survivor == null && following is not null) {
                        Follow(target, originalFollow);
                        following = null;
                    }
                    lighting.Offset(following ? (Vector2) (following.transform.position - hero.transform.position) : null);
                    if (following) {
                        // A real death disables the Knight's trigger colliders and
                        // releases its lock, even if the survivor is still inside.
                        deathAreas ??= FindCameraAreas();
                        UpdateCameraAreas(camera, following.transform.position, deathAreas);
                        if (target.mode == CameraTarget.TargetMode.FREE)
                            target.mode = camera.lockZoneList.Count > 0 ? CameraTarget.TargetMode.LOCK_ZONE : followMode;
                    }
                }
                yield return null;
            }
        } finally {
            lighting.Offset();
            _carryingDeath = false;
            UiManager.InternalChatBox.SetWatching(false);
            _spectatorHud.Hide();
            if (target) Follow(target, originalFollow);
            foreach (var body in bodies) if (body) body.enabled = true;
            if ((dream || resuming) && hero) ShowDreamKnight(hero, wasInvincible);
        }
        if (resuming && !_client.IsConnected) yield break;
        if (dreamExit) {
            // The native death routine normally restores health on waking. With the
            // victory return instead, do this only once we reach the waking scene.
            while (manager.IsInSceneTransition && room == UnityEngine.SceneManagement.SceneManager.GetActiveScene())
                yield return null;
            if (hero && room != UnityEngine.SceneManagement.SceneManager.GetActiveScene() &&
                PlayerData.instance.health <= 0) {
                if (pantheon && BossSequenceController.IsInSequence) hero.AddHealth(1);
                else hero.MaxHealth();
            }
            yield break;
        }
        if (dream && room != UnityEngine.SceneManagement.SceneManager.GetActiveScene()) yield break;
        if (victorySpot.HasValue || epilogue) {
            // Adapted from HKMultiplayerMOD Revive.RestoreVisibleState (MIT).
            // Same-room revival bypasses the fresh Knight that normally clears the death effect.
            var deathEffect = hero.heroDeathPrefab;
            deathEffect.transform.Find("Shade").gameObject.SetActive(false);
            deathEffect.SetActive(false);
            // Native HazardRespawn owns animation, ground placement, camera and normal input.
            hero.cState.dead = false;
            HeroBox.inactive = false;
            hero.GetComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Dynamic;
            hero.AffectedByGravity(true);
            hero.StartAnimationControl();
            // Only real-death Boss victories repay the associated Shade. Waves retain full HP.
            hero.AddHealth(arena == null && _trial == null ? 1 : PlayerData.instance.maxHealth);
            camera.SetMode(CameraController.CameraMode.FOLLOWING);
            target.mode = CameraTarget.TargetMode.FOLLOW_HERO;
            if (victorySpot is { } spot) {
                hero.SetHazardRespawn(spot, hero.cState.facingRight);
                yield return hero.HazardRespawn();
                hero.RegainControl();
            }
            _client.UpdateManager.AddRoomCommand(new VictoryArrival { Room = _client.UpdateManager.Room, RetryLease = retry });
            _client.UpdateManager.ResetArenaParticipation();
            Logger.Info($"[M12] victory revived scene={room.name} visit={stamp.Visit} retry={retry} hp={PlayerData.instance.health} input={hero.acceptingInput} at={hero.transform.position}");
            yield break;
        }
        if (resuming) ReturnFromDefeat(hero, dream);
        else while (native.MoveNext()) yield return native.Current;
    }
}
