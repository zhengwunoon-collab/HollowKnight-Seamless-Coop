using System;
using GlobalEnums;
using Logger = Hkmp.Logging.Logger;
using Hkmp.Util;
using UnityEngine;

namespace Hkmp.Game.Client;

// HKMultiplayerMOD 999e9563 MultiplayerRunner.UpdateReconnect/CancelReconnect (MIT).
// Keep only the current direct guest login in memory. Never replay an invitation.
internal partial class ClientManager {
    private const int MaxReconnectAttempts = 12;
    private const float ReconnectDelay = 5f;
    private Action _retryJoin;
    private bool _retrying;
    private int _attempt;
    private float _retryAt;

    private void BeginReconnect(Action retry) {
        _retryJoin = retry;
        _attempt = 0;
        _retrying = true;
        _retryAt = 0;
        MonoBehaviourUtil.Instance.OnUpdateEvent += UpdateReconnect;
    }

    private void UpdateReconnect() {
        if (!_retrying) return;
        var ready = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "Menu_Title" &&
            !Hkmp.Game.Server.Save.CampaignFiles.Active;
        if (_retryAt == 0) {
            var menu = UIManager.instance;
            // ShowMainMenuHome sets MAIN_MENU before the title is interactive.
            if (!ready || !menu || menu.menuState != MainMenuState.MAIN_MENU || menu.IsAnimatingMenus ||
                menu.IsFadingMenu || !menu.mainMenuScreen || !menu.mainMenuScreen.interactable) return;
            var retry = _retryJoin;
            _retryAt = Time.realtimeSinceStartup + ReconnectDelay;
            _uiManager.ShowReconnect(CancelReconnect, () => _retrying && _retryJoin == retry);
            return;
        }
        if (!ready) {
            CancelReconnect();
            return;
        }
        if (Time.realtimeSinceStartup < _retryAt) return;
        _retryAt = float.PositiveInfinity;
        Logger.Info($"Reconnecting ({++_attempt}/{MaxReconnectAttempts})");
        _netClient.UpdateManager.TraceSession("retry-start");
        _uiManager.ReconnectAttempt(_attempt, MaxReconnectAttempts);
        _retryJoin();
    }

    private void CancelReconnect() {
        if (!_retrying) return;
        if (_netClient.ConnectionStatus == Hkmp.Networking.Client.ClientConnectionStatus.Connecting)
            _netClient.Disconnect();
        _retryJoin = null;
        EndReconnect();
        _netClient.UpdateManager.TraceSession("retry-cancelled");
        Logger.Info("Reconnect cancelled");
    }

    private void EndReconnect() {
        if (!_retrying) return;
        _retrying = false;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= UpdateReconnect;
        if (_retryAt != 0 && !_netClient.IsConnected) _uiManager.CloseReconnect();
    }
}
