using Hkmp.Game.Settings;
using Hkmp.Networking.Client;
using Hkmp.Ui.Component;
using Hkmp.Ui.Resources;
using Hkmp.Util;
using UnityEngine;

namespace Hkmp.Ui;

/// <summary>
/// Class for creating and managing the ping interface.
/// </summary>
internal class PingInterface {
    /// <summary>
    /// The margin between the image and text, and the borders of the screen.
    /// </summary>
    private const float ScreenBorderMargin = 20f;

    /// <summary>
    /// The margin between the icon and the text.
    /// </summary>
    private const float IconTextMargin = 25f;

    /// <summary>
    /// The maximum width of the text component.
    /// </summary>
    private const float TextWidth = 50f;

    /// <summary>
    /// The maximum height of the text component.
    /// </summary>
    private const float TextHeight = 25f;

    /// <summary>
    /// The size (width and height) of the icon displayed in front of the text.
    /// </summary>
    private const float IconSize = 20f;

    public PingInterface(
        ComponentGroup pingComponentGroup,
        ModSettings modSettings,
        NetClient netClient
    ) {
        // Since we are initially not connected, we disable the object by default
        pingComponentGroup.SetActive(false);

        new ImageComponent(
            pingComponentGroup,
            new Vector2(
                ScreenBorderMargin, 1080f - ScreenBorderMargin),
            new Vector2(IconSize, IconSize),
            TextureManager.NetworkIcon
        );

        var pingTextComponent = new TextComponent(
            pingComponentGroup,
            new Vector2(
                ScreenBorderMargin + IconSize + IconTextMargin, 1080f - ScreenBorderMargin),
            new Vector2(TextWidth, TextHeight),
            "",
            UiManager.NormalFontSize,
            alignment: TextAnchor.MiddleLeft
        );

        // Register on update so we can set the text to the latest average RTT
        // HKMultiplayerMOD 999e9563 ConnectionHud (MIT), report state changes only.
        var visible = false;
        var shown = -1;
        var warning = 0;
        var pending = 0;
        var since = 0f;
        MonoBehaviourUtil.Instance.OnUpdateEvent += () => {
            var display = netClient.IsConnected && modSettings.DisplayPing;
            if (visible != display) {
                visible = display;
                pingComponentGroup.SetActive(display);
            }
            if (!netClient.IsConnected) {
                warning = 0;
                pending = 0;
                return;
            }

            var gap = netClient.UpdateManager.SilenceMs;
            var ping = netClient.UpdateManager.AverageRtt;
            var next = gap >= 5000 ? 2 : gap >= 1500 || ping >= (warning == 0 ? 250 : 200) ? 1 : 0;
            // Short RTT crossings must not fill the chat. Silence still warns immediately.
            if (pending != next) {
                pending = next;
                since = Time.realtimeSinceStartup;
            }
            if (next != warning && (next > warning && gap >= 1500 ||
                    Time.realtimeSinceStartup - since >= (next == 0 ? 3f : 1f))) {
                netClient.UpdateManager.TracePlay(next == 2 ? "link-stalled" : next == 1 ? "link-weak" : "link-back");
                if (netClient.UpdateManager.Timing != null)
                    Networking.Transport.SteamSession.Trace($"health={next} ack={ping} gap={gap}");
                else Logging.Logger.Info(next == 0 ? "[Support] recovered" : "[Support] unstable");
                warning = next;
                UiManager.InternalChatBox.AddMessage(UiManager.Label(
                    next == 2 ? "netLost" : next == 1 ? "netUnstable" : "netRecovered"));
            }
            if (pingComponentGroup.IsActive() && ping != shown) {
                shown = ping;
                pingTextComponent.SetText(ping.ToString());
            }
        };
    }
}
