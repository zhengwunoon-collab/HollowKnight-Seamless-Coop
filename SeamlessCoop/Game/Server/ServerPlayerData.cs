using Hkmp.Api.Server;
using Hkmp.Game.Server.Auth;
using Hkmp.Math;

namespace Hkmp.Game.Server;

/// <inheritdoc />
internal class ServerPlayerData : IServerPlayer {
    /// <inheritdoc />
    public ushort Id { get; }
    internal Networking.Packet.Data.GiftBalance Gifts;
    internal bool WarriorRewards { get; set; }
    internal bool GhostClaims { get; set; }
    internal byte GhostVisits;
    internal bool Graves { get; set; }
    internal bool GravePending;
    internal bool StoryFinale { get; set; }
    internal bool PersonalJournal { get; set; }
    internal bool CooperativeChallenges { get; set; }
    internal bool MixedQuests { get; set; }
    internal bool PendingAdmission { get; set; }
    internal Networking.Packet.Data.GodhomeDoor.Ticket? ClosedChallenge;
    internal byte TrialDoor;
    internal ushort? NpcDeparture;
    internal readonly System.Collections.Generic.HashSet<byte> PaidTolls = new();
    internal bool MatchOffered;
    internal bool PeerMatchOffered;
    internal bool RoyalMatchOffered;
    internal bool CopyOffered;
    internal bool CharacterRecords;
    internal bool ActiveVisitor;
    internal bool MatchExtrasOffered;
    internal string ProductVersion;
    internal string PendingReleaseNotice;
    internal bool RoomViewOffered;
    internal uint LastRoomQuery;
    internal uint LastStoryRequest;
    internal bool Ready;
    internal MatchProgress MatchOffer;
    internal int LastMatchRequest;
    internal int AppliedMatchRequest;
    internal int MatchRoster;
    internal (ushort Slot, ulong Login)[] MatchSources;
    internal bool FinaleSent { get; set; }
    internal (ChallengeParticipants Origin, uint Visit)? DreamDeparture { get; set; }
    internal uint EssenceSequence { get; set; }
    internal uint ShadeSequence { get; set; }
    internal uint VitalsSequence;
    internal Networking.Packet.Data.EncounterVitals Vitals;
    internal uint SummoningShade { get; set; }
    internal bool KeyPayments { get; set; }
    internal uint LastDoorRequest { get; set; }
    internal bool NailEconomyOffered { get; set; }
    internal bool NailEconomyActive { get; set; }

    /// <inheritdoc />
    public string IpAddressString { get; }

    /// <inheritdoc />
    public string AuthKey { get; }

    /// <inheritdoc />
    public bool IsAuthorized => _authorizedList.Contains(AuthKey);

    /// <inheritdoc />
    public string Username { get; }

    /// <inheritdoc />
    public string CurrentScene { get; set; }

    /// <inheritdoc />
    public Vector2 Position { get; set; } = Vector2.Zero;

    /// <inheritdoc />
    public bool Scale { get; set; }

    /// <inheritdoc />
    public bool HasMapIcon { get; set; }

    /// <inheritdoc />
    public Vector2 MapPosition { get; set; } = Vector2.Zero;

    /// <inheritdoc />
    public ushort AnimationId { get; set; }

    /// <inheritdoc />
    public Team Team { get; set; } = Team.None;

    /// <inheritdoc />
    public byte SkinId { get; set; }
    
    /// <summary>
    /// Whether this player is the host of their current scene.
    /// </summary>
    public bool IsSceneHost { get; set; }
    internal bool BossRetry { get; set; }
    internal bool BossTargeting { get; set; }
    internal bool BossParticipants { get; set; }
    internal uint LastRestSequence { get; set; }
    internal System.Collections.Generic.HashSet<(uint Activation, byte Phase, uint ContactIndex)> ConsumedContacts { get; } = new();
    internal System.Collections.Generic.HashSet<uint> RestReceipts { get; } = new();
    public Hkmp.Networking.Packet.Data.RoomStamp Room { get; set; }
    // Keep membership until the last occupant leaves. A confirmed hit can arrive after
    // its attacker has already crossed into another room on the same connection.
    public System.Collections.Concurrent.ConcurrentDictionary<string, byte> OccupiedRoomsVisited { get; } = new();

    /// <summary>
    /// Reference of the authorized list for checking whether this player is authorized.
    /// </summary>
    private readonly AuthKeyList _authorizedList;

    /// <summary>
    /// Constructs new server player data given ID, name, auth key and reference of authorized list.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="ipAddress">The IP address of the client as a string.</param>
    /// <param name="username">The username of the player.</param>
    /// <param name="authKey">The authentication key of the player.</param>
    /// <param name="authorizedList">A reference to the authorized list of the server.</param>
    public ServerPlayerData(
        ushort id,
        string ipAddress,
        string username,
        string authKey,
        AuthKeyList authorizedList
    ) {
        Id = id;
        IpAddressString = ipAddress;
        Username = username;
        AuthKey = authKey;

        CurrentScene = "";

        _authorizedList = authorizedList;
    }
}
