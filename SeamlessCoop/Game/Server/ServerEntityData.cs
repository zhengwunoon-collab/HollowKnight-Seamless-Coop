using System.Collections.Generic;
using Hkmp.Game.Client.Entity;
using Hkmp.Math;
using Hkmp.Networking.Packet.Data;
using JetBrains.Annotations;

namespace Hkmp.Game.Server;

/// <summary>
/// Class containing all the relevant data managed by the server about an entity.
/// </summary>
internal class ServerEntityData {
    internal EntityUpdate.PositionOrder Positions;
    public bool ArenaMember { get; set; }
    internal EntityTarget Target { get; set; }
    internal ulong ProtectionStamp;
    internal ulong DetachedFlightStamp;
    private EnemyHealthSnapshot _health;
    public EnemyHealthSnapshot Health => _health;
    internal readonly Queue<OwnedContact> PendingContacts = new();
    public void ResetHealth() {
        PendingContacts.Clear();
        _health = null;
        GenericData.RemoveAll(data => data.Type == Client.Entity.Component.EntityComponentType.HealthSnapshot);
    }
    public EnemyHealthSnapshot TerminalHealth => _health?.Dead == true ? _health : null;
    private static readonly bool TraceHealth = System.Environment.GetEnvironmentVariable("HKMP_PHASE1_TRACE") == "1";

    /// <summary>Accept a room host's latest absolute health before caching and forwarding its wire data.</summary>
    public bool AcceptHealth(EntityNetworkData data, string scene, bool isSceneHost, uint lease,
        System.Action<ushort, uint> confirmNails = null, ushort? entityId = null, uint epoch = 0) {
        if (!isSceneHost) {
            return false;
        }
        var state = EnemyHealthSnapshot.Decode(data);
        if (state == null || state.Scene != GodhomeDoor.Native(scene) || state.BossDamage != null && !BossRoster.SupportsAdmission(scene)) return false;
        if (state.Epoch != epoch) {
            Logging.Logger.Info($"[T18] obsolete health scene={scene} id={entityId} epoch={state.Epoch} current={epoch} lease={state.Lease}/{lease} rev={state.Revision} hp={state.Hp}");
            return false;
        }
        if (state.Lease != lease) {
            if (TraceHealth) Logging.Logger.Info($"[Seamless Phase1] obsolete scene={scene} entity={entityId} " +
                $"lease={state.Lease} current={lease} rev={state.Revision}");
            return false;
        }
        if (!state.Follows(_health)) {
            if (TraceHealth) Logging.Logger.Info($"[Seamless Phase1] skip scene={scene} entity={entityId} " +
                $"rev={state.Revision} retained={_health.Revision} hp={_health.Hp}");
            return false;
        }
        var previousReceipt = _health?.ContactReceipt ?? 0;
        if (state.ContactReceipt != previousReceipt &&
            (PendingContacts.Count == 0 || state.ContactReceipt != PendingContacts.Peek().Receipt)) return false;
        var previous = _health?.NailCredits;
        if (previous != null) {
            foreach (var pair in previous) {
                if (state.NailCredits == null || !state.NailCredits.TryGetValue(pair.Key, out var count)
                    || count < pair.Value) return false;
            }
        }
        _health = state;
        if (state.NailCredits != null && confirmNails != null) {
            foreach (var pair in state.NailCredits) {
                ushort before = 0;
                previous?.TryGetValue(pair.Key, out before);
                if (pair.Value > before) confirmNails(pair.Key, (uint)(pair.Value - before));
            }
        }
        return true;
    }

    /// <summary>
    /// Whether this entity spawned while in a scene already.
    /// </summary>
    public bool Spawned { get; set; }
    /// <summary>
    /// The type of the entity that spawned the new entity.
    /// </summary>
    public EntityType SpawningType { get; set; }
    /// <summary>
    /// The type of the entity that was spawned.
    /// </summary>
    public EntityType SpawnedType { get; set; }

    /// <summary>
    /// The last position of the entity.
    /// </summary>
    [CanBeNull]
    public Vector2 Position { get; set; }
    /// <summary>
    /// The last scale data of the entity.
    /// </summary>
    public EntityUpdate.ScaleData Scale { get; set; }
    /// <summary>
    /// The ID of the last played animation.
    /// </summary>
    public byte? AnimationId { get; set; }
    /// <summary>
    /// The wrap mode of the last played animation.
    /// </summary>
    public byte AnimationWrapMode { get; set; }
    /// <summary>
    /// Whether the entity is active.
    /// </summary>
    public bool? IsActive { get; set; }
    
    /// <summary>
    /// Generic data associated with this entity.
    /// </summary>
    public List<EntityNetworkData> GenericData { get; }
    
    /// <summary>
    /// Host FSM data to keep track of for transferring scene host.
    /// </summary>
    public Dictionary<byte, EntityHostFsmData> HostFsmData { get; }

    public ServerEntityData() {
        Scale = new EntityUpdate.ScaleData();
        GenericData = new List<EntityNetworkData>();
        HostFsmData = new Dictionary<byte, EntityHostFsmData>();
    }
}
