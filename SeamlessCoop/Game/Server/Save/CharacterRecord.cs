using System;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Hkmp.Game.Server.Save;

// A member record, not a mod settings file. HornetSaveBridge v0.8 restores
// partial PlayerData over its seeded defaults and then re-derives HK unlocks.
// Never import another player's native fields, profile, wallet or resource paths.
internal static class CharacterRecord {
    internal const ushort Index = ushort.MaxValue - 20;
    internal const int Limit = 24576;
    private static readonly string[] Fields = {
        "health", "healthBlue", "silk", "silkMax", "silkRegenMax", "silkSpoolParts", "ShellShards",
        "HeroCorpseScene", "HeroCorpseMoneyPool", "HeroCorpseType", "HeroDeathScenePos", "HeroDeathSceneSize",
        "IsSilkSpoolBroken", "CurrentCrestID", "Tools", "ToolEquips", "ExtraToolEquips",
        "ToolPouchUpgrades", "ToolKitUpgrades", "ToolLiquids", "LightningToolToggle", "LinecasterToolState",
        "hasSilkSpecial", "silkSpecialLevel", "hasNeedleThrow", "hasThreadSphere", "hasParry",
        "hasHarpoonDash", "hasSilkCharge", "hasSilkBomb", "hasSilkBossNeedle", "hasNeedolin",
        "hasNeedolinMemoryPowerup", "hasDash", "hasWalljump", "hasDoubleJump", "hasSuperJump"
    };

    internal static byte[] Pack(JObject local) {
        var pd = JObject.Parse((string)local["PlayerData"]);
        var data = new JObject { ["active"] = (bool)local["HornetActive"] };
        foreach (var field in Fields) if (pd[field] != null) data[field] = pd[field];
        var bytes = Encoding.UTF8.GetBytes(data.ToString(Formatting.None));
        if (Read(bytes) == null) throw new InvalidDataException();
        return bytes;
    }

    private static bool Valid(JToken item, string name) {
        switch (name) {
            case "HeroDeathScenePos": case "HeroDeathSceneSize":
                return item is JObject v && v.Count == 2 && new[] { "x", "y" }.All(axis =>
                    v[axis]?.Type is JTokenType.Float or JTokenType.Integer && System.Math.Abs((double)v[axis]) < 100000);
            case "ToolLiquids":
                // ToolItemLiquid in 0.8.0 stores a refill counter and two flags.
                // A valid Flea Brew or Lifeblood Syringe must not block the wallet.
                return item is JObject liquids && liquids.Count == 1 &&
                    liquids["savedData"] is JArray rows && rows.Count <= 128 &&
                    rows.All(row => row is JObject entry && entry.Count == 2 && Valid(entry["Name"], "Name") &&
                        entry["Data"] is JObject value && value.Count == 3 &&
                        Valid(value["RefillsLeft"], "Amount") && value["SeenEmptyState"]?.Type == JTokenType.Boolean &&
                        value["UsedExtra"]?.Type == JTokenType.Boolean);
            case "Tools": case "ToolEquips": case "ExtraToolEquips":
                return item is JObject db && db.Count == 1 && Valid(db["savedData"], "savedData");
            case "savedData": case "Slots":
                return item is JArray a && a.Count <= (name == "Slots" ? 32 : 128) &&
                    a.All(row => row is JObject o && o.Count > 0 && o.Properties().All(p =>
                        (name == "Slots" ? p.Name is "EquippedTool" or "IsUnlocked" :
                            p.Name is "Name" or "Data") && Valid(p.Value, p.Name)));
            case "Data":
                return item is JObject data && data.Properties().All(p => (p.Name is
                    "IsUnlocked" or "IsHidden" or "HasBeenSeen" or "HasBeenSelected" or "AmountLeft" or
                    "Slots" or "DisplayNewIndicator" or "Amount") && Valid(p.Value, p.Name));
            case "HeroCorpseScene": case "HeroCorpseType": case "CurrentCrestID": case "Name": case "EquippedTool":
                return item?.Type == JTokenType.String && ((string)item).Length <= 96 &&
                    ((string)item).All(c => char.IsLetterOrDigit(c) || " _-',().".Contains(c));
            case "health": case "healthBlue": case "silk": case "silkMax": case "silkRegenMax":
            case "silkSpoolParts": case "ShellShards": case "ToolPouchUpgrades": case "ToolKitUpgrades":
            case "LinecasterToolState": case "silkSpecialLevel": case "AmountLeft": case "Amount":
            case "HeroCorpseMoneyPool":
                return item?.Type == JTokenType.Integer && (long)item >= 0 &&
                    (long)item <= (name == "HeroCorpseMoneyPool" ? int.MaxValue : 65535);
            default: return item?.Type == JTokenType.Boolean;
        }
    }

    // The native host may save between a local death/payout and its loopback
    // wallet message. Do not advance one half of the pair in that interval.
    internal static bool SamePool(byte[] committed, byte[] local) =>
        ((int?)Read(committed)?["HeroCorpseMoneyPool"] ?? 0) == (int?)Read(local)?["HeroCorpseMoneyPool"];

    internal static JObject Read(byte[] bytes) {
        if (bytes == null || bytes.Length is 0 or > Limit) return null;
        try {
            using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(bytes))) {
                MaxDepth = 10, DateParseHandling = DateParseHandling.None
            };
            var data = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read() || data["active"]?.Type != JTokenType.Boolean || data["HeroCorpseMoneyPool"] == null ||
                data["Tools"] == null || data["ToolEquips"] == null || data["HeroDeathScenePos"] == null ||
                !data.Properties().All(p => (p.Name == "active" || Fields.Contains(p.Name)) && Valid(p.Value, p.Name)))
                return null;
            return data;
        } catch (Exception e) when (e is JsonException or OverflowException or FormatException or InvalidCastException) {
            return null;
        }
    }
}
