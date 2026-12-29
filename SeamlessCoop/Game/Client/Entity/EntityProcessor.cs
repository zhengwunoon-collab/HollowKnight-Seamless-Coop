using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Game.Client.Entity.Component;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Entity; 

/// <summary>
/// Data processing class that receives a set of parameters and processing a given game object into an entity if
/// applicable. Will recursively process children of the game object as well and report success and the list of
/// entities created.
/// </summary>
internal class EntityProcessor {
    /// <summary>
    /// Reference to the dictionary of entities from the entity manager.
    /// </summary>
    private static Dictionary<ushort, Entity> _entities;
    /// <summary>
    /// The net client used to pass onto constructed entities.
    /// </summary>
    private static NetClient _netClient;
    private static OrdinaryTargets _targets;
    private static BossSpectator _boss;
    private static EntityManager _manager;
    internal bool EncounterSpawn { get; init; }
    internal bool ClearedBattle { get; init; }

    /// <summary>
    /// The last used entity ID.
    /// </summary>
    private static ushort _lastId;
    internal static readonly HashSet<ushort> LocalSlots = new();
    internal static readonly HashSet<HealthManager> PersonalTargets = new();
    
    /// <summary>
    /// The game object to process.
    /// </summary>
    public GameObject GameObject { get; init; }
    /// <summary>
    /// Whether the local client is the scene host.
    /// </summary>
    public bool IsSceneHost { get; init; }
    /// <summary>
    /// Whether the scene host is determined for this scene locally.
    /// </summary>
    public bool IsSceneHostDetermined { get; init; }
    /// <summary>
    /// Whether the processing of this entity should happen under the assumption that was a late load of the
    /// game object.
    /// </summary>
    public bool LateLoad { get; init; }
    /// <summary>
    /// Whether the game object was spawned and should have the designated ID.
    /// </summary>
    public ushort? SpawnedId { get; init; }
    internal Dictionary<GameObject, ushort> ReplacementIds { get; init; }

    /// <summary>
    /// The list of entities that were created during the processing.
    /// </summary>
    public List<Entity> Entities { get; } = new();
    /// <summary>
    /// Whether the processing of the entity was a success.
    /// </summary>
    public bool Success => Entities.Count > 0;

    /// <summary>
    /// Initialize the entity processor with a reference to the entity dict and the net client.
    /// </summary>
    /// <param name="entities">A reference to the dictionary of entities from the entity manager.</param>
    /// <param name="netClient">The net client instance to pass onto constructed entities.</param>
    public static void Initialize(Dictionary<ushort, Entity> entities, NetClient netClient, OrdinaryTargets targets, BossSpectator boss, EntityManager manager) {
        _manager = manager;
        _entities = entities;
        _netClient = netClient;
        _targets = targets;
        _boss = boss;

        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += (_, _) => {
            _lastId = 0;
            LocalSlots.Clear();
            PersonalTargets.Clear();
        };
    }

    /// <summary>
    /// Process the game object set in this instance with the parameter set in this instance.
    /// </summary>
    /// <returns>The instance of this class for convenience.</returns>
    public EntityProcessor Process() {
        Process(GameObject);
        return this;
    }

