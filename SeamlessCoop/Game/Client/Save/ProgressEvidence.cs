using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Hkmp.Game.Server;
using Hkmp.Game.Server.Save;

namespace Hkmp.Game.Client.Save;

// User-requested report only. Take the local view on the Unity thread. Labels
// come from the bundled mapping, never the save, member names or the network.
internal static class ProgressEvidence {
    internal static string Capture() {
        if (!HeroController.instance || PlayerData.instance == null || SceneData.instance == null) return null;
        try {
            return Describe(SaveManager.GetCurrentSaveData(true), SaveManager.GetCurrentSaveData(false));
        } catch (Exception) {
            // A partially initialized scene must not prevent the rest of the export.
            return "progress unavailable";
        }
    }

    internal static string Describe(Dictionary<ushort, byte[]> world, Dictionary<ushort, byte[]> member) {
        var map = SaveDataMapping.Instance;
        var ids = map.PlayerDataIndices;
        var output = new StringBuilder("progress local-snapshot");
        bool Has(string field) => ServerSaveData.IsSet(member, ids[field]);
        int Number(Dictionary<ushort, byte[]> data, string field) =>
            data.TryGetValue(ids[field], out var value) && value.Length == sizeof(int) ? BitConverter.ToInt32(value, 0) : -1;
        void Fragments(bool mask) {
            var (count, receipts) = MatchProgress.FragmentTally(member, mask);
            output.AppendLine().Append(mask ? "mask" : "vessel").Append(" units=").Append(count)
                .Append(" receipts=").Append(receipts).Append(" limit=").Append(mask ? 16 : 9);
            foreach (var index in MatchProgress.FragmentReceipts(mask)) {
                var source = map.PersistentBoolIndices.TryGetValue(index, out var key)
                    ? key.SceneName : map.PlayerDataIndices[index];
                output.Append(' ').Append(source).Append(ServerSaveData.IsSet(member, index) ? "=1" : "=0");
            }
        }
        Fragments(true);
        Fragments(false);
        var scenes = new HashSet<string>(ServerSaveData.BossScenes(
            member.TryGetValue(ids[ServerSaveData.BossSceneList], out var list) ? list : null));
        output.AppendLine().Append("shared-vs-unlock-list");
        foreach (var name in ServerSaveData.CampaignStatues(world).Distinct())
            output.Append(' ').Append(name.Replace(" Boss Scene", "").Replace(' ', '-'))
                .Append(scenes.Contains(name) ? "=1" : "=0");
        output.AppendLine().Append("personal grubs=").Append(Number(world, "grubsCollected"))
            .Append(" cursor=").Append(Number(member, "grubRewards"));
        foreach (var step in new[] { 5, 10, 46 }) {
            var index = map.PersistentBoolIndices[new PersistentItemKey { SceneName = "Crossroads_38", Id = "Reward " + step }];
            output.Append(" release").Append(step).Append(ServerSaveData.IsSet(member, index) ? "=1" : "=0");
        }
        output.Append(" grimm-stage=").Append(Number(world, "grimmChildLevel"))
            .Append(" banished=").Append(ServerSaveData.IsSet(world, ids["destroyedNightmareLantern"]) ? 1 : 0)
            .Append(" flower=").Append(ServerSaveData.IsSet(world, ids["xunFlowerGiven"]) ? 1 : 0);
        foreach (var charm in new[] { 3, 23, 24, 25, 30, 35, 36, 40 })
            output.Append(" charm").Append(charm).Append(Has("gotCharm_" + charm) ? "=1" : "=0");
        output.AppendLine().Append("match personal=Grubhome,Seer,Bretta,Mourner,Fountain,LegEater,Divine,Grimm-or-Nymm ")
            .Append("royal=separate-to-Kingsoul only-verified-gaps");
        return output.ToString();
    }
}
