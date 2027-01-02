// The original Collect Steam allowlist and the bounded head/event/tail design of
// HKMultiplayerMOD BugReport.ReadModLog and LogSummary (09e8ae3, MIT, Yesid Robayo).
// Project fixed fields only. No log fragment or exception message is a report field.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Hkmp.Support;

internal sealed class LogEvidence {
    private const int Head = 8192, Tail = 262144;
    private readonly Queue<string> _events = new();
    private readonly Queue<string> _samples = new();
    private readonly Dictionary<string, int> _counts = new();
    internal string Api { get; private set; }
    internal string Route { get; private set; }
    internal int Ping { get; private set; } = -1;
    private int _links;
    internal int Exceptions { get; private set; }
    internal int Rows => _events.Count + _samples.Count;
    internal int Sources { get; private set; }

    private static readonly Regex Steam = new(
        @"\A(?:\[[0-9]{2}:[0-9]{2}:[0-9]{2}\]:)?\[(?:INFO|I)\]: *\[Hkmp\.Networking\.Transport\.SteamSession\] \[SteamCheck\] " +
        @"((?:[01][0-9]|2[0-3])[0-5][0-9][0-5][0-9]) (offer|decline|confirm|private|friends|cancelled|rejected|host|guest|invite|lost|overflow|link-failed|closed|" +
        @"offline|lobby-changed|owner-changed|owner-left|local-left|" +
        @"send-full slot=(?:-1|[0-9]{1,5})|send-(?:resumed|failed|overflow|expired) slot=(?:-1|[0-9]{1,5}) peak=[0-9]{1,3} waitMs=[0-9]{1,10}|" +
        @"sendError=-?[0-9]{1,6}|health=-?[0-9]{1,5} ack=-?[0-9]{1,6} gap=-?[0-9]{1,8}|" +
        @"app n=# avg=# max=# jitter=# events=# eventAck=# dispatch=# native=# batch=# rx=# full=# frames=# frame=# slow=#".Replace("#", @"-?[0-9]{1,7}") +
        (@"(?: slot=(?:-[12]|[0-9]{1,5}) routed=# stale=# taken=# queued=# partial=# badFrame=# badPacket=# ok=# older=#(?: motion=# merged=# motionGap=#" +
        @"(?: nativeGap=# pump=# limits=# poses=# draws=# offset=#)?)?)?|").Replace("#", @"[0-9]{1,7}") +
        @"link sdr=# local=(?:-1|[0-9]{1,4}|10000) remote=(?:-1|[0-9]{1,4}|10000) txP=# rxP=# txB=# rxB=# pending=# unacked=# queueUs=#|".Replace("#", @"-?[0-9]{1,8}") +
        @"loopback|admitted|disconnect|kicked|route-unavailable|route=(?<route>direct|local|relay|unknown) state=-?[0-9]{1,2} ping=(?<ping>-?[0-9]{1,6}) rx=[0-9]{1,9})\z");

    private static readonly Regex SceneCode = new(
        @"\A(?:Town|Menu_Title|Tutorial_01|Deepnest_East_Hornet|Room_Final_Boss_Core|Room_temple|GG_(?:Atrium|Workshop|Boss_Door_Entrance)|" +
        @"(?:Crossroads|Greenpath|Fungus[123]|Ruins[12]|Waterways|Mines|Deepnest(?:_East)?|Abyss|RestingGrounds|Cliffs|White_Palace|Hive|Dream|Outskirts)_[0-9]{1,2}[a-z]?(?:_boss)?|" +
        @"GG_(?:Hornet_[12]|False_Knight|Mantis_Lords|Radiance|Hollow_Knight|Watcher_Knights|Uumuu|Soul_Master))\z");
    internal static string Scene(string name) => name != null && name.Length <= 48 && SceneCode.IsMatch(name) ? name : "other";

