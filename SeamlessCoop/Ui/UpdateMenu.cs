using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using UnityEngine.UI;

namespace Hkmp.Ui;

// The companion is a local build dependency. No pin means no process, no
// update network or picker, even if a file with this name is placed nearby.
internal static class UpdateClient {
    private static readonly string[] Pin = LoadPin();
    internal static bool Enabled => Pin.Length == 2;
    internal static bool HasMirror => Enabled && Pin[1] == "1";
    internal static bool Available { get; set; }
    internal static string Version => PeerRelease.Local;
    internal static volatile string Peer;
    internal static void ObservePeer(byte[] bytes) {
        if (!Enabled) return;
        var version = PeerRelease.Read(bytes);
        if (PeerRelease.Newer(version, Version)) Peer = version;
    }

    // At most two extra idle-title checks per session. A failed download never retries itself.
    internal static int RetryDelay(string mode, string error, int attempts) =>
        mode == "check" && error == "network" ? attempts switch { 0 => 15, 1 => 60, _ => 0 } : 0;

    private static string[] LoadPin() {
        using var stream = typeof(UpdateClient).Assembly.GetManifestResourceStream("SeamlessCoop.UpdatePin");
        if (stream == null) return Array.Empty<string>();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim().Split(' ');
    }

    internal sealed class Request {
        internal volatile int Percent;
        internal volatile string Notice;
        internal string Id, Target, Notes, Error;
        internal int Bytes;
        internal bool Waiting, Cancelled;

        internal Task Start(string mode, bool preview, bool mirror, int locale, string id) {
            var file = Path.Combine(Path.GetDirectoryName(typeof(UpdateClient).Assembly.Location), "SeamlessUpdate.exe");
            using var game = Process.GetCurrentProcess();
            var args = $"{mode} {(preview ? "preview" : "stable")} {(mirror ? 1 : 0)} {locale} {id ?? "-"} {game.Id}";
            return Task.Run(() => {
                try {
                    if (!Enabled || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException();
                    using var bytes = File.OpenRead(file);
                    using var sha = SHA256.Create();
                    var installed = string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
                    // The rc.36 updater cannot replace itself. Retain its exact production
                    // pin for core-only upgrades. Full Setup deploys the component-aware helper.
                    if (installed != Pin[0] && (installed != "d1cd8b3070c1b703352332f574f6a109d696d3ed2e62b55cb52bc3769ae124e7" ||
                        File.Exists(Path.Combine(Path.GetDirectoryName(file), "..", "SeamlessHornet", "HornetInHallownest.dll"))))
                        throw new IOException();
#if SIGNED_NOTICES
                    var notices = mode == "check" && !mirror
                        ? SeamlessCoop.Setup.SignedNotice.FromPinned(bytes, preview, Version) : null;
                    Notice = notices?.Cached();
#endif
                    using var process = Process.Start(new ProcessStartInfo(file, args) {
                        UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
                        WorkingDirectory = Path.GetDirectoryName(file)
                    });
#if SIGNED_NOTICES
                    // A slow API must not delay discovery until the player has left the title.
                    // Race only metadata. The helper is still the sole source of actionable offers.
                    var pages = new Lazy<Task<byte[]>>(() => Task.Run(() => {
                        var signed = notices.Fetch();
                        if (signed == null) return null;
                        try {
                            var version = notices.Verify(signed);
                            if (!PeerRelease.Newer(Notice, version)) Notice = version;
                            return signed;
                        } catch (Exception e) when (e is SeamlessCoop.Setup.Failure or DecoderFallbackException) {
                            return null;
                        }
                    }));
                    if (notices != null && !process.WaitForExit(1500)) _ = pages.Value;
#endif
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null) {
                        var parts = line.Split(' ');
                        switch (parts[0]) {
                            case "progress": Percent = int.Parse(parts[1]); break;
                            case "waiting": Waiting = true; return;
                            case "cancel": Cancelled = true; return;
                            case "error":
                                Error = parts[1];
#if SIGNED_NOTICES
                                if (notices != null) {
                                    if (Error == "network") {
                                        if (pages.Value.GetAwaiter().GetResult() is { } signed)
                                            notices.Remember(signed, Notice);
                                    } else notices.Forget();
                                }
#endif
                                return;
                            case "offer":
                                Id = parts[1];
                                Target = parts[2];
                                Bytes = int.Parse(parts[3]);
                                Notes = Encoding.UTF8.GetString(Convert.FromBase64String(parts[4]));
#if SIGNED_NOTICES
                                if (notices != null) {
                                    var backup = pages.IsValueCreated ? pages.Value : null;
                                    _ = Task.Run(async () => notices.CacheOffer(
                                        backup == null ? null : await backup, Target, Id));
                                }
#endif
                                return;
                        }
                    }
                    Error = "failed";
                } catch (Exception) {
                    // A blocked, missing or unavailable helper never blocks the title screen.
                    Error = "failed";
                }
            });
        }
    }
}

