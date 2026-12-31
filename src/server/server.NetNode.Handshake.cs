using System.Globalization;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private const double HandshakeTimeoutSeconds = 8.0;

    private string BuildHelloLine() => string.Create(
        CultureInfo.InvariantCulture,
        $"HELLO|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}|{roomContent.Installed}\n");

    private string BuildWelcomeLine()
    {
        int fixedMask=roomContent.Frozen;
        string suffix=fixedMask<0?string.Empty:"|"+fixedMask.ToString(CultureInfo.InvariantCulture);
        return FormattableString.Invariant($"WELCOME|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}{suffix}\n");
    }

    private static bool TryValidateHandshakeLine(
        string line,
        string expectedTag,
        out int remoteProtocol,
        out string remoteBuild,
        out string failure)
    {
        remoteProtocol = 0;
        remoteBuild = "unknown";
        failure = string.Empty;

        if (string.IsNullOrWhiteSpace(line))
        {
            failure = "empty handshake";
            return false;
        }

        var parts = line.Split('|');
        if (parts.Length is not (3 or 4) || parts.Length==4 && !RoomDlc.Parse(parts[3],out _) ||
            !string.Equals(parts[0], expectedTag, StringComparison.OrdinalIgnoreCase))
        {
            failure = "legacy or malformed handshake";
            return false;
        }

        remoteBuild = string.IsNullOrWhiteSpace(parts[2]) ? "unknown" : parts[2].Trim();
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out remoteProtocol))
        {
            failure = "invalid protocol number";
            return false;
        }

        if (remoteProtocol != BuildInfo.NetworkProtocolVersion)
        {
            failure = string.Create(
                CultureInfo.InvariantCulture,
                $"protocol {remoteProtocol} is incompatible with {BuildInfo.NetworkProtocolVersion}");
            return false;
        }

        if (!string.Equals(remoteBuild, BuildInfo.Version, StringComparison.OrdinalIgnoreCase))
        {
            failure = string.Create(
                CultureInfo.InvariantCulture,
                $"build {remoteBuild} does not match {BuildInfo.Version}");
            return false;
        }

        return true;
    }

    private bool RejectIncompatiblePeer(string line, string expectedTag)
    {
        if (TryValidateHandshakeLine(line, expectedTag, out var remoteProtocol, out var remoteBuild, out var failure))
            return false;

        _log.Warning(
            "[NetNode] Rejected incompatible co-op peer: {Failure}; remoteBuild={RemoteBuild} remoteProtocol={RemoteProtocol} localBuild={LocalBuild} localProtocol={LocalProtocol}",
            failure,
            remoteBuild,
            remoteProtocol,
            BuildInfo.Version,
            BuildInfo.NetworkProtocolVersion);
        LobbySession.NotifyProtocolMismatch(remoteBuild, remoteProtocol, BuildInfo.Version, BuildInfo.NetworkProtocolVersion, _role);
        return true;
    }

    private bool CompleteHostHandshake(int senderId,int installed)
    {
        if (_role != NetRole.Host || senderId is <2 or >4)
            return false;

        var newlyCompleted = false;
        lock (_clientsLock)
        {
            bool live = _useSteamTransport
                ? _steamClients.TryGetValue(senderId, out var pending) && !pending.Closing
                : _clients.ContainsKey(senderId);
            if (!live || !roomContent.Admit(senderId, installed)) return false;
            if (_useSteamTransport)
            {
                if (_steamClients.TryGetValue(senderId, out var steamClient))
                    newlyCompleted = steamClient.TryCompleteHandshake();
            }
            else if (_clients.TryGetValue(senderId, out var client))
            {
                newlyCompleted = client.TryCompleteHandshake();
            }

            _connectedClientCount = CountCompletedHostClientsLocked();
        }

        if (!newlyCompleted)
            return true;

        lock (_sync)
        {
            _hasRemote = true;
            if (_primaryRemoteId == 0)
                _primaryRemoteId = senderId;
        }

        SeedPartyHealth(senderId);
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-connected", () =>
        {
            if (!IsCurrentNetworkSession())
                return;
            LobbySession.SetRole(_role);
            LobbySession.NotifyRemoteConnected(_role);
        });
        return true;
    }

    // The transport's welcome carries the host's HP. Older guests may
    // not have taken a hit in minutes. Seed their latest values too.
    private void SeedPartyHealth(int recipient)
    {
        ClientConnection? tcp;
        SteamClientConnection? steam;
        lock (_clientsLock)
        {
            _clients.TryGetValue(recipient, out tcp);
            _steamClients.TryGetValue(recipient, out steam);
        }
        if (!TryGetRemoteHpSnapshots(out var snapshots)) return;
        try
        {
            foreach (var peer in snapshots)
            {
                if (peer.Id == recipient || peer.Id is <2 or >4 || peer.MaxLife <= 0 ||
                    !IsHostClientHandshakeComplete(peer.Id) || CombatPlayerLease(peer.Id) == 0) continue;
                var line = new PlayerHealthFrame(peer.Life, peer.MaxLife, peer.Lif, peer.BonusLife, peer.Recover).Encode(peer.Id);
                if (tcp != null) _ = SendLineToClientSafe(tcp, line);
                else if (steam != null) _ = SendLineToSteamClientSafe(steam, line);
            }
        }
        finally { ReleaseConsumedList(snapshots); }
    }

    private int CountCompletedHostClientsLocked()
    {
        var count = 0;
        if (_useSteamTransport)
        {
            foreach (var connection in _steamClients.Values)
            {
                if (connection.HandshakeComplete)
                    count++;
            }
        }
        else
        {
            foreach (var connection in _clients.Values)
            {
                if (connection.HandshakeComplete)
                    count++;
            }
        }

        return count;
    }

    private async Task EnforceTcpHandshakeTimeoutAsync(
        ClientConnection connection,
        CancellationTokenSource receiveCancellation,
        CancellationToken cancellationToken)
    {
        if (connection == null || _role != NetRole.Host)
            return;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!cancellationToken.IsCancellationRequested && !connection.HandshakeComplete)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds >= HandshakeTimeoutSeconds)
            {
                _log.Warning(
                    "[NetNode] Closing TCP peer {RemoteEndPoint}: compatible HELLO not received within {TimeoutSeconds:F0}s",
                    connection.RemoteEndPoint,
                    HandshakeTimeoutSeconds);
                try { receiveCancellation.Cancel(); } catch { }
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }
}
