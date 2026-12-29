using System;
using System.Collections.Generic;

namespace Hkmp.Networking.Transport;

// One writer per connection, under its update manager's send lock. Steam owns every
// accepted frame. Only keep fragments the native send buffer has not accepted yet.
internal sealed class SteamWriter {
    private readonly ISteamPlatform _platform;
    private readonly ulong _peer;
    private Queue<(byte[] Frame, int Since)> _pending;
    private int _peak;
    private int _start;
    private int? _lastTrace;
    internal int Slot = -1;
    internal volatile bool Failed;

    internal SteamWriter(ISteamPlatform platform, ulong peer) {
        _platform = platform;
        _peer = peer;
    }

    internal void Send(byte[] frame, bool reliable) {
        if (Failed) return;
        if (_pending != null && !reliable) return;
        if (_pending == null) {
            var status = _platform.Send(_peer, frame, reliable);
            if (status != SteamSendResult.Full) {
                Failed = status == SteamSendResult.Failed;
                return;
            }
            if (!reliable) return;
            _start = Environment.TickCount;
            if (!_lastTrace.HasValue || unchecked((uint) (_start - _lastTrace.Value)) >= 3000) {
                SteamSession.Trace($"send-full slot={Slot}");
                _lastTrace = _start;
            }
            _peak = 0;
            _pending = new();
        }
        if (_pending.Count == SteamFrame.QueueLimit) {
            Fail("overflow", Environment.TickCount);
            return;
        }
        _pending.Enqueue((frame, Environment.TickCount));
        _peak = System.Math.Max(_peak, _pending.Count);
    }

    // Retry on the ordinary send tick, never spin or delay another connection.
    internal bool Drain(int timeout) {
        if (Failed) return false;
        if (_pending == null) return true;
        int now = Environment.TickCount;
        for (int i = 0; i < SteamFrame.BatchSize; i++) {
            if (Failed) return false;
            var next = _pending.Peek();
            var status = _platform.Send(_peer, next.Frame, true);
            if (status != SteamSendResult.Accepted) {
                if (status == SteamSendResult.Failed) Fail("failed", now);
                else if (timeout > 0 && unchecked((uint) (now - next.Since)) >= timeout) Fail("expired", now);
                return false;
            }
            _pending.Dequeue();
            if (_pending.Count == 0) {
                _pending = null;
                if (_lastTrace == _start || unchecked(now - _start) >= 3000) Trace("resumed", now);
                return true;
            }
        }
        return false;
    }

    private void Trace(string reason, int now) =>
        SteamSession.Trace($"send-{reason} slot={Slot} peak={_peak} waitMs={unchecked((uint) (now - _start))}");

    private void Fail(string reason, int now) {
        Failed = true;
        Trace(reason, now);
        _pending = null;
    }
}
