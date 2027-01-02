using Hkmp.Animation;
using Hkmp.Game;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Client.Save;
using Hkmp.Game.Settings;
using Hkmp.Math;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Packet.Update;
using Hkmp.Util;

namespace Hkmp.Networking.Client;

/// <summary>
/// Specialization of <see cref="UdpUpdateManager{TOutgoing,TPacketId}"/> for client to server packet sending.
/// </summary>
internal class ClientUpdateManager : UdpUpdateManager<ServerUpdatePacket, ServerUpdatePacketId> {
    internal SessionPopulation Population { get; set; }
    internal bool VictoryRevival { get; set; }
    internal bool HornetAdmission { get; set; }
    internal bool DetachedFlight { get; set; }
    internal bool BossRetry { get; set; }
    internal bool BossTargeting { get; set; }
    internal bool BossParticipants { get; set; }
    internal bool Admitted => _participation != null;
    public RoomStamp Room { get; set; }
    public System.Collections.Generic.Dictionary<ushort, SpawnLife> SpawnLives { get; set; } = new();
    public uint Epoch(ushort id) => SpawnLives.TryGetValue(id, out var life) ? life.Epoch : 0;

    // Leave and subsequent enter can overtake the final reliable hit. Both carry
    // the latest changed health under its original lease until a new baseline arrives.
    private readonly System.Collections.Generic.Dictionary<ushort, ReliableEntityUpdate> _terminals = new();
    private readonly System.Collections.Generic.List<RestCommit> _rests = new();
    private uint _visit;
    private uint? _invalidCompassVisit, _invalidSampleVisit;
    internal uint PendingVisit => _visit;
    private uint _restSequence;
    private ArenaParticipation _participation;

    // One most recent remote sample, never a movement history. Capture the
    // age of applied gameplay separately from the transport heartbeat.
    private int _connectedAt;
    private int? _roomUpdate, _motion;
    private int _lastPeer = -1, _x, _y;

    internal void ClearSample() {
        _roomUpdate = _motion = null;
        _lastPeer = -1;
        _x = _y = 0;
    }

    internal void RoomApplied() => _roomUpdate = System.Environment.TickCount;

    internal void MotionApplied(PlayerUpdate update) {
        _motion = System.Environment.TickCount;
        _lastPeer = update.Id;
        _x = (int)update.Position.X;
        _y = (int)update.Position.Y;
    }

    internal System.Func<string> Snapshot { get; set; }

    internal void TracePlay(string step) {
        var now = System.Environment.TickCount;
        int Age(int? then) => then.HasValue ? System.Math.Max(0, unchecked(now - then.Value)) : -1;
        TraceSession(step, _lastPeer, Room, Population?.Count ?? 0, System.FormattableString.Invariant(
            $" ageMs={Age(_connectedAt)} roomMs={Age(_roomUpdate)} posMs={Age(_motion)} x={_x} y={_y}") + Snapshot?.Invoke());
    }

    public void BeginConnection() {
        _connectedAt = System.Environment.TickCount;
        ClearSample();
        _visit = _restSequence = 0;
        _invalidCompassVisit = _invalidSampleVisit = null;
        _participation = null;
        _rests.Clear();
        _terminals.Clear();
    }

    public void AcceptBootstrap(RoomStamp stamp) {
        lock (Lock) {
            if (_participation != null && (_participation.Room.Visit != stamp.Visit || _participation.Room.Generation != stamp.Generation))
                _participation = null;
            _terminals.Clear();
            _rests.RemoveAll(rest => rest.Room.Visit < stamp.Visit);
            foreach (var rest in _rests) AddRoomCommand(rest);
        }
    }

    public void ResetArenaParticipation() {
        lock (Lock) _participation = null;
    }

    internal void ResumeDeath() {
        lock (Lock) _participation = new ArenaParticipation { Room = Room, Dead = true };
    }

    public void AdmitToArena() {
        lock (Lock) {
            if (Room.Lease == 0 || _participation != null) return;
            _participation = new ArenaParticipation { Room = Room };
            AddRoomCommand(_participation);
        }
    }

    public void CommitRest() {
        lock (Lock) {
            if (_visit == 0) return;
            var stamp = Room.Lease == 0 ? new RoomStamp(_visit, 0, 0) : Room;
            var rest = new RestCommit { Room = stamp, Sequence = checked(++_restSequence) };
            _rests.Add(rest);
            AddRoomCommand(rest);
        }
    }

