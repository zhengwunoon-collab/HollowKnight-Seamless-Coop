using Hkmp.Game.Client.Entity.Component;

namespace Hkmp.Networking.Packet.Data;

// A native pooled area emission can outlive its direct target. The owner reports its
// activation and actual spawn position. Every recipient runs the same stock area prefab.
internal enum AreaKind : byte { HatchBurst, FocusSpore, FocusDung, FlukeLaunch1, FlukeLaunch2, FlukeBurst1, FlukeBurst2, PelletLaunch, PelletBurst, Thorns, DungTrail, DungTrailEnd, CycloneStart, CycloneEnd, GreatStart, GreatEnd, Spirit, Shade, CombatAnimation }

internal sealed record OwnedArea : IRoomData {
    public RoomStamp Room { get; set; }
    public uint Activation;
    public float X, Y;
    public AreaKind Kind;
    public Animation.AnimationClip Clip;
    // These effects use the existing native animation onset and take at most the
    // grounded bit (Sharp Shadow). Other clips never materialize via this command.
    internal static bool IsCombatAnimation(Animation.AnimationClip clip) => clip is
        Animation.AnimationClip.Scream or Animation.AnimationClip.Scream2 or Animation.AnimationClip.NADashSlash or
        Animation.AnimationClip.QuakeFall or Animation.AnimationClip.QuakeFall2 or
        Animation.AnimationClip.QuakeLand or Animation.AnimationClip.QuakeLand2 or
        Animation.AnimationClip.ShadowDashSharp or Animation.AnimationClip.ShadowDashDownSharp;
    public bool Modified;
    public bool CombatModifier;
    public int OwnerNailDamage;
    public float VelocityX, VelocityY, Spin, Rotation, ScaleX, ScaleY;
    internal bool CarriesNail => Kind is AreaKind.CycloneStart or AreaKind.GreatStart ||
        (Kind == AreaKind.CombatAnimation && Clip is Animation.AnimationClip.NADashSlash or
            Animation.AnimationClip.ShadowDashSharp or Animation.AnimationClip.ShadowDashDownSharp);
    internal bool SpiritFlight => Kind is AreaKind.Spirit or AreaKind.Shade;
    internal bool Launch => SpiritFlight || Kind is AreaKind.FlukeLaunch1 or AreaKind.FlukeLaunch2 or AreaKind.PelletLaunch;
    internal bool HasFinitePose => float.IsFinite(X) && float.IsFinite(Y) &&
        (!Launch || float.IsFinite(VelocityX) && float.IsFinite(VelocityY) &&
            float.IsFinite(Spin) && float.IsFinite(Rotation) && float.IsFinite(ScaleX) && float.IsFinite(ScaleY));
    internal bool Burst => Kind is AreaKind.FlukeBurst1 or AreaKind.FlukeBurst2 or AreaKind.PelletBurst;
    public ushort Owner;
    public uint Receipt;
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;

    public void WriteData(IPacket packet) {
        Room.Write(packet);
        packet.Write(Activation);
        packet.Write((byte)Kind);
        packet.Write(Modified);
        if (Kind == AreaKind.CombatAnimation) { packet.Write((ushort)Clip); packet.Write(CombatModifier); }
        if (Launch) {
            packet.Write(VelocityX);
            packet.Write(VelocityY);
            packet.Write(Spin);
            packet.Write(Rotation);
            packet.Write(ScaleX);
            packet.Write(ScaleY);
        }
        packet.Write(X);
        packet.Write(Y);
        packet.Write(Owner);
        packet.Write(Receipt);
        if (CarriesNail && Receipt != 0) packet.Write(OwnerNailDamage);
    }

