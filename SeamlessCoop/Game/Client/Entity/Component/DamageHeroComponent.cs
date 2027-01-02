using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Util;
using UnityEngine;

namespace Hkmp.Game.Client.Entity.Component;

/// <inheritdoc />
/// This component manages the damage that an entity deals to the player.
internal class DamageHeroComponent : EntityComponent {
    /// <summary>
    /// The host-client pair of <see cref="DamageHero"/> unity components of the entity.
    /// </summary>
    private readonly HostClientPair<DamageHero> _damageHero;

    /// <summary>
    /// The last value of damage dealt for the damage hero.
    /// </summary>
    private int _lastDamageDealt;
    private readonly byte _friendship;
    private readonly int? _wakeLayer;
    private readonly HealthManagerComponent _pool;
    private readonly HostClientPair<HealthManager> _actors;
    private int _baseDamage;
    private int _maxHp;

    public DamageHeroComponent(
        NetClient netClient,
        ushort entityId,
        HostClientPair<GameObject> gameObject,
        HostClientPair<DamageHero> damageHero,
        byte friendship,
        HealthManagerComponent pool,
        int? wakeLayer
    ) : base(netClient, entityId, gameObject) {
        _damageHero = damageHero;
        _lastDamageDealt = damageHero.Host.damageDealt;
        _friendship = friendship;
        _pool = pool;
        _wakeLayer = wakeLayer;
        if (_friendship != CharmFriendship.None) {
            _actors = new HostClientPair<HealthManager> {
                Host = gameObject.Host.GetComponent<HealthManager>(),
                Client = gameObject.Client.GetComponent<HealthManager>()
            };
            _baseDamage = _lastDamageDealt;
            _maxHp = _actors.Host ? _actors.Host.hp : 0;
        }

        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
    }

    /// <summary>
    /// Callback method to check for damage hero updates.
    /// </summary>
    private void OnUpdate() {
        if (IsControlled) {
            if (_friendship != CharmFriendship.None && _damageHero.Client) ApplyContact();
            return;
        }

        if (GameObject.Host == null) {
            return;
        }

        var newDamageDealt = _damageHero.Host.damageDealt;
        // Native Friendly? runs before a returning room's residual health is applied.
        if (_friendship == CharmFriendship.Hiveblood && newDamageDealt == 0 && _actors.Host &&
            _actors.Host.hp < (_pool?.Maximum ?? 0)) {
            _damageHero.Host.damageDealt = newDamageDealt = LocalDamage(_actors.Host, 0);
        }
        if (newDamageDealt != _lastDamageDealt) {
            _lastDamageDealt = newDamageDealt;
            
            var data = new EntityNetworkData {
                Type = EntityComponentType.DamageHero
            };
            data.Packet.Write((byte) newDamageDealt);

            SendData(data);
        }
    }

    /// <inheritdoc />
    public override void InitializeHost() {
        // A pooled child can already be in Fire by the first sample. Publish
        // its native value even if it has not changed since registration.
        if (_damageHero.Host.gameObject != GameObject.Host) _lastDamageDealt = -1;
    }

    /// <inheritdoc />
    public override void Update(EntityNetworkData data, bool alreadyInSceneUpdate) {
        _lastDamageDealt = data.Packet.ReadByte();
        ApplyContact();
    }

    // EnemySync.FriendlyDamage (HKMultiplayerMOD f982e76b, MIT). Re-evaluate on a
    // health snapshot too. A wounded bee can turn hostile without a damage delta.
    private void ApplyContact() {
        var damage = _lastDamageDealt;
        if (_friendship != CharmFriendship.None) damage = LocalDamage(_actors.Client, damage);
        _damageHero.Host.damageDealt = damage;
        _damageHero.Client.damageDealt = damage;
        // The replica handles local contact. Its inactive original takes over
        // on migration, possibly long after the one-shot wake transition.
        if (damage > 0 && _wakeLayer is int layer) GameObject.Client.layer = GameObject.Host.layer = layer;
    }

    /// <inheritdoc />
    private int LocalDamage(HealthManager actor, int damage) {
        // Prefer M11's current projected maximum over a historical population peak.
        if (_pool?.Maximum > 0) _maxHp = _pool.Maximum;
        else if (actor && actor.hp > _maxHp) _maxHp = actor.hp;
        if (damage > _baseDamage) _baseDamage = damage;
        return CharmFriendship.LocalDamage(_friendship, damage, _baseDamage, actor, _maxHp);
    }

    public override void Destroy() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
    }
}
