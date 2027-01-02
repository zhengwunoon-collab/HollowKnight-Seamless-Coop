using System.Diagnostics;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Networking.Transport;

internal interface ISteamTiming {
    SteamTiming Timing { get; }
}

// One anonymous window per local lobby. The host's own loopback must never
// contribute a low RTT or a fast dequeue to remote measurements.
internal sealed class SteamTiming {
    // Remote client only. A quiet stream, a high but steady RTT, and a slow
    // local frame are not evidence that motion updates arrived in a burst.
    internal struct DeliveryCadence {
        private long _now, _last, _burst, _until;
        private int _count;
        private bool _gap;
        internal bool Uneven => _now < _until;

        internal void BeginFrame(long milliseconds) {
            if (milliseconds - _now > 45) this = default;
            _now = milliseconds;
            _count = 0;
        }

        internal void Delivered() {
            if (++_count == 1) {
                _gap = _last != 0 && _now - _last >= 55;
                _last = _now;
            } else if (_count == 3 && _gap) {
                if (_burst != 0 && _now - _burst < 1500) _until = _now + 1500;
                _burst = _now;
            }
        }
    }

    internal DeliveryCadence Delivery;
    private int _samples, _last = -1, _peak, _delta, _events, _eventPeak, _native, _dispatch;
    private int _frames, _slow, _batch, _messages, _frag;
    private int _slot = -1, _routed, _stale, _taken, _queued;
    private int _partial, _badFrame, _badPacket, _accepted, _older;
    private long _total, _frame, _frameTotal;
    private long _lastNativeUs;
    private int _nativeGap, _pumpMs, _limits, _poses, _draws, _offset;
    internal static long Now => Stopwatch.GetTimestamp();
    internal (string Route, int Ping, long QueueMs)? Link { get; set; }
    internal (long Ack, int Slow)? LastWindow { get; private set; }


    // Only the remote client's Unity pump uses this slot. Adjacent visual-only
    // samples of one player in the same drain cannot render between callbacks.
    private PlayerUpdate _position;
    private EntityUpdate _motion;
    private int _merged, _moving, _gapMs;
    private long _lastMotion;
    internal bool MergePosition(IPacketData data) {
        var last = _position;
        var prior = _motion;
        _position = null;
        _motion = null;
        if (data is EntityUpdate motion && motion.UpdateTypes.Contains(EntityUpdateType.Position)) {
            var now = _frame;
            if (_lastMotion != 0 && now != _lastMotion)
                _gapMs = System.Math.Max(_gapMs, Ms(now - _lastMotion));
            _lastMotion = now;
            _moving++;
            // Only adjacent, pure samples of one incarnation within this pump.
            // There can be no intermediate render or action in the queued callbacks.
            if (!motion.OnlyPosition) return false;
            _motion = motion;
            if (prior == null || prior.Id != motion.Id || prior.Room != motion.Room ||
                prior.Epoch != motion.Epoch || !(prior.SourceFrame < motion.SourceFrame)) return false;
            prior.Position = motion.Position;
            prior.SourceFrame = motion.SourceFrame;
            _motion = prior;
            _merged++;
            return true;
        }
        if (data is not PlayerUpdate current || current.UpdateTypes.Count != 1 ||
            !current.UpdateTypes.Contains(PlayerUpdateType.Position)) return false;
        if (last == null || last.Id != current.Id) {
            _position = current;
            return false;
        }
        last.Position = current.Position;
        last.RidingLift = current.RidingLift;
        _position = last;
        return true;
    }

    private static int Ms(long ticks) => (int)(ticks * 1000 / Stopwatch.Frequency);

    internal void Ack(int ms, bool payload) {
        lock (this) {
            if (_last >= 0) _delta += System.Math.Abs(ms - _last);
            _last = ms;
            _peak = System.Math.Max(ms, _peak);
            _samples++;
            _total += ms;
            if (!payload) return;
            _events++;
            _eventPeak = System.Math.Max(ms, _eventPeak);
        }
    }