internal partial class UiManager {
    private UpdateClient.Request _offer, _job;
    private Task _work;
    private string _jobMode;
    private bool _preview, _mirror, _staged, _announced;
    private int _noticeLanguage;
    private int _retries;
    private float _nextRetry;
    private string _verifiedNotice;
    private bool _automatic, _peerShown;
    private float _titleSince = -1;
    private MenuScreen _progressPage;
    private AutoLocalizeTextUI _coopEntry;
    private MenuButton _updates;

    private static string UpdateHighlight() => "<color=#FFDE69><b>" + Label("updateNew") + "</b></color>";

    private void RefreshUpdateLabel() {
        if (!_updates) return;
        var text = _updates.GetComponentInChildren<Text>(true);
        text.supportRichText = true;
        text.text = UpdateClient.Available ? UpdateHighlight() : Label("updates");
    }

    private bool AtTitle() => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "Menu_Title" && GM && !GM.IsInSceneTransition &&
        _netClient.ConnectionStatus == ClientConnectionStatus.NotConnected &&
        !_connectInterface.Connecting && Steam?.Busy != true && Steam?.Client == null;

    // Adapted from HKMultiplayerMOD UpdateCheck.Begin / Update (09e8ae3, MIT).
    // Only the pinned companion can supply a downloadable offer.
    private void PollUpdates() {
        if (UpdateClient.Peer is { } peer && _netClient.IsConnected && InternalChatBox != null) {
            UpdateClient.Peer = null;
            if (!_peerShown && _modSettings.AutoCheckUpdates &&
                PeerRelease.Newer(peer, UpdateClient.Version, _modSettings.PreviewReleases)) {
                _peerShown = true;
                InternalChatBox.AddMessage(Label("peerNewer", peer));
            }
        }
        if (_work != null && _work.IsCompleted) {
            var showing = _progressPage && _campaignMenu == _progressPage &&
                UM.currentDynamicMenu == _progressPage && AtTitle();
            _work = null;
            _progressPage = null;
            if (_job.Waiting) {
                if (showing) Application.Quit();
                return;
            }
            if (_job.Error != null && _job.Error != "current")
                Logging.Logger.Info(_job.Error switch {
                    "expired" => "[Support] update-expired",
                    "platform" => "[Support] update-platform",
                    "network" => "[Support] update-network",
                    "hash" or "signature" or "size" or "invalid" => "[Support] update-invalid",
                    _ => "[Support] update-failed"
                });
            if (_job.Id != null) {
                _offer = _job;
                _staged = _jobMode != "check";
                _verifiedNotice = _job.Target;
            } else if (_jobMode == "check") {
                _verifiedNotice = _job.Error == "network" ? _job.Notice : null;
                var delay = UpdateClient.RetryDelay(_jobMode, _job.Error, _retries);
                if (delay > 0 && _modSettings.AutoCheckUpdates) {
                    _retries++;
                    _nextRetry = Time.unscaledTime + delay;
                    _announced = false;
                }
            }
            if (showing) {
                if (_job.Cancelled) ReturnFromSteam();
                else OpenUpdates(_job.Error);
            }
        }
        if (!AtTitle()) {
            _titleSince = -1;
            return;
        }
        if (_titleSince < 0) _titleSince = Time.unscaledTime;
        if (_work == null && (_preview != _modSettings.PreviewReleases ||
            _mirror != _modSettings.UseUpdateMirror || _noticeLanguage != Locale ||
            _automatic != _modSettings.AutoCheckUpdates)) {
            _offer = null;
            _staged = false;
            _preview = _modSettings.PreviewReleases;
            _mirror = _modSettings.UseUpdateMirror;
            _noticeLanguage = Locale;
            _automatic = _modSettings.AutoCheckUpdates;
            _verifiedNotice = null;
            _retries = 0;
            _nextRetry = 0;
            _announced = false;
        }
        if (_work != null && _jobMode == "check" && _job.Notice != null) _verifiedNotice = _job.Notice;
        var notice = _offer != null || _verifiedNotice != null;
        if (UpdateClient.Available != notice) {
            UpdateClient.Available = notice;
            if (_coopEntry) _coopEntry.RefreshTextFromLocalization();
            RefreshUpdateLabel();
        }
        if (_work != null) {
            if (_progressPage && _jobMode == "fetch")
                _progressPage.title.GetComponent<Text>().text = Label("updateFetching", _job.Percent);
            return;
        }
        if (_announced || !_modSettings.AutoCheckUpdates || Time.unscaledTime < _nextRetry ||
            Time.unscaledTime - _titleSince < 2f ||
            UM.menuState != GlobalEnums.MainMenuState.MAIN_MENU || UM.IsAnimatingMenus || UM.IsFadingMenu) return;
        BeginUpdate("check", false);
    }

