// Adapted from HKMultiplayerMOD f982e76b (MIT, Yesid Robayo). See THIRD_PARTY.md.
using System;
using System.Collections.Generic;
using Hkmp.Util;

namespace Hkmp.Game.Client.Save;

// HKMultiplayerMOD GrimmchildGift. Derive the current stage from native sources,
// never from a sum of independent clients' counter deltas.
internal static class GrimmchildGift {
    private const int GrimmchildCharm = 40;
    internal const string GotCharm = "gotCharm_40";
    internal const string Nymm = "nymmSpoken";
    internal const string Flames = "scenesFlameCollected";
    internal const int Required = 3; // Initial Scene and Defeated NPC both write three.
    private static readonly string[][] FlameScenes = {
        new[] { "Fungus1_10", "Mines_10", "Ruins1_28" },
        new[] { "Deepnest_East_03", "RestingGrounds_06", "Tutorial_01" },
        new[] { "Abyss_02", "Fungus2_30", "Hive_03" }
    };

    internal static bool Source(int level, string scene) =>
        level >= 1 && level <= FlameScenes.Length && Array.IndexOf(FlameScenes[level - 1], scene) >= 0;

    internal static int CheckFlames(int level, List<string> scenes, bool brumm, int required = Required) {
        if (level < 1 || level > FlameScenes.Length || required <= 0) return 0;
        var expected = 0;
        foreach (var scene in FlameScenes[level - 1]) {
            if (scenes.Contains(scene)) {
                expected++;
            }
        }

        if (level == 3 && brumm) {
            expected++;
        }

        return System.Math.Min(expected, required);
    }

    // Older clients could count a fourth flame (Brumm plus three bearers).
    // Native dialogue compares equality. Preserve imported progress with no ledger.
    internal static void RestoreFlames(Dictionary<ushort, byte[]> data) {
        var fields = SaveDataMapping.Instance.PlayerDataIndices;
        if (!data.TryGetValue(fields["flamesCollected"], out var count) ||
            BitConverter.ToInt32(count, 0) <= Required ||
            !data.TryGetValue(fields["grimmChildLevel"], out var stage) ||
            !data.TryGetValue(fields[Flames], out var list)) return;

        var scenes = (List<string>) EncodeUtil.DecodeSaveDataValue(Flames, list);
        var brumm = data.TryGetValue(fields["gotBrummsFlame"], out var flag) && flag is [1];
        if (CheckFlames(BitConverter.ToInt32(stage, 0), scenes, brumm) == Required)
            data[fields["flamesCollected"]] = BitConverter.GetBytes(Required);
    }

    // The native level starts at one even before the first meeting.
    internal static bool StageOpen(bool met, bool present, int level, bool ritual, bool banished) =>
        met && present && level is >= 1 and <= 3 && !ritual && !banished;

    // Nymm NPC / Get Charm sets both fields. Cost isn't a v25 save field.
    internal static void RestoreMelody(PlayerData pd) {
        if (!pd.destroyedNightmareLantern) return;
        // A partial older receipt must leave the personal conversation available.
        pd.nymmSpoken = pd.gotCharm_40;
        if (!pd.gotCharm_40) return;
        pd.hasCharm = true;
        pd.grimmChildLevel = 5;
        pd.charmCost_40 = 3;
        pd.CountCharms();
    }

    internal static void Grant(PlayerData pd) {
        pd.SetBool(GotCharm, true);
        pd.SetBool("newCharm_40", true);
        pd.SetBool("hasCharm", true);
        if (pd.GetInt("grimmChildLevel") < 1) {
            pd.SetInt("grimmChildLevel", 1);
        }

        pd.CountCharms();
    }

    internal static void Revoke(PlayerData pd) {
        pd.SetBool(GotCharm, false);
        pd.SetBool("newCharm_40", false);
        pd.CountCharms();
        if (pd.GetBool("equippedCharm_40") || pd.equippedCharms.Contains(GrimmchildCharm)) {
            pd.SetBool("equippedCharm_40", false);
            pd.UnequipCharm(GrimmchildCharm);
            pd.CalculateNotchesUsed();
            var hero = HeroController.instance;
            if (hero != null) {
                hero.CharmUpdate();
            }

            PlayMakerFSM.BroadcastEvent("CHARM EQUIP CHECK");
            PlayMakerFSM.BroadcastEvent("CHARM INDICATOR CHECK");
        }
    }
}
