using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using Serilog;

public sealed partial class NetNode
{
    // ================= TCP HOST =================
    private void StartHost()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(_bindEp);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();

        var lep = (IPEndPoint)_listener.LocalEndpoint;
        _log.Information("[NetNode][Net] Host started OK. Bound to {0}:{1}", lep.Address, lep.Port);

        _acceptTask = Task.Run(() => AcceptLoop(_cts.Token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(_cts.Token));
    }

    // ================= TCP CLIENT =================
    private void StartClient()
    {
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => ConnectWithRetryAsync(_cts.Token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(_cts.Token));
    }

    /// <summary>
    /// Enables OS-level TCP keep-alive probes. Complements the application PING: this one also
    /// keeps the mapping alive inside routers/VPN adapters that only watch the transport layer, and
    /// makes a half-open connection fail fast instead of hanging in a read forever.
    /// </summary>
    private void ConfigureTcpSocketKeepAlive(TcpClient tcp)
    {
        try
        {
            var socket = tcp.Client;
            if (socket == null)
                return;

            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
        }
        catch (Exception ex)
        {
            // Per-option support varies by OS/runtime; the application PING is the portable path.
            _log.Debug("[NetNode][Net] TCP keep-alive options unavailable: {Message}", ex.Message);
        }
    }

