using System;
using System.Collections.Generic;
using Hkmp.Game.Client.Entity.Component;
using Hkmp.Logging;
using Hkmp.Math;

namespace Hkmp.Networking.Packet.Data;

/// <summary>
/// Base entity update class for reliable and non-reliable entity update data.
/// </summary>
internal abstract class BaseEntityUpdate : IRoomData {
    protected static readonly int UpdateTypeCount = Enum.GetNames(typeof(EntityUpdateType)).Length;

    public RoomStamp Room { get; set; }
    /// <inheritdoc />
    public abstract bool IsReliable { get; }

    /// <inheritdoc />
    public abstract bool DropReliableDataIfNewerExists { get; }
    
    /// <summary>
    /// The ID of the entity.
    /// </summary>
    public ushort Id { get; set; }
    public uint Epoch { get; set; }

    /// <inheritdoc />
    public abstract void WriteData(IPacket packet);

    /// <inheritdoc />
    public abstract void ReadData(IPacket packet);
}

/// <summary>
/// Packet data for the non-reliable part of an entity update.
/// </summary>
internal class EntityUpdate : BaseEntityUpdate {
    internal bool OnlyPosition => UpdateTypes.Count == 1 && UpdateTypes.Contains(EntityUpdateType.Position);

    // Local sequence extended around ReceivedThrough. Never written to the wire.
    internal long? SourceFrame;
    internal static void Stamp(IPacketData packet, long frame) {
        foreach (EntityUpdate motion in ((RawPacketDataCollection)packet).DataInstances)
            motion.SourceFrame = frame;
    }

    // Owned by each live replica and its server history. Scene admission and life
    // validation precede this check. Older packets may still carry independent actions.
    internal struct PositionOrder {
        private RoomStamp _room;
        private uint _epoch;
        private long? _frame;
        internal bool Accept(EntityUpdate motion) {
            if (!motion.UpdateTypes.Contains(EntityUpdateType.Position)) return false;
            if (motion.SourceFrame is not long frame) return true;
            if (_room == motion.Room && _epoch == motion.Epoch && frame <= _frame) return false;
            _room = motion.Room;
            _epoch = motion.Epoch;
            _frame = frame;
            return true;
        }
    }

    /// <inheritdoc />
    public override bool IsReliable => false;

    /// <inheritdoc />
    public override bool DropReliableDataIfNewerExists => false;

    /// <summary>
    /// A set containing the types of updates contained in this packet.
    /// </summary>
    public HashSet<EntityUpdateType> UpdateTypes { get; }

    /// <summary>
    /// The position of the entity.
    /// </summary>
    public Vector2 Position { get; set; }

    /// <summary>
    /// The scale data of the entity.
    /// </summary>
    public ScaleData Scale { get; set; }
        
    /// <summary>
    /// The ID of the animation of the entity.
    /// </summary>
    public byte AnimationId { get; set; }
    /// <summary>
    /// The wrap mode of the animation.
    /// </summary>
    public byte AnimationWrapMode { get; set; }

    /// <summary>
    /// Construct the entity update data.
    /// </summary>
    public EntityUpdate() {
        UpdateTypes = new HashSet<EntityUpdateType>();
        Scale = new ScaleData();
    }

    /// <inheritdoc />
    public override void WriteData(IPacket packet) {
        Room.Write(packet);
        packet.Write(Id);
        if ((Id & 0x8000) != 0) packet.Write(Epoch);

        // Construct the byte flag representing update types
        byte updateTypeFlag = 0;
        // Keep track of value of current bit
        byte currentTypeValue = 1;

        for (var i = 0; i < UpdateTypeCount; i++) {
            // Cast the current index of the loop to a PlayerUpdateType and check if it is
            // contained in the update type list, if so, we add the current bit to the flag
            if (UpdateTypes.Contains((EntityUpdateType) i)) {
                updateTypeFlag |= currentTypeValue;
            }

            currentTypeValue *= 2;
        }

        // Write the update type flag
        packet.Write(updateTypeFlag);

        // Conditionally write the state and data fields
        if (UpdateTypes.Contains(EntityUpdateType.Position)) {
            packet.Write(Position);
        }

        if (UpdateTypes.Contains(EntityUpdateType.Scale)) {
            Scale.WriteData(packet);
        }

        if (UpdateTypes.Contains(EntityUpdateType.Animation)) {
            packet.Write(AnimationId);
            packet.Write(AnimationWrapMode);
        }
    }

