using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Hkmp.Game.Client.Save;
using Hkmp.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Hkmp.Game.Server.Save;

// A locator is valid only in this family of copies. It is not a login credential.
// Only an admitted member's ordinary login can resolve their own locator.
internal static class BranchKey {
    internal static bool IsLocator(string key) =>
        key.Length == 65 && key[0] == '~' && key.Skip(1).All(Uri.IsHexDigit);

    internal static string For(Guid family, string key) {
        if (family == Guid.Empty || IsLocator(key)) return key;
        using var hash = SHA256.Create();
        return "~" + BitConverter.ToString(hash.ComputeHash(
            Encoding.UTF8.GetBytes(family.ToString("N") + "/" + key))).Replace("-", "");
    }

    internal static void Export(JObject members, Guid family) {
        foreach (var property in members.Properties().ToArray()) {
            var locator = For(family, property.Name);
            if (locator != property.Name) property.Replace(new JProperty(locator, property.Value));
        }
    }
}

internal partial class ServerSaveData {
    internal Guid BranchFamily { get; set; }

    internal void BindBranchMember(string key) {
        var family = BranchFamily;
        if (family == Guid.Empty || PlayerSaveData.ContainsKey(key)) return;
        var alias = BranchKey.For(family, key);
        if (!PlayerSaveData.Remove(alias, out var progress)) return;
        PlayerSaveData.Add(key, progress);
        if (Shades.Remove(alias, out var shade)) Shades.Add(key, shade);
        if (Characters.Remove(alias, out var character)) Characters.Add(key, character);
        if (Returns.Remove(alias, out var pending)) Returns.Add(key, pending);
    }
}

internal static partial class CampaignFiles {
    internal static Guid Family { get; private set; }
    internal static int EmptySlot() => Enumerable.Range(1, Slots).FirstOrDefault(slot => !Exists(slot));

    // Capture one successfully published generation, never a mutable world plus a later roster.
    internal static byte[] ExportBranch(string recipient, out int slot, out int minutes, out int members) {
        if (!Hosting || !SaveManager.CanSettleReward() || _ownerMatch != null)
            throw new InvalidOperationException();
        var before = _committed;
        global::GameManager.instance.SaveGame();
        if (_committed == null || before == _committed) throw new IOException();
        var doc = CampaignHistory.Document(_committed.Text, _slot);
        var roster = (JObject)doc["Members"]["playerSaveData"];
        if (roster[recipient] == null || doc["PendingOwnerMatch"] != null) throw new InvalidDataException();
        var family = Family == Guid.Empty ? _id : Family;
        minutes = (int)((double)doc["Native"]["playerData"]["playTime"] / 60);
        slot = _slot;
        members = roster.Count;
        // Explicit projection. Never send the host's native save, owner key, settings or mod sidecar.
        BranchKey.Export(roster, family);
        var payload = new JObject {
            ["CopyFamily"] = family.ToString("D"),
            ["PlayTime"] = doc["Native"]["playerData"]["playTime"],
            ["Members"] = doc["Members"],
            ["World"] = doc["World"],
            ["SplitGodhome"] = true,
            ["AllowMatchHost"] = doc["AllowMatchHost"],
            ["AllowPartnerTravel"] = doc["AllowPartnerTravel"],
            ["FriendlyKnockback"] = doc["FriendlyKnockback"]
        };
        return Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
    }

    internal static void ImportBranch(byte[] data, int slot, string owner) {
        if (!_guest || Hosting || slot is < 1 or > Slots || Exists(slot) || !SaveManager.CanSettleReward())
            throw new InvalidOperationException();
        var gm = global::GameManager.instance;
        if (gm.profileID != CoopSlot || gm.playerData != PlayerData.instance || gm.sceneData != SceneData.instance)
            throw new InvalidOperationException();
        var doc = JObject.Parse(new UTF8Encoding(false, true).GetString(data),
            new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (doc.Count != 8 || doc["PlayTime"] is not JValue { Value: double and >= 0 and <= float.MaxValue or long and >= 0 } ||
            doc["AllowMatchHost"]?.Type != JTokenType.Boolean || doc["AllowPartnerTravel"]?.Type != JTokenType.Boolean ||
            doc["FriendlyKnockback"]?.Type != JTokenType.Integer || doc["World"] is not JObject || doc["Members"]?["playerSaveData"] is not JObject members ||
            members.Properties().Any(p => !BranchKey.IsLocator(p.Name)) ||
            !Guid.TryParse((string)doc["CopyFamily"], out var family) || family == Guid.Empty ||
            doc["Native"] != null || doc["CampaignOwner"] != null || doc["PendingOwnerMatch"] != null ||
            doc["SplitGodhome"]?.Value<bool>() != true) throw new InvalidDataException();
        var key = BranchKey.For(family, owner);
        if (members.Property(key) is not { } me) throw new InvalidDataException();
        me.Replace(new JProperty(owner, me.Value));
        var id = Guid.NewGuid();
        var serializer = JsonSerializer.Create(Settings);
        doc["CampaignSlot"] = slot;
        doc["CampaignId"] = id.ToString("D");
        doc["CampaignOwner"] = owner;
        // Only the recipient has a native image for this Knight. Never deserialize a
        // foreign native PlayerData into the running game or switch the current slot.
        var native = JObject.FromObject(new SaveGameData(gm.playerData, gm.sceneData), serializer);
        native["playerData"]["playTime"] = doc["PlayTime"];
        doc.Remove("PlayTime");
        doc["Native"] = native;
        // Apply the same numeric token normalization as a normal load from disk.
        var snapshot = Decode(JObject.Parse(doc.ToString(Formatting.None)));
        if (snapshot == null || !ServerSaveData.SupportsCampaignMode(gm.playerData.permadeathMode,
                gm.playerData.bossRushMode, snapshot.World.PlayerDataEntries)) throw new InvalidDataException();
        var saved = snapshot.ReadProgress();
        // New guests have sparse records. Complete their defaults from this Knight,
        // keeping the authoritative wallet, receipts, Shade and qualification fields.
        var personal = SaveManager.Extract(false, gm.playerData, gm.sceneData);
        foreach (var pair in saved.PlayerSaveData[owner]) personal[pair.Key] = pair.Value;
        saved.PlayerSaveData[owner] = personal;
        snapshot.Members = ModSaveFile.FromServerSaveData(saved);
        var text = JsonConvert.SerializeObject(snapshot, Formatting.None, Settings);
        CampaignHistory.Commit.Prepare(text, slot, id, null);
        var path = FileFor(slot);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        if (Exists(slot)) throw new IOException();
        SafeFile.PublishNew(path, text);
    }
}
