// Reuse the existing SessionMenu pages, controls and bench confirmation
// adapted from HKMultiplayerMOD (MIT, Yesid Robayo, 999e9563).
using System.Linq;
using Hkmp.Game.Client.Save;
using Hkmp.Networking.Packet.Data;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static Hkmp.Ui.UiManager;

namespace Hkmp.Ui;

internal sealed partial class SessionMenu {
    private const int SourcesPage = 11, SelectionPage = 12, GainsPage = 13;
    private static readonly (MatchCategory Category, string Label)[] Categories = {
        (MatchCategory.Nail, "matchNail"), (MatchCategory.Movement, "matchMovement"),
        (MatchCategory.Spells, "matchSpells"), (MatchCategory.Health, "matchHealth"),
        (MatchCategory.Charms, "matchCharms"), (MatchCategory.Notches, "matchNotches"),
        (MatchCategory.Basic, "matchBasic"), (MatchCategory.Dream, "matchDream"),
        (MatchCategory.Maps, "matchMaps"), (MatchCategory.Tram, "matchTram"),
        (MatchCategory.Kingsoul, "matchKingsoul")
    };
    private readonly MenuButton[] _sources = new MenuButton[MaxPartnerRows];
    private readonly MenuButton[] _toggles = new MenuButton[Categories.Length];
    private MatchSource _source;
    private int _sourceRow;
    private MatchCategory _categories;
    private Text _sourceHint, _selectionHeader, _selectionHint, _gainsHeader, _gains, _scope;
    private MenuButton _preview, _edit, _apply, _approveRoyal, _leaveGains;
    private GameObject _paging;
    private Text _pageCount;
    private const int LinesPerPage = 7;
    private int _gainPage;
    private bool _submitted, _royalReview;

    private void BuildPeerMatchPages() {
        Text Caption(GameObject page, int size, int height) {
            var text = AddText(page, string.Empty, size);
            text.GetComponent<LayoutElement>().preferredHeight = height;
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = 24;
            text.resizeTextMaxSize = size;
            return text;
        }
        var list = NewPage(SourcesPage);
        _sourceHint = Caption(list, 32, 102);
        for (var i = 0; i < _sources.Length; i++) {
            var row = i;
            _sources[i] = AddButton(list, string.Empty, () => SelectSource(row), 38, 1360);
        }
        var tools = AddRow(list, "Roster", 84);
        AddButton(tools, Label("matchRefresh"), ChooseSource, 34, 620);
        AddButton(tools, Label("cancel"), CancelMatch, 34, 530);

        var selection = NewPage(SelectionPage);
        _selectionHeader = Caption(selection, 38, 64);
        for (var i = 0; i < Categories.Length; i += 2) {
            var pair = AddRow(selection, "Categories", 66, 45);
            for (var j = i; j < i + 2 && j < Categories.Length; j++) {
                var index = j;
                _toggles[index] = AddButton(pair, string.Empty, () => SelectCategories(
                    _categories ^ Categories[index].Category), 34, i + 1 == Categories.Length ? 1360 : 704);
            }
        }
        var presets = AddRow(selection, "Presets", 76);
        AddButton(presets, Label("matchDefault"), () => SelectCategories(MatchCategory.Default), 32, 500);
        AddButton(presets, Label("matchAll"), () => SelectCategories(
            Networking.Packet.Data.MatchLevel.Available(_actions.Match.SupportsKingsoul)), 32, 435);
        AddButton(presets, Label("matchClear"), () => SelectCategories(MatchCategory.None), 32, 435);
        _selectionHint = Caption(selection, 28, 64);
        var choices = AddRow(selection, "Selection", 84);
        AddButton(choices, Label("matchChange"), ChooseSource, 34, 595);
        _preview = AddButton(choices, Label("matchReview"), PreviewPeer, 34, 595);

        var gains = NewPage(GainsPage);
        _gainsHeader = Caption(gains, 38, 78);
        _gains = Caption(gains, 34, 330);
        _paging = AddRow(gains, "Pages", 74);
        AddButton(_paging, Label("matchPrev"), () => PageThrough(-1), 32, 455);
        _pageCount = Caption(_paging, 32, 74);
        _pageCount.GetComponent<LayoutElement>().preferredWidth = 200;
        AddButton(_paging, Label("matchNext"), () => PageThrough(1), 32, 455);
        _scope = Caption(gains, 28, 90);
        var actions = AddRow(gains, "Confirmation", 84);
        _leaveGains = AddButton(actions, Label("cancel"), CancelMatch, 32, 390);
        _edit = AddButton(actions, Label("matchEdit"), EditSelection, 32, 470);
        _apply = AddButton(actions, Label("matchConfirm"), () => ConfirmPeer(false), 32, 555);
        // A second click at the old button position must never accept the warning.
        _approveRoyal = AddButton(gains, Label("matchAcceptRoyal"), () => ConfirmPeer(true), 34, 1280);
    }