    /// <inheritdoc />
    public override void ReadData(IPacket packet) {
        Room = RoomStamp.Read(packet);
        Id = packet.ReadUShort();
        if ((Id & 0x8000) != 0) Epoch = packet.ReadUInt();

        // Read the byte flag representing update types and reconstruct it
        var updateTypeFlag = packet.ReadByte();
        // Keep track of value of current bit
        var currentTypeValue = 1;

        for (var i = 0; i < UpdateTypeCount; i++) {
            // If this bit was set in our flag, we add the type to the list
            if ((updateTypeFlag & currentTypeValue) != 0) {
                UpdateTypes.Add((EntityUpdateType) i);
            }

            // Increase the value of current bit
            currentTypeValue *= 2;
        }

        // Based on the update types, we read the corresponding values
        if (UpdateTypes.Contains(EntityUpdateType.Position)) {
            Position = packet.ReadVector2();
        }
            
        if (UpdateTypes.Contains(EntityUpdateType.Scale)) {
            Scale.ReadData(packet);
        }

        if (UpdateTypes.Contains(EntityUpdateType.Animation)) {
            AnimationId = packet.ReadByte();
            AnimationWrapMode = packet.ReadByte();
        }
    }

    /// <summary>
    /// Data class containing compact information about an entity's scale, which can be more efficiently networked.
    /// </summary>
    public class ScaleData {
        /// <summary>
        /// Whether this instance originates from a client. This influences how to write certain data.
        /// </summary>
        public bool origin { private get; init; }
        
        /// <summary>
        /// Whether the x of the scale is defined.
        /// </summary>
        public bool x { get; set; }
        /// <summary>
        /// Whether the y of the scale is defined.
        /// </summary>
        public bool y { get; set; }
        /// <summary>
        /// Whether the z of the scale is defined.
        /// </summary>
        public bool z { get; set; }

        /// <summary>
        /// Whether the x of the scale is only flipped from positive to negative or vice versa.
        /// </summary>
        public bool xFlipped { get; set; }
        /// <summary>
        /// Whether the y of the scale is only flipped from positive to negative or vice versa.
        /// </summary>
        public bool yFlipped { get; set; }
        /// <summary>
        /// Whether the z of the scale is only flipped from positive to negative or vice versa.
        /// </summary>
        public bool zFlipped { get; set; }

        /// <summary>
        /// The float value for the x of the scale.
        /// </summary>
        public float xScale { get; set; }
        /// <summary>
        /// The float value for the y of the scale.
        /// </summary>
        public float yScale { get; set; }
        /// <summary>
        /// The float value for the z of the scale.
        /// </summary>
        public float zScale { get; set; }

        /// <summary>
        /// Whether the x of the scale is positive if it was only flipped.
        /// </summary>
        public bool xPos { get; private set; }
        /// <summary>
        /// Whether the y of the scale is positive if it was only flipped.
        /// </summary>
        public bool yPos { get; private set; }
        /// <summary>
        /// Whether the z of the scale is positive if it was only flipped.
        /// </summary>
        public bool zPos { get; private set; }

        /// <summary>
        /// Whether this data instance is empty (no x, y and z defined).
        /// </summary>
        public bool IsEmpty => !x && !y && !z;

        // v25 has only four masks: X, Y, XY and XYZ. A change involving Z
        // must include the current X and Y, even when those axes did not move.
        internal static ScaleData Delta((float x, float y, float z) before, (float x, float y, float z) now) {
            var depth = now.z != before.z;
            return new ScaleData {
                origin = true,
                x = depth || now.x != before.x,
                y = depth || now.y != before.y,
                z = depth,
                xScale = now.x, yScale = now.y, zScale = now.z,
                xFlipped = !depth && now.x != before.x && System.Math.Abs(now.x + before.x) < .0001f,
                yFlipped = !depth && now.y != before.y && System.Math.Abs(now.y + before.y) < .0001f
            };
        }

        internal bool CanSend => !IsEmpty && (!z || x && y) &&
            (!x || float.IsFinite(xScale)) && (!y || float.IsFinite(yScale)) && (!z || float.IsFinite(zScale));

