using System.Linq;
using GlobalEnums;
using Modding;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Hkmp.Ui;

internal partial class UiManager {
    // The same fields and argument order as GameManager.GetSaveStatsForSlot.
    // Read the owner's existing JSON directly, without touching a native slot.
    private static SaveStats SlotStats(JObject pd) => new(
        pd.Value<int>("maxHealthBase"), pd.Value<int>("geo"), pd["mapZone"].ToObject<MapZone>(),
        pd.Value<float>("playTime"), pd.Value<int>("MPReserveMax"), pd.Value<int>("permadeathMode"),
        pd.Value<bool>("bossRushMode"), pd.Value<float>("completionPercentage"),
        pd.Value<bool>("unlockedCompletionRate"));

    private static void DrawSaveCard(MenuButton button, int number, (string label, JObject player) card) {
        var template = UM.saveProfileScreen.GetComponentsInChildren<SaveSlotButton>(true)
            .First(slot => (int) slot.saveSlot == number - 1);
        // Keep the clone inactive through presentation and removal of ALL native
        // submission paths. Only the existing cooperative menu handles input.
        button.gameObject.SetActive(false);
        var slot = Object.Instantiate(template, button.transform, false);
        var rect = (RectTransform) slot.transform;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f);
        rect.anchoredPosition = Vector2.zero;
        slot.gameObject.SetActive(true);
        var label = button.transform.Find("Label").GetComponent<Text>();
        label.GetComponent<ContentSizeFitter>().enabled = false;
        label.text = string.Empty;
        label.rectTransform.anchorMin = label.rectTransform.anchorMax = new Vector2(.5f, .5f);
        label.rectTransform.sizeDelta = rect.sizeDelta;
        SaveStats stats = null;
        if (card.player != null) {
            try {
                if (card.player["mapZone"] != null && card.player["maxHealthBase"] != null &&
                    card.player["geo"] != null && card.player["playTime"] != null) {
                    stats = SlotStats(card.player);
                    var source = card.label == "slotBackup" ? "backup" : "owner";
                    var time = card.player.Value<float>("playTime") > 0 ? "timed" : "zero";
                    Game.Server.Save.CampaignFiles.TraceSave($"card-{source}-{time}");
                }
            } catch (System.Exception e) when (e is Newtonsoft.Json.JsonException or System.FormatException
                or System.InvalidCastException or System.OverflowException or System.ArgumentException) {
                // Keep recovery reachable when one slot contains malformed display fields.
                Logging.Logger.Warn($"Slot {number}: {e.GetType().Name} while reading save stats");
            }
            if (stats == null) card.label = "slotCorrupt";
        }
        var hasPlayer = stats != null;
        if (hasPlayer) {
            ReflectionHelper.SetField(slot, "gm", GM);
            ReflectionHelper.CallMethod(slot, "PresentSaveSlot", stats);
        }

        slot.myCanvasGroup.alpha = 1;
        slot.slotNumberText.alpha = 1;
        slot.activeSaveSlot.gameObject.SetActive(hasPlayer);
        slot.newGameText.gameObject.SetActive(!hasPlayer);
        slot.activeSaveSlot.alpha = slot.newGameText.alpha = 0;
        slot.backgroundCg.alpha = hasPlayer ? 1 : 0;
        slot.loadingText.alpha = slot.saveCorruptedText.alpha = slot.defeatedText.alpha = 0;
        slot.defeatedBackground.alpha = slot.brokenSteelOrb.alpha = 0;
        if (!hasPlayer) {
            var text = slot.newGameText.GetComponentInChildren<Text>(true);
            if (text.TryGetComponent<AutoLocalizeTextUI>(out var loc)) Object.DestroyImmediate(loc);
            text.text = Label(card.label);
        } else if (card.label == "slotBackup") {
            slot.locationText.text = Label("slotBackup", slot.locationText.text);
        }

        foreach (var graphic in slot.GetComponentsInChildren<Graphic>(true)) graphic.raycastTarget = false;
        foreach (var trigger in slot.GetComponentsInChildren<EventTrigger>(true)) Object.DestroyImmediate(trigger);
        var anim = button.gameObject.AddComponent<SlotHighlight>();
        anim.Highlight = slot.highlight;
        anim.Summary = hasPlayer ? slot.activeSaveSlot : slot.newGameText;
        anim.Fleur = slot.topFleur;
        foreach (var cursor in label.GetComponentsInChildren<Animator>(true))
            cursor.gameObject.SetActive(false);
        if (slot.leftCursor && slot.rightCursor) {
            button.leftCursor = slot.leftCursor;
            button.rightCursor = slot.rightCursor;
        }
        foreach (var native in slot.GetComponentsInChildren<Selectable>(true)) Object.DestroyImmediate(native);
        button.gameObject.SetActive(true);
    }
}

// Use the same highlight triggers as SaveSlotButton.OnSelect / ValidateDeselect.
internal sealed class SlotHighlight : MonoBehaviour, ISelectHandler, IDeselectHandler {
    internal Animator Highlight;
    internal Animator Fleur;
    internal CanvasGroup Summary;

    private System.Collections.IEnumerator Start() {
        // The native ZeroAlphaOnStart runs before the slot fade.
        yield return null;
        Fleur.ResetTrigger("hide");
        Fleur.SetTrigger("show");
        yield return UIManager.instance.FadeInCanvasGroup(Summary);
    }

    public void OnSelect(BaseEventData _) => Animate(true);
    public void OnDeselect(BaseEventData _) => Animate(false);

    private void Animate(bool selected) {
        Highlight.ResetTrigger(selected ? "hide" : "show");
        Highlight.SetTrigger(selected ? "show" : "hide");
    }
}
