using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace Hkmp.Game.Client.Entity.Component; 

/// <inheritdoc />
/// This component manages the <see cref="Collider2D"/> unity component of an entity.
internal class ColliderComponent : EntityComponent {
    /// <summary>
    /// Host-client pair for the box collider of the entity.
    /// </summary>
    private readonly HostClientPair<Collider2D> _collider;
    private readonly CircleCollider2D _hostCircle;
    private readonly CircleCollider2D _replicaCircle;

    private readonly bool _child;
    private readonly Rigidbody2D _body;
    private (RigidbodyType2D Type, bool Simulated, bool Trigger)? _motion;
    private bool? _lastEnabled;
    internal SpawnJarComponent Jar { get; set; }

    public ColliderComponent(
        NetClient netClient, 
        ushort entityId, 
        HostClientPair<GameObject> gameObject,
        HostClientPair<Collider2D> collider,
        bool child,
        Rigidbody2D body
    ) : base(netClient, entityId, gameObject) {
        _child = child;
        _body = body;
        _collider = collider;
        if (entityId >= OrdinarySpawnCatalog.Authored && !child && collider.Host is BoxCollider2D &&
            gameObject.Host.TryGetComponent<CircleCollider2D>(out var circle) &&
            SharedContact(gameObject.Host.GetComponents<PlayMakerFSM>().SelectMany(fsm => fsm.FsmStates)
                .Select(state => state.Actions))) {
            _hostCircle = circle;
            _replicaCircle = gameObject.Client.GetComponent<CircleCollider2D>();
        }

        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdateCollider;
    }

    // Spawn Wait and Activate on ambush flyers switch both owner shapes together.
    // A late arrival gets the box snapshot without the original SetCircleCollider cue.
    // Only reuse it for pairs whose native actions prove both directions match.
    internal static bool SharedContact(IEnumerable<FsmStateAction[]> states) {
        var shows = false;
        var hides = false;
        foreach (var actions in states) {
            bool? box = null, circle = null;
            foreach (var action in actions) {
                if (!action.Enabled) continue;
                if (action is SetCollider b && b.gameObject.OwnerOption == OwnerDefaultOption.UseOwner) {
                    if (b.active.UseVariable || box.HasValue) return false;
                    box = b.active.Value;
                } else if (action is SetCircleCollider c && c.gameObject.OwnerOption == OwnerDefaultOption.UseOwner) {
                    if (c.active.UseVariable || circle.HasValue) return false;
                    circle = c.active.Value;
                }
            }
            if (box != circle) return false;
            shows |= box == true;
            hides |= box == false;
        }
        return shows && hides;
    }

    /// <summary>
    /// Callback for checking the collider each update.
    /// </summary>
    private void OnUpdateCollider() {
        if (IsControlled) {
            return;
        }

        if (_collider.Host == null) {
            return;
        }

        var newEnabled = _child ? _collider.Host.gameObject.activeSelf : _collider.Host.enabled;
        var motion = _body ? (_body.bodyType, _body.simulated, _collider.Host.isTrigger) : default;
        if (_lastEnabled == newEnabled && (!_body || _motion == motion)) return;
        _lastEnabled = newEnabled;

        var data = new EntityNetworkData { Type = EntityComponentType.Collider };
        data.Packet.Write(newEnabled);
        if (_body) {
            // Keep v25's enabled byte first. Older peers ignore the length-delimited tail.
            _motion = motion;
            data.Packet.Write((byte) motion.bodyType);
            data.Packet.Write(motion.simulated);
            data.Packet.Write(motion.isTrigger);
        }
        SendData(data);
    }

    // Adapted from HKMultiplayerMOD EnemySync (f982e76b, MIT). Only the
    // simulation body resumes physics. The visible replica remains interpolated.
    internal bool HasMotion => _body && _collider.Host && _motion.HasValue;

    internal void RestoreBody() {
        if (!HasMotion) return;
        var motion = _motion.Value;
        _body.bodyType = motion.Type;
        _body.simulated = motion.Simulated;
        _collider.Host.isTrigger = motion.Trigger;
        if (motion is { Type: RigidbodyType2D.Dynamic, Simulated: true } && _body.gameObject.activeInHierarchy)
            _body.WakeUp();
    }

    /// <inheritdoc />
    public override void InitializeHost() {
    }

    /// <inheritdoc />
    public override void Update(EntityNetworkData data, bool alreadyInSceneUpdate) {
        if (!IsControlled || data.Packet.Remaining is not (1 or 4)) return;

        var enabled = data.Packet.ReadBool();
        if (_body && data.Packet.Remaining == 3) {
            var kind = data.Packet.ReadByte();
            if (kind > (byte) RigidbodyType2D.Static) return;
            _motion = ((RigidbodyType2D) kind, data.Packet.ReadBool(), data.Packet.ReadBool());
        } else {
            _motion = null;
        }
        if (_child) {
            _collider.Host.gameObject.SetActive(enabled);
            _collider.Client.gameObject.SetActive(enabled);
            return;
        }
        if (_collider.Host != null) {
            _collider.Host.enabled = enabled;
        }

        if (_hostCircle) _hostCircle.enabled = enabled;
        if (_replicaCircle) _replicaCircle.enabled = enabled;

        if (_collider.Client != null) {
            _collider.Client.enabled = enabled;
            Jar?.PresentFall(enabled, alreadyInSceneUpdate);
        }
    }

    /// <inheritdoc />
    public override void Destroy() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdateCollider;
    }
}
