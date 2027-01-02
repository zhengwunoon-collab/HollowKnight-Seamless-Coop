using Hkmp.Api.Client;
using UnityEngine;

namespace Hkmp.Game.Client;

/// <inheritdoc />
internal class ClientPlayerData : IClientPlayer {
    /// <inheritdoc />
    public ushort Id { get; }

    /// <inheritdoc />
    public string Username { get; }

    /// <inheritdoc />
    public bool IsInLocalScene { get; set; }

    internal uint RoomVisit { get; set; }
    internal uint VictoryVisit;
    internal bool IsDead { get; set; }
    internal uint LastNailActivation { get; set; }
    internal uint LastGreatSlashActivation { get; set; }
    internal GameObject GreatSlashEffect { get; set; }
    internal uint LastCycloneActivation { get; set; }
    internal uint LastTrailActivation { get; set; }

    /// <inheritdoc />
    public GameObject PlayerContainer { get; set; }

    /// <inheritdoc />
    public GameObject PlayerObject { get; set; }

    private enum Presentation { Knight, Native, Substitute }
    private Presentation _appearance;
    internal bool VisitorVisible => _appearance == Presentation.Native;
    internal VisitorEffect[] VisitorVisuals;
    private float _nameHeight;

    // Only change the displayed label. Keep the authenticated name, team and hitbox intact.
    internal void PresentVisitor(bool active, bool available = false) {
        var next = !active ? Presentation.Knight : available ? Presentation.Native : Presentation.Substitute;
        if (next == _appearance) return;
        if (VisitorVisuals != null)
            foreach (var effect in VisitorVisuals)
                if (effect) effect.gameObject.SetActive(false);
        var name = PlayerContainer ? PlayerContainer.transform.Find(PlayerManager.UsernameObjectName) : null;
        if (name && name.TryGetComponent<TextMesh>(out var text)) {
            if (_appearance == Presentation.Knight) _nameHeight = name.localPosition.y;
            var p = name.localPosition;
            name.localPosition = new Vector3(p.x, available ? 2.5f : _nameHeight, p.z);
            text.text = next == Presentation.Substitute ? Ui.UiManager.Label("guestHornet", Username) : Username;
        }
        _appearance = next;
    }

    // Death hides the remote body but retains its container for revival.
    // Camera wake-up does not require an initialized collision body.
    internal bool AliveInScene => IsInLocalScene && !IsDead;
    internal Collider2D LiveBody => AliveInScene && PlayerObject && PlayerObject.activeInHierarchy &&
        PlayerObject.TryGetComponent(out Collider2D body) && body.enabled ? body : null;

    /// <inheritdoc />
    public Team Team { get; set; }

    /// <inheritdoc />
    public byte SkinId { get; set; }

    public ClientPlayerData(
        ushort id,
        string username
    ) {
        Id = id;
        Username = username;
    }
}
