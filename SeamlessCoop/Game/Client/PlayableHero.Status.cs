using System;
using System.Collections.Generic;
using System.Reflection;
using Hkmp.Networking.Packet.Data;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using UnityEngine;

namespace Hkmp.Game.Client;

internal sealed partial class PlayableHero {
    // Hornet in Hallownest 0.8.0, HkEnemyHitBridge.ForwardHit (MIT).
    // A replica's feedback never changes its HP, so upstream cannot start
    // poison or zap there. Keep the native tag and its timer on the attacker.
    // Only a confirmed HP decrease may install it. No peer supplies tag data.
    private FieldInfo _poison, _zap, _taker;
    private PropertyInfo _poisonTag, _zapTag;
    private MethodInfo _addTag;
    private ILHook _tickHook;
    private bool _ticking;
    private readonly Dictionary<uint, (int Poison, int Zap)> _tags = new();

    private void BindStatus(Assembly module) {
        var bridge = module.GetType("HornetInHallownest.Modules.HkEnemyHitBridge");
        var attack = _forwarded == null ? null : Nullable.GetUnderlyingType(_forwarded.FieldType);
        if (bridge == null || attack == null) return;
        var gameplay = attack.Assembly.GetType("GlobalSettings.Gameplay");
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public;
        _taker = bridge.GetField("tagTaker", fields);
        _addTag = _taker?.FieldType.GetMethod("AddDamageTagToStack", fields);
        _poison = attack.GetField("PoisonDamageTicks");
        _zap = attack.GetField("ZapDamageTicks");
        _poisonTag = gameplay?.GetProperty("PoisonPouchDamageTag");
        _zapTag = gameplay?.GetProperty("ZapDamageTag");
        var extra = bridge.GetMethod("ForwardExtraDamage", fields);
        if (_addTag == null || _poison == null || _zap == null ||
            _poisonTag == null || _zapTag == null || extra == null) return;
        try {
            // Extra damage uses the *enemy* as Source, without ForwardedHit.
            // Mark just this upstream call, never all generic hits on the enemy.
            _tickHook = new ILHook(extra, il => {
                var cursor = new ILCursor(il);
                cursor.GotoNext(i => i.MatchCallvirt<IHitResponder>("Hit"));
                cursor.Remove();
                cursor.EmitDelegate<Action<IHitResponder, HitInstance>>((target, hit) => {
                    var before = _ticking;
                    try { _ticking = true; target.Hit(hit); }
                    finally { _ticking = before; }
                });
            });
        } catch (Exception e) when (e is not OutOfMemoryException) {
            Logging.Logger.Warn("Visitor status bridge unavailable: " + e.GetType().Name);
        }
    }

    internal static bool HasStatus(uint activation) {
        var hero = Current;
        if (hero?._tickHook == null || hero._ticking || hero._forwarded.GetValue(null) is not { } hit) return false;
        var poison = (int)hero._poison.GetValue(hit);
        var zap = (int)hero._zap.GetValue(hit);
        if (poison <= 0 && zap <= 0) return false;
        // Only retain small integers. Missed or blocked hits never retain a Unity object.
        if (hero._tags.Count >= 128) return false;
        hero._tags[activation] = (poison, zap);
        return true;
    }

    internal static void SettleStatus(HealthManager enemy, uint activation) {
        var hero = Current;
        if (hero == null || !hero._tags.Remove(activation, out var ticks) ||
            !enemy || enemy.isDead || !hero.IsHornet) return;
        var component = enemy.GetComponent(hero._taker.DeclaringType);
        if (!component || hero._taker.GetValue(component) is not { } receiver) return;
        if (ticks.Poison > 0)
            hero._addTag.Invoke(receiver, new[] { hero._poisonTag.GetValue(null), ticks.Poison });
        if (ticks.Zap > 0)
            hero._addTag.Invoke(receiver, new[] { hero._zapTag.GetValue(null), ticks.Zap });
    }
}
