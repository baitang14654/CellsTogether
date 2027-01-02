using System.Net.Sockets;
using DeadCellsMultiplayerMod;
using Steamworks;
using DeadCellsMultiplayerMod.Network;

public sealed partial class NetNode
{
    private void CloseClientConnection()
    {
        try { _stream?.Close(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null;
        _client = null;
    }

    private static bool IsRealtimeSteamLine(string line) => DeliveryPolicy.IsRealtimeSteamLine(line);
    private static bool IsDroppableTcpRealtimeLine(string line) => DeliveryPolicy.IsDroppableTcpRealtimeLine(line);
    private static EP2PSend ResolveSteamSendType(string line) => DeliveryPolicy.SteamUnreliable(line)
        ? EP2PSend.k_EP2PSendUnreliable : EP2PSend.k_EP2PSendReliable;

    private int GetSteamOutgoingChannel()
    {
        return _role == NetRole.Host
            ? SteamP2PChannelHostToClient
            : SteamP2PChannelClientToHost;
    }

    private bool HasAnyConnection()
    {
        if (_role == NetRole.Host)
        {
            lock (_clientsLock)
            {
                return _useSteamTransport ? _steamClients.Count > 0 : _clients.Count > 0;
            }
        }
        if (_useSteamTransport)
        {
            lock (_sync) return _hasRemote;
        }

        return _stream != null && _client != null && _client.Connected;
    }

    /// <summary>Sends a pre-encoded mob protocol line. Line must start with MOB.</summary>
    public Task SendMobWireLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return Task.CompletedTask;

        if (!line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        if (_role != NetRole.Host && _role != NetRole.Client)
            return Task.CompletedTask;

        if (!HasAnyConnection())
            return Task.CompletedTask;

        return SendLineSafe(line);
    }

    // Published by the game thread. Socket callbacks must not read native levels.
    private volatile int separateMobGrids;
    internal void SetSeparateMobGrids(int mask)=>separateMobGrids=mask;
    internal static bool SkipGridSnapshot(int mask,int peer,string line)=>
        peer is >=1 and <=PartyLimits.MaxPlayers && (mask & (1<<peer))!=0 &&
        (line.StartsWith("MOBSTATE2|",StringComparison.Ordinal) ||
         line.StartsWith("MOBSTATE|",StringComparison.Ordinal) ||
         line.StartsWith("MOBMOVE|",StringComparison.Ordinal) ||
         line.StartsWith("MOBDRAW|",StringComparison.Ordinal));

    private Task SendLineSafe(string line)
    {
        var transport = ReadTransportSnapshot();
        if (!transport.HasConnection)
            return Task.CompletedTask;

        // In a free-route arena the host can join a guest's live simulation.
        // Keep room commands on their normal path. Only scoped combat frames
        // use the authenticated guest seat, including the host's hit intents.
        if(transport.Role==NetRole.Host && localSeat is {HostedArena:true} arena && CombatWire.Scoped(line))
        {
            if(WrapCombat(arena,line) is {} packet)
                for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                    if(CombatWire.Allows(arena,1,peer,line.AsSpan().TrimEnd()))SendCombatTo(peer,packet,arena);
            return Task.CompletedTask;
        }
        if(transport.Role==NetRole.Client)
        {
            if(localSeat is {} seat && (seat.Delegated && CombatWire.Scoped(line) || seat.MotionOwner>0 && CombatWire.Motion(line)))
            {
                var packet=WrapCombat(seat,line);
                if(packet==null)return Task.CompletedTask;
                line=packet;
            }
            else if(SkipGridSnapshot(separateMobGrids,1,line))return Task.CompletedTask;
        }
        if (IsDroppableTcpRealtimeLine(line) && !_realtimePacketBudget.TryConsume(line.Length))
        {
            NetTrafficDiagnostics.RecordBudgetDrop();
            return Task.CompletedTask;
        }

        NetTrafficDiagnostics.TryFlush(_log, _role.ToString());

        if (transport.Role == NetRole.Host)
            return BroadcastLineSafe(line);

        if (transport.Kind == DeadCellsMultiplayerMod.Network.NetTransportKind.Steam && _steamBridge != null)
            return SendLineToSteamBridgeSafe(_steamHostId.m_SteamID, line, ResolveSteamSendType(line), GetSteamOutgoingChannel());

        return SendLineToStreamSafe(_stream, _sendLock, line);
    }

    private async Task BroadcastLineSafe(string line)
    {
        if (_useSteamTransport && _steamBridge != null)
        {
            List<SteamClientConnection> steamSnapshot;
            lock (_clientsLock)
            {
                steamSnapshot = new List<SteamClientConnection>(_steamClients.Count);
                foreach (var c in _steamClients.Values)
                    if(c.IdentitySent && !SkipRoomCombat(c.AssignedId,line))steamSnapshot.Add(c);
            }
            if (steamSnapshot.Count == 0) return;
            var sendType = ResolveSteamSendType(line);
            var channel = SteamP2PChannelHostToClient;
            var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
            if (!encoded.Success)
            {
                _log.Warning("[NetNode] Rejected Steam broadcast: {Error}", encoded.Error);
                return;
            }
            var bytes = encoded.Bytes;
            NetTrafficDiagnostics.RecordSent(bytes.Length);
            foreach (var client in steamSnapshot)
            {
                if (!client.Closing)
                    _steamBridge?.TrySend(client.SteamId.m_SteamID, sendType, channel, bytes, out _);
            }
            return;
        }

        List<ClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = new List<ClientConnection>(_clients.Count);
            foreach (var c in _clients.Values)
                if(!SkipRoomCombat(c.AssignedId,line))snapshot.Add(c);
        }
        if (snapshot.Count == 0) return;
        var tasks = new Task[snapshot.Count];
        for (var i = 0; i < snapshot.Count; i++)
            tasks[i] = SendLineToClientSafe(snapshot[i], line);
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task SendKnownUsersToSteamClientSafe(SteamClientConnection connection)
    {
        List<RemotePlayerState> snapshot;
        lock (_sync)
        {
            if (_remotes.Count == 0)
                return;
            snapshot = new List<RemotePlayerState>(_remotes.Values);
        }

        foreach (var state in snapshot)
        {
            var username = state.Username;
            if (string.IsNullOrWhiteSpace(username))
                continue;
            var line = BuildTaggedLine("USER", state.Id, username);
            await SendLineToSteamClientSafe(connection, line).ConfigureAwait(false);
            await SendLineToSteamClientSafe(connection, BuildReadyLine(state.Id, state.Ready)).ConfigureAwait(false);
            await SendLineToSteamClientSafe(connection, BuildCoopStateLine(state.Id, state.CoopId, state.HasContinueSave)).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(state.Skin))
            {
                var skinLine = BuildTaggedLine("SKIN", state.Id, state.Skin);
                await SendLineToSteamClientSafe(connection, skinLine).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(state.Head))
            {
                var headLine = BuildTaggedLine("HEAD", state.Id, state.Head);
                await SendLineToSteamClientSafe(connection, headLine).ConfigureAwait(false);
            }
        }
    }

    private async Task SendLineToStreamSafe(NetworkStream? stream, SemaphoreSlim? sendLock, string line, ClientConnection? peer = null)
    {
        if (stream == null || sendLock == null || _disposed || peer?.Lifetime.IsCancellationRequested == true || string.IsNullOrEmpty(line))
            return;

        var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected TCP protocol line: {Error}", encoded.Error);
            return;
        }
        var bytes = encoded.Bytes;
        NetTrafficDiagnostics.RecordSent(bytes.Length);

        var realtime = IsDroppableTcpRealtimeLine(line);
        CancellationToken token = default;
        var locked = false;
        try
        {
            token = peer?.Lifetime ?? _cts?.Token ?? CancellationToken.None;
            // Position and visual animation packets become obsolete immediately. If a previous TCP
            // write is still in flight, drop only those stale visual packets instead of creating an
            // unbounded chain of Tasks waiting on the send semaphore. Full mob snapshots, HP,
            // control, death and hit lines remain reliable and ordered.
            if (realtime)
            {
                // A hit has no later frame that can replace it. Allow a
                // short asynchronous wait for the current write, bounded
                // independently of the socket timeout and the audio TTL.
                int wait = line.StartsWith("CT1|sfx|",StringComparison.Ordinal) ? 40 : 0;
                locked = await sendLock.WaitAsync(wait, token).ConfigureAwait(false);
                if (!locked)
                    return;
            }
            else
            {
                await sendLock.WaitAsync(token).ConfigureAwait(false);
                locked = true;
            }

            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested || _disposed) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            // Stop this socket's backlog on the first broken write. The
            // receive loop still performs the single authoritative removal.
            if (ex is System.IO.IOException or SocketException) peer?.Dispose();
            NetTrafficDiagnostics.RecordSendError();
            _log.Warning("[NetNode] send error: {msg}", ex.Message);
        }
        finally
        {
            if (locked)
            {
                try { sendLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private Task SendLineToSteamClientSafe(SteamClientConnection client, string line, EP2PSend? sendType = null)
    {
        if(client.IdentitySent)TrySendSteamPeerLine(client,line,sendType);
        return Task.CompletedTask;
    }

    private bool TrySendSteamPeerLine(SteamClientConnection client, string line, EP2PSend? sendType = null)
    {
        var bridge = _steamBridge;
        if (client.Closing || bridge == null)
            return false;
        var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected Steam payload for {SteamId}: {Error}", client.SteamId.m_SteamID, encoded.Error);
            return false;
        }
        var bytes = encoded.Bytes;
        NetTrafficDiagnostics.RecordSent(bytes.Length);
        var st = sendType ?? ResolveSteamSendType(line);
        if (client.Closing) return false;
        if (bridge.TrySend(client.SteamId.m_SteamID, st, SteamP2PChannelHostToClient, bytes, out var err))return true;
        _log.Warning("[NetNode] Steam send failed to {SteamId}: {Error}", client.SteamId.m_SteamID, err);
        return false;
    }

    private Task SendLineToSteamBridgeSafe(ulong steamId, string line, EP2PSend sendType, int channel)
    {
        if (_steamBridge == null || steamId == 0UL)
            return Task.CompletedTask;

        if (!ProtocolWire.TryEncode(line, (int)Math.Min((uint)MaxProtocolLineChars, SteamMaxPacketSizeBytes), out var bytes))
        {
            _log.Warning(
                "[NetNode] Steam payload too large for {SteamId} (protocol limit {Limit} bytes)",
                steamId,
                MaxProtocolLineChars);
            return Task.CompletedTask;
        }
        NetTrafficDiagnostics.RecordSent(bytes.Length);

        if (!_steamBridge.TrySend(steamId, sendType, channel, bytes, out var err))
        {
            var ctx = line.StartsWith("HELLO", StringComparison.Ordinal) ? " HELLO" : string.Empty;
            _log.Warning("[NetNode] Steam send failed to {SteamId}: {Error}{Context}", steamId, err, ctx);
        }
        return Task.CompletedTask;
    }
}
