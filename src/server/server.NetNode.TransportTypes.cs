using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Steamworks;

public sealed partial class NetNode
{
    private sealed class ClientConnection : IDisposable
    {
        private readonly CancellationTokenSource _stopWrites = new();
        private int _closed;
        // Cache the token before publication. Late senders may still have a
        // snapshot of this object after the source itself has been disposed.
        public CancellationToken Lifetime { get; }
        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public int AssignedId { get; }
        public EndPoint? RemoteEndPoint => Client.Client?.RemoteEndPoint;
        private int _handshakeComplete;
        public bool HandshakeComplete => Volatile.Read(ref _handshakeComplete) != 0;
        // Per connection, separate from receiving HELLO. A reused id starts closed.
        public volatile bool IdentitySent;

        public ClientConnection(TcpClient client, int assignedId)
        {
            Lifetime = _stopWrites.Token;
            Client = client;
            Stream = client.GetStream();
            AssignedId = assignedId;
        }

        public bool TryCompleteHandshake() => Interlocked.Exchange(ref _handshakeComplete, 1) == 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _stopWrites.Cancel(); } catch { }
            try { Stream.Close(); } catch { }
            try { Client.Close(); } catch { }
            _stopWrites.Dispose();
            // No WaitHandle is used. As for NetNode._sendLock, disposing
            // SemaphoreSlim while writers wait can strand those writers.
        }
    }

    private sealed class SteamClientConnection : IDisposable
    {
        public CSteamID SteamId { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public int AssignedId { get; }
        private int _handshakeComplete;
        public bool HandshakeComplete => Volatile.Read(ref _handshakeComplete) != 0;
        // Per connection, separate from receiving HELLO. A reused id starts closed.
        public volatile bool IdentitySent;
        public readonly object IdentityGate = new();
        private int _healthSeeded;
        public bool TryBeginHealthSeed() => IdentitySent && HandshakeComplete && !Closing &&
            Interlocked.Exchange(ref _healthSeeded,1)==0;
        private readonly object _initialStateSync = new();
        private DateTime _lastInitialStateSentUtc = DateTime.MinValue;
        private long _lastPacketReceivedTicks;
        private int _closing;
        public bool Closing => Volatile.Read(ref _closing) != 0;
        public bool TryBeginClose() => Interlocked.CompareExchange(ref _closing, 1, 0) == 0;

        public SteamClientConnection(CSteamID steamId, int assignedId)
        {
            SteamId = steamId;
            AssignedId = assignedId;
            _lastPacketReceivedTicks = Stopwatch.GetTimestamp();
        }

        public long LastPacketReceivedTicks => Interlocked.Read(ref _lastPacketReceivedTicks);
        public void MarkPacketReceived() => Interlocked.Exchange(ref _lastPacketReceivedTicks, Stopwatch.GetTimestamp());

        public bool TryCompleteHandshake() => Interlocked.Exchange(ref _handshakeComplete, 1) == 0;

        public bool TryReserveInitialStateSend(TimeSpan minInterval, bool force = false)
        {
            var now = DateTime.UtcNow;
            lock (_initialStateSync)
            {
                if (!force &&
                    _lastInitialStateSentUtc != DateTime.MinValue &&
                    now - _lastInitialStateSentUtc < minInterval)
                {
                    return false;
                }

                _lastInitialStateSentUtc = now;
                return true;
            }
        }

        public void Dispose()
        {
            try { SendLock.Dispose(); } catch { }
        }
    }
}