    private static readonly Regex Header = new(
        @"\A(?:\[[0-9]{2}:[0-9]{2}:[0-9]{2}\]:)?\[(?:INFO|I|DEBUG|D|WARN|W|ERROR|E|FINE|F)\]: *\[Hkmp\.[a-zA-Z.0-9_+<>-]{1,120}\] ");
    private static readonly Regex ErrorType = new(
        @"\A(?:(?:System|UnityEngine|System\.IO|System\.Net\.Sockets)\.)?(NullReference|IndexOutOfRange|ArgumentOutOfRange|KeyNotFound|MissingReference|MissingMethod|TypeLoad|FileLoad|FileNotFound|UnauthorizedAccess|InvalidOperation|InvalidData|IOException|Socket|Timeout|OutOfMemory|BadImageFormat|Argument|Format|NotSupported|DllNotFound|TypeInitialization|Overflow|Unity)(?:Exception)?:");
    private static readonly Regex ApiHeader = new(
        @"\A\[(?:INFO|I)\]: *\[API\] - Modding API: (1\.[0-9]\.[0-9]{4,5}(?:\.[0-9])?-[0-9]{1,4})\z");
    private static readonly Regex Session = new(
        @"\A\[SessionCheck\] ((?:[01][0-9]|2[0-3])[0-5][0-9][0-5][0-9][0-9]{3} " +
        @"(?:open-host|open-guest|rejoined|admit|member-new|member-known|member-busy|member-ready|cloak-host|cloak-guest|cloak-control|cloak-interrupted|cloak-owner|cloak-peer|" +
        @"dish-loaded|dish-request|dish-ready|report|dish-owner|dish-peer|dish-baseline|dish-avatar|dish-leave|dish-exit|cloak-queued|cloak-elsewhere|cloak-resume|" +
        @"run-owner|run-peer|link-weak|link-stalled|link-back|timeout-exit|steam-exit|map-door|map-room|map-invalid|pose-player|pose-effect|pose-entity|pose-scale|pose-combat|pose-fsm|" +
        @"party-ready|party-wait|party-loading|party-dead|party-ui|party-out|" +
        @"profile-busy|login-cancelled|retry-planned|retry-unavailable|retry-start|retry-cancelled|retry-timeout|retry-io|retry-rejected|" +
        @"timeout-pending|timeout-cleared|timed-out|steam-departure|peer-timeout|peer-left|lost-notice|left-notice|server-close|leave-sent|app-quit) " +
        @"(?:udp|steam) slot=(?:-1|[0-9]{1,5}) rxMs=[0-9]{1,10} txMs=(?:-1|[0-9]{1,10})" +
        @"(?: path=(?:loopback|peer)| visit=[0-9]{1,10} generation=[0-9]{1,10} lease=[0-9]{1,10} peers=[0-9]{1,5}" +
        @"(?: run=[0-9]{1,10} tier=[0-5] stage=[0-9]{1,2}|" +
        @" ageMs=[0-9]{1,10} roomMs=(?:-1|[0-9]{1,10}) posMs=(?:-1|[0-9]{1,10}) x=-?[0-9]{1,5} y=-?[0-9]{1,5}" +
        @"(?: conn=[0-9]{1,10} inboundMs=(?:-1|[0-9]{1,10}) dispatchMs=(?:-1|[0-9]{1,10}) queued=[0-9]{1,9} tracked=[0-9]{1,5} partial=[0-8]" +
        @" host=[01] self=(?:-1|[0-9]{1,5}) owner=(?:-1|[01]) pending=[0-9]{1,9}" +
        @" roster=[0-9]{1,5} local=[0-9]{1,5} active=[0-9]{1,5} mesh=[0-9]{1,5} watch=[0-9]{1,5})?)?)?)\z");
    private static readonly Regex Checkpoint = new(
        @"\A\[CampaignCheck\] ((?:[01][0-9]|2[0-3])[0-5][0-9][0-5][0-9][0-9]{3} " +
        @"(?:savedCloaks=[0-9]{1,5}|save=(?:failed|rejected|retry|recovered|host|guest|detached|entered|" +
        @"card-(?:backup|owner)-(?:timed|zero)|resume-(?:dish|shore|other)-(?:ground|other)-(?:owned|missing)-(?:timed|zero))|" +
        @"session=(?:manual-udp|manual-steam|retry-udp|login-timeout|login-io|login-addons|login-denied|guest-loaded|return|quit|title) conn=[0-9]{1,10}))\z");
    private static readonly Regex Event = new(
        @"\A\[Support\] (steam-unavailable|steam-failed|host-login-failed|rejected|incompatible|update-(?:invalid|network|platform|expired|failed)|connected|disconnected|timed-out|recovered|unstable)\z");

    private void Note(string key) {
        _counts.TryGetValue(key, out var n);
        _counts[key] = n + 1;
        Keep(_events, key, 50);
    }

    private static void Keep(Queue<string> target, string value, int limit) {
        if (target.Count >= limit) target.Dequeue();
        target.Enqueue(value);
    }