        /// <inheritdoc cref="IPacketData.WriteData" />
        public void WriteData(IPacket packet) {
            // Logger.Debug($"ScaleData.WriteData x: {x}, y: {y}, z: {z}, xFlipped: {xFlipped}, yFlipped: {yFlipped}, zFlipped: {zFlipped}, xScale: {xScale}, yScale: {yScale}, zScale: {zScale}");
            
            // 0 0 0 0 0 0 0 0
            byte flagByte = 0;

            if (x && !y && !z) {
                // Only x defined
                // ( 1 0 ) 0 0 0 0 0 0
                flagByte |= 1;
            } else if (!x && y && !z) {
                // Only y defined
                // ( 0 1 ) 0 0 0 0 0 0
                flagByte |= 2;
            } else if (x && y && !z) {
                // Only x and y defined
                // ( 1 1 ) 0 0 0 0 0 0
                flagByte |= 3;
            }

            if (xFlipped) {
                // 1 x ( 1 ) 0 0 0 0 0
                flagByte |= 4;

                if ((origin && xScale > 0) || (!origin && xPos)) {
                    // 1 x 1 ( 1 ) 0 0 0 0
                    flagByte |= 8;
                }
            }
            
            if (yFlipped) {
                // 1 x x x ( 1 ) 0 0 0
                flagByte |= 16;

                if ((origin && yScale > 0) || (!origin && yPos)) {
                    // 1 x x x 1 ( 1 ) 0 0
                    flagByte |= 32;
                }
            }
            
            if (zFlipped) {
                // 1 x x x x x ( 1 ) 0
                flagByte |= 64;

                if ((origin && zScale > 0) || (!origin && zPos)) {
                    // 1 x x x x x 1 ( 1 )
                    flagByte |= 128;
                }
            }
            
            // Logger.Debug($"  Flag: {flagByte}");
            packet.Write(flagByte);

            if (x && !xFlipped) {
                // Logger.Debug($"  xScale: {xScale}");
                packet.Write(xScale);
            }

            if (y && !yFlipped) {
                // Logger.Debug($"  yScale: {yScale}");
                packet.Write(yScale);
            }

            if (z && !zFlipped) {
                // Logger.Debug($"  zScale: {zScale}");
                packet.Write(zScale);
            }
        }

        /// <inheritdoc cref="IPacketData.ReadData "/>
        public void ReadData(IPacket packet) {
            var flagByte = packet.ReadByte();
            // Logger.Debug($"ScaleData.ReadData flag: {flagByte}");

            var firstBit = (flagByte & 1) != 0;
            var secondBit = (flagByte & 2) != 0;

            if (firstBit) {
                x = true;
            }

            if (secondBit) {
                y = true;
            }

            if (!firstBit && !secondBit) {
                x = y = z = true;
            }

            if ((flagByte & 4) != 0) {
                xFlipped = true;

                if ((flagByte & 8) != 0) {
                    xPos = true;
                }
            }

            if ((flagByte & 16) != 0) {
                yFlipped = true;

                if ((flagByte & 32) != 0) {
                    yPos = true;
                }
            }

            if ((flagByte & 64) != 0) {
                zFlipped = true;

                if ((flagByte & 128) != 0) {
                    zPos = true;
                }
            }

            if (x && !xFlipped) {
                xScale = packet.ReadFloat();
                // Logger.Debug($"  xScale: {xScale}");
            }

            if (y && !yFlipped) {
                yScale = packet.ReadFloat();
                // Logger.Debug($"  yScale: {yScale}");
            }

            if (z && !zFlipped) {
                zScale = packet.ReadFloat();
                // Logger.Debug($"  zScale: {zScale}");
            }
            
            // Logger.Debug($"  x: {x}, y: {y}, z: {z}, xFlipped: {xFlipped}, yFlipped: {yFlipped}, zFlipped: {zFlipped}, xPos: {xPos}, yPos: {yPos}, zPos: {zPos}");
        }

