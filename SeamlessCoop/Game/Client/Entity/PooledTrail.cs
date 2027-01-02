using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker.Actions;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client.Entity;

// Adapted from HKMultiplayerMOD EnemySync's timed emitter (70c7108, MIT).
// Like HKMP's FlingObjectsFromGlobalPoolTime, capture the result of each
// native Spawn. The controller has no OnEnter and its replica is disabled.
// Running a second timer on the replica would depend on its FPS and position.
internal sealed class PooledTrail {
    internal sealed class Capture {
        private readonly Dictionary<Object, Entity> _owners;

        internal Capture(Dictionary<Object, Entity> owners) => _owners = owners;

        internal void AfterSpawn(ILContext il) {
            var cursor = new ILCursor(il);
            cursor.GotoNext(MoveType.After, instruction => instruction.MatchCall(typeof(ObjectPoolExtensions), "Spawn"));
            cursor.Emit(OpCodes.Dup);
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.EmitDelegate<System.Action<GameObject, SpawnObjectFromGlobalPoolOverTime>>(Spawned);
        }

        private void Spawned(GameObject shot, SpawnObjectFromGlobalPoolOverTime action) {
            if (shot && action.Owner && _owners.TryGetValue(action.Owner, out var actor))
                actor.EmitTrail(action.gameObject.Value, shot);
        }
    }

    internal readonly GameObject Prefab;
    private uint _sequence;
    private uint _lease;
    private CombatWindow _received;

    private PooledTrail(GameObject prefab) => Prefab = prefab;

    internal static PooledTrail Bind(PlayMakerFSM controller) {
        // Both dash actions author the same local prefab. Never accept an
        // object name, resource or damage setting from the network.
        var prefab = controller.FsmStates.SelectMany(state => state.Actions)
            .OfType<SpawnObjectFromGlobalPoolOverTime>().Where(action => action.Enabled)
            .Select(action => action.gameObject.Value).FirstOrDefault(item => item && item.name == "Flame Trail");
        return prefab ? new PooledTrail(prefab) : null;
    }

    internal EntityNetworkData Emission(uint lease, Vector3 position, Vector3 angles) {
        var data = new EntityNetworkData { Type = Component.EntityComponentType.PooledTrail };
        data.Packet.Write(lease);
        data.Packet.Write(++_sequence);
        data.Packet.Write(position.x);
        data.Packet.Write(position.y);
        data.Packet.Write(position.z);
        data.Packet.Write(angles.x);
        data.Packet.Write(angles.y);
        data.Packet.Write(angles.z);
        return data.ValidPooledTrail(lease) ? data : null;
    }

    internal GameObject Receive(EntityNetworkData data, uint lease) {
        if (!Prefab || !data.ValidPooledTrail(lease)) return null;
        if (_lease != lease) {
            _lease = lease;
            _received = new CombatWindow();
        }
        var packet = data.Packet;
        packet.ReadUInt();
        if (!_received.Take(packet.ReadUInt())) return null;
        var position = new Vector3(packet.ReadFloat(), packet.ReadFloat(), packet.ReadFloat());
        var angles = new Vector3(packet.ReadFloat(), packet.ReadFloat(), packet.ReadFloat());
        // The prefab owns damage, collision lifetime, particles and recycling.
        return Prefab.Spawn(position, Quaternion.Euler(angles));
    }
}