    private async Task ConnectWithRetryAsync(CancellationToken ct)
    {
        var maxAttempts = LobbySession.ClientConnectMaxAttempts;
        var attempt = 0;

        while (!ct.IsCancellationRequested && attempt < maxAttempts)
        {
            attempt++;
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-attempt", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectAttempt(attempt);
            });
            try
            {
                _log.Information("[NetNode] Client connecting to {dest}", _destEp);

                var tcp = new TcpClient(AddressFamily.InterNetwork);
                tcp.NoDelay = true;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

                await tcp.ConnectAsync(_destEp.Address, _destEp.Port, timeoutCts.Token).ConfigureAwait(false);
                ConfigureTcpSocketKeepAlive(tcp);
                _client = tcp;
                _stream = tcp.GetStream();

                _log.Information("[NetNode] Client connected to {dest}", _destEp);

                await SendLineSafe(BuildHelloLine()).ConfigureAwait(false);

                // Do not report a live room until WELCOME and ID pass the compatibility
                // handshake. The old path showed "connected" for arbitrary TCP listeners.
                _recvTask = Task.Run(() => RecvLoop(_stream!, ct, 1, null));
                return;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                CloseClientConnection();
                _log.Warning("[NetNode] Client connect error: {msg}", ex.Message);
                if (attempt >= maxAttempts)
                {
                    MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
                    {
                        if (IsCurrentNetworkSession())
                            LobbySession.NotifyClientConnectFailed();
                    });
                    break;
                }
                await Task.Delay(3000, ct).ConfigureAwait(false);
            }
        }
    }

    // ================= TCP ACCEPT & RECV =================
    private async Task AcceptLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                var tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    try { tcp.Close(); } catch { }
                    break;
                }

                if (!TryTakeNextUnusedClientId(out var assignedId))
                {
                    _log.Warning("[NetNode] Max players reached, kicking client");
                    try { tcp.Close(); } catch { }
                    continue;
                }
                tcp.NoDelay = true;
                ConfigureTcpSocketKeepAlive(tcp);
                var connection = new ClientConnection(tcp, assignedId);
                lock (_clientsLock)
                {
                    _clients[assignedId] = connection;
                    _connectedClientCount = CountCompletedHostClientsLocked();
                }

                _log.Information("[NetNode] Host accepted {ep}", connection.RemoteEndPoint);

                // The registry already owns the socket for cancellation. Keep
                // the game thread from sending into it until both lines have
                // been written, including during a busy join in a live room.
                await SendLineToStreamSafe(connection.Stream,connection.SendLock,BuildWelcomeLine(),connection).ConfigureAwait(false);

                // Identity BEFORE state. Handling "ID|" is what makes the joining peer adopt the
                // Client role, and the launch coordinator refuses a RUNCOMMIT from a peer whose role
                // it has not yet observed. Sending the cached launch first therefore raced: the
                // client rejected a perfectly valid launch it would never be offered again, and sat
                // in the lobby. (The Steam path already sent WELCOME+ID before its cached state,
                // which is why this reproduced far more readily over direct IP.)
                await SendLineToStreamSafe(connection.Stream,connection.SendLock,$"ID|{assignedId}\n",connection).ConfigureAwait(false);
                if(connection.Lifetime.IsCancellationRequested || ct.IsCancellationRequested || _disposed)
                {
                    CleanupHostClient(connection);
                    continue;
                }
                connection.IdentitySent=true;

                if (_role == NetRole.Host)
                {
                    int? cachedBossRune;
                    int? cachedSeed;
                    int? cachedRunSeedSequence;
                    string? cachedLaunchKind;
                    string? cachedRunCommitPayload;
                    string? cachedRunExecutePayload;
                    string? cachedRunReadyPayload;
                    int? cachedSerializerSeq;
                    int? cachedSerializerUid;
                    string? cachedLevelDescPayload;
                    List<string> cachedLevelSeedPayloads;
                    List<string> cachedLevelGraphPayloads;
                    string? cachedGeneratePayload;
                    string? cachedCustomGameDataPayload;
                    string? cachedRuneProgressPayload;
                    string? cachedHeroSkin;
                    string? cachedHeroHeadSkin;
                    string? cachedCoopId;
                    bool cachedHasContinueSave;
                    RoomHealth? cachedRules;
                    lock (_hostCacheSync)
                    {
                        cachedBossRune = _cachedHostBossRune;
                        cachedSeed = _cachedHostSeed;
                        cachedRunSeedSequence = _cachedHostRunSeedSequence;
                        cachedLaunchKind = _cachedHostLaunchKind;
                        cachedRunCommitPayload = _cachedHostRunCommitPayload;
                        cachedRunExecutePayload = _cachedHostRunExecutePayload;
                        cachedRunReadyPayload = _cachedHostRunReadyPayload;
                        cachedSerializerSeq = _cachedHostSerializerSeq;
                        cachedSerializerUid = _cachedHostSerializerUid;
                        cachedLevelDescPayload = _cachedHostLevelDescPayload;
                        // Replay EVERY generated level, not just the most recent: the joiner needs
                        // the one for the level it is about to load, which is rarely the last one
                        // the host generated.
                        cachedLevelSeedPayloads = new List<string>(_cachedHostLevelSeedsByLevelId.Values);
                        cachedLevelGraphPayloads = new List<string>(_cachedHostLevelGraphsByLevelId.Values);
                        cachedGeneratePayload = _cachedHostGeneratePayload;
                        cachedCustomGameDataPayload = _cachedHostCustomGameDataPayload;
                        cachedRuneProgressPayload = _cachedHostRuneProgressPayload;
                        cachedHeroSkin = _cachedHostHeroSkin;
                        cachedHeroHeadSkin = _cachedHostHeroHeadSkin;
                        cachedCoopId = _cachedHostCoopId;
                        cachedHasContinueSave = _cachedHostHasContinueSave;
                        cachedRules = _cachedHostRules;
                    }

                    if (cachedSerializerSeq.HasValue && cachedSerializerUid.HasValue)
                        await SendLineToClientSafe(connection, $"HXSYNC|{cachedSerializerSeq.Value}|{cachedSerializerUid.Value}\n").ConfigureAwait(false);

                    if (cachedBossRune.HasValue)
                        await SendLineToClientSafe(connection, $"BOSSRUNE|{cachedBossRune.Value}\n").ConfigureAwait(false);

                    if (cachedCoopId != null)
                        await SendLineToClientSafe(connection, BuildCoopStateLine(1, cachedCoopId, cachedHasContinueSave)).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(cachedCustomGameDataPayload))
                        await SendLineToClientSafe(connection, $"CGDATA|{cachedCustomGameDataPayload}\n").ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(cachedRuneProgressPayload))
                        await SendLineToClientSafe(connection, $"RUNEPROG|{cachedRuneProgressPayload}\n").ConfigureAwait(false);

                    // GEN carries the pending launch action the client's auto-start gate waits on.
                    // It must precede RUNCOMMIT so the client already knows which launch kind the
                    // committed run belongs to when the commit lands.
                    if (!string.IsNullOrWhiteSpace(cachedGeneratePayload))
                        await SendLineToClientSafe(connection, $"GEN|{cachedGeneratePayload}\n").ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(cachedRunCommitPayload))
                        await SendLineToClientSafe(connection, $"{RunLaunchWireCodec.CommitTag}|{cachedRunCommitPayload}\n").ConfigureAwait(false);

                    if (cachedSeed.HasValue && cachedRunSeedSequence.HasValue)
                        await SendLineToClientSafe(
                            connection,
                            $"SEED|{cachedRunSeedSequence.Value}|{cachedSeed.Value}|{cachedLaunchKind ?? string.Empty}\n").ConfigureAwait(false);

                    // A late joiner must receive the authoritative current level before RUNEXEC
                    // can auto-start it. Keeping execute ahead of LSEED/LGRAPH recreated the old
                    // race where a fast client entered LevelGen while the large graph packet was
                    // still behind the execute packet on a real network. Client launch state is
                    // order-independent, so prerequisites can safely be replayed first.
                    if (cachedLevelDescPayload != null)
                        await SendLineToClientSafe(connection, $"LDESC|{cachedLevelDescPayload}\n").ConfigureAwait(false);

                    for (var i = 0; i < cachedLevelSeedPayloads.Count; i++)
                        await SendLineToClientSafe(connection, $"LSEED|{cachedLevelSeedPayloads[i]}\n").ConfigureAwait(false);

                    for (var i = 0; i < cachedLevelGraphPayloads.Count; i++)
                        await SendLineToClientSafe(connection, $"LGRAPH|{cachedLevelGraphPayloads[i]}\n").ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(cachedRunExecutePayload))
                        await SendLineToClientSafe(connection, $"{RunLaunchWireCodec.ExecuteTag}|{cachedRunExecutePayload}\n").ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(cachedHeroSkin))
                        await SendLineToClientSafe(connection, BuildTaggedLine("SKIN", 1, cachedHeroSkin)).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(cachedHeroHeadSkin))
                        await SendLineToClientSafe(connection, BuildTaggedLine("HEAD", 1, cachedHeroHeadSkin)).ConfigureAwait(false);

                    if (cachedRules is {} rules)
                        await SendLineToClientSafe(connection, $"HPMULT|{rules.Payload}\n").ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(cachedRunReadyPayload))
                        await SendLineToClientSafe(connection, $"{RunLaunchWireCodec.ReadyTag}|{cachedRunReadyPayload}\n").ConfigureAwait(false);
                }

                await SendKnownUsersToClientSafe(connection).ConfigureAwait(false);
                if (_role == NetRole.Host && TryBuildLocalHpLine(out var localHpLine))
                    await SendLineToClientSafe(connection, localHpLine).ConfigureAwait(false);

                _ = Task.Run(() => RecvLoop(connection.Stream, ct, assignedId, connection));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] AcceptLoop error: {msg}", ex.Message);
        }
    }

    private async Task RecvLoop(NetworkStream stream, CancellationToken ct, int? senderId, ClientConnection? sender)
    {
        using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sender?.Lifetime ?? default);
        var recvCt = recvCts.Token;
        var incomingLines = Channel.CreateBounded<string>(new BoundedChannelOptions(PendingNetworkLineLimit)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });

        try
        {
            var readTask = ReadIncomingLinesLoop(stream, incomingLines.Writer, senderId, recvCt);
            var processTask = ProcessIncomingLinesLoop(incomingLines.Reader, stream, senderId, sender, recvCts, recvCt);
            var handshakeTask = sender == null
                ? Task.CompletedTask
                : EnforceTcpHandshakeTimeoutAsync(sender, recvCts, recvCt);
            // EOF before HELLO must free the slot immediately, even with a
            // stalled game thread. Cancel the handshake watchdog on EOF.
            try { await Task.WhenAll(readTask, processTask).ConfigureAwait(false); }
            finally
            {
                recvCts.Cancel();
                await handshakeTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (recvCt.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] RecvLoop error: {msg}", ex.Message);
        }
        finally
        {
            try { recvCts.Cancel(); } catch { }
            if (_role == NetRole.Host && sender != null)
            {
                CleanupHostClient(sender);
            }
            else
            {
                CleanupClient();
            }
        }
    }

    private async Task ReadIncomingLinesLoop(NetworkStream stream, ChannelWriter<string> writer, int? senderId, CancellationToken ct)
    {
        var buf = new byte[4096];
        var frames = new TcpLines(MaxProtocolLineChars);
#if TOGETHER_QA
        using var delayed=RelayLabDelay.Open(stream,ct);
        int loss=int.TryParse(Environment.GetEnvironmentVariable("RELAY_QA_LOSS"),out var pct)?Math.Clamp(pct,0,85):0;
        var lossRandom=new Random(40633+(senderId??0)*3461+(Environment.GetEnvironmentVariable("TOGETHER_QA_INSTANCE") switch
            {"guest"=>2,"guest3"=>3,"guest4"=>4,"guest5"=>5,"guest6"=>6,"guest7"=>7,"guest8"=>8,_=>1}));
        int realtime=0,dropped=0;
        var traffic=new RelayTrafficSample(senderId??0);
#endif

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
#if TOGETHER_QA
                if(delayed!=null)n=await delayed.Read(buf,ct).ConfigureAwait(false);
                else
#endif
                n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                if (n <= 0)
                    break;

                int offset=0;
                while (offset<n && frames.Read(buf.AsSpan(0,n),ref offset,out var line))
                {
                    if (line.Length == 0)
                        continue;

#if TOGETHER_QA
                    traffic.Observe(line);
                    // Fault injection ends at the test boundary. Select whole messages
                    // exactly as the Steam sender would (including the final newline).
                    if(loss>0 && ResolveSteamSendType(line+"\n")==Steamworks.EP2PSend.k_EP2PSendUnreliable)
                    {
                        realtime++;
                        bool skip=lossRandom.Next(100)<loss;
                        if(skip)dropped++;
                        if(realtime==1 || realtime%500==0)
                            _log.Information("[RelayQA] Realtime from={Source} loss={Pct}% dropped={Dropped}/{Total}",senderId,loss,dropped,realtime);
                        if(skip)continue;
                    }
#endif
                    // Resolve fast-path lines here rather than after the ordered channel. Mob
                    // traffic needs no game thread, and a control line waiting on a full
                    // main-thread queue would otherwise head-of-line block every movement
                    // snapshot behind it — and then the socket read itself.
#if TOGETHER_QA
                    QaInspectHandoffTcp(stream,senderId,line);
#endif
                    if (TryHandleFastPathLine(line, senderId))
                        continue;

                    if(!ct.IsCancellationRequested)ObserveClosingDeath(senderId??0,line,stream,null);
                    await writer.WriteAsync(line, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] Recv read error: {msg}", ex.Message);
        }
        finally
        {
#if TOGETHER_QA
            if(loss>0 && realtime>0)
                _log.Information("[RelayQA] Final realtime from={Source} loss={Pct}% dropped={Dropped}/{Total}",senderId,loss,dropped,realtime);
#endif
            writer.TryComplete();
        }
    }

    private async Task ProcessIncomingLinesLoop(
        ChannelReader<string> reader,
        NetworkStream stream,
        int? senderId,
        ClientConnection? sender,
        CancellationTokenSource recvCts,
        CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var line))
                {
                    var lineCopy = line;

                    await MainThreadPump.EnqueueNetworkMainThreadAsync(() =>
                    {
                        // Enqueue completes before the frame executes. A new
                        // player can already occupy this number in the same room.
#if TOGETHER_QA
                        if (ct.IsCancellationRequested && ReferenceEquals(lineCopy,QaHandoffTcp))
                            Volatile.Write(ref qaHandoffCancelled,1);
#endif
                        if (ct.IsCancellationRequested || !IsCurrentNetworkSession()) return;
                        if (sender != null)
                        {
                            lock (_clientsLock)
                                if (!_clients.TryGetValue(sender.AssignedId, out var live) ||
                                    !ReferenceEquals(live, sender) || sender.Lifetime.IsCancellationRequested) return;
                        }
                        else if (!ReferenceEquals(stream, _stream)) return;

                        try
                        {
                            if (!HandleLine(lineCopy, senderId, out var forwardLine))
                            {
                                try { recvCts.Cancel(); } catch { }
                                return;
                            }

                            if (_role == NetRole.Host && sender != null && forwardLine != null)
                                ForwardLineToOtherClients(sender, forwardLine);
                        }
                        catch (Exception ex)
                        {
                            _log.Warning("[NetNode] HandleLine(main-thread) failed: {msg}", ex.Message);
                        }
                    }, ct).ConfigureAwait(false);
#if TOGETHER_QA
                    if (ReferenceEquals(lineCopy,QaHandoffTcp))Volatile.Write(ref qaHandoffPosted,1);
                    QaAidPostedToPump(senderId,lineCopy);
#endif
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] Recv process error: {msg}", ex.Message);
        }
    }

    private void ForwardLineToOtherClients(ClientConnection sender, string line)
    {
        List<ClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = new List<ClientConnection>(_clients.Count);
            foreach (var c in _clients.Values)
            {
                if (c.AssignedId != sender.AssignedId)
                    snapshot.Add(c);
            }
        }

        foreach (var client in snapshot)
        {
            _ = SendLineToClientSafe(client, line);
        }
    }

    private void CleanupHostClient(ClientConnection sender)
    {
        bool wasConnected;
        // TryTakeNextUnusedClientId takes this same gate. Once a vacancy
        // is public, an immediate replacement must wait for the old receive
        // queues instead of seeing a full room or inheriting the old state.
        lock (_usedClientIds)
        {
            lock (_clientsLock)
            {
                // A delayed close callback must never evict the next occupant of this slot.
                if (!_clients.TryGetValue(sender.AssignedId,out var live) || !ReferenceEquals(live,sender)) return;
                wasConnected = sender.HandshakeComplete;
                EndCombatPlayerLease(sender.AssignedId);
                _clients.Remove(sender.AssignedId);
                roomContent.Leave(sender.AssignedId);
                _connectedClientCount = CountCompletedHostClientsLocked();
            }
            // Keep the client registry and receive buffer locks disjoint.
            lock (_sync)
            {
                RemovePendingPeerStateLocked(sender.AssignedId);
                _hasRemote = Volatile.Read(ref _connectedClientCount) > 0;
            }
            _usedClientIds.Remove(sender.AssignedId);
        }

        // The old stream and cancellation source belong to this object, not the id.
        sender.Dispose();

        if (wasConnected)
        {
            bool stillNoCompletedClients;
            lock (_clientsLock)
            {
                stillNoCompletedClients = CountCompletedHostClientsLocked() == 0;
            }
            if (stillNoCompletedClients)
            {
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-disconnected", () =>
                {
                    if (IsCurrentNetworkSession() && Volatile.Read(ref _connectedClientCount) == 0)
                        LobbySession.NotifyRemoteDisconnected(_role);
                });
            }
            else
            {
                // A connected client left but others remain. Reconcile the departed client's ghost
                // slot and purge its mob interest (Phase 17) without the full lobby reset, which is
                // only correct when the last client leaves the session.
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-left", () =>
                {
                    if (IsCurrentNetworkSession())
                        ModEntry.Instance?.HandleNetworkDisconnectGhostCleanup(_role);
                });
            }
        }
    }

    private Task SendLineToClientSafe(ClientConnection client, string line)
    {
        return client.IdentitySent ? SendLineToStreamSafe(client.Stream, client.SendLock, line, client) : Task.CompletedTask;
    }

    private async Task SendKnownUsersToClientSafe(ClientConnection connection)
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
            await SendLineToClientSafe(connection, line).ConfigureAwait(false);
            await SendLineToClientSafe(connection, BuildReadyLine(state.Id, state.Ready)).ConfigureAwait(false);
            await SendLineToClientSafe(connection, BuildCoopStateLine(state.Id, state.CoopId, state.HasContinueSave)).ConfigureAwait(false);
        }
    }
}