        /// <summary>
        /// Merge the given data into this instance.
        /// </summary>
        /// <param name="data">Another instance of ScaleData.</param>
        public void Merge(ScaleData data) {
            // A flip encodes a target sign, not a magnitude. A later flip
            // cannot replace an earlier absolute size in this packet or history.
            (bool flipped, bool positive, float value) Axis(bool known, float prior, bool flip, bool sign, float value) {
                if (!flip) return (false, false, value);
                var positive = data.origin ? value > 0 : sign;
                if (!known) return (true, positive, value);
                return (false, false, positive ? System.Math.Abs(prior) : -System.Math.Abs(prior));
            }

            if (data.x) {
                (xFlipped, xPos, xScale) = Axis(x && !xFlipped, xScale, data.xFlipped, data.xPos, data.xScale);
                x = true;
            }
            if (data.y) {
                (yFlipped, yPos, yScale) = Axis(y && !yFlipped, yScale, data.yFlipped, data.yPos, data.yScale);
                y = true;
            }
            if (data.z) {
                (zFlipped, zPos, zScale) = Axis(z && !zFlipped, zScale, data.zFlipped, data.zPos, data.zScale);
                z = true;
            }
        }

        /// <inheritdoc />
        public override string ToString() {
            return
                $"ScaleData: x: {x}, y: {y}, z: {z}, xFlipped: {xFlipped}, yFlipped: {yFlipped}, zFlipped: {zFlipped}, xPos: {xPos}, yPos: {yPos}, zPos: {zPos}, xScale: {xScale}, yScale: {yScale}, zScale: {zScale}";
        }
    }
}

/// <summary>Selected Knight and visit at this entity revision. Visit zero explicitly clears the binding.</summary>
internal readonly record struct EntityTarget(uint Revision, ushort Peer, uint Visit) {
    internal void Write(IPacket packet) {
        packet.Write(Revision);
        packet.Write(Visit);
        if (Visit != 0) packet.Write(Peer);
    }

    internal static EntityTarget Read(IPacket packet) {
        var revision = packet.ReadUInt();
        var visit = packet.ReadUInt();
        return new EntityTarget(revision, visit == 0 ? (ushort)0 : packet.ReadUShort(), visit);
    }
}

/// <summary>
/// Packet data for the reliable part of an entity update.
/// </summary>
internal class ReliableEntityUpdate : BaseEntityUpdate {
    public EntityTarget Target { get; set; }

    /// <inheritdoc />
    public override bool IsReliable => true;

    /// <inheritdoc />
    public override bool DropReliableDataIfNewerExists => false;
    
    /// <summary>
    /// A set containing the types of updates contained in this packet.
    /// </summary>
    public HashSet<EntityUpdateType> UpdateTypes { get; }
    
    /// <summary>
    /// Whether the entity is active or not.
    /// </summary>
    public bool IsActive { get; set; }
    
    /// <summary>
    /// List of generic entity network data for entity components and FSM updates.
    /// </summary>
    public List<EntityNetworkData> GenericData { get; }
    
    /// <summary>
    /// Dictionary of data for a host entity's FSMs.
    /// </summary>
    public Dictionary<byte, EntityHostFsmData> HostFsmData { get; }

    /// <summary>
    /// Construct the reliable entity update data.
    /// </summary>
    public ReliableEntityUpdate() {
        UpdateTypes = new HashSet<EntityUpdateType>();
        GenericData = new List<EntityNetworkData>();
        HostFsmData = new Dictionary<byte, EntityHostFsmData>();
    }

    // Position updates are unreliable. Keep a moving enemy's last launch point
    // beside its outcome in one reliable update. v25 skips unknown framed components.
    internal void AddLiveData(EntityNetworkData data) {
        GenericData.Add(data);
        if (data.DropOrigin == null) return;
        var origin = new EntityNetworkData { Type = EntityComponentType.DropOrigin };
        origin.Packet.Write(data.DropOrigin);
        GenericData.Add(origin);
    }

