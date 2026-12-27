using System;
using Hkmp.Networking.Client;
using Hkmp.Networking.Transport;
using UnityEngine;

namespace Hkmp.Ui;

internal partial class UiManager {
    internal SteamSession Steam { get; private set; }
    private bool _checkedSteam, _readColdInvite;
    private int _partyCount;
    private float _steamDeadline;

    private void CheckSteam() {
        if (Steam != null && (Steam.Online || Steam.Client != null || Steam.Busy)) return;
        Steam?.Dispose();
        Steam = null;
        var platform = SteamLink.TryReal();
        if (platform == null) return;
        Steam = new SteamSession(platform);
        Steam.InvitationReceived += () => {
            ShowInvitation(true);
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "Menu_Title")
                _connectInterface.Notice("steamPending");
        };
        Steam.Lost += SteamLost;

        // HKMultiplayerMOD SteamworksPlatform.TryParseConnect. Startup is still an offer.
        if (_readColdInvite) return;
        _readColdInvite = true;
        var args = Environment.GetCommandLineArgs();
        var at = Array.IndexOf(args, "+connect_lobby");
        if (at >= 0 && at + 1 < args.Length && ulong.TryParse(args[at + 1], out var lobby))
            Steam.Offer(lobby, 0);
    }

    private void SteamLost() {
        _connectInterface.Notice("steamEnded");
        if (_netClient.IsConnected) {
            ReturnToMainMenuFromGame();
            RequestClientDisconnectEvent?.Invoke();
            RequestServerStopHostEvent?.Invoke();
        } else if (Steam?.Client != null) {
            if (_netClient.ConnectionStatus == ClientConnectionStatus.Connecting) {
                _netClient.Disconnect();
                _connectInterface.OnClientDisconnect();
                RequestServerStopHostEvent?.Invoke();
            } else {
                ReturnFromSteam("steamUnavailable");
                return;
            }
        }
        _connectInterface.SteamError("steamUnavailable");
    }

    private void UpdateSteam() {
        if (!_checkedSteam) {
            _checkedSteam = true;
            CheckSteam();
        }
        if (Steam == null) return;
        try {
            if (Steam.Busy && Time.realtimeSinceStartup >= _steamDeadline) {
                var pending = !Steam.Cancelled;
                Steam.Dispose();
                Steam = null;
                if (pending) ReturnFromSteam(_reviewInvite ? "steamFailed" : "steamHostFailed");
                return;
            }
            Steam.Update();
            var count = _modSettings.SharePartySize && Steam.Client != null && _netClient.IsConnected
                ? _netClient.UpdateManager.Population?.Count ?? 0 : 0;
            if (count != _partyCount) {
                _partyCount = count;
                Steam.SetStatus(count > 0 ? Label("steamStatus", count) : null);
            }
        } catch (InvalidOperationException) when (!Steam.Online) {
            if (Steam.Client != null) SteamLost();
            Steam.Dispose();
            Steam = null;
        }
    }

    private void ReturnFromSteam(string error = null) {
        UM.UIGoToDynamicMenu(_connectMenu);
        _connectGroup.SetActive(true);
        ShowInvitation(Steam?.Invited == true);
        if (error != null) _connectInterface.SteamError(error);
    }

    private bool _reviewInvite;
    private void OpenSteam(string username, int port) {
        if (_netClient.ConnectionStatus != ClientConnectionStatus.NotConnected) return;
        CheckSteam();
        if (Steam == null || !Steam.Online) {
            _connectInterface.SteamError("steamUnavailable");
            return;
        }
        if (Steam.Busy) { _connectInterface.SteamError("steamWaiting"); return; }

        _connectGroup.SetActive(false);
        void Back() => ReturnFromSteam();
        void Pending(System.Action start) {
            ShowCampaignChoices(Label("steamWaiting"), new(), () => {
                Steam?.Close();
                Back();
            }, shown: () => {
                if (Steam?.Online != true) { ReturnFromSteam("steamUnavailable"); return; }
                _steamDeadline = Time.realtimeSinceStartup + 20f;
                start();
            });
        }
        void Host(bool friends) {
            if (!_modSettings.FullSynchronisation) { ReturnFromSteam("steamFullSync"); return; }
            if (port < 0 || port > 65535) { ReturnFromSteam("noPort"); return; }
            Pending(() => Steam.Host(friends, ok => {
                if (ok) OpenCampaignMenu(username, port);
                else ReturnFromSteam("steamHostFailed");
            }));
        }

        if (Steam.Invited && _reviewInvite) {
            var invitation = Steam.Invitation;
            ShowCampaignChoices(Label("steamQuestion"), new() {
                (Label("steamConfirm"), () => Pending(() => Steam.Confirm(invitation, ok => {
                    if (!ok) {
                        ReturnFromSteam(Steam.Failure switch {
                            LobbyJoinResult.Full => "steamFull",
                            LobbyJoinResult.NotAllowed => "steamDenied",
                            LobbyJoinResult.Gone => "steamGone",
                            _ => "steamFailed"
                        });
                        return;
                    }
                    ReturnFromSteam();
                    _connectInterface.BeginConnect();
                    RequestClientConnectEvent?.Invoke("Steam", 0, username, false);
                }))),
                (Label("steamDecline"), () => { Steam.Decline(); Back(); })
            }, Back);
            return;
        }

        var details = new System.Collections.Generic.List<string> {
            Label("steamGuide", Label("partners"), Label("steamInvite"))
        };
        if (port > 0) details.Add(Label("sessionPort", port));
        ShowCampaignChoices(Label("steam"), new() {
            (Label("steamPrivate"), () => Host(false)),
            (Label("steamFriends"), () => Host(true))
        }, Back, details);
    }
}
