using Hkmp.Networking.Packet.Data;

namespace Hkmp.Networking.Packet.Update;

/// <summary>
/// Specialization of the update packet for server to client communication.
/// </summary>
internal class ClientUpdatePacket : UpdatePacket<ClientUpdatePacketId> {
    /// <inheritdoc />
    protected override IPacketData InstantiatePacketDataFromId(ClientUpdatePacketId packetId) {
        switch (packetId) {
            case ClientUpdatePacketId.Slice:
                return new SliceData();
            case ClientUpdatePacketId.SliceAck:
                return new SliceAckData();
            case ClientUpdatePacketId.ServerClientDisconnect:
                return new ServerClientDisconnect();
            case ClientUpdatePacketId.PlayerConnect:
                return new PacketDataCollection<PlayerConnect>();
            case ClientUpdatePacketId.PlayerDisconnect:
                return new PacketDataCollection<ClientPlayerDisconnect>();
            case ClientUpdatePacketId.RoomPlayerEnter:
                return new PacketDataCollection<RoomPlayerEnter>();
            case ClientUpdatePacketId.PlayerEnterScene:
                return new PacketDataCollection<ClientPlayerEnterScene>();
            case ClientUpdatePacketId.PlayerAlreadyInScene:
                return new ClientPlayerAlreadyInScene();
            case ClientUpdatePacketId.PlayerLeaveScene:
                return new PacketDataCollection<ClientPlayerLeaveScene>();
            case ClientUpdatePacketId.PlayerUpdate:
                return new PacketDataCollection<PlayerUpdate>();
            case ClientUpdatePacketId.PlayerMapUpdate:
                return new PacketDataCollection<PlayerMapUpdate>();
            case ClientUpdatePacketId.EntitySpawn:
                return new PacketDataCollection<EntitySpawn>();
            case ClientUpdatePacketId.EntityUpdate:
                return new PacketDataCollection<EntityUpdate>();
            case ClientUpdatePacketId.ReliableEntityUpdate:
                return new PacketDataCollection<ReliableEntityUpdate>();
            case ClientUpdatePacketId.RoomBootstrap:
                return new RoomBootstrapBatch();
            case ClientUpdatePacketId.PlayerDeath:
                return new PacketDataCollection<GenericClientData>();
            case ClientUpdatePacketId.SpawnBaseline:
                return new PacketDataCollection<SpawnBaseline>();
            case ClientUpdatePacketId.OwnedArea:
                return new PacketDataCollection<OwnedArea>();
            case ClientUpdatePacketId.SessionPopulation:
                return new SessionPopulation();
            case ClientUpdatePacketId.VictoryRoster: return new VictoryRoster();
            case ClientUpdatePacketId.ShadeRoster: return new ShadeRoster();
            case ClientUpdatePacketId.BossRoster:
                return new BossRoster();
            case ClientUpdatePacketId.EncounterProgress:
                return new EncounterProgress();
            case ClientUpdatePacketId.NailSoulTotal:
                return new NailSoulTotal();
            case ClientUpdatePacketId.PlayerSetting:
                return new PacketDataCollection<ClientPlayerSettingUpdate>();
            case ClientUpdatePacketId.ServerSettingsUpdated:
                return new ServerSettingsUpdate();
            case ClientUpdatePacketId.ChatMessage:
                return new PacketDataCollection<ChatMessage>();
            case ClientUpdatePacketId.SaveUpdate:
                return new PacketDataCollection<SaveUpdate>();
            default:
                return new EmptyData();
        }
    }
}
