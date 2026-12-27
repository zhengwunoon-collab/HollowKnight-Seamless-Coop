#if SIGNED_NOTICES
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Hkmp.Networking.Packet.Data;
using Hkmp.Support;
using Mono.Cecil;
using Newtonsoft.Json;

namespace SeamlessCoop.Setup;

// Feed the unchanged companion verifier the policy from the already hash-checked
// companion. Never load executable code or obtain trust material from Pages.
internal sealed class Policy {
    public string Key { get; set; }
    public string Layout { get; set; }
    public string[] Roots { get; set; }
    public bool Development { get; set; }
}

internal sealed class Failure : Exception {
    internal Failure(string reason) : base(reason) { }
}

internal sealed class SignedNotice {
    private const string Root = "https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop/releases/download";
    private const string Pages = "https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/updates/";
    private const int Limit = 88 + Release.Limit;
    private readonly Policy _policy;
    private readonly string _track, _current, _folder;
    private string Cache => Path.Combine(_folder, "notice-" + _track + ".signed");

    internal SignedNotice(Policy policy, bool preview, string current, string folder) {
        _policy = policy;
        _track = preview ? "preview" : "stable";
        _current = current;
        _folder = folder;
    }

    internal static SignedNotice FromPinned(Stream file, bool preview, string current) {
        try {
            file.Position = 0;
            using var assembly = AssemblyDefinition.ReadAssembly(file);
            var resource = assembly.MainModule.Resources.OfType<EmbeddedResource>().Single(r => r.Name == "policy");
            var policy = JsonConvert.DeserializeObject<Policy>(Encoding.UTF8.GetString(resource.GetResourceData()));
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (policy is { Development: false, Roots: [Root] } && !string.IsNullOrEmpty(local))
                return new SignedNotice(policy, preview, current, Path.Combine(local, "SeamlessCoopSteam"));
        } catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or BadImageFormatException) {
            // A different companion layout must not interfere with the existing primary check.
        }
        return null;
    }

    internal string Verify(byte[] data) {
        if (data.Length <= 88 || data.Length > Limit) throw new Failure("size");
        return Release.Verify(data.Skip(88).ToArray(), data.Take(88).ToArray(), _policy, _track, _current).Version;
    }

    private static bool Optional(Exception e) => e is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or Failure or DecoderFallbackException;

    internal string Cached() {
        try {
            Report.NoLinks(Cache);
            if (!File.Exists(Cache)) return null;
            var info = new FileInfo(Cache);
            var age = DateTime.UtcNow - info.LastWriteTimeUtc;
            if (info.Length > Limit || age < TimeSpan.Zero || age > TimeSpan.FromDays(3)) return null;
            using var stream = File.OpenRead(Cache);
            return Verify(ReadIndex(stream));
        } catch (Exception e) when (Optional(e)) { return null; }
    }

    internal void Forget() {
        try {
            Report.NoLinks(Cache);
            File.Delete(Cache);
        } catch (Exception e) when (Optional(e)) { }
    }

    internal string Remember(byte[] data, string expected) {
        var version = Verify(data);
        if (expected != null && expected != version) return null;
        try {
            Report.NoLinks(Cache);
            Directory.CreateDirectory(_folder);
            var temp = Cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    output.Write(data, 0, data.Length);
                if (!File.Exists(Cache)) File.Move(temp, Cache);
                else File.Replace(temp, Cache, null);
            } finally {
                File.Delete(temp);
            }
        } catch (Exception e) when (Optional(e)) { /* A read-only profile can still show a live notice. */ }
        return version;
    }

    private static byte[] ReadIndex(Stream stream) {
        var clock = Stopwatch.StartNew();
        var buffer = new byte[Limit + 1];
        int length = 0, count;
        while ((count = stream.Read(buffer, length, buffer.Length - length)) > 0) {
            length += count;
            if (length > Limit || clock.ElapsedMilliseconds > 6000) throw new Failure("size");
        }
        Array.Resize(ref buffer, length);
        return buffer;
    }

    // Metadata only. A Pages or cached notice can never stage a file or approve installation.
    internal byte[] Fetch() => Download(new Uri(Pages + _track + "/release.signed"));

    // The helper does not persist check-only responses. Cache only the exact
    // signed index it verified, even before the next Pages refresh.
    internal void CacheOffer(byte[] pages, string version, string id) {
        try {
            if (!PeerRelease.Newer(version, _current, _track == "preview")) return;
            if (!Matches(pages, id)) pages = Download(new Uri(Root + "/v" + version + "/Update-release.signed"));
            if (Matches(pages, id)) Remember(pages, version);
        } catch (Exception e) when (Optional(e)) { /* No effect on the helper's original verified offer. */ }
    }

    private static bool Matches(byte[] bytes, string id) =>
        bytes is { Length: > 88 } && Release.Sha256(bytes.Skip(88).ToArray()) == id;

    // Same restricted release-asset redirect as the companion. Pages never redirects.
    private static byte[] Download(Uri location) {
        try {
            var request = WebRequest.CreateHttp(location);
            request.UserAgent = "SeamlessCoop-Update/1";
            request.UseDefaultCredentials = false;
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 5000;
            using var response = (HttpWebResponse) request.GetResponse();
            if (location.Host == "github.com" && (int) response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                Uri.TryCreate(location, response.Headers["Location"], out var asset) &&
                asset.Scheme == Uri.UriSchemeHttps && asset.IsDefaultPort && asset.UserInfo.Length == 0 &&
                asset.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
                return Download(asset);
            if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > Limit) return null;
            using var stream = response.GetResponseStream();
            return ReadIndex(stream);
        } catch (Exception e) when (Optional(e) || e is WebException or NotSupportedException) {
            if (e is WebException failure) failure.Response?.Dispose();
            return null;
        }
    }
}
#endif