    /// <inheritdoc />
    public override void WriteData(IPacket packet) {
        Room.Write(packet);
        packet.Write(Id);
        if ((Id & 0x8000) != 0) packet.Write(Epoch);

        // Construct the byte flag representing update types
        byte updateTypeFlag = 0;
        // Keep track of value of current bit
        byte currentTypeValue = 1;

        for (var i = 0; i < UpdateTypeCount; i++) {
            // Cast the current index of the loop to a PlayerUpdateType and check if it is
            // contained in the update type list, if so, we add the current bit to the flag
            if (UpdateTypes.Contains((EntityUpdateType) i)) {
                updateTypeFlag |= currentTypeValue;
            }

            currentTypeValue *= 2;
        }

        // Write the update type flag
        packet.Write(updateTypeFlag);
        
        if (UpdateTypes.Contains(EntityUpdateType.Active)) {
            packet.Write(IsActive);
        }

        if (UpdateTypes.Contains(EntityUpdateType.Data)) {
            if (GenericData.Count > byte.MaxValue) {
                Logger.Error("Length of entity network data instances exceeded max value of byte");
            }
                
            var length = (byte)System.Math.Min(GenericData.Count, byte.MaxValue);

            packet.Write(length);
            for (var i = 0; i < length; i++) {
                GenericData[i].WriteData(packet);
            }
        }

        if (UpdateTypes.Contains(EntityUpdateType.Target)) Target.Write(packet);
        if (UpdateTypes.Contains(EntityUpdateType.HostFsm)) {
            var length = (byte) HostFsmData.Count;
            packet.Write(length);

            foreach (var pair in HostFsmData) {
                packet.Write(pair.Key);

                pair.Value.WriteData(packet);
            }
        }
    }

    /// <inheritdoc />
    public override void ReadData(IPacket packet) {
        Room = RoomStamp.Read(packet);
        Id = packet.ReadUShort();
        if ((Id & 0x8000) != 0) Epoch = packet.ReadUInt();

        // Read the byte flag representing update types and reconstruct it
        var updateTypeFlag = packet.ReadByte();
        // Keep track of value of current bit
        var currentTypeValue = 1;

        for (var i = 0; i < UpdateTypeCount; i++) {
            // If this bit was set in our flag, we add the type to the list
            if ((updateTypeFlag & currentTypeValue) != 0) {
                UpdateTypes.Add((EntityUpdateType) i);
            }

            // Increase the value of current bit
            currentTypeValue *= 2;
        }
        
        if (UpdateTypes.Contains(EntityUpdateType.Active)) {
            IsActive = packet.ReadBool();
        }

        if (UpdateTypes.Contains(EntityUpdateType.Data)) {
            var length = packet.ReadByte();

            for (var i = 0; i < length; i++) {
                var entityNetworkData = new EntityNetworkData();
                entityNetworkData.ReadData(packet);
                // Fold the optional presentation into its snapshot before authority,
                // lease and revision checks. It has no standalone effect or history.
                if (entityNetworkData.Type == EntityComponentType.DropOrigin) {
                    if (i > 0 && GenericData.Count != 0 && GenericData[^1].Type == EntityComponentType.HealthSnapshot &&
                        GenericData[^1].DropOrigin == null && entityNetworkData.Packet.Length == 2 * sizeof(float)) {
                        var point = entityNetworkData.Packet.ReadVector2();
                        if (float.IsFinite(point.X) && float.IsFinite(point.Y)) GenericData[^1].DropOrigin = point;
                    }
                    continue;
                }
                GenericData.Add(entityNetworkData);
            }
        }

        if (UpdateTypes.Contains(EntityUpdateType.Target)) Target = EntityTarget.Read(packet);
        if (UpdateTypes.Contains(EntityUpdateType.HostFsm)) {
            var length = packet.ReadByte();

            for (var i = 0; i < length; i++) {
                var key = packet.ReadByte();

                var data = new EntityHostFsmData();
                data.ReadData(packet);
                
                HostFsmData.Add(key, data);
            }
        }
    }
}

/// <summary>
/// Generic data for a networked entity.
/// </summary>
internal class EntityNetworkData {
    internal long ReceivedAt { get; private set; }
    internal Vector2 DropOrigin { get; set; }
    /// <summary>
    /// The type of the data.
    /// </summary>
    public EntityComponentType Type { get; set; }
    /// <summary>
    /// Packet instance containing the data for easy reading and writing of data.
    /// </summary>
    public Packet Packet { get; set; }

    // Older v24 writers send just the native bool and direction. Each nested component is length-framed.
    internal bool AcceptProtection(uint lease, bool bootstrap, ref ulong latest) {
        if (Packet.Length == 2) return latest == 0 || (latest >> 32) < lease;
        if (Packet.Length != 2 + sizeof(ulong)) return false;
        return AcceptStamp(2, lease, bootstrap, ref latest);
    }

