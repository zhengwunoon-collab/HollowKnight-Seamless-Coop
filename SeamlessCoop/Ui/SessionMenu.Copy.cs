using System;
using Hkmp.Game.Server;
using Hkmp.Game.Server.Save;
using UnityEngine.UI;
using static Hkmp.Ui.UiManager;

namespace Hkmp.Ui;

internal sealed partial class SessionMenu {
    private const int CopyPage = 14;
    private Text _copyText;
    private readonly MenuButton[] _copyButtons = new MenuButton[MaxPartnerRows];
    private MenuButton _confirmCopy;
    private ServerPlayerData[] _targets;
    private ServerPlayerData _copyRecipient;
    private CampaignCopy _copyPreview;
    private int _emptySlot;
    private bool _waiting;

    private void BuildCopy() {
        var page = NewPage(CopyPage);
        _copyText = AddText(page, string.Empty, 36);
        _copyText.GetComponent<LayoutElement>().preferredHeight = 210;
        _copyText.resizeTextForBestFit = true;
        _copyText.resizeTextMinSize = 23;
        _copyText.resizeTextMaxSize = 36;
        for (var i = 0; i < _copyButtons.Length; i++) {
            int row = i;
            _copyButtons[i] = AddButton(page, string.Empty, () => PreviewCopy(row), 34, 1320);
        }
        _confirmCopy = AddButton(page, Label("choiceConfirm"), ConfirmCopy, 36, 1250);
        AddButton(page, Label("cancel"), CloseCopy, 36);
    }

    private void ShowCopy(string message, bool confirm = false) {
        _copyText.text = message;
        _confirmCopy.gameObject.SetActive(confirm);
        for (var i = 0; i < _copyButtons.Length; i++) {
            bool active = _targets != null && i < _targets.Length;
            _copyButtons[i].gameObject.SetActive(active);
            if (active) SetButtonText(_copyButtons[i], $"{i + 1}. {_targets[i].Username}");
        }
        if (CurrentPage == CopyPage) SelectFirst();
        else ShowPage(CopyPage);
    }

    private void OpenCopy() {
        CampaignCopy.CheckExpiry();
        _copyPreview = null;
        _copyRecipient = null;
        _targets = null;
        _waiting = Host?.SendingCopy ?? CampaignCopy.Pending?.Destination > 0;
        if (_waiting) ShowCopy(Label("branchWaiting"));
        else if (Host != null) {
            _targets = Host.CopyTargets();
            ShowCopy((Host.CopyResult == null ? "" : Label(Host.CopyResult) + "\n") +
                Label(_targets.Length > 0 ? "branchPick" : "branchEmpty"));
        } else if (CampaignCopy.Pending is { Expired: false } request) {
            _copyPreview = request;
            _emptySlot = CampaignFiles.EmptySlot();
            ShowCopy(request.Summary + "\n" + (_emptySlot == 0 ? Label("branchFull") :
                Label("branchReceive", _emptySlot)), _emptySlot > 0);
        } else ShowCopy(Label(CampaignCopy.Result ?? "branchEmpty"));
    }

    private void PreviewCopy(int row) {
        if (Busy || _targets == null || row >= _targets.Length) return;
        _copyRecipient = _targets[row];
        _targets = null;
        try {
            _copyPreview = Host?.PreviewCopy(_copyRecipient);
        } catch (Exception e) when (e is not OutOfMemoryException) {
            Logging.Logger.Warn("Campaign snapshot unavailable: " + e.GetType().Name);
        }
        ShowCopy(_copyPreview == null ? Label("branchFailed") :
            _copyPreview.Summary + "\n" + Label("branchSend", _copyRecipient.Username), _copyPreview != null);
    }

    private void ConfirmCopy() {
        if (Busy || _waiting || _copyPreview == null) return;
        if (_copyRecipient != null) Host?.SendCopy(_copyRecipient, _copyPreview);
        else if (CampaignCopy.Pending == _copyPreview) _copyPreview.Accept(_emptySlot);
        _copyPreview = null;
        OpenCopy();
    }

    private void CheckCopy() {
        if (_waiting && !(Host?.SendingCopy ?? CampaignCopy.Pending is { Expired: false, Destination: > 0 }) ||
            _copyPreview != null && (_copyPreview.Expired || _copyRecipient == null && CampaignCopy.Pending != _copyPreview))
            OpenCopy();
    }

    private void CloseCopy() {
        if (Host != null) Host.CancelCopy();
        else if (_waiting || CampaignCopy.Pending == _copyPreview) CampaignCopy.Pending?.Cancel();
        _targets = null;
        _copyRecipient = null;
        _copyPreview = null;
        ShowPage(StatusPage);
    }
}
