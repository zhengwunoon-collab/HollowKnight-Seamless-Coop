// Manual preparation and folder flow adapted from HKMultiplayerMOD BugReport
// (09e8ae3, MIT, Yesid Robayo). No browser, clipboard or network destination.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Hkmp.Networking.Client;
using Hkmp.Support;
using UnityEngine;
using static Hkmp.Ui.UiManager;

namespace Hkmp.Ui;

internal sealed class Help {
    private Task<Report> _preview;
    private Task _save;
    private string _message;

    internal bool Pending => _preview is { IsCompleted: false } || _save is { IsCompleted: false };
    private Report Preview => _preview?.Status == TaskStatus.RanToCompletion ? _preview.Result : null;
    internal bool Saved => _save?.Status == TaskStatus.RanToCompletion;
    internal string Action => Label(Saved ? "reportFolder" : Preview == null && !Pending ? "reportRetry" : "reportSave");

    internal void Prepare(NetClient net) {
        if (Pending) return;
        _message = null;
        _save = null;
        var mac = Application.platform == RuntimePlatform.OSXPlayer;
        var game = mac ? Application.dataPath : Path.GetDirectoryName(Application.dataPath);
        var native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            mac ? "Library/Logs/Team Cherry/Hollow Knight" :
            @"AppData\LocalLow\Team Cherry\Hollow Knight");
        var steam = SessionMenu.Steam;
        var sample = new LiveStatus {
            Version = UpdateClient.Version, Api = Modding.ModHooks.ModVersion,
            Scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name,
            Ram = SystemInfo.systemMemorySize, Vram = SystemInfo.graphicsMemorySize,
            Protocol = Networking.Packet.Data.RoomStamp.ProtocolVersion,
            Frame = (int)(Time.unscaledDeltaTime * 1000),
            Connected = net?.IsConnected == true, Steam = steam?.Client != null,
            Encounter = SessionMenu.Spectator?.ActiveEncounter == true
        };
        if (sample.Connected) {
            sample.Progress = Game.Client.Save.ProgressEvidence.Capture();
            var udp = net.UpdateManager;
            udp.TracePlay("report");
            // The hosting client's own acknowledgements and silence cover loopback.
            sample.Gap = sample.Steam && steam.Hosting ? -1 : udp.SilenceMs;
            if (!sample.Steam) {
                sample.Ping = udp.AverageRtt;
                (sample.Sent, sample.Lost, sample.Bytes) = udp.SupportCounters;
            } else if (steam.Timing?.Link is { } link) {
                sample.Route = link.Route;
                sample.Ping = link.Ping;
                sample.Queue = link.QueueMs;
            }
            sample.WorstFrame = steam?.Timing?.LastWindow?.Slow ?? -1;
        }
        _preview = Task.Run(() => Report.Prepare(game, Report.Home, native, sample));
    }

    internal List<string> Details() {
        var report = Preview;
        if (Pending) return new List<string> { Label("reportBusy") };
        if (report == null) {
            _ = _preview?.Exception;
            return new List<string> { Label("reportFail") };
        }
        var details = new List<string> {
            Label("reportVersion", report.Mod, report.Api),
            Label(report.RepairViews ? "reportViewsRepair" : report.Healthy ? "reportHealthy" : "reportCheck"),
            Label("reportCount", report.Samples, report.Exceptions)
        };
        if (report.Ping >= 0) details.Add(Label("reportLink", Label(report.Route switch {
            "udp" => "directNet", "relay" => "netRelay", "direct" => "netDirect", "local" => "netLocal", _ => "steam"
        }), report.Ping));
        details.Add(Label(_message ?? (Saved ? "reportSaved" :
            _save?.Exception?.GetBaseException() is ReportFullException ? "reportFull" :
            _save?.IsFaulted == true ? "reportFail" : "reportPrivate")));
        return details;
    }

    internal void Run(NetClient net) {
        if (Pending) return;
        if (Preview == null) { Prepare(net); return; }
        if (Saved) { Open(); return; }
        _message = null;
        var report = Preview;
        _save = Task.Run(() => report.Export(Report.Home));
    }

    internal void Open() {
        try {
            var folder = Report.Folder(Report.Home);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        } catch (Exception) {
            _message = "reportFail";
        }
    }
}

internal partial class UiManager {
    private void OpenHelp() {
        _connectGroup.SetActive(false);
        var help = new Help();
        help.Prepare(_netClient);
        bool leaving = false;
        void Back() { leaving = true; ReturnFromSteam(); }
        void Refresh() {
            var actions = new List<(string, Action)>();
            var wait = help.Pending;
            if (!wait) {
                actions.Add((help.Action, () => { help.Run(_netClient); Refresh(); }));
                if (!help.Saved) actions.Add((Label("reportFolder"), () => { help.Open(); Refresh(); }));
            }
            ShowCampaignChoices(Label("helpFeedback"), actions, Back, help.Details(), shown: () => {
                if (wait) GM.StartCoroutine(Ready());
            });
        }
        IEnumerator Ready() {
            var menu = _campaignMenu;
            yield return new WaitUntil(() => !help.Pending || !menu || UM.currentDynamicMenu != menu);
            if (!leaving && menu && _campaignMenu == menu && UM.currentDynamicMenu == menu &&
                UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "Menu_Title" &&
                !_netClient.IsConnected) Refresh();
        }
        Refresh();
    }
}