    internal bool ValidPooledTrail(uint lease) {
        if (lease == 0 || Packet.Length != 2 * sizeof(uint) + 6 * sizeof(float)) return false;
        var bytes = Packet.ToArray();
        if (BitConverter.ToUInt32(bytes, 0) != lease || BitConverter.ToUInt32(bytes, 4) == 0) return false;
        for (var offset = 8; offset < bytes.Length; offset += sizeof(float))
            if (!float.IsFinite(BitConverter.ToSingle(bytes, offset))) return false;
        return true;
    }

    internal bool AcceptDetachedFlight(uint lease, bool bootstrap, ref ulong latest) {
        var bytes = Packet.ToArray();
        if (bytes.Length < 9) return false;
        var expected = bytes[8] switch { 0 => 9, 1 => 49, 2 => 45, 3 => 65, _ => 0 };
        return bytes.Length == expected && AcceptStamp(0, lease, bootstrap, ref latest);
    }

    private bool AcceptStamp(int offset, uint lease, bool bootstrap, ref ulong latest) {
        var stamp = BitConverter.ToUInt64(Packet.ToArray(), offset);
        var writer = (uint)(stamp >> 32);
        if (writer == 0 || (uint)stamp == 0 || writer > lease || (!bootstrap && writer != lease) || stamp <= latest)
            return false;
        latest = stamp;
        return true;
    }

    public EntityNetworkData() {
        Packet = new Packet();
    }

    /// <inheritdoc cref="IPacketData.WriteData" />
    public void WriteData(IPacket packet) {
        packet.Write((ushort) Type);

        var data = Packet.ToArray();
        
        if (data.Length > ushort.MaxValue) {
            Logger.Error("Length of entity network data exceeded max value of ushort");
        }
            
        var length = (ushort) System.Math.Min(data.Length, ushort.MaxValue);

        packet.Write(length);
        for (var i = 0; i < length; i++) {
            packet.Write(data[i]);
        }
    }

    /// <inheritdoc cref="IPacketData.ReadData" />
    public void ReadData(IPacket packet) {
        ReceivedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Type = (EntityComponentType) packet.ReadUShort();

        var length = packet.ReadUShort();
        var data = new byte[length];
        
        for (var i = 0; i < length; i++) {
            data[i] = packet.ReadByte();
        }

        Packet = new Packet(data);
    }
}

/// <summary>
/// Class containing data for host FSMs including state and FSM variables.
/// Used to make host transfer easier since all clients receive updates on host FSM details.
/// </summary>
internal readonly record struct NativeWaitSample(ushort ActionIndex, float Duration, float Elapsed, bool Finished);

internal class EntityHostFsmData {
    private static readonly int TypeCount = Enum.GetNames(typeof(Type)).Length;

    private Dictionary<byte, uint> _integerRevisions;
    public uint WaitRevision { get; set; }
    public NativeWaitSample[] Waits { get; set; } = Array.Empty<NativeWaitSample>();
    /// <summary>
    /// The types of content that is in this data class.
    /// </summary>
    public HashSet<Type> Types { get; }
    
    /// <summary>
    /// The index of the current (or last) state of the FSM.
    /// </summary>
    public byte CurrentState { get; set; }
    
    /// <summary>
    /// Dictionary containing indices of float variables to their respective values.
    /// </summary>
    public Dictionary<byte, float> Floats { get; }
    /// <summary>
    /// Dictionary containing indices of int variables to their respective values.
    /// </summary>
    public Dictionary<byte, int> Ints { get; }
    /// <summary>
    /// Dictionary containing indices of bool variables to their respective values.
    /// </summary>
    public Dictionary<byte, bool> Bools { get; }
    /// <summary>
    /// Dictionary containing indices of string variables to their respective values.
    /// </summary>
    public Dictionary<byte, string> Strings { get; }
    /// <summary>
    /// Dictionary containing indices of vector2 variables to their respective values.
    /// </summary>
    public Dictionary<byte, Vector2> Vec2s { get; }
    /// <summary>
    /// Dictionary containing indices of vector3 variables to their respective values.
    /// </summary>
    public Dictionary<byte, Vector3> Vec3s { get; }

