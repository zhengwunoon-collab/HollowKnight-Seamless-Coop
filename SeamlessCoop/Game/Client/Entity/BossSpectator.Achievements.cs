using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Game.Client.Entity;

internal sealed partial class BossSpectator {
    // Only unconditional defeat actions in native campaign battles. In particular,
    // Grimm's conversation, the trials, endings and Godhome own their own awards.
    private static string DefeatAchievement(string scene) => scene switch {
        "Crossroads_10" => "FK_DEFEAT",
        BossRoster.HornetRoom => "HORNET_1",
        BossRoster.SentinelRoom => "HORNET_2",
        BossRoster.SoulRoom => "SOUL_MASTER_DEFEAT",
        BossRoster.LordsRoom => "MANTIS_LORDS",
        BossRoster.DefenderRoom => "DUNG_DEFENDER",
        BossRoster.VesselRoom => "BROKEN_VESSEL",
        BossRoster.CollectorRoom => "COLLECTOR",
        BossRoster.GardensRoom => "TRAITOR_LORD",
        BossRoster.Champion => "DREAM_FK",
        BossRoster.Tyrant => "DREAM_SOUL_MASTER_DEFEAT",
        BossRoster.Kin => "DREAM_BROKEN_VESSEL",
        BossRoster.White => "WHITE_DEFENDER",
        BossRoster.Prince => "GREY_PRINCE",
        BossRoster.Nightmare => "NIGHTMARE_GRIMM",
        _ => null
    };

    internal Save.PartyActions Party { private get; init; }
    private bool _awardSent, _liveVictory;

    private bool CanAward(RoomStamp room, ushort peer, bool native) =>
        !_awardSent && (native || _liveVictory) && DefeatParticipant(room, peer);

    private bool DefeatParticipant(RoomStamp room, ushort peer) {
        if (_roster == null || _roster.Room != room || room.Lease == 0) return false;
        var visit = (peer, room.Visit);
        return _roster.Survivors.Contains(visit) || _roster is VictoryRoster victory &&
            (victory.Fallen.Contains(visit) || victory.Revived.Contains(visit));
    }

    private bool ParticipantAwards =>
        _client.IsConnected && _client.UpdateManager.BossRetry && _client.UpdateManager.BossParticipants;

    private string CurrentAchievement() => ParticipantAwards
        ? DefeatAchievement(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name)
        : null;

    // CheckAllAchievements also runs on bench load. These seven checks read
    // shared world flags, unlike e.g. Broken Vessel's personal Journal entry.
    // Let native retries through only for defeats witnessed this connection.
    private readonly HashSet<string> _earnedDefeats = new();
    private bool _checkingSave;

    internal void ForgetDefeats() => _earnedDefeats.Clear();

    private bool CanReplay(string key) => key is not ("HORNET_1" or "HORNET_2" or "SOUL_MASTER_DEFEAT" or
        "DREAM_FK" or "DREAM_SOUL_MASTER_DEFEAT" or "DREAM_BROKEN_VESSEL" or "NIGHTMARE_GRIMM") ||
        _earnedDefeats.Contains(key);

    internal void CheckAllAchievements(On.GameManager.orig_CheckAllAchievements orig, global::GameManager game) {
        var previous = _checkingSave;
        _checkingSave = ParticipantAwards;
        try {
            orig(game);
        } finally {
            _checkingSave = previous;
        }
    }

    // The simulator may run the native award before the server commits. The
    // replica can miss the whole corpse or just its CallMethodProper action.
    internal void AwardAchievement(On.GameManager.orig_AwardAchievement orig, global::GameManager game, string key) {
        // CheckMapAchievement runs on save load as well as a native purchase.
        if (key == "MAP" && _client.IsConnected && Party?.Match?.MatchedMap == true) return;
        if (key is "CHARMED" or "ENCHANTED" && _client.IsConnected && Party?.Match is { } match &&
            Server.MatchProgress.SuppressCharm(match.CharmGuard, game.playerData.charmsOwned, key)) return;
        if (_checkingSave) {
            if (!CanReplay(key)) return;
        } else if (key != null && key == CurrentAchievement()) {
            if (!CanAward(_client.UpdateManager.Room, _localPeer(), true)) return;
            _awardSent = true;
            _earnedDefeats.Add(key);
        }
        orig(game, key);
    }

    // The reliable roster and completion packets can overtake each other.
    // Call the native API through the same hook, retaining platform checks.
    private void CompleteAchievement() {
        if (_liveVictory && _roster != null && CanAward(_client.UpdateManager.Room, _localPeer(), false) &&
            CurrentAchievement() is { } key) {
            global::GameManager.instance.AwardAchievement(key);
            // A late roster can arrive after the local End cleanup.
            if (_finished && _singleRoom is BossRoster.CollectorRoom or BossRoster.GardensRoom)
                FinishScriptedBattle();
        }
    }
}