    public void ReadData(IPacket packet) {
        Room = RoomStamp.Read(packet);
        Activation = packet.ReadUInt();
        Kind = (AreaKind)packet.ReadByte();
        Modified = packet.ReadBool();
        if (Kind == AreaKind.CombatAnimation) { Clip = (Animation.AnimationClip)packet.ReadUShort(); CombatModifier = packet.ReadBool(); }
        if (Launch) {
            VelocityX = packet.ReadFloat();
            VelocityY = packet.ReadFloat();
            Spin = packet.ReadFloat();
            Rotation = packet.ReadFloat();
            ScaleX = packet.ReadFloat();
            ScaleY = packet.ReadFloat();
        }
        X = packet.ReadFloat();
        Y = packet.ReadFloat();
        Owner = packet.ReadUShort();
        Receipt = packet.ReadUInt();
        if (CarriesNail && Receipt != 0) OwnerNailDamage = packet.ReadInt();
    }
}

// A contact of a consumed native source. Only the server assigns Owner and Receipt.
// The origin supplies a native variant and direction, never damage, HP or a reward.
internal sealed class OwnedContact : IRoomData {
    internal const byte Weaver = 6, Shield = 7, GrimmLevel2 = 8, GrimmLevel4 = 10, Pellet = 11, ShamanPellet = 12;
    internal const byte Spirit = 13, ShamanSpirit = 14, Shade = 15, ShamanShade = 16, Fall = 17, ShamanFall = 18;
    // Negotiated only. Fixed ranges for the forwarded native nail/spell/generic
    // result. No serialized HitInstance, arbitrary flag, float multiplier or source object.
    internal const byte Visitor = ShamanFall + 1;
    internal const int Grades = 64;
    // Negotiated visitor contacts are single-use. 2 asks for a status
    // confirmation. Outcome markers are server-only and never apply another hit.
    internal const uint Tagged = 2, Confirmed = 3, Blocked = 4;
    // The upgraded Silkspear can exceed one 64-grade range. Retain the
    // category in Variant, with one extra grade bank in the visitor ordinal.
    internal const uint Upper = 4, UpperPlain = Upper + 1, UpperTagged = Upper + Tagged;
    internal bool RequestsStatus => ContactIndex is Tagged or UpperTagged;
    internal bool VisitorRequest => VisitorHit && ContactIndex is 1 or Tagged or UpperPlain or UpperTagged;
    internal int VisitorDamage => 1 + (Variant - Visitor) % Grades + (ContactIndex > Upper ? Grades : 0);
    internal bool VisitorHit => Variant >= Visitor && Variant < Visitor + 3 * Grades;
    internal bool ConsumedOnHit => Variant < 4 || Variant is Pellet or ShamanPellet;
    // Only present on an authenticated authority dispatch. The sender never serializes this stat.
    public int OwnerNailDamage;
    public RoomStamp Room { get; set; }
    public uint Activation;
    public uint ContactIndex;
    public ushort Target;
    public uint Epoch;
    public uint Release;
    public byte Variant;
    public float Direction;
    public ushort Owner;
    public uint Receipt;
    public bool IsReliable => true;
    public bool DropReliableDataIfNewerExists => false;

    public void WriteData(IPacket packet) {
        Room.Write(packet);
        packet.Write(Activation);
        packet.Write(ContactIndex);
        packet.Write(Target);
        packet.Write(Epoch);
        packet.Write(Release);
        packet.Write(Variant);
        packet.Write(Direction);
    }

    public void ReadData(IPacket packet) {
        Room = RoomStamp.Read(packet);
        Activation = packet.ReadUInt();
        ContactIndex = packet.ReadUInt();
        Target = packet.ReadUShort();
        Epoch = packet.ReadUInt();
        Release = packet.ReadUInt();
        Variant = packet.ReadByte();
        Direction = packet.ReadFloat();
    }

    public EntityNetworkData Dispatch() {
        var data = new EntityNetworkData { Type = EntityComponentType.OwnedContact };
        WriteData(data.Packet);
        data.Packet.Write(Owner);
        data.Packet.Write(Receipt);
        if (Variant == Shield) data.Packet.Write(OwnerNailDamage);
        return data;
    }

    public static OwnedContact FromAuthorityDispatch(IPacket packet) {
        var contact = new OwnedContact();
        contact.ReadData(packet);
        contact.Owner = packet.ReadUShort();
        contact.Receipt = packet.ReadUInt();
        if (contact.Variant == Shield) contact.OwnerNailDamage = packet.ReadInt();
        return contact;
    }
}