    public void AddRoomCommand(IPacketData data) {
        // Reject the invalid command before it enters reliable history. Never
        // synthesize a hit direction, projectile origin or encounter clock.
        if (data is OwnedArea { HasFinitePose: false } ||
            data is OwnedContact hit && !float.IsFinite(hit.Direction) ||
            data is EncounterProgress progress && !float.IsFinite(progress.WaitRemaining)) {
            InvalidSample("pose-combat");
            return;
        }
        lock (Lock) {
            if (!CurrentUpdatePacket.TryGetSendingPacketData(ServerUpdatePacketId.RoomCommand, out var collection)) {
                collection = new PacketDataCollection<RoomCommand>();
                CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.RoomCommand, collection);
            }
            ((PacketDataCollection<RoomCommand>) collection).DataInstances.Add(new RoomCommand { Payload = data });
        }
    }

    /// <inheritdoc />
    public override void ResendReliableData(ServerUpdatePacket lostPacket) {
        lock (Lock) {
            CurrentUpdatePacket.SetLostReliableData(lostPacket);
        }
    }

    /// <summary>
    /// Find an existing or create a new PlayerUpdate instance in the current update packet.
    /// </summary>
    /// <returns>The existing or new PlayerUpdate instance.</returns>
    private PlayerUpdate FindOrCreatePlayerUpdate() {
        if (!CurrentUpdatePacket.TryGetSendingPacketData(
                ServerUpdatePacketId.PlayerUpdate,
                out var packetData)) {
            packetData = new PlayerUpdate();
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerUpdate, packetData);
        }

        return (PlayerUpdate) packetData;
    }

    /// <summary>
    /// Set slice data in the current packet.
    /// </summary>
    /// <param name="chunkId">The ID of the chunk the slice belongs to.</param>
    /// <param name="sliceId">The ID of the slice within the chunk.</param>
    /// <param name="numSlices">The number of slices in the chunk.</param>
    /// <param name="data">The raw data in the slice as a byte array.</param>
    public void SetSliceData(byte chunkId, byte sliceId, byte numSlices, byte[] data) {
        lock (Lock) {
            var sliceData = new SliceData {
                ChunkId = chunkId,
                SliceId = sliceId,
                NumSlices = numSlices,
                Data = data
            };

            // The old v25 reader ignores unknown save indices. Offer alongside the existing
            // login slice without changing the v25 or Shade capability trailers.
            SetSaveUpdate(KeyPayments.UpdateIndex, [1]);
            SetSaveUpdate(GeoGift.Index, [1]);
            SetSaveUpdate(WarriorEssence.OfferIndex, [1]);
            SetSaveUpdate(WarriorEssence.OfferIndex, [2]); // Personal dream-ghost receipts alongside the balance.
            SetSaveUpdate(WarriorEssence.OfferIndex, [3]); // Personal visits to previously settled graves.
            SetSaveUpdate(Finale.Offer, [1]);
            SetSaveUpdate(SaveUpdate.PersonalJournal, [1]);
            SetSaveUpdate(SaveUpdate.MixedQuests, [1]);
            SetSaveUpdate(MatchLevel.Index, [1]);
            SetSaveUpdate(MatchLevel.Index, [2]); // Optional navigation and access, alongside legacy M20.
            SetSaveUpdate(MatchLevel.Index, [3]); // Recipient-selected member and categories.
            SetSaveUpdate(MatchLevel.Index, [4]); // Optional fragments and separate Kingsoul confirmation.
            SetSaveUpdate(MatchLevel.Index, [5]); // Can receive independent campaign branches.
            SetSaveUpdate(MatchLevel.Index, [6]); // Local character state can be scoped to one campaign.
            SetSaveUpdate(MatchLevel.Index, [8]); // Member character + wallet in a single ShadeChange, and contact profiles.
            SetSaveUpdate(RoomFrame.Index, [1]);
            if (Segments != null) SetSaveUpdate(Transport.UdpSegments.Offer, [1]);
            SetSaveUpdate(GodhomeDoor.Index, [1]);
            if (PeerRelease.Offer != null) SetSaveUpdate(PeerRelease.Index, PeerRelease.Offer);
            CurrentUpdatePacket.ShadeCapability = true;
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.Slice, sliceData);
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

            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.SliceAck, sliceAckData);
        }
    }

    /// <summary>
    /// Update the player position in the current packet.
    /// </summary>
    /// <param name="position">Vector2 representing the new position.</param>
    /// <param name="ridingLift">Whether the player is standing on a Ruins lift.</param>
    public void UpdatePlayerPosition(Vector2 position, bool ridingLift = false) {
        if (!position.IsFinite) {
            InvalidSample("pose-player");
            return;
        }
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Position);
            playerUpdate.Position = position;
            playerUpdate.RidingLift = ridingLift;
        }
    }

    /// <summary>
    /// Update the player scale in the current packet.
    /// </summary>
    /// <param name="scale">The boolean scale.</param>
    public void UpdatePlayerScale(bool scale) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Scale);
            playerUpdate.Scale = scale;
        }
    }

    // Remember the first bad transient sample per visit, not every frame.
    internal void InvalidSample(string step) {
        if (_invalidSampleVisit == _visit) return;
        _invalidSampleVisit = _visit;
        TraceSession(step, room: Room.Visit == _visit ? Room : new RoomStamp(_visit, 0, 0));
    }

    internal void InvalidCompass(string step) {
        if (_invalidCompassVisit == _visit) return;
        _invalidCompassVisit = _visit;
        TraceSession(step, room: Room.Visit == _visit ? Room : new RoomStamp(_visit, 0, 0));
    }

    /// <summary>
    /// Update the player map position in the current packet.
    /// </summary>
    /// <param name="mapPosition">Vector2 representing the new map position.</param>
    public void UpdatePlayerMapPosition(Vector2 mapPosition) {
        // A non-finite compass projection would invalidate the entire update
        // at Packet.ReadFloat, including room admission and personal saves.
        if (!mapPosition.IsFinite) {
            InvalidCompass("map-invalid");
            return;
        }
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.MapPosition);
            playerUpdate.MapPosition = mapPosition;
        }
    }

    /// <summary>
    /// Update whether the player has a map icon.
    /// </summary>
    /// <param name="hasIcon">Whether the player has a map icon.</param>
    public void UpdatePlayerMapIcon(bool hasIcon) {
        lock (Lock) {
            if (!CurrentUpdatePacket.TryGetSendingPacketData(
                    ServerUpdatePacketId.PlayerMapUpdate,
                    out var packetData
                )) {
                packetData = new PlayerMapUpdate();
                CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerMapUpdate, packetData);
            }

            ((PlayerMapUpdate) packetData).HasIcon = hasIcon;
        }
    }

    /// <summary>
    /// Update the player animation in the current packet.
    /// </summary>
    /// <param name="clip">The animation clip.</param>
    /// <param name="frame">The frame of the animation.</param>
    /// <param name="effectInfo">Boolean array of effect info.</param>
    public void UpdatePlayerAnimation(AnimationClip clip, int frame = 0, bool[] effectInfo = null) {
        if (effectInfo is { Length: > byte.MaxValue }) {
            InvalidSample("pose-effect");
            return;
        }
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Animation);

            // Create a new animation info instance
            var animationInfo = new AnimationInfo {
                ClipId = (ushort) clip,
                Frame = (byte) frame,
                EffectInfo = effectInfo
            };

            // And add it to the list of animation info instances
            playerUpdate.AnimationInfos.Add(animationInfo);
        }
    }
    
    /// <summary>
    /// Set entity spawn data for an entity that spawned later in the scene.
    /// </summary>
    /// <param name="id">The ID of the entity.</param>
    /// <param name="spawningType">The type of the entity that spawned the new entity.</param>
    /// <param name="spawnedType">The type of the entity that was spawned.</param>
    public void SetEntitySpawn(ushort id, EntityType spawningType, EntityType spawnedType, bool arenaMember) {
        lock (Lock) {
            PacketDataCollection<EntitySpawn> entitySpawnCollection;

            // Check if there is an existing data collection or create one if not
            if (CurrentUpdatePacket.TryGetSendingPacketData(ServerUpdatePacketId.EntitySpawn, out var packetData)) {
                entitySpawnCollection = (PacketDataCollection<EntitySpawn>) packetData;
            } else {
                entitySpawnCollection = new PacketDataCollection<EntitySpawn>();
                CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.EntitySpawn, entitySpawnCollection);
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
    /// Find an existing or create a new EntityUpdate instance in the current update packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <typeparam name="T">The type of the entity update. Either <see cref="EntityUpdate"/> or
    /// <see cref="ReliableEntityUpdate"/>.</typeparam>
    /// <returns>The existing or new EntityUpdate instance.</returns>
    private T FindOrCreateEntityUpdate<T>(ushort entityId) where T : BaseEntityUpdate, new() {
        var entityUpdate = default(T);
        PacketDataCollection<T> entityUpdateCollection;

        var packetId = typeof(T) == typeof(EntityUpdate) 
            ? ServerUpdatePacketId.EntityUpdate 
            : ServerUpdatePacketId.ReliableEntityUpdate;

        // First check whether there actually exists entity data at all
        if (CurrentUpdatePacket.TryGetSendingPacketData(
                packetId,
                out var packetData
        )) {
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
    /// Update an entity's position in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="position">The new position of the entity.</param>
    public void UpdateEntityPosition(ushort entityId, Vector2 position) {
        if (!position.IsFinite) {
            InvalidSample("pose-entity");
            return;
        }
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Position);
            entityUpdate.Position = position;
        }
    }

    /// <summary>
    /// Update an entity's scale in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="scale">The scale data of the entity.</param>
    public bool UpdateEntityScale(ushort entityId, EntityUpdate.ScaleData scale) {
        if (!scale.CanSend) {
            InvalidSample("pose-scale");
            return false;
        }
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Scale);
            entityUpdate.Scale.Merge(scale);
            return true;
        }
    }

    /// <summary>
    /// Update an entity's animation ID in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="animationId">The new animation ID of the entity.</param>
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
    /// <param name="data">The entity network data to add.</param>
    /// <param name="shadeRecovery">Whether this session reserves the personal Shade slots.</param>
    public void AddEntityData(ushort entityId, EntityNetworkData data, bool shadeRecovery = false) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId);

            entityUpdate.UpdateTypes.Add(EntityUpdateType.Data);
            entityUpdate.AddLiveData(data);
            // A departure can overtake a helper's final hit. Only authored
            // enemies also carry nonlethal wounds across the room boundary.
            var authored = entityId >= OrdinarySpawnCatalog.Authored;
            if ((authored || shadeRecovery && ShadeRoster.Contains(entityId)) &&
                data.Type == Hkmp.Game.Client.Entity.Component.EntityComponentType.HealthSnapshot &&
                EnemyHealthSnapshot.Decode(data) is { } health && (health.Dead || authored && health.Revision > 1) &&
                health.Epoch == entityUpdate.Epoch) {
                var terminal = new ReliableEntityUpdate { Id = entityId, Room = Room, Epoch = health.Epoch };
                terminal.UpdateTypes.Add(EntityUpdateType.Data);
                terminal.GenericData.Add(data);
                if (!_terminals.TryGetValue(entityId, out var last) || last.Epoch < health.Epoch ||
                    last.Epoch == health.Epoch && health.Follows(EnemyHealthSnapshot.Decode(last.GenericData[0]))) _terminals[entityId] = terminal;
            }
        }
    }

    /// <summary>
    /// Add host entity FSM data to the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="fsmIndex">The index of the FSM of the entity.</param>
    /// <param name="data">The host FSM data to add.</param>
    /// <param name="completedCue">Optional native event delivered by this FSM in the same update.</param>
    public bool AddEntityHostFsmData(ushort entityId, byte fsmIndex, EntityHostFsmData data, EntityNetworkData completedCue = null) {
        if (!data.CanSend()) {
            InvalidSample("pose-fsm");
            return false;
        }
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId);

            if (completedCue != null) {
                entityUpdate.UpdateTypes.Add(EntityUpdateType.Data);
                entityUpdate.GenericData.Add(completedCue);
            }
            entityUpdate.UpdateTypes.Add(EntityUpdateType.HostFsm);

            if (entityUpdate.HostFsmData.TryGetValue(fsmIndex, out var existingData)) {
                existingData.MergeData(data);
            } else {
                entityUpdate.HostFsmData.Add(fsmIndex, data);
            }
            return true;
        }
    }

    /// <summary>
    /// Set that the player has disconnected in the current packet.
    /// </summary>
    public void SetPlayerDisconnect() {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerDisconnect, new EmptyData());
        }
    }

    /// <summary>
    /// Set enter scene data in the current packet.
    /// </summary>
    /// <param name="sceneName">The name of the entered scene.</param>
    /// <param name="position">The position of the player.</param>
    /// <param name="scale">The scale of the player.</param>
    /// <param name="animationClipId">The animation clip ID of the player.</param>
    public void SetEnterSceneData(
        string sceneName,
        Vector2 position,
        bool scale,
        ushort animationClipId,
        uint visit = 0
    ) {
        lock (Lock) {
            if (visit != 0) {
                _visit = visit;
                var command = new RoomVisit {
                    Visit = visit, NewSceneName = sceneName, Position = position,
                    Scale = scale, AnimationClipId = animationClipId
                };
                command.Terminals.AddRange(_terminals.Values);
                command.Rests.AddRange(_rests);
                command.FinalParticipation = _participation;
                AddRoomCommand(command);
                return;
            }
            CurrentUpdatePacket.SetSendingPacketData(
                ServerUpdatePacketId.PlayerEnterScene,
                new ServerPlayerEnterScene {
                    NewSceneName = sceneName,
                    Position = position,
                    Scale = scale,
                    AnimationClipId = animationClipId
                }
            );
        }
    }

    /// <summary>
    /// Set that the player has left the given scene in the current packet.
    /// </summary>
    /// <param name="sceneName">The name of the scene that the player left.</param>
    public void SetLeftScene(string sceneName) {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(
                ServerUpdatePacketId.PlayerLeaveScene, 
                new ServerPlayerLeaveScene {
                    SceneName = sceneName
                }
            );
        }
    }

    /// <summary>
    /// Set that the player has died in the current packet.
    /// </summary>
    public void SetDeath() {
        lock (Lock) {
            if (_participation is { Dead: false } entered && entered.Room.Visit == _visit) {
                _participation = new ArenaParticipation { Room = entered.Room, Dead = true };
                AddRoomCommand(_participation);
                if (VictoryRevival) return;
            }
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerDeath, new ReliableEmptyData());
        }
    }

    /// <summary>
    /// Set a chat message in the current packet.
    /// </summary>
    /// <param name="message">The string message.</param>
    public void SetChatMessage(string message) {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.ChatMessage, new ChatMessage {
                Message = message
            });
        }
    }

    // As for respawn, the receiver holds ServerSaveLock across this v25 collection.
    // The UI may expose a transient 4/3 and may reset it before raising the cap.
    internal bool TrySetFragment(ushort source, bool mask, int previousCap, int previousRest, int cap, int rest) {
        var unit = mask ? 4 : 3;
        if (previousRest < 0 || previousRest >= unit || rest != (previousRest + 1) % unit ||
            cap != previousCap + (rest != 0 ? 0 : mask ? 1 : 33)) return false;
        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        lock (Lock) {
            SetSaveUpdate(source, [1]);
            if (cap != previousCap)
                SetSaveUpdate(fields[mask ? "maxHealthBase" : "MPReserveMax"], System.BitConverter.GetBytes(cap));
            SetSaveUpdate(fields[mask ? "heartPieces" : "vesselFragments"], System.BitConverter.GetBytes(rest));
        }
        return true;
    }

    // The sender can rotate CurrentUpdatePacket between two SetSaveUpdate
    // calls. Keep one native checkpoint together, using the same v25 fields.
    internal void SetRespawn(string scene, string marker, int type, byte zone) {
        if (!EncodeUtil.TryGetStringIndex(scene, out var room) || !EncodeUtil.TryGetStringIndex(marker, out var point)) {
            Logging.Logger.Warn("Unsupported respawn location, retaining the last checkpoint");
            return;
        }

        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        lock (Lock) {
            SetSaveUpdate(fields["respawnScene"], System.BitConverter.GetBytes(room));
            SetSaveUpdate(fields["mapZone"], [zone]);
            SetSaveUpdate(fields["respawnMarkerName"], System.BitConverter.GetBytes(point));
            SetSaveUpdate(fields["respawnType"], System.BitConverter.GetBytes(type));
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

            if (CurrentUpdatePacket.TryGetSendingPacketData(ServerUpdatePacketId.SaveUpdate, out var packetData)) {
                saveUpdateCollection = (PacketDataCollection<SaveUpdate>) packetData;
            } else {
                saveUpdateCollection = new PacketDataCollection<SaveUpdate>();
                CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.SaveUpdate, saveUpdateCollection);
            }
            
            saveUpdateCollection.DataInstances.Add(new SaveUpdate {
                SaveDataIndex = index,
                Value = value
            });
        }
    }

    /// <summary>
    /// Set server settings update.
    /// </summary>
    /// <param name="serverSettings">The server settings instance that contains the updated values.</param>
    public void SetServerSettingsUpdate(ServerSettings serverSettings) {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.ServerSettings, new ServerSettingsUpdate {
                ServerSettings = serverSettings
            });
        }
    }
    
    /// <summary>
    /// Add a player setting update to the current packet.
    /// </summary>
    /// <param name="team">The team that the player would like to switch to, or null, if the team does not need to be
    /// updated.</param>
    /// <param name="skinId">The ID of the skin that the player would like to switch to, or null, if the skin does not
    /// need to be updated.</param>
    public void AddPlayerSettingUpdate(Team? team = null, byte? skinId = null) {
        if (!team.HasValue && !skinId.HasValue) {
            return;
        }
        
        lock (Lock) {
            if (!CurrentUpdatePacket.TryGetSendingPacketData(
                    ServerUpdatePacketId.PlayerSetting,
                    out var packetData
                )) {
                packetData = new ServerPlayerSettingUpdate();
                CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerSetting, packetData);
            }

            var playerSettingUpdate = (ServerPlayerSettingUpdate) packetData;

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
}
