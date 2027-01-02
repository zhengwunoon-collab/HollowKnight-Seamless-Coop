using System.Collections.Generic;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Networking.Packet.Update;

/// <summary>
/// Specialization of the update packet for client to server communication.
/// </summary>
internal class ServerUpdatePacket : UpdatePacket<ServerUpdatePacketId> {
    // Remainders can return to zero on assembly. Respawn locations can
    // change in either direction. Compare source frames per field because
    // older v25 clients can send only the changed part of a checkpoint.
    internal sealed class FragmentOrder {
        private readonly Dictionary<ushort, long> _frames = new();

        internal void Apply(ServerUpdatePacket packet, long receivedThrough) {
            Filter(packet.NormalPacketData, Position(packet.Sequence, receivedThrough));
            foreach (var prior in packet.ResendPacketData) {
                Filter(prior.Value, Position(prior.Key, receivedThrough));
            }
        }

        private static long Position(ushort origin, long through) =>
            through + unchecked((short) (origin - through));

        private void Filter(Dictionary<ServerUpdatePacketId, IPacketData> data, long position) {
            if (data.TryGetValue(ServerUpdatePacketId.EntityUpdate, out var motion)) EntityUpdate.Stamp(motion, position);
            if (!data.TryGetValue(ServerUpdatePacketId.SaveUpdate, out var field)) return;
            var values = ((RawPacketDataCollection) field).DataInstances;
            var ids = SaveDataMapping.Instance.PlayerDataIndices;
            for (var i = values.Count - 1; i >= 0; --i) {
                var item = (SaveUpdate) values[i];
                var index = item.SaveDataIndex;
                if (!ids.TryGetValue(index, out var name)) continue;
                var length = name switch {
                    "heartPieces" or "vesselFragments" or "respawnType" => sizeof(int),
                    "respawnScene" or "respawnMarkerName" => sizeof(ushort),
                    "mapZone" => sizeof(byte),
                    _ => 0
                };
                if (length == 0) continue;
                // A rejected counter must not supersede a valid retransmission.
                if (item.Value.Length != length ||
                    name is "heartPieces" or "vesselFragments" && !SaveUpdate.ValidFragmentCount(name, System.BitConverter.ToInt32(item.Value, 0)) ||
                    _frames.TryGetValue(index, out var latest) && position < latest)
                    values.RemoveAt(i);
                else _frames[index] = position;
            }
        }
    }

    /// <inheritdoc />
    protected override IPacketData InstantiatePacketDataFromId(ServerUpdatePacketId packetId) {
        switch (packetId) {
            case ServerUpdatePacketId.Slice:
                return new SliceData();
            case ServerUpdatePacketId.SliceAck:
                return new SliceAckData();
            case ServerUpdatePacketId.PlayerUpdate:
                return new PlayerUpdate();
            case ServerUpdatePacketId.PlayerMapUpdate:
                return new PlayerMapUpdate();
            case ServerUpdatePacketId.EntitySpawn:
                return new PacketDataCollection<EntitySpawn>();
            case ServerUpdatePacketId.EntityUpdate:
                return new PacketDataCollection<EntityUpdate>();
            case ServerUpdatePacketId.ReliableEntityUpdate:
                return new PacketDataCollection<ReliableEntityUpdate>();
            case ServerUpdatePacketId.RoomCommand:
                return new PacketDataCollection<RoomCommand>();
            case ServerUpdatePacketId.PlayerEnterScene:
                return new ServerPlayerEnterScene();
            case ServerUpdatePacketId.PlayerLeaveScene:
                return new ServerPlayerLeaveScene();
            case ServerUpdatePacketId.ChatMessage:
                return new ChatMessage();
            case ServerUpdatePacketId.SaveUpdate:
                return new PacketDataCollection<SaveUpdate>();
            case ServerUpdatePacketId.ServerSettings:
                return new ServerSettingsUpdate();
            case ServerUpdatePacketId.PlayerSetting:
                return new ServerPlayerSettingUpdate();
            default:
                return new EmptyData();
        }
    }
}