    public EntityHostFsmData() {
        Types = new HashSet<Type>();

        Floats = new Dictionary<byte, float>();
        Ints = new Dictionary<byte, int>();
        Bools = new Dictionary<byte, bool>();
        Strings = new Dictionary<byte, string>();
        Vec2s = new Dictionary<byte, Vector2>();
        Vec3s = new Dictionary<byte, Vector3>();
    }

    // Validate one authority sample as a unit, including its native clock.
    // A bad value must not enter the accumulated delta or its retransmissions.
    internal bool CanSend() {
        if (Waits.Length > ushort.MaxValue || Floats.Count > byte.MaxValue || Ints.Count > byte.MaxValue ||
            Bools.Count > byte.MaxValue || Strings.Count > byte.MaxValue || Vec2s.Count > byte.MaxValue ||
            Vec3s.Count > byte.MaxValue) return false;
        foreach (var wait in Waits)
            if (!float.IsFinite(wait.Duration) || !float.IsFinite(wait.Elapsed)) return false;
        foreach (var p in Floats)
            if (!float.IsFinite(p.Value)) return false;
        foreach (var p in Vec2s)
            if (p.Value == null || !p.Value.IsFinite) return false;
        foreach (var p in Vec3s)
            if (p.Value == null || !float.IsFinite(p.Value.X) || !float.IsFinite(p.Value.Y) ||
                !float.IsFinite(p.Value.Z)) return false;
        foreach (var p in Strings)
            if (p.Value == null || System.Text.Encoding.UTF8.GetByteCount(p.Value) > ushort.MaxValue) return false;
        return true;
    }

    /// <summary>
    /// Merges the data from the given data class into the current one.
    /// </summary>
    /// <param name="otherData">The other <see cref="EntityHostFsmData"/> instance.</param>
    public void MergeData(EntityHostFsmData otherData) {
        // An outbound batch can start with a decoded update rather than an empty accumulator.
        if (_integerRevisions == null && WaitRevision != 0 && Ints.Count != 0) {
            _integerRevisions = new Dictionary<byte, uint>();
            foreach (var index in Ints.Keys) _integerRevisions[index] = WaitRevision;
        }
        var hasClock = otherData.Types.Contains(Type.Waits);
        var currentClock = !hasClock || otherData.WaitRevision > WaitRevision;
        if (hasClock && currentClock) {
            WaitRevision = otherData.WaitRevision;
            Waits = otherData.Waits;
            Types.Add(Type.Waits);
        }
        if (currentClock && otherData.Types.Contains(Type.State)) {
            Types.Add(Type.State);

            CurrentState = otherData.CurrentState;
        }

        if (otherData.Types.Contains(Type.Floats)) {
            Types.Add(Type.Floats);

            foreach (var pair in otherData.Floats) {
                Floats[pair.Key] = pair.Value;
            }
        }
        
        if (otherData.Types.Contains(Type.Ints)) {
            Types.Add(Type.Ints);
            
            foreach (var pair in otherData.Ints) {
                // A sparse legacy delta can still contribute an independent variable.
                if (hasClock) {
                    _integerRevisions ??= new Dictionary<byte, uint>();
                    if (_integerRevisions.TryGetValue(pair.Key, out var last) && last >= otherData.WaitRevision) continue;
                    _integerRevisions[pair.Key] = otherData.WaitRevision;
                }
                Ints[pair.Key] = pair.Value;
            }
        }
        
        if (otherData.Types.Contains(Type.Bools)) {
            Types.Add(Type.Bools);
            
            foreach (var pair in otherData.Bools) {
                Bools[pair.Key] = pair.Value;
            }
        }
        
        if (otherData.Types.Contains(Type.Strings)) {
            Types.Add(Type.Strings);
            
            foreach (var pair in otherData.Strings) {
                Strings[pair.Key] = pair.Value;
            }
        }
        
        if (otherData.Types.Contains(Type.Vector2s)) {
            Types.Add(Type.Vector2s);
            
            foreach (var pair in otherData.Vec2s) {
                Vec2s[pair.Key] = pair.Value;
            }
        }
        
        if (otherData.Types.Contains(Type.Vector3s)) {
            Types.Add(Type.Vector3s);
            
            foreach (var pair in otherData.Vec3s) {
                Vec3s[pair.Key] = pair.Value;
            }
        }
    }