    private void BeginUpdate(string mode, bool show = true) {
        if (!AtTitle() || _work != null) return;
        _announced = true;
        _job = new UpdateClient.Request();
        _jobMode = mode;
        void Start() {
            if (!AtTitle()) return;
            _work = _job.Start(mode, _preview, _mirror, Locale, mode == "check" || mode == "offline" ? null : _offer.Id);
            if (show) _progressPage = _campaignMenu;
        }
        if (!show) { Start(); return; }
        var installing = mode is "restart" or "apply";
        void Back() {
            if (installing) return;
            _progressPage = null;
            ReturnFromSteam();
        }
        ShowCampaignChoices(Label(installing ? "updateApplying" : "updateChecking"), new(), Back, shown: Start,
            addBack: !installing);
    }

    private void OpenUpdates(string error = null) {
        if (!AtTitle()) return;
        _connectGroup.SetActive(false);
        void Back() => ReturnFromSteam();
        if (_work != null) {
            ShowCampaignChoices(Label("updateChecking"), new(), Back, shown: () => _progressPage = _campaignMenu);
            return;
        }
        var actions = new List<(string, Action)>();
        var details = new List<string>();
        var version = UpdateClient.Version;
        var title = Label("updates");
        if (error != null) {
            details.Add(Label(error switch {
                "current" => "updateCurrent",
                "signature" or "hash" or "size" or "invalid" => "updateInvalid",
                "expired" => "updateExpired",
                "platform" => "updatePlatform",
                "network" => "updateNetwork",
                _ => "updateUnavailable"
            }));
            _offer = null;
            _staged = false;
        }
        if (_offer != null) {
            title = Label("updateNew");
            details.Add(Label("updateSize", version, _offer.Target, (_offer.Bytes / 1048576d).ToString("0.00")));
            var rest = _offer.Notes;
            while (rest.Length > 40) {
                var last = rest.LastIndexOf(' ', 40);
                if (last < 24) last = char.IsHighSurrogate(rest[39]) ? 39 : 40;
                details.Add(rest.Substring(0, last));
                rest = rest.Substring(last).TrimStart();
            }
            details.Add(rest);
            if (_staged) {
                details.Add(Label("updateReady"));
                actions.Add((Label("updateExit"), () => BeginUpdate("apply")));
                if (Steam?.Online == true && Environment.GetEnvironmentVariable("SteamAppId") == "367520")
                    actions.Add((Label("updateRestart"), () => BeginUpdate("restart")));
            } else actions.Add((Label("updateFetch"), () => BeginUpdate("fetch")));
            actions.Add((Label("updateLater"), () => { _offer = null; _verifiedNotice = null; Back(); }));
        } else {
            if (_verifiedNotice != null) details.Add(Label("updateSeen", _verifiedNotice));
            details.Add(Label("verLine", Label("productTitle"), version));
            actions.Add((Label("updateCheck"), () => BeginUpdate("check")));
            actions.Add((Label("updateOffline"), () => BeginUpdate("offline")));
        }
        ShowCampaignChoices(title, actions, Back, details, addBack: _offer == null);
    }
}