    private void Parse(string line, bool native) {
        if (line.Length == 0 || line.Length > 1024 || line.Any(c => c < 32 && c != '\t')) return;
        var value = line;
        if (!native) {
            var api = ApiHeader.Match(line);
            if (api.Success) { Api = api.Groups[1].Value; return; }
            var header = Header.Match(line);
            if (!header.Success) return;
            value = line.Substring(header.Length);
            if (value.StartsWith("[SteamCheck] ", StringComparison.Ordinal)) {
                var m = Steam.Match(line);
                if (!m.Success) return;
                var metrics = m.Groups[2].Value;
                // SampleRoute emits one app window, followed by one route per peer.
                // Preserve every anonymous row but never summarize a lobby by its last peer.
                if (metrics.StartsWith("app ", StringComparison.Ordinal)) {
                    _links = 0;
                    Route = null;
                    Ping = -1;
                } else if (m.Groups["route"].Success || metrics == "route-unavailable") {
                    var single = ++_links == 1 && m.Groups["route"].Success;
                    Route = single ? m.Groups["route"].Value : null;
                    Ping = single ? int.Parse(m.Groups["ping"].Value, CultureInfo.InvariantCulture) : -1;
                }
                var row = m.Groups[1].Value + " " + metrics;
                if (metrics.Contains("=") && !metrics.StartsWith("send", StringComparison.Ordinal)) Keep(_samples, row, 72);
                else Keep(_events, row, 50);
                return;
            }
            if (value.StartsWith("[SessionCheck] ", StringComparison.Ordinal)) {
                var session = Session.Match(value);
                if (session.Success) Keep(_events, "UTC " + session.Groups[1].Value, 50);
                return;
            }
            if (value.StartsWith("Failed to save cooperative campaign ", StringComparison.Ordinal))
                Note("campaign-write-failed");
            if (value.StartsWith("[CampaignCheck] ", StringComparison.Ordinal)) {
                var saved = Checkpoint.Match(value);
                if (saved.Success) Keep(_events, "UTC " + saved.Groups[1].Value, 50);
                return;
            }
            if (value.StartsWith("Exception occured while executing ", StringComparison.Ordinal) &&
                value.Contains("packet handler")) Note("dispatch-error");
            var item = Event.Match(value);
            if (item.Success) { Note(item.Groups[1].Value); return; }
            if (value.StartsWith("[Seamless Phase0] scene=", StringComparison.Ordinal)) {
                var scene = Scene(value.Substring(24).Split(';')[0]);
                if (scene != "other") Keep(_events, "room " + scene, 50);
                return;
            }
            if (value.StartsWith("Connection to server failed", StringComparison.Ordinal)) Note("login-refused");
            else if (value == "DTLS connection timed out") Note("udp-timeout");
            else if (value == "Connection to server accepted") Note("accepted");
            else if (value == "Disconnecting from server") Note("leaving");
            else if (value.StartsWith("Received ServerClientDisconnect", StringComparison.Ordinal)) Note("server-close");
            else if (value.StartsWith("[ProgressCheck] missing ", StringComparison.Ordinal)) Note("sync-world");
            else if (value.StartsWith("Tried registering entity with forced ID", StringComparison.Ordinal)) Note("sync-duplicate");
            else if (value.StartsWith("Tried to update host FSM", StringComparison.Ordinal)) Note("sync-fsm");
            else if (value.StartsWith("Invalid EntitySpawnDetails", StringComparison.Ordinal)) Note("sync-spawn");
            else if (value.StartsWith("Entity '", StringComparison.Ordinal) && value.Contains("unknown animation")) Note("sync-animation");
        } else {
            if (value.StartsWith("  at GameManager.SetupHeroRefs (", StringComparison.Ordinal)) Note("setup-hero-refs");
            if (value.StartsWith("  at Crawler.Start (", StringComparison.Ordinal)) Note("crawler-start");
        }
        var error = ErrorType.Match(value);
        if (error.Success) { Exceptions++; Note("exception-" + error.Groups[1].Value); }
    }

    internal void Read(string file, bool native = false) {
        if (!File.Exists(file)) return;
        Report.NoLinks(file);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Sources++;
        int length = (int)System.Math.Min(stream.Length, Head + Tail);
        var buffer = new byte[length];
        int Section(int start, int count) {
            int got = 0;
            while (got < count) {
                int n = stream.Read(buffer, start + got, count - got);
                if (n == 0) break;
                got += n;
            }
            return got;
        }
        void Lines(int start, int count, bool cutFirst, bool cutLast) {
            var text = Encoding.UTF8.GetString(buffer, start, count).TrimStart('\ufeff');
            var lines = text.Split('\n');
            for (int i = cutFirst ? 1 : 0; i < lines.Length - (cutLast ? 1 : 0); i++)
                Parse(lines[i].TrimEnd('\r'), native);
        }
        if (stream.Length <= length) Lines(0, Section(0, length), false, false);
        else {
            Lines(0, Section(0, Head), false, true);
            stream.Seek(-Tail, SeekOrigin.End);
            Lines(0, Section(0, Tail), true, false);
        }
    }

    internal string Summary() {
        var result = new StringBuilder();
        result.AppendLine("sources=" + Sources + " exceptions=" + Exceptions);
        if (Api != null) result.AppendLine("api=" + Api);
        foreach (var item in _counts) result.AppendLine(item.Key + "=" + item.Value);
        foreach (var line in _events) result.AppendLine(line);
        foreach (var line in _samples) result.AppendLine(line);
        return result.ToString();
    }
}
