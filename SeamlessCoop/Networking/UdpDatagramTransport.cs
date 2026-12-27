using System;
using System.Collections.Generic;
using System.Threading;
using Org.BouncyCastle.Tls;

namespace Hkmp.Networking;

/// <summary>
/// Abstract base class of the client and server datagram transports for DTLS over UDP.
/// </summary>
internal abstract class UdpDatagramTransport : DatagramTransport {

    private readonly Queue<ArraySegment<byte>> _received = new();
    private bool _closed;
    private bool _handshakeCancelled;

    public void Enqueue(byte[] buffer, int length) {
        lock (_received) {
            if (_closed) return;
            _received.Enqueue(new ArraySegment<byte>(buffer, 0, length));
            Monitor.Pulse(_received);
        }
    }

    public int Receive(byte[] buf, int off, int len, int waitMillis) {
        lock (_received) {
            if (!_closed && _received.Count == 0) Monitor.Wait(_received, waitMillis);
            // DTLS retries -1 as a timeout. Only a cancelled, still pending handshake
            // needs a terminal result. Established connections retain normal Close.
            if (_handshakeCancelled) throw new TlsFatalAlert(AlertDescription.user_canceled);
            if (_closed || _received.Count == 0) return -1;

            var data = _received.Dequeue();
            var copied = System.Math.Min(len, data.Count);
            Array.Copy(data.Array, data.Offset, buf, off, copied);
            if (copied < data.Count) {
                // Preserve HKMP's handling of a short caller buffer.
                _received.Enqueue(new ArraySegment<byte>(data.Array, data.Offset + copied, data.Count - copied));
            }
            return copied;
        }
    }

    /// <summary>
    /// The maximum number of bytes to receive in a single call to <see cref="Receive"/>.
    /// </summary>
    /// <returns>The maximum number of bytes that can be received.</returns>
    public abstract int GetReceiveLimit();

    /// <summary>
    /// The maximum number of bytes to send in a single call to <see cref="Send"/>.
    /// </summary>
    /// <returns>The maximum number of bytes that can be sent.</returns>
    public abstract int GetSendLimit();

    /// <summary>
    /// This method is called whenever the corresponding DtlsTransport's Send is called.
    /// </summary>
    /// <param name="buf">Byte array containing the bytes to send.</param>
    /// <param name="off">The offset in the buffer at which to start sending bytes.</param>
    /// <param name="len">The number of bytes to send.</param>
    public abstract void Send(byte[] buf, int off, int len);

    // Readers and the socket producer can still be running when DTLS closes the transport.
    public void Close() => Close(false);

    internal void CancelHandshake() => Close(true);

    private void Close(bool cancelHandshake) {
        lock (_received) {
            _handshakeCancelled |= cancelHandshake;
            _closed = true;
            _received.Clear();
            Monitor.PulseAll(_received);
        }
    }

    public void Dispose() => Close();
}