    /// <summary>
    /// Process the given game object to (potentially) become an entity. Check for child objects as well and will
    /// recursively process those.
    /// </summary>
    /// <param name="gameObject">The game object to process.</param>
    /// <param name="entries">Entity registry entries to check against for the entity or null to use all
    /// top-level entries.</param>
    /// <param name="parentClientObject">The client object of the parent entity for this entity or null if no such
    /// parent exists.</param>
    /// <param name="localChild">Reserve a saved actor's child slot without creating a replica.</param>
    private void Process(
        GameObject gameObject,
        IEnumerable<EntityRegistryEntry> entries = null,
        GameObject parentClientObject = null,
        bool localChild = false
    ) {
        EntityRegistryEntry foundEntry;

        // If the given entries are null, query the entity registry for all top-level entries
        // Otherwise only use the given entries (used for child entities)
        if (entries == null) {
            if (!EntityRegistry.TryGetEntry(gameObject, out foundEntry)) {
                return;
            }
        } else {
            if (!EntityRegistry.TryGetEntry(entries, gameObject, out foundEntry)) {
                return;
            }
        }

        ushort id;
        
        // If a spawned ID is defined we check whether an entity with the given ID already exists
        // Otherwise we find a new ID that isn't used yet
        if (ReplacementIds != null) {
            if (!ReplacementIds.TryGetValue(gameObject, out id) || _entities.ContainsKey(id)) return;
        } else if (SpawnedId.HasValue) {
            id = SpawnedId.Value;
            
            if (_entities.ContainsKey(id)) {
                Logger.Warn($"Tried registering entity with forced ID ({id}), but an entity with the ID already exists");
                return;
            }
        } else {
            // The upper half is reserved for scene-file IDs.
            var limit = _netClient.ShadeRecovery ? Hkmp.Networking.Packet.Data.ShadeRoster.FirstSlot : OrdinarySpawnCatalog.Authored;
            if (_netClient.UpdateManager.BossRetry && gameObject.scene.name == BossRoster.WatcherRoom)
                limit = BossRoster.WatcherFirst;
            while (_lastId < limit && _entities.ContainsKey(_lastId)) {
                _lastId++;
            }

            if (_lastId >= limit) {
                Logger.Error("Transient entity ID space exhausted");
                return;
            }
            id = _lastId;
            _lastId++;

            // Consume the old transient slot, but bind native one-shot deaths
            // by level ID on both peers, independently of registration order.
            if (parentClientObject == null && gameObject.TryGetComponent<PersistentBoolItem>(out var item) &&
                !item.semiPersistent && gameObject.TryGetComponent<HealthManager>(out _)) {
                var key = new PersistentItemKey { SceneName = gameObject.scene.name, Id = gameObject.name };
                if (SaveDataMapping.Instance.PermanentActors.TryGetValue(key, out var permanent)) {
                    id = permanent.Id;
                    if (_entities.ContainsKey(id)) return;
                    if (SaveDataMapping.BattleCleared(key)) {
                        // Leave native Start to restore the saved state. A history
                        // packet must never replay the kill, journal or drops.
                        LocalSlots.Add(id);
                        return;
                    }
                }
            }
        }

        // A persistent controller restores the authored body on Start. Do
        // not clone it first or promote its dormant replica on an empty visit.
        // Preserve all v25 slots, including the Mawlek arms, head and dummy.
        if (localChild || ClearedBattle && (foundEntry.EncounterMember && foundEntry.BossTargetDecisions != null ||
            foundEntry.Type is EntityType.CrystalGuardianLaser or EntityType.WatcherKnight)) {
            LocalSlots.Add(id);
            if (foundEntry.Children != null) {
                foreach (var child in gameObject.GetChildren()) Process(child, foundEntry.Children, localChild: true);
            }
            return;
        }

        // Keep the historical slot even for a local preloaded drop.
        if (gameObject.TryGetComponent<PreInstantiateGameObject>(out _) &&
            gameObject.transform.parent is { } source && Entity.PickupCorpse(source.gameObject) == gameObject) {
            LocalSlots.Add(id);
            return;
        }
        // Preserve the v25 registration slots (including subsequent shell/head IDs).
        // The Wingmould's Wound turns off the next Knight's foothold.
        // Leave the hit, Journal, collider and native reset on each PC.
        // Dream platforms derive visibility from the live bodies.
        // Myla has one hostile slot. A Knight without Crystal Heart keeps
        // the local native NPC instead, including during a remote fight.
        if (foundEntry.Type == EntityType.InfectedMyla && !PlayerData.instance.hasSuperDash ||
            foundEntry.Type == EntityType.Wingmould ||
            foundEntry.Type == EntityType.DreamPlatform && ObservationClient.Instance?.Negotiated == true) {
            if (foundEntry.Type == EntityType.Wingmould) PersonalTargets.Add(gameObject.GetComponent<HealthManager>());
            LocalSlots.Add(id);
            return;
        }
        // The one-shot guard's saved Activate broadcasts BG QUICK OPEN on
        // the first frame, before the room role can enable a registered gate.
        // Leave cleared gates live, without shifting the following entity IDs.
        if (foundEntry.Type == EntityType.BattleGate && foundEntry.FsmName == "BG Control" &&
            SaveDataMapping.GuardCleared(gameObject.scene.name)) {
            LocalSlots.Add(id);
            return;
        }
        // Local entry opens each arena's own camera lock. Mirroring that
        // child leaves a late Knight off-screen on the approach. Keep the v25 slot.
        if (_netClient.UpdateManager.BossRetry &&
            (BossRoster.Warrior(gameObject.scene.name) &&
                (foundEntry.Type == EntityType.BattleGate && foundEntry.FsmName == "Control" ||
                 foundEntry.Type == EntityType.CameraLockArea) ||
             foundEntry.Type == EntityType.CameraLockArea &&
                (gameObject.scene.name == Finale.Core && gameObject.transform.parent?.name == "Gate" ||
                 _netClient.UpdateManager.HornetAdmission && gameObject.scene.name == BossRoster.SentinelRoom &&
                    gameObject.transform.parent?.name == "Battle Scene"))) {
            LocalSlots.Add(id);
            return;
        }
        // A Knight can still be in the tent while Nightmare Grimm fights.
        // As in the rematches, let local entry close the native Dream Gate.
        if (_netClient.UpdateManager.BossParticipants && foundEntry.Type == EntityType.BattleGate &&
            (foundEntry.FsmName == "BG Control" || BossRoster.DreamRematch(gameObject.scene.name) ||
             gameObject.scene.name == BossRoster.Nightmare) &&
            gameObject.scene.name != BossRoster.WatcherRoom &&
            (BossRoster.SupportsAdmission(gameObject.scene.name, _netClient.UpdateManager.HornetAdmission) ||
             _netClient.UpdateManager.BossRetry && gameObject.scene.name is
                 BossRoster.ArchiveRoom + "_boss" or BossRoster.GardensRoom + "_boss")) {
            LocalSlots.Add(id);
            return;
        }

        // Get the array of component types for the entity or create an empty one if it is null
        var componentTypes = foundEntry.ComponentTypes ?? Array.Empty<EntityComponentType>();
        
        // Depending on whether a parent object was given we create the entity with this parent object
        Entity entity;
        var hasHealth = gameObject.TryGetComponent<HealthManager>(out var actor);
        var godhome = _netClient.UpdateManager.BossRetry && BossRoster.Godhome(gameObject.scene.name);
        // Reuse the authored Boss bodies and native statue roster. A mandatory
        // wave or a summon can be encounter-owned without being a Boss pool.
        var bossPool = hasHealth && (foundEntry.BossTargetDecisions != null ||
            foundEntry.Type == EntityType.FalseKnightHead ||
            godhome && gameObject.scene.name != BossRoster.Ordeal && BossSceneController.Instance &&
            BossSceneController.Instance.bosses?.Contains(actor) == true);
        var encounterMember = EncounterSpawn || foundEntry.EncounterMember || _boss.OwnsAuthoredActor(gameObject) ||
            hasHealth &&
            (_manager.Arena?.Contains(actor) == true || HealthManagerComponent.NativeBattle(actor) ||
             _netClient.UpdateManager.BossRetry && BossRoster.Trial(gameObject.scene.name) ||
             godhome && (gameObject.scene.name == BossRoster.Ordeal || bossPool));
        if (parentClientObject == null) {
            Logger.Info($"Registering entity ({foundEntry.Type}) '{gameObject.name}' with ID '{id}'");

            entity = new Entity(
                _netClient,
                _manager.HookOwners,
                id,
                foundEntry,
                gameObject,
                encounterMember: encounterMember, bossPool: bossPool, types: componentTypes
            );
        } else {
            Logger.Info($"Registering entity ({foundEntry.Type}) '{gameObject.name}' with ID '{id}' with parent: {parentClientObject.name}");
            
            // Find the correct child of the client object of the parent entity
            var clientObject = parentClientObject.GetChildren()
                .FirstOrDefault(c => {
                    if (Entities.Any(processedEntity => processedEntity.Object.Client == c)) {
                        return false;
                    }

                    return c.name.Contains(foundEntry.BaseObjectName);
                });
            if (clientObject == null) {
                Logger.Warn("Could not find child of client object of parent entity");
                return;
            }
            
            Logger.Debug($"Found child of client object of parent entity: {clientObject.name}, {clientObject.GetInstanceID()}");

            entity = new Entity(
                _netClient,
                _manager.HookOwners,
                id,
                foundEntry,
                gameObject,
                clientObject,
                encounterMember, bossPool, componentTypes
            );
        }

        _entities[id] = entity;
        _targets.Bind(entity);
        // A phase uses its M11 pool. Summons and scenery may belong to the
        // same encounter without owning a Boss bar. Additive actors belong
        // to their active campaign room, not the "_boss" content scene.
        if (_netClient.UpdateManager.BossParticipants && bossPool && entity.Health != null &&
            BossRoster.CampaignBar(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name))
            _boss.Bars.Track(entity);

        if (_netClient.UpdateManager.BossParticipants && entity.Type is (EntityType.FalseKnight or EntityType.FalseKnightHead)) {
            if (_boss.ScoresTargets && entity.Health != null) _boss.TrackDamage(entity.Health);
        }

        else if (entity.BossDecisions != null && entity.Health != null)
            _boss.TrackDamage(entity.Health);

        Entities.Add(entity);

        // If this entry has child entries, we recursively check the children of the object as well
        if (foundEntry.Children != null) {
            foreach (var childObj in gameObject.GetChildren()) {
                Process(childObj, foundEntry.Children, entity.Object.Client);
            }
        }
        
        if (LateLoad && IsSceneHostDetermined) {
            if (IsSceneHost) {
                // Since this is a late load it needs to be initialized as host if we are the scene host
                entity.InitializeHost();
            } else {
                // Since this is a late load we need to update the 'active' state of the entity
                entity.UpdateIsActive(true);
            }
        }
    }
}
