using System;
using System.Collections.Generic;
using Hkmp.Game;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Settings;
using Hkmp.Math;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Packet.Update;

namespace Hkmp.Networking.Server;

/// <summary>
/// Specialization of <see cref="UdpUpdateManager{TOutgoing,TPacketId}"/> for server to client packet sending.
/// </summary>
internal class ServerUpdateManager : UdpUpdateManager<ClientUpdatePacket, ClientUpdatePacketId> {
    internal readonly ServerUpdatePacket.FragmentOrder Fragments = new();
    public RoomStamp Room { get; set; }
    public System.Collections.Generic.Dictionary<ushort, SpawnLife> SpawnLives { get; set; } = new();
    public uint Epoch(ushort id) => SpawnLives.TryGetValue(id, out var life) ? life.Epoch : 0;

    public void RefreshSpawns(Dictionary<ushort, SpawnLife> lives) {
        lock (Lock) {
            SpawnLives = lives;
            if (!CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.SpawnBaseline, out var collection)) {
                collection = new PacketDataCollection<SpawnBaseline>();
                CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.SpawnBaseline, collection);
            }
            ((PacketDataCollection<SpawnBaseline>)collection).DataInstances.Add(new SpawnBaseline { Room = Room, Lives = lives });
        }
    }

    // A client can ACK an update while it is still assembling ServerInfo, before
    // its main thread has registered the session handlers. The first v25 visit
    // proves those handlers are installed. Keep only changes to the login list.
    private Dictionary<ushort, (string Name, bool? Timeout)> _loginChanges;
    private uint _loginRevision;

    internal void BeginLoginRoster(uint revision) {
        lock (Lock) {
            _loginRevision = revision;
            _loginChanges = new();
        }
    }

    internal void CompleteLoginRoster(uint revision, int count, int bonus) {
        lock (Lock) {
            if (_loginChanges == null) return;
            var changes = _loginChanges;
            _loginChanges = null;
            foreach (var (id, change) in changes) {
                if (change.Timeout is bool timeout) AddPlayerDisconnectData(id, change.Name, timeout);
                else AddPlayerConnectData(id, change.Name);
            }
            if (_loginRevision != revision)
                SetPopulation(new SessionPopulation { Count = count, Revision = revision, BossBonus = bonus });
        }
    }

    internal void SetPopulation(SessionPopulation population) {
        lock (Lock) CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.SessionPopulation, population);
    }

    public void SetBossRoster(BossRoster roster) {
        lock (Lock) CurrentUpdatePacket.SetSendingPacketData(roster is VictoryRoster ? ClientUpdatePacketId.VictoryRoster : ClientUpdatePacketId.BossRoster, roster);
    }

    internal void SetShades(ShadeRoster roster) {
        lock (Lock) CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.ShadeRoster, roster);
    }

    public void SetEncounter(EncounterProgress progress) {
        lock (Lock) {
            // One swing can kill both Maggots before the next send.
            if (progress.State == SaveDataMapping.PrayerSlug &&
                CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.EncounterProgress, out var queued) &&
                queued is EncounterProgress { State: SaveDataMapping.PrayerSlug } previous && previous.Room == Room) {
                progress = progress with { Retired = [..previous.Retired, ..progress.Retired] };
            }
            CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.EncounterProgress, progress with { Room = Room });
        }
    }

    public void AddOwnedArea(OwnedArea area) {
        lock (Lock) {
            if (!CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.OwnedArea, out var collection)) {
                collection = new PacketDataCollection<OwnedArea>();
                CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.OwnedArea, collection);
            }
            ((PacketDataCollection<OwnedArea>)collection).DataInstances.Add(area with { Room = Room });
        }
    }

    /// <inheritdoc />
    public override void ResendReliableData(ClientUpdatePacket lostPacket) {
        lock (Lock) {
            CurrentUpdatePacket.SetLostReliableData(lostPacket);
        }
    }

    /// <summary>
    /// Find or create a packet data instance in the current packet that matches the given ID of a client.
    /// </summary>
    /// <param name="id">The ID of the client in the generic client data.</param>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <typeparam name="T">The type of the generic client packet data.</typeparam>
    /// <returns>An instance of the packet data in the packet.</returns>
    private T FindOrCreatePacketData<T>(ushort id, ClientUpdatePacketId packetId) where T : GenericClientData, new() {
        return FindOrCreatePacketData(
            packetId,
            packetData => packetData.Id == id,
            () => new T {
                Id = id
            }
        );
    }

    /// <summary>
    /// Find or create a packet data instance in the current packet that matches a function.
    /// </summary>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <param name="findFunc">The function to match the packet data.</param>
    /// <param name="constructFunc">The function to construct the packet data if it does not exist.</param>
    /// <typeparam name="T">The type of the generic client packet data.</typeparam>
    /// <returns>An instance of the packet data in the packet.</returns>
    private T FindOrCreatePacketData<T>(
        ClientUpdatePacketId packetId, 
        Func<T, bool> findFunc, 
        Func<T> constructFunc
    ) where T : IPacketData, new() {
        PacketDataCollection<T> packetDataCollection;
        IPacketData packetData = null;

        // First check whether there actually exists a data collection for this packet ID
        if (CurrentUpdatePacket.TryGetSendingPacketData(packetId, out var iPacketDataAsCollection)) {
            // And if so, try to find the packet data with the requested client ID
            packetDataCollection = (PacketDataCollection<T>) iPacketDataAsCollection;

            foreach (T existingPacketData in packetDataCollection.DataInstances) {
                if (findFunc(existingPacketData)) {
                    packetData = existingPacketData;
                    break;
                }
            }
        } else {
            // If no data collection exists, we create one instead
            packetDataCollection = new PacketDataCollection<T>();
            CurrentUpdatePacket.SetSendingPacketData(packetId, packetDataCollection);
        }

        // If no existing instance was found, create one and add it to the (newly created) collection
        if (packetData == null) {
            packetData = constructFunc.Invoke();

            packetDataCollection.DataInstances.Add(packetData);
        }

        return (T) packetData;
    }
    
    /// <summary>
    /// Set slice data in the current packet.
    /// </summary>
    /// <param name="chunkId">The ID of the chunk the slice belongs to.</param>
    /// <param name="sliceId">The ID of the slice within the chunk.</param>
    /// <param name="numSlices">The number of slices in the chunk.</param>
    /// <param name="data">The raw data in the slice as a byte array.</param>
    internal bool ShadeCapability { get; set; }

    public void SetSliceData(byte chunkId, byte sliceId, byte numSlices, byte[] data) {
        lock (Lock) {
            var sliceData = new SliceData {
                ChunkId = chunkId,
                SliceId = sliceId,
                NumSlices = numSlices,
                Data = data
            };

            CurrentUpdatePacket.ShadeCapability = ShadeCapability;
            CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.Slice, sliceData);
        }
    }

    /// <summary>
    /// Set slice acknowledgement data in the current packet.
    /// </summary>
    /// <param name="chunkId">The ID of the chunk the slice belongs to.</param>
    /// <param name="numSlices">The number of slices in the chunk.</param>
    /// <param name="acked">A boolean array containing whether a certain slice in the chunk was acknowledged.</param>
    public void SetSliceAckData(byte chunkId, ushort numSlices, bool[] acked) {
        lock (Lock) {
            var sliceAckData = new SliceAckData {
                ChunkId = chunkId,
                NumSlices = numSlices,
                Acked = acked
            };

            CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.SliceAck, sliceAckData);
        }
    }

    /// <summary>
    /// Add player connect data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player connecting.</param>
    /// <param name="username">The username of the player connecting.</param>
    public void AddPlayerConnectData(ushort id, string username) {
        lock (Lock) {
            if (_loginChanges != null) {
                _loginChanges[id] = (username, null);
                return;
            }
            var playerConnect = FindOrCreatePacketData<PlayerConnect>(id, ClientUpdatePacketId.PlayerConnect);
            playerConnect.Id = id;
            playerConnect.Username = username;
        }
    }

    /// <summary>
    /// Add player disconnect data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player disconnecting.</param>
    /// <param name="username">The username of the player disconnecting.</param>
    /// <param name="timedOut">Whether the player timed out or disconnected normally.</param>
    public void AddPlayerDisconnectData(ushort id, string username, bool timedOut = false) {
        lock (Lock) {
            CancelRoomEntry(id);
            if (_loginChanges != null) {
                // A peer who came and went during login was never in the snapshot.
                if (!_loginChanges.Remove(id)) _loginChanges[id] = (username, timedOut);
                return;
            }
            var playerDisconnect =
                FindOrCreatePacketData<ClientPlayerDisconnect>(id, ClientUpdatePacketId.PlayerDisconnect);
            playerDisconnect.Id = id;
            playerDisconnect.Username = username;
            playerDisconnect.TimedOut = timedOut;
        }
    }

    /// <summary>
    /// Add player enter scene data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="username">The username of the player.</param>
    /// <param name="position">The position of the player.</param>
    /// <param name="scale">The scale of the player.</param>
    /// <param name="team">The team of the player.</param>
    /// <param name="skinId">The ID of the skin of the player.</param>
    /// <param name="animationClipId">The ID of the animation clip of the player.</param>
    public void AddPlayerEnterSceneData(
        ushort id,
        string username,
        Vector2 position,
        bool scale,
        Team team,
        byte skinId,
        ushort animationClipId, uint visit = 0
    ) {
        lock (Lock) {
            ClientPlayerEnterScene playerEnterScene;
            if (visit != 0) {
                var member = FindOrCreatePacketData<RoomPlayerEnter>(id, ClientUpdatePacketId.RoomPlayerEnter);
                member.Visit = visit;
                playerEnterScene = member;
            } else {
                playerEnterScene = FindOrCreatePacketData<ClientPlayerEnterScene>(id, ClientUpdatePacketId.PlayerEnterScene);
            }
            playerEnterScene.Id = id;
            playerEnterScene.Username = username;
            playerEnterScene.Position = position;
            playerEnterScene.Scale = scale;
            playerEnterScene.Team = team;
            playerEnterScene.SkinId = skinId;
            playerEnterScene.AnimationClipId = animationClipId;
        }
    }

    /// <summary>
    /// Add player already in scene data to the current packet.
    /// </summary>
    /// <param name="playerEnterSceneList">An enumerable of ClientPlayerEnterScene instances to add.</param>
    /// <param name="entitySpawnList">An enumerable of EntitySpawn instances to add.</param> 
    /// <param name="entityUpdateList">An enumerable of EntityUpdate instances to add.</param>
    /// <param name="reliableEntityUpdateList">An enumerable of ReliableEntityUpdate instances to add.</param>
    /// <param name="sceneHost">Whether the player is the scene host.</param>
    public void AddPlayerAlreadyInSceneData(
        IEnumerable<ClientPlayerEnterScene> playerEnterSceneList,
        IEnumerable<EntitySpawn> entitySpawnList = null,
        IEnumerable<EntityUpdate> entityUpdateList = null,
        IEnumerable<ReliableEntityUpdate> reliableEntityUpdateList = null,
        bool sceneHost = false, RoomStamp room = default, bool transfer = false, EncounterProgress encounter = null,
        Dictionary<ushort, SpawnLife> lives = null, ushort recipient = 0
    ) {
        lock (Lock) {
            Room = room;
            SpawnLives = lives ?? new Dictionary<ushort, SpawnLife>();
            // The new recipient baseline supersedes pending entries for the old room.
            if (room.Lease != 0 && !transfer &&
                CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.RoomPlayerEnter, out var entries))
                ((RawPacketDataCollection) entries).DataInstances.Clear();
            ClientPlayerAlreadyInScene alreadyInScene = room.Lease == 0
                ? new ClientPlayerAlreadyInScene()
                : new RoomBootstrap { Recipient = recipient, Room = room, Transfer = transfer, Spawns = new SpawnBaseline { Room = room, Lives = SpawnLives }, Encounter = encounter == null ? null : encounter with { Room = room } };
            alreadyInScene.SceneHost = sceneHost;
            alreadyInScene.PlayerEnterSceneList.AddRange(playerEnterSceneList);

            if (entitySpawnList != null) {
                alreadyInScene.EntitySpawnList.AddRange(entitySpawnList);
            }

            if (entityUpdateList != null) {
                alreadyInScene.EntityUpdateList.AddRange(entityUpdateList);
            }

            if (reliableEntityUpdateList != null) {
                alreadyInScene.ReliableEntityUpdateList.AddRange(reliableEntityUpdateList);
            }

            if (alreadyInScene is RoomBootstrap bootstrap) {
                CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.RoomBootstrap, new RoomBootstrapBatch(bootstrap));
            } else {
                CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.PlayerAlreadyInScene, alreadyInScene);
            }
        }
    }

    /// <summary>
    /// Add player leave scene data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player that left the scene.</param>
    /// <param name="sceneName">The name of the scene that the player left.</param>
    public void AddPlayerLeaveSceneData(ushort id, string sceneName) {
        lock (Lock) {
            CancelRoomEntry(id);
            var playerLeaveScene = FindOrCreatePacketData<ClientPlayerLeaveScene>(id, ClientUpdatePacketId.PlayerLeaveScene);
            playerLeaveScene.Id = id;
            playerLeaveScene.SceneName = sceneName;
        }
    }

    // Leave is decoded before both forms of entry. A pending entry in this
    // unsent frame must not recreate a player after the server removed them.
    private void CancelRoomEntry(ushort id) {
        if (CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.RoomPlayerEnter, out var entries)) {
            ((RawPacketDataCollection) entries).DataInstances.RemoveAll(row => ((RoomPlayerEnter) row).Id == id);
        }
        if (CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.RoomBootstrap, out var batch)) {
            foreach (RoomBootstrap snapshot in ((RoomBootstrapBatch) batch).DataInstances)
                snapshot.PlayerEnterSceneList.RemoveAll(row => row.Id == id);
        }
    }

    /// <summary>
    /// Update a player's position in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="position">The position of the player.</param>
    /// <param name="ridingLift">Whether the player is standing on a Ruins lift.</param>
    public void UpdatePlayerPosition(ushort id, Vector2 position, bool ridingLift = false) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Position);
            playerUpdate.Position = position;
            playerUpdate.RidingLift = ridingLift;
        }
    }

    /// <summary>
    /// Update a player's scale in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="scale">The scale of the player.</param>
    public void UpdatePlayerScale(ushort id, bool scale) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Scale);
            playerUpdate.Scale = scale;
        }
    }

    /// <summary>
    /// Update a player's map position in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="mapPosition">The map position of the player.</param>
    public void UpdatePlayerMapPosition(ushort id, Vector2 mapPosition) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.MapPosition);
            playerUpdate.MapPosition = mapPosition;
        }
    }

    /// <summary>
    /// Update whether the player has a map icon.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="hasIcon">Whether the player has a map icon.</param>
    public void UpdatePlayerMapIcon(ushort id, bool hasIcon) {
        lock (Lock) {
            var playerMapUpdate = FindOrCreatePacketData<PlayerMapUpdate>(id, ClientUpdatePacketId.PlayerMapUpdate);
            playerMapUpdate.HasIcon = hasIcon;
        }
    }

    /// <summary>
    /// Update a player's animation in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="clipId">The ID of the animation clip.</param>
    /// <param name="frame">The frame of the animation.</param>
    /// <param name="effectInfo">Boolean array containing effect info.</param>
    public void UpdatePlayerAnimation(ushort id, ushort clipId, byte frame, bool[] effectInfo) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Animation);

            var animationInfo = new AnimationInfo {
                ClipId = clipId,
                Frame = frame,
                EffectInfo = effectInfo
            };

            playerUpdate.AnimationInfos.Add(animationInfo);
        }
    }

    /// <summary>
    /// Set entity spawn data for an entity that spawned.
    /// </summary>
    /// <param name="id">The ID of the entity.</param>
    /// <param name="spawningType">The type of the entity that spawned the new entity.</param>
    /// <param name="spawnedType">The type of the entity that was spawned.</param>
    public void SetEntitySpawn(ushort id, EntityType spawningType, EntityType spawnedType, bool arenaMember) {
        lock (Lock) {
            PacketDataCollection<EntitySpawn> entitySpawnCollection;

            if (CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.EntitySpawn, out var packetData)) {
                entitySpawnCollection = (PacketDataCollection<EntitySpawn>) packetData;
            } else {
                entitySpawnCollection = new PacketDataCollection<EntitySpawn>();
                CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.EntitySpawn, entitySpawnCollection);
            }
            
            entitySpawnCollection.DataInstances.Add(new EntitySpawn {
                Room = Room,
                Id = id,
                SpawningType = spawningType,
                SpawnedType = spawnedType, ArenaMember = arenaMember
            });
        }
    }

    /// <summary>
    /// Find or create an entity update instance in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <typeparam name="T">The type of the entity update. Either <see cref="EntityUpdate"/> or
    /// <see cref="ReliableEntityUpdate"/>.</typeparam>
    /// <returns>An instance of the entity update in the packet.</returns>
    private T FindOrCreateEntityUpdate<T>(ushort entityId) where T : BaseEntityUpdate, new() {
        var entityUpdate = default(T);
        PacketDataCollection<T> entityUpdateCollection;
        
        var packetId = typeof(T) == typeof(EntityUpdate) 
            ? ClientUpdatePacketId.EntityUpdate 
            : ClientUpdatePacketId.ReliableEntityUpdate;

        // First check whether there actually exists entity data at all
        if (CurrentUpdatePacket.TryGetSendingPacketData(
                packetId,
                out var packetData)
           ) {
            // And if there exists data already, try to find a match for the entity type and id
            entityUpdateCollection = (PacketDataCollection<T>) packetData;
            foreach (var existingPacketData in entityUpdateCollection.DataInstances) {
                var existingEntityUpdate = (T) existingPacketData;
                if (existingEntityUpdate.Id == entityId && existingEntityUpdate.Room == Room && existingEntityUpdate.Epoch == Epoch(entityId)) {
                    entityUpdate = existingEntityUpdate;
                    break;
                }
            }
        } else {
            // If no data exists yet, we instantiate the data collection class and put it at the respective key
            entityUpdateCollection = new PacketDataCollection<T>();
            CurrentUpdatePacket.SetSendingPacketData(packetId, entityUpdateCollection);
        }

        // If no existing instance was found, create one and add it to the (newly created) collection
        if (entityUpdate == null) {
            entityUpdate = new T { Id = entityId, Room = Room, Epoch = Epoch(entityId) };
            entityUpdateCollection.DataInstances.Add(entityUpdate);
        }

        return entityUpdate;
    }

    /// <summary>
    /// Update an entity's position in the packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="position">The position of the entity.</param>
    public void UpdateEntityPosition(ushort entityId, Vector2 position) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Position);
            entityUpdate.Position = position;
        }
    }
        
    /// <summary>
    /// Update an entity's scale in the packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="scale">The scale data of the entity.</param>
    public void UpdateEntityScale(ushort entityId, EntityUpdate.ScaleData scale) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Scale);
            entityUpdate.Scale.Merge(scale);
        }
    }
        
    /// <summary>
    /// Update an entity's animation in the packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="animationId">The animation ID of the entity.</param>
    /// <param name="animationWrapMode">The wrap mode of the animation of the entity.</param>
    public void UpdateEntityAnimation(ushort entityId, byte animationId, byte animationWrapMode) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Animation);
            entityUpdate.AnimationId = animationId;
            entityUpdate.AnimationWrapMode = animationWrapMode;
        }
    }
        
    internal void UpdateEntityTarget(ushort id, EntityTarget target) {
        lock (Lock) {
            var update = FindOrCreateEntityUpdate<ReliableEntityUpdate>(id);
            update.UpdateTypes.Add(EntityUpdateType.Target);
            update.Target = target;
        }
    }

    /// <summary>
    /// Update whether an entity is active or not.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="isActive">Whether the entity is active or not.</param>
    public void UpdateEntityIsActive(ushort entityId, bool isActive) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Active);
            entityUpdate.IsActive = isActive;
        }
    }
        
    /// <summary>
    /// Add data to an entity's update in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="data">The list of entity network data to add.</param>
    public void AddEntityData(ushort entityId, List<EntityNetworkData> data) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Data);
            foreach (var part in data) entityUpdate.AddLiveData(part);
        }
    }
    
    /// <summary>
    /// Add host entity FSM data to the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="fsmIndex">The index of the FSM of the entity.</param>
    /// <param name="data">The host FSM data to add.</param>
    public void AddEntityHostFsmData(ushort entityId, byte fsmIndex, EntityHostFsmData data) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.HostFsm);

            if (entityUpdate.HostFsmData.TryGetValue(fsmIndex, out var existingData)) {
                existingData.MergeData(data);
            } else {
                entityUpdate.HostFsmData.Add(fsmIndex, data);
            }
        }
    }

    private uint _nailSoulTotal;

    public void AddConfirmedNails(uint count) {
        lock (Lock) {
            _nailSoulTotal += count;
            CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.NailSoulTotal,
                new NailSoulTotal { Count = _nailSoulTotal });
        }
    }

    /// <summary>
    /// Add player death data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    public void AddPlayerDeathData(ushort id) {
        lock (Lock) {
            var playerDeath = FindOrCreatePacketData<GenericClientData>(id, ClientUpdatePacketId.PlayerDeath);
            playerDeath.Id = id;
        }
    }

    /// <summary>
    /// Add a player setting update to the current packet for the receiving player.
    /// </summary>
    /// <param name="team">An optional team, if the player's team changed, or null if no such team was supplied.
    /// </param>
    /// <param name="skinId">An optional byte for the ID of the skin, if the player's skin changed, or null if no skin
    /// ID was supplied.</param>
    public void AddPlayerSettingUpdateData(Team? team = null, byte? skinId = null) {
        if (!team.HasValue && !skinId.HasValue) {
            return;
        }
        
        lock (Lock) {
            var playerSettingUpdate = FindOrCreatePacketData(
                ClientUpdatePacketId.PlayerSetting,
                packetData => packetData.Self,
                () => new ClientPlayerSettingUpdate {
                    Self = true
                }
            );

            if (team.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Team);
                playerSettingUpdate.Team = team.Value;
            }

            if (skinId.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Skin);
                playerSettingUpdate.SkinId = skinId.Value;
            }
        }
    }
    
    /// <summary>
    /// Add a player setting update to the current packet for another player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="team">An optional team, if the player's team changed, or null if no such team was supplied.
    /// </param>
    /// <param name="skinId">An optional byte for the ID of the skin, if the player's skin changed, or null if no such
    /// ID was supplied.</param>
    public void AddOtherPlayerSettingUpdateData(ushort id, Team? team = null, byte? skinId = null) {
        lock (Lock) {
            var playerSettingUpdate = FindOrCreatePacketData(
                ClientUpdatePacketId.PlayerSetting,
                packetData => packetData.Id == id && !packetData.Self,
                () => new ClientPlayerSettingUpdate {
                    Id = id
                }
            );

            if (team.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Team);
                playerSettingUpdate.Team = team.Value;
            }

            if (skinId.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Skin);
                playerSettingUpdate.SkinId = skinId.Value;
            }
        }
    }

    /// <summary>
    /// Update the server settings in the current packet.
    /// </summary>
    /// <param name="serverSettings">The ServerSettings instance.</param>
    public void UpdateServerSettings(ServerSettings serverSettings) {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(
                ClientUpdatePacketId.ServerSettingsUpdated,
                new ServerSettingsUpdate {
                    ServerSettings = serverSettings
                }
            );
        }
    }

    /// <summary>
    /// Set that the client is disconnected from the server with the given reason.
    /// </summary>
    /// <param name="reason">The reason for the disconnect.</param>
    public void SetDisconnect(DisconnectReason reason) {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(
                ClientUpdatePacketId.ServerClientDisconnect,
                new ServerClientDisconnect {
                    Reason = reason
                }
            );
        }
    }

    /// <summary>
    /// Add a chat message to the current packet.
    /// </summary>
    /// <param name="message">The string message.</param>
    public void AddChatMessage(string message) {
        lock (Lock) {
            PacketDataCollection<ChatMessage> packetDataCollection;

            if (CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.ChatMessage, out var packetData)) {
                packetDataCollection = (PacketDataCollection<ChatMessage>) packetData;
            } else {
                packetDataCollection = new PacketDataCollection<ChatMessage>();

                CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.ChatMessage, packetDataCollection);
            }

            packetDataCollection.DataInstances.Add(new ChatMessage {
                Message = message
            });
        }
    }
    
    /// <summary>
    /// Set save update data.
    /// </summary>
    /// <param name="index">The index of the save data entry.</param>
    /// <param name="value">The array of bytes that represents the changed value.</param>
    public void SetSaveUpdate(ushort index, byte[] value) {
        lock (Lock) {
            PacketDataCollection<SaveUpdate> saveUpdateCollection;

            if (CurrentUpdatePacket.TryGetSendingPacketData(ClientUpdatePacketId.SaveUpdate, out var packetData)) {
                saveUpdateCollection = (PacketDataCollection<SaveUpdate>) packetData;
            } else {
                saveUpdateCollection = new PacketDataCollection<SaveUpdate>();
                CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.SaveUpdate, saveUpdateCollection);
            }
            
            saveUpdateCollection.DataInstances.Add(new SaveUpdate {
                SaveDataIndex = index,
                Value = value
            });
        }
    }
}