    private void ChooseSource() {
        if (Busy || _actions?.Match is not { SupportsPeers: true, Committing: false } match) return;
        _source = null;
        _categories = MatchCategory.Default;
        match.Cancel();
        match.FetchSources();
        if (CurrentPage == SourcesPage) RefreshPeerMatch(match);
        else ShowPage(SourcesPage);
    }

    // Display the row number within this roster, never the session key or
    // account identity. Keep the selected object even if another name matches.
    private static string SourceLabel(MatchSource source, int row) =>
        Label("matchSource", row + 1, Label(source.Host ? "partyHost" : "partyGuest"), source.Name);

    private static bool Present(MatchSource source) =>
        source != null && _actions.Members.Any(m => m.Id == source.Id && m.Username == source.Name);

    private void SelectSource(int row) {
        if (Busy || _actions?.Match is not { Allowed: true } match ||
            row >= match.Sources.Length || !Present(match.Sources[row])) return;
        _sourceRow = row;
        _source = match.Sources[row];
        ShowPage(SelectionPage);
    }

    private void SelectCategories(MatchCategory categories) {
        if (Busy || _actions?.Match is not { } match) return;
        _categories = categories;
        RefreshPeerMatch(match);
    }

    private void PreviewPeer() {
        if (Busy || _actions?.Match is not { Allowed: true, Committing: false } match ||
            _categories == MatchCategory.None || !Present(_source)) return;
        _gainPage = 0;
        _submitted = _royalReview = false;
        _approveRoyal.interactable = false;
        _apply.interactable = false;
        match.RequestPeer(_source, _categories);
        ShowPage(GainsPage);
    }

    private void EditSelection() {
        if (Busy || _actions?.Match is not { } match) return;
        if (match.Committing || !match.Allowed) {
            CancelMatch();
            return;
        }
        match.Cancel();
        if (!Present(_source)) ChooseSource();
        else ShowPage(SelectionPage);
    }

    private void PageThrough(int step) {
        if (Busy || _actions?.Match is not { } match) return;
        _apply.interactable = false;
        _gainPage += step;
        RefreshPeerMatch(match);
    }

    // Reuse the invitation's neutral-input rule. A held page turn or a
    // queued submission during the native fade cannot accept the preview.
    private void ArmConfirmation() {
        var button = _royalReview ? _approveRoyal : _apply;
        if (Busy || button.interactable || !button.gameObject.activeInHierarchy) return;
        var input = global::GameManager.instance.inputHandler.inputActions;
        if (!input.menuSubmit.IsPressed && !input.jump.IsPressed && !Input.GetMouseButton(0))
            button.interactable = true;
    }