    // The Unity pump owns routing. A lobby can have several remote peers, so
    // only label a window with a temporary slot if it carried just that stream.
    internal void Routed(int slot = -1) {
        _slot = _routed == 0 || _slot == slot ? slot : -2;
        _routed++;
    }

    internal void StaleStream() => _stale++;

    internal void Dispatch(long start, int queued = 0) {
        lock (this) {
            _dispatch = System.Math.Max(_dispatch, Ms(Now - start));
            if (queued == 0) return; // Client main-thread dispatch, not the server's receive queue.
            _taken++;
            _queued = System.Math.Max(_queued, queued);
        }
    }

    internal void NoFrame(bool partial) {
        lock (this) {
            if (partial) _partial++;
            else _badFrame++;
        }
    }

    internal void BadPacket() {
        lock (this) _badPacket++;
    }

    // A valid update resets the heartbeat even when its ACK is stale or the
    // sequence number did not advance. Count that separately from RTT samples.
    internal void Accepted(bool advanced) {
        lock (this) {
            _accepted++;
            if (!advanced) _older++;
        }
    }

    internal void Frame() {
        _position = null;
        _motion = null;
        var now = Now;
        Delivery.BeginFrame(now * 1000 / Stopwatch.Frequency);
        if (_frame != 0) {
            _frames++;
            _frameTotal += now - _frame;
            _slow = System.Math.Max(_slow, Ms(now - _frame));
        }
        _frame = now;
    }

    // Native message receipt and Unity polling use separate clocks. Keep intervals
    // in their own clock domains. These counters are all on the Unity thread.
    internal void Pumped(int received) {
        if (received == SteamFrame.BatchSize) _limits++;
        _pumpMs = System.Math.Max(_pumpMs, Ms(Now - _frame));
    }

    internal void Applied() => _poses++;

    // Count only actual draw-only enemy offsets, in thousandths of a world unit.
    internal void Drawn(float distance) {
        _draws++;
        _offset = System.Math.Max(_offset, (int) (distance * 1000 + .5f));
    }

    internal void Receive(long microseconds, int batch, bool fullSegment, long arrivalUs = 0) {
        if (arrivalUs > _lastNativeUs) {
            if (_lastNativeUs > 0)
                _nativeGap = System.Math.Max(_nativeGap, (int) ((arrivalUs - _lastNativeUs) / 1000));
            _lastNativeUs = arrivalUs;
        }
        _messages++;
        if (fullSegment) _frag++;
        _batch = System.Math.Max(batch, _batch);
        _native = System.Math.Max(_native, (int)(microseconds / 1000));
    }

    internal string Sample() {
        lock (this) {
            LastWindow = _samples == 0 ? null : (Mean(_total, _samples), _slow);
            var sample = $"app n={_samples} avg={Mean(_total, _samples)} max={_peak} " +
                $"jitter={Mean(_delta, _samples - 1)} events={_events} eventAck={_eventPeak} " +
                $"dispatch={_dispatch} native={_native} batch={_batch} rx={_messages} full={_frag} " +
                $"frames={_frames} frame={Mean(Ms(_frameTotal), _frames)} slow={_slow} " +
                $"slot={_slot} routed={_routed} stale={_stale} taken={_taken} queued={_queued} " +
                $"partial={_partial} badFrame={_badFrame} badPacket={_badPacket} ok={_accepted} older={_older} " +
                $"motion={_moving} merged={_merged} motionGap={_gapMs} " +
                $"nativeGap={_nativeGap} pump={_pumpMs} limits={_limits} poses={_poses} draws={_draws} offset={_offset}";
            _nativeGap = _pumpMs = _limits = _poses = _draws = _offset = 0;
            _moving = _merged = _gapMs = 0;
            _lastMotion = 0;
            _samples = _peak = _delta = _events = _eventPeak = _native = _dispatch = 0;
            _frames = _slow = _batch = _messages = _frag = 0;
            _slot = -1;
            _routed = _stale = _taken = _queued = _partial = _badFrame = _badPacket = _accepted = _older = 0;
            _total = _frameTotal = 0;
            _last = -1;
            return sample;
        }
    }

    private static long Mean(long total, int count) => count <= 0 ? -1 : total / count;
}
