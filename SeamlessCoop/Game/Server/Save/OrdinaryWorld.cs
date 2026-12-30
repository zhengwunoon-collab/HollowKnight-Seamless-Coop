using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Game.Server.Save;

// World-save data. Scene keys are authored level objects, independent of occupancy and lease.
internal sealed class OrdinaryWorld {
    public uint Rest { get; set; }
    public Dictionary<string, Dictionary<ushort, SpawnLife>> Scenes { get; set; } = new();

    // The seven authored Gruzzers report to Battle Control. Keep their wire
    // IDs, but a wounded or dead brood belongs to this attempt, never a bench.
    private static readonly HashSet<ushort> Brood = new(OrdinarySpawnCatalog.Paths[BossRoster.GruzRoom]
        .Where(p => p.Key.StartsWith("_Enemies/Fly Spawn/", System.StringComparison.Ordinal))
        .Select(p => (ushort)(OrdinarySpawnCatalog.Authored | p.Value)));

    public Dictionary<ushort, SpawnLife> Baseline(string scene) {
        if (!Scenes.TryGetValue(scene, out var lives)) return new();
        var copy = new Dictionary<ushort, SpawnLife>(lives);
        // Copy() also uses this path on import. Discard only old T18 entries,
        // preserving native battle completion and unrelated enemies.
        if (scene == BossRoster.GruzRoom)
            foreach (var id in Brood) copy.Remove(id);
        return copy;
    }

    public SpawnLife Life(string scene, ushort id) =>
        Scenes.TryGetValue(scene, out var lives) && lives.TryGetValue(id, out var life) ? life : default;

    public bool Record(string scene, ushort id, SpawnLife life) {
        if (scene == BossRoster.GruzRoom && Brood.Contains(id)) return false;
        if (!Scenes.TryGetValue(scene, out var lives)) Scenes.Add(scene, lives = new());
        lives[id] = life;
        return true;
    }

    public Dictionary<string, ushort[]> Refresh() {
        var changed = new Dictionary<string, ushort[]>();
        var epoch = checked(++Rest);
        foreach (var scene in Scenes) {
            var affected = scene.Value.Where(pair => pair.Value.Dead || pair.Value.Hp > 0).Select(pair => pair.Key).ToArray();
            if (affected.Length == 0) continue;
            changed.Add(scene.Key, affected);
            foreach (var id in affected) scene.Value[id] = new SpawnLife(epoch, false);
        }
        return changed;
    }

    public OrdinaryWorld Copy() {
        lock (this) return new OrdinaryWorld { Rest = Rest, Scenes = Scenes.ToDictionary(s => s.Key, s => Baseline(s.Key)) };
    }
}