    private void ConfirmPeer(bool royal) {
        var button = royal ? _approveRoyal : _apply;
        if (Busy || royal != _royalReview || !button.isActiveAndEnabled || !button.IsInteractable() ||
            _actions?.Match is not { WaitingConfirm: true } match || !Present(_source)) return;
        if (royal) match.ConfirmKingsoul();
        else if (match.NeedsRoyalConsent) _royalReview = true;
        else match.Confirm();
        _submitted = match.Committing;
        if (_submitted) RefreshTitle();
        RefreshPeerMatch(match);
        SelectFirst();
    }

    private void RefreshPeerMatch(MatchHostLevel match) {
        if (CurrentPage == SourcesPage) {
            var roster = match.Sources;
            _sourceHint.text = !match.Allowed ? Label("matchOff") : roster.Length != 0
                ? Label("matchPickHint") : match.Status;
            for (var i = 0; i < _sources.Length; i++) {
                var button = _sources[i];
                button.gameObject.SetActive(i < roster.Length);
                if (i >= roster.Length) continue;
                button.interactable = match.Allowed && Present(roster[i]);
                SetButtonText(button, button.interactable ? SourceLabel(roster[i], i) : Label("peerLeft"));
            }
        } else if (_source != null) {
            var problem = !match.Allowed ? Label("matchOff") : !Present(_source) ? Label("matchSourceLeft") : null;
            if (CurrentPage == SelectionPage) {
                _selectionHeader.text = Label("matchFrom", SourceLabel(_source, _sourceRow));
                for (var i = 0; i < _toggles.Length; i++) {
                    var (category, key) = Categories[i];
                    if (category == MatchCategory.Kingsoul) {
                        _toggles[i].interactable = match.SupportsKingsoul;
                        if (!match.SupportsKingsoul) {
                            SetButtonText(_toggles[i], Label("matchRoyalUnavailable"));
                            continue;
                        }
                    }
                    var state = Label((_categories & category) != 0 ? "settingOn" : "settingOff");
                    SetButtonText(_toggles[i], Label(key, state));
                }
                _selectionHint.text = problem ?? Label(_categories == MatchCategory.None ? "matchEmpty" :
                    (_categories & MatchCategory.Dream) != 0 ? "matchDreamHint" :
                    (_categories & MatchCategory.Charms) != 0 ? "matchPersonalHint" : "matchBasicHint");
                _preview.interactable = problem == null && _categories != MatchCategory.None;
            } else {
                _gainsHeader.text = Label("matchFrom", SourceLabel(_source, _sourceRow));
                if (match.WaitingConfirm && problem != null) match.Cancel();
                var review = _royalReview && match.NeedsRoyalConsent;
                var lines = (review ? match.RoyalDifference + "\n\n" + Label("matchRoyalWarning") :
                    _submitted ? match.Status : problem ?? match.Status).Split('\n');
                var pages = (lines.Length + LinesPerPage - 1) / LinesPerPage;
                _gainPage = Mathf.Clamp(_gainPage, 0, pages - 1);
                _pageCount.text = Label("matchPages", _gainPage + 1, pages);
                _paging.SetActive(pages > 1);
                _gains.text = string.Join("\n", lines.Skip(_gainPage * LinesPerPage).Take(LinesPerPage));
                _scope.text = match.WaitingConfirm ? Label("matchScope") : string.Empty;
                // Once submitted, closing this page cannot revoke the transaction.
                SetButtonText(_leaveGains, Label(_submitted ? "back" : "cancel"));
                _edit.gameObject.SetActive(!match.Committing && match.Allowed);
                SetButtonText(_apply, Label(match.NeedsRoyalConsent ? "matchContinue" : "matchConfirm"));
                _apply.gameObject.SetActive(!review && match.WaitingConfirm && _gainPage == pages - 1);
                _approveRoyal.gameObject.SetActive(review);
            }
        }
        var focus = EventSystem.current?.currentSelectedGameObject;
        if (!Busy && gameObject.activeInHierarchy && (!focus || !focus.activeInHierarchy ||
            focus.TryGetComponent<Selectable>(out var selected) && !selected.IsInteractable())) SelectFirst();
    }
}