    /// <inheritdoc cref="IPacketData.WriteData" />
    public void WriteData(IPacket packet) {
        // Construct the byte flag representing update types
        byte updateTypeFlag = 0;
        // Keep track of value of current bit
        byte currentTypeValue = 1;

        for (var i = 0; i < TypeCount; i++) {
            // Cast the current index of the loop to a PlayerUpdateType and check if it is
            // contained in the update type list, if so, we add the current bit to the flag
            if (Types.Contains((Type) i)) {
                updateTypeFlag |= currentTypeValue;
            }

            currentTypeValue *= 2;
        }

        // Write the update type flag
        packet.Write(updateTypeFlag);

        if (Types.Contains(Type.State)) {
            packet.Write(CurrentState);
        }

        void WriteVarDict<T>(Type type, Dictionary<byte, T> dict, Action<T> writeValue) {
            if (Types.Contains(type)) {
                var length = (byte) dict.Count;
                packet.Write(length);

                foreach (var pair in dict) {
                    packet.Write(pair.Key);
                    writeValue.Invoke(pair.Value);
                }
            }
        }

        if (Types.Contains(Type.Waits)) {
            packet.Write(WaitRevision);
            packet.Write(checked((ushort)Waits.Length));
            foreach (var wait in Waits) {
                packet.Write(wait.ActionIndex);
                packet.Write(wait.Duration);
                packet.Write(wait.Elapsed);
                packet.Write(wait.Finished);
            }
        }
        WriteVarDict(Type.Floats, Floats, packet.Write);
        WriteVarDict(Type.Ints, Ints, packet.Write);
        WriteVarDict(Type.Bools, Bools, packet.Write);
        WriteVarDict(Type.Strings, Strings, packet.Write);
        WriteVarDict(Type.Vector2s, Vec2s, packet.Write);
        WriteVarDict(Type.Vector3s, Vec3s, packet.Write);
    }

    /// <inheritdoc cref="IPacketData.ReadData" />
    public void ReadData(IPacket packet) {
        // Read the byte flag representing update types and reconstruct it
        var updateTypeFlag = packet.ReadByte();
        // Keep track of value of current bit
        var currentTypeValue = 1;

        for (var i = 0; i < TypeCount; i++) {
            // If this bit was set in our flag, we add the type to the list
            if ((updateTypeFlag & currentTypeValue) != 0) {
                Types.Add((Type) i);
            }

            // Increase the value of current bit
            currentTypeValue *= 2;
        }

        if (Types.Contains(Type.State)) {
            CurrentState = packet.ReadByte();
        }

        void ReadVarDict<T>(Type type, Dictionary<byte, T> dict, Func<T> readValue) {
            if (Types.Contains(type)) {
                var length = packet.ReadByte();

                for (var i = 0; i < length; i++) {
                    dict.Add(packet.ReadByte(), readValue.Invoke());
                }
            }
        }
        
        if (Types.Contains(Type.Waits)) {
            WaitRevision = packet.ReadUInt();
            Waits = new NativeWaitSample[packet.ReadUShort()];
            for (var i = 0; i < Waits.Length; i++)
                Waits[i] = new NativeWaitSample(packet.ReadUShort(), packet.ReadFloat(), packet.ReadFloat(), packet.ReadBool());
        }
        ReadVarDict(Type.Floats, Floats, packet.ReadFloat);
        ReadVarDict(Type.Ints, Ints, packet.ReadInt);
        ReadVarDict(Type.Bools, Bools, packet.ReadBool);
        ReadVarDict(Type.Strings, Strings, packet.ReadString);
        ReadVarDict(Type.Vector2s, Vec2s, packet.ReadVector2);
        ReadVarDict(Type.Vector3s, Vec3s, packet.ReadVector3);
    }

    /// <summary>
    /// Enum for update types of this class.
    /// </summary>
    public enum Type : byte {
        State,
        Floats,
        Ints,
        Bools,
        Strings,
        Vector2s,
        Vector3s,
        Waits
    }
}

/// <summary>
/// Enumeration of entity update types.
/// </summary>
internal enum EntityUpdateType {
    Position = 0,
    Scale,
    Animation,
    Active,
    Data,
    HostFsm,
    Target
}
