// Adapted from HKMultiplayerMOD Game/Updater.cs and UpdateCheck.cs at 09e8ae3.
// MIT, Yesid Robayo. A signed fixed-layout index replaces a peer or API URL.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace SeamlessCoop.Setup;

internal sealed class Release {
    internal const int Limit = 65536;
    internal const int MaxAssetBytes = 64 * 1024 * 1024;
    internal const string Platform = "HollowKnightSeamlessCoop/1 windows-x64 1.5.12620";
    internal static readonly string[] Names = { "HKMP.dll", "BouncyCastle.Cryptography.dll" };
    internal static readonly string[] Character = {
        "HornetInHallownest.dll", "UnitySceneRepacker.Bindings.dll", "unityscenerepacker.dll"
    };
    // The core envelope is intentionally byte-compatible with the rc.36 agent.
    // The separate signature binds these files to that exact verified offer.
    internal void AddCharacter(byte[] signed, Policy trust) {
        if (signed.Length <= 88 || signed.Length > 1024) throw new Failure("invalid");
        var data = signed.Skip(88).ToArray();
        if (!SignatureValid(trust.Key, data, signed.Take(88).ToArray())) throw new Failure("signature");
        var lines = Encoding.ASCII.GetString(data).Split('\n');
        if (lines.Length != Character.Length + 3 || lines[0] != "SeamlessCoop/Hornet/1" ||
            lines[1] != Id || lines[lines.Length - 1] != "") throw new Failure("invalid");
        for (var i = 0; i < Character.Length; i++) AddFile(Character[i], lines[2 + i]);
    }

    private void AddFile(string name, string line) {
        var file = line.Split(' ');
        if (file.Length != 3 || file[0] != name || !int.TryParse(file[1], NumberStyles.None,
                CultureInfo.InvariantCulture, out var size) || size < 1 || size > MaxAssetBytes ||
            !Regex.IsMatch(file[2], @"\A[0-9a-f]{64}\z")) throw new Failure("invalid");
        Files.Add(name, (size, file[2]));
    }

    internal readonly Dictionary<string, (int Size, string Hash)> Files = new();
    internal string Version, Id;
    internal string[] Notes;

    private static bool SignatureValid(string publicKey, byte[] data, byte[] signatureText) {
        try {
            var signature = Convert.FromBase64String(Encoding.ASCII.GetString(signatureText).Trim());
            if (signature.Length != 64) return false;
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(Convert.FromBase64String(publicKey), 0));
            verifier.BlockUpdate(data, 0, data.Length);
            return verifier.VerifySignature(signature);
        } catch (Exception e) when (e is FormatException or ArgumentException) {
            return false;
        }
    }

    internal static string Sha256(byte[] data) {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(data);
        var builder = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) builder.Append(b.ToString("x2"));
        return builder.ToString();
    }

    internal static Release Verify(byte[] data, byte[] signature, Policy trust, string track, string current) {
        if (data.Length > Limit || signature.Length > 128 || !SignatureValid(trust.Key, data, signature))
            throw new Failure("signature");
        // Canonical UTF-8/LF records. No optional fields, duplicate keys, URLs,
        // wildcards, offsets, executable directives or user-supplied path mapping.
        var lines = new UTF8Encoding(false, true).GetString(data).Split('\n');
        if (lines.Length != 19 || lines[18] != "" || lines[0] != Platform || lines[1] != trust.Layout ||
            track != "stable" && track != "preview" ||
            lines[2] != track && !(track == "preview" && lines[2] == "stable")) throw new Failure("platform");
        var result = new Release { Id = Sha256(data), Version = lines[3], Notes = lines.Skip(7).Take(11).ToArray() };
        try {
            if ((ReleaseVersion.Parse(result.Version).Length == 3) != (lines[2] == "stable")) throw new Failure("platform");
        } catch (FormatException) {
            throw new Failure("invalid");
        }
        if (!DateTime.TryParseExact(lines[4], "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var expires) || expires < DateTime.UtcNow.Date)
            throw new Failure("expired");
        if (result.Notes.Any(n => n.Length < 1 || n.Length > 110 || n.Any(char.IsControl) ||
            n.IndexOfAny(new[] { '<', '>', '{', '}' }) >= 0)) throw new Failure("invalid");
        for (var i = 0; i < Names.Length; i++) {
            result.AddFile(Names[i], lines[5 + i]);
        }
        if (ReleaseVersion.Compare(result.Version, current) <= 0) throw new Failure("current");
        return result;
    }
}
