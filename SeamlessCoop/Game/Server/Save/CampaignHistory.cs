// Session, rescue and pre-restore snapshots adapted from HKMultiplayerMOD WorldStore
// CoopSaves and WorldSync.RescueIfWorse, 9b677116 (MIT, Yesid Robayo). See THIRD_PARTY.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Hkmp.Game.Server.Save;

internal static class CampaignHistory {
    private const string DateFormat = "yyyy-MM-dd_HH-mm-ss-fffffff";
    internal const string BeforeRestore = "_before-restore";
    internal const string Rescue = "_rescue";

    // Never display a member's saved authentication key.
    internal static string Tag(string value) {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value)), 0, 4).Replace("-", "");
    }

    private static bool Session(string file) => !file.EndsWith(BeforeRestore + ".json", StringComparison.Ordinal)
        && !file.EndsWith(Rescue + ".json", StringComparison.Ordinal);

    private static string DirectoryFor(string path) => path + ".history";

    private static bool IsPoint(string file) {
        var name = Path.GetFileNameWithoutExtension(file);
        if (name.Length < DateFormat.Length || !DateTime.TryParseExact(name.Substring(0, DateFormat.Length),
            DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return false;
        return name.Substring(DateFormat.Length) is "" or BeforeRestore or Rescue;
    }

    internal static IEnumerable<string> Archives(string path) {
        var dir = DirectoryFor(path);
        return Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.json").Where(IsPoint).OrderByDescending(n => n, StringComparer.Ordinal)
            : Enumerable.Empty<string>();
    }

    internal static void Delete(string path) {
        var dir = DirectoryFor(path);
        if (!Directory.Exists(dir)) return;
        foreach (var file in Archives(path)) File.Delete(file);
        foreach (var file in Directory.GetFiles(dir, "*.json.tmp")) {
            if (IsPoint(Path.ChangeExtension(file, null))) File.Delete(file);
        }
        if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    internal static void Archive(string path, string text, string suffix = "") {
        var dir = DirectoryFor(path);
        Directory.CreateDirectory(dir);
        var now = DateTime.UtcNow;
        string target;
        do {
            target = Path.Combine(dir, now.ToString(DateFormat, CultureInfo.InvariantCulture) + suffix + ".json");
            now = now.AddTicks(1);
        } while (File.Exists(target));
        SafeFile.Write(target, text);
        // Never evict the selected point during a failed restore. Apply all
        // retention limits on the next successful session or rescue snapshot.
        if (suffix == BeforeRestore) return;

        var names = Archives(path).Select(Path.GetFileName).ToList();
        var keep = BackupRetention.Keep(names, Session);
        foreach (var name in names.Where(n => !keep.Contains(n))) File.Delete(Path.Combine(dir, name));
    }

    internal static string Contents(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    internal static IEnumerable<string> Points(string path) =>
        SafeFile.Candidates(path).Where(File.Exists).Concat(Archives(path));

    internal static bool OwnedBy(JObject document, string owner) =>
        !string.IsNullOrEmpty(owner) && document?["CampaignOwner"]?.Type == JTokenType.String &&
        (string) document["CampaignOwner"] == owner &&
        Guid.TryParse((string) document["CampaignId"], out var id) && id != Guid.Empty &&
        document["Members"]?["playerSaveData"]?[owner] is JObject;

    internal static JObject Document(string text, int slot) {
        if (text == null) return null;
        try {
            // The canonical file is a single line. We retain the original text,
            // never a per-token source location on every scene or member item.
            var document = JObject.Parse(text, new JsonLoadSettings { LineInfoHandling = LineInfoHandling.Ignore });
            if (!HasSaveData(document["Native"]) || !HasSaveData(document["World"]) ||
                document["Members"] is not JObject members || members["playerSaveData"] is not JObject players ||
                players.Properties().Any(player => !HasSaveData(player.Value))) {
                return null;
            }
            // A pre-FC05 save has neither marker. A partial identity is not a legacy save.
            var id = document["CampaignId"];
            var savedSlot = document["CampaignSlot"];
            if (id != null || savedSlot != null) {
                if (id?.Type != JTokenType.String || !Guid.TryParse((string) id, out _) ||
                    savedSlot?.Type != JTokenType.Integer || savedSlot.Value<int>() != slot) {
                    return null;
                }
            }
            if (members["ordinaryWorldV1"] is {} ordinary &&
                (ordinary is not JObject || ordinary["Scenes"] is not JObject scenes ||
                 scenes.Properties().Any(scene => scene.Value is not JObject))) {
                return null;
            }
            return document;
        } catch (Exception e) when (e is JsonException or FormatException or InvalidCastException or OverflowException or ArgumentException) {
            return null;
        }
    }

    // Native saves always serialize these fields, even at the opening. A
    // syntactically valid empty object would otherwise load constructor defaults.
    // A new guest's sparse member record is legitimate and is not a native save.
    internal static bool HasHostImage(JObject document) =>
        document?["Native"]?["playerData"] is JObject data &&
        data["playTime"] is JValue { Value: double and >= 0 and <= float.MaxValue or long and >= 0 } &&
        data["maxHealthBase"] is JValue { Value: long and > 0 and <= int.MaxValue } &&
        data["geo"]?.Type == JTokenType.Integer && data["mapZone"] is JValue { Type: JTokenType.Integer or JTokenType.String } &&
        document["World"]["playerData"].HasValues &&
        document["CampaignOwner"] is JValue { Type: JTokenType.String } owner &&
        document["Members"]["playerSaveData"][(string) owner]?["playerData"]?.HasValues == true;

    // Keep the last committed bytes and summaries, never the mutable live character objects.
    // A single rescue point covers every affected character and the matching world.
    internal sealed class Commit {
        internal readonly string Text;
        private readonly Dictionary<string, CharacterSummary> _members;
        private readonly CharacterSummary _native;
        private readonly int? _paidNail;
        private readonly string _owner;
        private readonly Guid _id;
        private readonly Guid _family;

        internal Commit(string text, JObject document) {
            Text = text;
            var native = (JObject) document["Native"]["playerData"];
            _native = CharacterSummary.From(native);
            _owner = (string) document["CampaignOwner"];
            Guid.TryParse((string) document["CampaignId"], out _id);
            Guid.TryParse((string) document["CopyFamily"], out _family);
            _members = ((JObject) document["Members"]["playerSaveData"]).Properties().ToDictionary(
                p => BranchKey.For(_family, p.Name), p => CharacterSummary.From((JObject) p.Value["playerData"]), StringComparer.Ordinal);
            if (document["Members"]["fixedLootV1"] is JValue { Value: true } && NailGrade(native) != null)
                _paidNail = NailGrade(document["Members"]["playerSaveData"][_owner]?["playerData"]);
        }

        // A native upgrade can precede the smith debit. Bootstrap restores the
        // owner's committed pair, and the member check below still forbids any
        // loss of a paid grade. Keep the raw summary for the rescue snapshot.
        private static int? NailGrade(JToken data) =>
            data?["nailSmithUpgrades"] is JValue { Value: long grade } && grade is >= 0 and <= 4 &&
            data["nailDamage"] is JValue { Value: long damage } && damage == 5 + grade * 4 ? (int) grade : null;

        private bool RetainsHost(Commit before) {
            var restoring = before._paidNail < before._native.NailUpgrades && _paidNail == _native.NailUpgrades;
            return _native.RetainsPermanent(before._native, restoring);
        }

        // Only the recipient's approved fields and authored pickup receipts
        // may update a prior record. Preserve even unknown fields from the file.
        internal Commit WithMatch(int slot, Guid campaign, string member, Dictionary<ushort, byte[]> personal,
            MatchProgress plan, JsonSerializer serializer, out ModSaveFile.SaveData pending) =>
            WithPersonal(slot, campaign, member, personal, plan.Changes, serializer, out pending);

        internal Commit WithPersonal(int slot, Guid campaign, string member, Dictionary<ushort, byte[]> personal,
            Dictionary<ushort, byte[]> changes, JsonSerializer serializer, out ModSaveFile.SaveData pending) {
            pending = null;
            var doc = Document(Text, slot);
            if (doc == null || !Guid.TryParse((string)doc["CampaignId"], out var id) || id != campaign) return null;
            var players = (JObject)doc["Members"]["playerSaveData"];
            var alias = BranchKey.For(_family, member);
            if (alias != member && players[alias] is JObject retained && players[member] == null) {
                players.Remove(alias);
                players[member] = retained;
            }
            if (players[member] is not JObject target) {
                // A first admission can precede the next ordinary campaign save.
                target = JObject.FromObject(Util.EncodeUtil.ConvertFromServerSaveData(personal), serializer);
                players[member] = target;
            }
            var saved = (JObject)target["playerData"];
            var claims = target["sceneData"]["persistentBoolItems"] as JArray;
            changes = MatchProgress.Checkpoint(personal, changes, field => (bool?)saved[field] == true,
                key => claims?.Any(item => (string)item["sceneName"] == key.SceneName &&
                    (string)item["id"] == key.Id && (bool?)item["activated"] == true) == true);
            if (changes == null) return null;
            var approved = Util.EncodeUtil.ConvertFromServerSaveData(changes);
            var delta = JObject.FromObject(approved, serializer);
            void ApplyTo(JObject image) {
                var fields = (JObject)image["playerData"];
                foreach (var entry in ((JObject)delta["playerData"]).Properties())
                    fields[entry.Name] = entry.Value.DeepClone();

                var scene = (JObject)image["sceneData"];
                if (approved.SceneData.PersistentIntData.Count != 0) {
                    var items = (JArray)(scene["persistentIntItems"] ??= new JArray());
                    foreach (var claim in approved.SceneData.PersistentIntData) {
                        var existing = items.FirstOrDefault(item => (string)item["id"] == claim.Id &&
                            (string)item["sceneName"] == claim.SceneName);
                        if (existing != null) existing["value"] = claim.Value;
                        else items.Add(JObject.FromObject(claim, serializer));
                    }
                }
                if (approved.SceneData.PersistentBoolData.Count != 0) {
                    var items = (JArray)(scene["persistentBoolItems"] ??= new JArray());
                    foreach (var claim in approved.SceneData.PersistentBoolData) {
                        var existing = items.FirstOrDefault(item => (string)item["id"] == claim.Id &&
                            (string)item["sceneName"] == claim.SceneName);
                        if (existing != null) existing["activated"] = true;
                        else items.Add(JObject.FromObject(claim, serializer));
                    }
                }
            }
            ApplyTo(target);
            if ((string)doc["CampaignOwner"] == member) {
                // Several matches may succeed before the next native game
                // save. Replaying only the latest would lose earlier gains.
                if (doc[nameof(CampaignSave.PendingOwnerMatch)] is JObject prior) {
                    ApplyTo(prior);
                    pending = prior.ToObject<ModSaveFile.SaveData>(serializer);
                } else {
                    pending = approved;
                    doc[nameof(CampaignSave.PendingOwnerMatch)] = delta;
                }
            }
            return new Commit(doc.ToString(Formatting.None), doc);
        }

        // Full automatic saves may advance an existing campaign, never replace
        // it with another roster or a freshly reset Knight. Explicit recovery
        // instead uses Preview.Restore, with its own review and undo point.
        internal static Commit Prepare(string text, int slot, Guid campaign, Commit previous) {
            var doc = Document(text, slot);
            if (!HasHostImage(doc) || !OwnedBy(doc, (string) doc["CampaignOwner"]))
                throw new InvalidDataException("Incomplete campaign snapshot");
            var next = new Commit(text, doc);
            if (next._id != campaign || previous != null &&
                (previous._id != campaign || previous._owner != next._owner ||
                 !next.RetainsHost(previous) ||
                 previous._members.Any(p => !next._members.TryGetValue(p.Key, out var member) ||
                     !member.RetainsPermanent(p.Value))))
                throw new InvalidDataException("Campaign identity or permanent progression changed");
            return next;
        }

        internal bool LostProgressSince(Commit previous) =>
            previous != null && (CharacterSummary.LostProgress(previous._native, _native) ||
                previous._members.Any(p => !_members.TryGetValue(p.Key, out var next) ||
                    CharacterSummary.LostProgress(p.Value, next)));
    }

    // Keep the reviewed generation intact until confirmation. The path must come
    // from this slot, and a stale screen cannot overwrite a later save.
    internal sealed class Preview {
        internal readonly int Slot;
        private readonly string _selected;
        private readonly string _path, _source, _primary, _backup, _current;
        internal string Revision => Tag(_selected);
        internal readonly bool CanRestore;
        internal readonly bool DifferentHost;
        internal readonly int Minutes;
        internal readonly int Missing;
        internal readonly List<(bool host, string tag, CharacterSummary data, string comparison)> Characters = new();

        internal Preview(string path, string source, int slot, string host, Func<JObject, bool> loadable) {
            JObject Read(string text) {
                var doc = Document(text, slot);
                return doc != null && loadable(doc) ? doc : null;
            }

            if (!Points(path).Contains(source)) throw new InvalidDataException("Unknown recovery point");
            Slot = slot;
            _path = path;
            _source = source;
            _primary = Contents(path);
            _backup = Contents(path + ".bak");
            var current = Read(_primary);
            _current = _primary;
            if (current == null) {
                current = Read(_backup);
                _current = current == null ? null : _backup;
            }
            _selected = source == path ? _primary : source == path + ".bak" ? _backup : File.ReadAllText(source);
            var selected = _selected == _current ? current : Read(_selected);
            if (selected == null) throw new InvalidDataException("Incomplete recovery point");
            if (current != null && (current.Value<string>("CampaignId") ?? Guid.Empty.ToString()) !=
                (selected.Value<string>("CampaignId") ?? Guid.Empty.ToString()))
                throw new InvalidDataException("Different campaign");

            var players = (JObject) selected["Members"]["playerSaveData"];
            var now = (JObject) current?["Members"]["playerSaveData"];
            DifferentHost = !OwnedBy(selected, host) || current != null && !OwnedBy(current, host);
            CanRestore = !DifferentHost && source != path && _selected != _primary;
            Minutes = (int) (CharacterSummary.From((JObject) selected["Native"]["playerData"]).PlayTime / 60);
            Missing = now?.Properties().Count(p => players[p.Name] == null) ?? 0;
            foreach (var member in players.Properties().OrderByDescending(p => p.Name == host)
                         .ThenBy(p => p.Name, StringComparer.Ordinal)) {
                var data = CharacterSummary.From((JObject) member.Value["playerData"]);
                var other = (JObject) now?[member.Name]?["playerData"];
                var comparison = "";
                if (current != null && _current != _selected) {
                    if (other == null) comparison = "notPresent";
                    else {
                        var previous = CharacterSummary.From(other);
                        if (CharacterSummary.LostProgress(previous, data)) comparison = "lessProgress";
                        else if (CharacterSummary.LostProgress(data, previous)) comparison = "moreProgress";
                    }
                }
                Characters.Add((member.Name == host, Tag(member.Name), data, comparison));
            }
        }

        internal bool HasCurrent => _current != null;

        internal void Restore(string path) {
            if (!CanRestore || path != _path || !Points(path).Contains(_source) ||
                Contents(_source) != _selected || Contents(path) != _primary || Contents(path + ".bak") != _backup)
                throw new InvalidDataException("Campaign selection changed");

            // Only a validated generation can be an undo point. Archiving a damaged
            // primary as a rescue could evict the last good point before publication.
            if (_current != null) {
                Archive(path, _current, BeforeRestore);
            }
            SafeFile.Publish(path, _selected, rotate: _current == _primary);
        }
    }

    private static bool HasSaveData(JToken value) {
        if (value is not JObject data || data["playerData"] is not JObject || data["sceneData"] is not JObject scene) {
            return false;
        }

        // Omitted lists inherit the existing empty defaults. An explicit null
        // would survive decoding and fail on the next HKMP scene-data iteration.
        return ValidItems(scene["geoRocks"]) && ValidItems(scene["persistentBoolItems"]) &&
            ValidItems(scene["persistentIntItems"]);

        static bool ValidItems(JToken items) => items == null || items is JArray list && list.All(item => item is JObject);
    }
}
