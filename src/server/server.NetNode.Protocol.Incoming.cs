using System.Globalization;
using System.Text;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.AdvancedCoop;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.Network;

public sealed partial class NetNode
{
    // Pending mob traffic can accumulate while the main thread is loading a level. Keep generous
    // bounded queues so a stalled or malformed peer cannot grow memory without limit. The oldest
    // entries are dropped first; generation fencing and newest-per-sync-id consumption make that
    // the correct failure mode for state/move snapshots.
    private const int PendingMobStateLimit = 8192;
    private const int PendingMobMoveLimit = 8192;
    private const int PendingMobHitLimit = 2048;
    private const int PendingMobDieLimit = 2048;
    private const int PendingMobAttackLimit = 2048;
    private const int PendingMobDrawLimit = 4096;
    private const int PendingNetworkLineLimit = 1024;
    private const int PendingAttackLimit = 1024;
    private const int PendingControlStateLimit = 256;
    private const int PendingInteractionLimit = 512;
    private const int MaxProtocolLineChars = 1_100_000;
    private const int MaxIdentityFieldChars = 128;

    private void AppendLatestMobMovesLocked(IReadOnlyList<MobMoveSnapshot> moves)
    {
        if (moves == null || moves.Count == 0)
            return;

        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            // Movement is disposable presentation traffic. If the consumer is stalled, keeping a
            // complete history is actively harmful: the game thread would spend time applying
            // positions that are already obsolete. Start a fresh latest-only window at the bound.
            _pendingMobMoves.Upsert((move.Generation, move.Index), move, MobMoveSnapshot.Merge);
        }
    }

    /// <summary>
    /// Lines that can be fully handled on the network thread, without hopping to the game thread.
    /// </summary>
    /// <remarks>
    /// Mob traffic (MOBMOVE/MOBSTATE/MOBHIT/...) is by far the highest-volume part of the protocol
    /// and consists only of string parsing plus an append into a <c>_pending*</c> list under
    /// <c>_sync</c>. None of it touches the Haxe runtime. Routing it through the bounded
    /// main-thread action queue therefore bought nothing and cost a great deal: the parse ran on
    /// the render thread, and once that queue filled, back-pressure propagated all the way back
    /// into the socket read loop, so movement snapshots AND the reliable keyframes that repair
    /// them arrived late and bunched. That is invisible with two instances on one machine (the
    /// queue never fills) and severe over real latency and jitter.
    ///
    /// MobSync still consumes the pending lists on the game thread in its frame loop, and every
    /// mob packet carries a generation, so handling these lines earlier than surrounding protocol
    /// lines is safe: a snapshot for a level the peer has not built yet is rejected by the
    /// existing generation fence and re-sent by the host's periodic authoritative resync.
    /// </remarks>
    private static bool TryReadRestart(string line,out int seed,out long floor)
    {
        seed=0;
        floor=0;
        if(!line.StartsWith("RESTART|",StringComparison.Ordinal))return false;
        var payload=line.AsSpan("RESTART|".Length);
        int cut=payload.IndexOf('|');
        return cut>0 &&
            int.TryParse(payload[..cut],NumberStyles.Integer,CultureInfo.InvariantCulture,out seed) && seed>0 &&
            long.TryParse(payload[(cut+1)..],NumberStyles.Integer,CultureInfo.InvariantCulture,out floor) && floor>0;
    }

    private bool TryHandleFastPathLine(string line, int? senderId)
    {
        if (IsSupersededNetworkSession())
            return true;
        if (string.IsNullOrEmpty(line))
            return false;

        if (PendingRescue is {} rescue && line.StartsWith("CT1|aid|1|", StringComparison.Ordinal))
            rescue.Observe(senderId ?? 0, line, Environment.TickCount64);
        if (TryHandleCombatRoute(line,senderId))return true;
        if (TryHandleMobTrafficFastPath(line, senderId))
            return true;

        if (_role == NetRole.Host)
            return TryHandleHostFastPathLine(line);

        if (_role != NetRole.Client)
            return false;

        // LSEED/LGRAPH/WRECIPE are read immediately on this stream. Reset
        // their previous generation here so the main-thread RESTART handler
        // cannot discard the new packets that have already followed it.
        // Returning false still orders gameplay and UI work on the game thread.
        if(TryReadRestart(line,out int seed,out long floor))
        {
            PrepareRestart(seed,floor);
            return false;
        }
        return TryHandleClientFastPathLine(line);
    }

    private bool TryHandleMobTrafficFastPath(string line, int? senderId)
    {
        if (line.Length < 4 || !line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var forceSenderId = _role == NetRole.Host && senderId.HasValue;
            if (!TryHandleMobTrafficLineCore(line, senderId, forceSenderId, out _))
                return false;

            NetNodeMobTrafficStats.RecordFastPathLine();
            NetTrafficDiagnostics.RecordReceived(line.Length);
            NetTrafficDiagnostics.TryFlush(_log, _role.ToString());
            return true;
        }
        catch (Exception ex)
        {
            // A malformed mob packet must never tear down the receive loop.
            _log.Warning("[NetNode] Mob fast-path line handling failed: {msg}", ex.Message);
            return true;
        }
    }

    private void ReceiveMobDeath(string line, int? senderId, bool forceSenderId, CombatSeat? seat=null)
    {
        if (!TryParseMobDiePayload(line["MOBDIE|".Length..], senderId, forceSenderId, out var die, seat))
            return;
        lock (_sync)
        {
            _pendingMobDies.AddBounded(die);
            _hasRemote = true;
        }
    }

    /// <summary>
    /// Shared handling for every MOB* protocol line. Pure parse plus a bounded enqueue; safe to run
    /// on either the network thread or the game thread.
    /// </summary>
    private bool TryHandleMobTrafficLineCore(string line, int? senderId, bool forceSenderId, out string? forwardLine)
    {
        forwardLine = null;
        bool combatHost=DrivesCombat;

        if (line.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["MOBSTATE2|".Length..].TrimEnd('\r', '\n');
            var parsedStates = new List<MobStateSnapshot>();
            if (MobWireBinary.TryParseMobStatesBase64(payload, parsedStates))
            {
                MobSyncTrace.RecordWireReceive("state", parsedStates.Count, line.Length);
                lock (_sync)
                {
                    // MOBSTATE packets are often split into multiple wire lines when a level has
                    // many mobs. The old client path replaced the pending list with each incoming
                    // packet, so after level transitions the client only consumed the final chunk
                    // of the host's bootstrap/full-resync. First Prison worked because it usually
                    // fit in one packet; bigger next levels did not. Always append and let
                    // TryConsumeMobStates swap/clear the accumulated frame batch. Generation checks
                    // in MobSync still reject stale old-level states.
                    if (parsedStates.Count > 0)
                        _pendingMobStates.AppendBounded(parsedStates);

                    _hasRemote = true;
                }
            }

            return true;
        }

        if (line.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["MOBSTATE|".Length..];
            var parsedStates = ParseMobStatesPayload(payload);
            MobSyncTrace.RecordWireReceive("state", parsedStates.Count, line.Length);
            lock (_sync)
            {
                // MOBSTATE packets can be chunked. Appending on the client is required so a
                // full next-level mob bootstrap is consumed as one accumulated frame batch instead
                // of keeping only the last chunk.
                if (parsedStates.Count > 0)
                    _pendingMobStates.AppendBounded(parsedStates);
                _hasRemote = true;
            }
            return true;
        }

        if (line.StartsWith("MOBREG|", StringComparison.OrdinalIgnoreCase))
        {
            if (combatHost)
                return true;

            var payload = line["MOBREG|".Length..];
            if (TryParseMobRegistryPayload(payload, out var parsedRegistry) && parsedRegistry.Count > 0)
            {
                lock (_sync)
                {
                    _pendingMobRegistry.AppendBounded(parsedRegistry);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase))
        {
            if (!combatHost)
            {
                var payload = line["MOBMOVE|".Length..];
                var parsedMoves = ParseMobMovesPayload(payload);
                lock (_sync)
                {
                    if (parsedMoves.Count > 0)
                    {
                        MobSyncTrace.RecordWireReceive("move", parsedMoves.Count, line.Length);
                        AppendLatestMobMovesLocked(parsedMoves);
                        _hasRemote = true;
                    }
                }
            }
            return true;
        }

        if (line.StartsWith("MOBHIT|", StringComparison.OrdinalIgnoreCase))
        {
            if (!combatHost)
                return true;

            var payload = line["MOBHIT|".Length..];
            if (TryParseMobHitPayload(payload, senderId, forceSenderId, out var hit))
            {
                lock (_sync)
                {
                    _pendingMobHits.AddBounded(hit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBDIE|", StringComparison.OrdinalIgnoreCase))
        {
            // Death is host-authoritative. A client may report damage intent, never a completed
            // death; do not enqueue or relay a spoofed/stale client MOBDIE to other peers.
            if (combatHost)
                return true;

            ReceiveMobDeath(line, senderId, forceSenderId);
            return true;
        }

        if (line.StartsWith("MOBDRAW|", StringComparison.OrdinalIgnoreCase))
        {
            if (!combatHost)
                return true;

            var payload = line["MOBDRAW|".Length..];
            if (TryParseMobDrawPayload(payload, senderId, forceSenderId, out var draws))
            {
                lock (_sync)
                {
                    foreach (var draw in draws)
                        _pendingMobDraws.Upsert((draw.Generation,draw.UserId,draw.MobIndex),draw);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBEVENT|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["MOBEVENT|".Length..];
            var parsed = ParseMobEventsPayload(payload);
            var effectiveUserId = forceSenderId && senderId.HasValue ? senderId.Value : (senderId ?? 0);
            if (parsed.Count > 0)
            {
                lock (_sync)
                {
                    foreach (var u in parsed)
                    {
                        if (u.Events == null)
                            continue;
                        foreach (var ev in u.Events)
                        {
                            if (string.IsNullOrEmpty(ev))
                                continue;
                            if (ev.StartsWith("attack|", StringComparison.Ordinal) && !combatHost)
                            {
                                if (TryParseMobAttackEvent(ev, u.Index, u.X, u.Y, u.Dir, u.Type, u.Generation, out var attack))
                                {
                                    _pendingMobAttacks.AddBounded(attack);
#if TOGETHER_QA
                                    if(ModEntry.Qa660CollectorTrace && attack.AttackSeq>0)
                                        _log.Information("[QA660-Col] gate=decoded id={Id} seq={Seq} skill={Skill} gen={Gen}",attack.Index,attack.AttackSeq,attack.SkillId,attack.Generation);
#endif
                                }
                            }
                            else if (ev.StartsWith("hit|", StringComparison.Ordinal) && combatHost)
                            {
                                if (TryParseMobHitEvent(ev, u.Index, u.X, u.Y, effectiveUserId, u.Type, u.Generation, out var hit))
                                {
                                    _pendingMobHits.AddBounded(hit);
                                }
                            }
                            else if (ev == "die" && !combatHost)
                            {
                                // Death is host-authoritative (mirrors MOBDIE| above); never enqueue
                                // or relay a stale/spoofed client MOBEVENT die on the host.
                                var die = new MobDie(effectiveUserId, u.Index, u.X, u.Y, u.Generation, u.Type);
                                _pendingMobDies.AddBounded(die);
                            }
                        }
                    }
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBATK|", StringComparison.OrdinalIgnoreCase))
        {
            if (combatHost)
                return true;

            var payload = line["MOBATK|".Length..];
            if (TryParseMobAttackPayload(payload, out var attack))
            {
                lock (_sync)
                {
                    _pendingMobAttacks.AddBounded(attack);
                    _hasRemote = true;
                }
            }
            return true;
        }

        return false;
    }

    private static string ClampProtocolText(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0)
            return string.Empty;
        return value.Length <= maxChars ? value : value[..maxChars];
    }

    private RoomHealth? _roomHealth;
    internal RoomHealth? HostHealth
    {
        get { lock (_sync) return _disposed ? null : _roomHealth; }
    }

    // Names can arrive via USER or the periodic LOBBYSTATE. A guest can
    // rename its own seat, never the primary peer or a different connection.
    private string? RecordName(int? claimed,int? sender,string name,string? details=null)
    {
        int player=(IsHost?sender:claimed)??0;
        if(player is <1 or >PartyLimits.MaxPlayers || player==id || IsHost && player==1)return null;
        name=ClampProtocolText(name,MaxIdentityFieldChars);
        bool primary;
        lock(_sync)
        {
            var remote=GetOrCreateRemoteLocked(player);
            remote.Username=name;
            remote.HasRemote=true;
            _hasRemote=true;
            if(_primaryRemoteId==0)_primaryRemoteId=IsHost?player:1;
            primary=IsHost?player==_primaryRemoteId:player==1;
        }
        if(primary)LobbySession.ReceiveRemoteUsername(name);
        if(!IsHost)return null;
        return details==null ? BuildTaggedLine("USER",player,name) :
            BuildTaggedLine("LOBBYSTATE",player,name+"|"+details);
    }

    internal string? ReceiveLobbyHeartbeat(string payload,int? sender)
    {
        // Sender format is seat|name|level|seed|signature. The room hop
        // retains the descriptive fields but replaces the claimed identity.
        var fields=payload.Split('|',6);
        if(fields.Length!=5 || string.IsNullOrWhiteSpace(fields[1]) ||
           !int.TryParse(fields[0],NumberStyles.None,CultureInfo.InvariantCulture,out int claimed) ||
           !int.TryParse(fields[3],NumberStyles.Integer,CultureInfo.InvariantCulture,out _))return null;
        return RecordName(claimed,sender,fields[1].Trim(),string.Join("|",fields,2,3));
    }

    private bool HandleLine(string line, int? senderId, out string? forwardLine)
    {
        forwardLine = null;
        var forceSenderId = _role == NetRole.Host && senderId.HasValue;

        if (TryHandleCombatRoute(line,senderId))return true;
        if (!RoomControl.Accepts(IsHost,line)) return true;
        if (line.StartsWith("ID|"))
        {
            if (_role == NetRole.Host)
                return true;

            var part = line["ID|".Length..];
            // Steam can resend the welcome for a single connection. A new
            // assignment needs a new connection and fresh per-seat state.
            if (!PartyLimits.GuestDigit(part)) return false;
            int assigned = part[0] - '0';
            lock (_sync)
            {
                if (ID != 0) return ID == assigned;
                ID = assigned;
                _hasRemote = true;
                _connectedClientCount = 1;
                if (_primaryRemoteId == 0)
                    _primaryRemoteId = 1;
            }
            _log.Information("[NetNode] Assigned ID {Id}", ID);
            if (!_useSteamTransport)
            {
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:client-connected", () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    LobbySession.SetRole(_role);
                    LobbySession.NotifyRemoteConnected(_role);
                });
            }
            return true;
        }

        if(line.StartsWith("ROOMPLAN|",StringComparison.Ordinal))
        {
            ReceiveLobbyPlan(line[9..]);
            return true;
        }
        if(line.StartsWith("ROOMDLC|",StringComparison.Ordinal))
            return IsHost || RoomDlc.Parse(line[8..],out int content) && ReceiveContent(content);

        if (line.StartsWith("WELCOME", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Client)return true;
            if (RejectIncompatiblePeer(line, "WELCOME"))return false;
            var welcome=line.Split('|');
            if(welcome.Length==4 && (!RoomDlc.Parse(welcome[3],out int required) || !ReceiveContent(required)))
                return false;
            lock (_sync) _hasRemote = true;
            return true;
        }

        if (line.StartsWith("HELLO", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Client)
                return true;

            if (RejectIncompatiblePeer(line, "HELLO"))
                return false;

            // A three-field diagnostic peer advertises only the base game.
            var hello=line.Split('|');
            int installed=0;
            if(hello.Length==4 && !RoomDlc.Parse(hello[3],out installed))return false;
            if (!senderId.HasValue || !CompleteHostHandshake(senderId.Value,installed))return false;

            lock (_sync) _hasRemote = true;
            if (_role == NetRole.Host && _useSteamTransport && senderId.HasValue)
            {
                SteamClientConnection? steamConnection = null;
                lock (_clientsLock)
                {
                    _steamClients.TryGetValue(senderId.Value, out steamConnection);
                }

                if (steamConnection != null)
                    _ = Task.Run(() => SendInitialStateToSteamClient(steamConnection, forceSend: true));
            }
            return true;
        }

        if (line.Equals("PING", StringComparison.OrdinalIgnoreCase))
        {
            lock (_sync) _hasRemote = true;
            return true;
        }

        if(line.StartsWith(RushDraft.Tag,StringComparison.Ordinal))
        {
            ReceiveRushDraft(line,senderId);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.CommitTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.CommitTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchCommitPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.AckTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.AckTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchAckPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.ExecuteTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.ExecuteTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchExecutePayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.QueuedTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.QueuedTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchQueuedPayload(payload,senderId??0,CombatPlayerLease(senderId??0));
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.ReadyTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.ReadyTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLevelReadyPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.CancelTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.CancelTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchCancelPayload(payload);
            return true;
        }

        if (line.StartsWith("SEED|", StringComparison.Ordinal))
        {
            var partsSeed = line.Split('|');
            if (partsSeed.Length >= 4 &&
                int.TryParse(partsSeed[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) &&
                int.TryParse(partsSeed[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostSeed))
            {
                var launchKind = partsSeed[3];
                lock (_sync) _hasRemote = true;
                RunLaunchFlow.ReceiveHostRunSeed(sequence, hostSeed, launchKind);
                _log.Information(
                    "[NetNode] Received host run seed seq={Sequence} seed={Seed} launch={LaunchKind}",
                    sequence,
                    hostSeed,
                    launchKind);
            }
            else
            {
                _log.Warning("[NetNode] Malformed SEED line: \"{line}\"");
            }
            return true;
        }

        if (line.StartsWith("RESTART|", StringComparison.Ordinal))
        {
            if (_role==NetRole.Client && TryReadRestart(line,out int restartSeed,out long recipeFloor))
            {
                lock (_sync) _hasRemote = true;
                RunLaunchFlow.ReceiveHostRunRestart(restartSeed,recipeFloor);
            }
            else
            {
                _log.Warning("[NetNode] Malformed RESTART line: \"{line}\"");
            }

            return true;
        }

        if (line.StartsWith("HXSYNC|", StringComparison.Ordinal))
        {
            var payload = line["HXSYNC|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveSerializerSync(payload);
            return true;
        }

        if (line.StartsWith("BOSSRUNE|", StringComparison.Ordinal))
        {
            var payload = line["BOSSRUNE|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveBossRune(payload);
            return true;
        }

        if (line.StartsWith("BOSSRUNE_UPDATE_CELLS|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["BOSSRUNE_UPDATE_CELLS|".Length..].Trim();
            if (TryParseInterBossRuneUpdateCellsPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    _pendingBossRuneUpdateCells.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                {
                    forwardLine =
                        $"BOSSRUNE_UPDATE_CELLS|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{(ev.Add ? 1 : 0)}|{ev.LevelId}\n";
                }
            }
            return true;
        }

        if (line.StartsWith("USER|"))
        {
            var payload = line["USER|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var username);
            forwardLine=RecordName(effectiveId,senderId,username);
            return true;
        }

        if (line.StartsWith("READY|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["READY|".Length..];
            var parts = payload.Split('|');
            if (parts.Length >= 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedReadyId))
            {
                var effectiveId = forceSenderId ? senderId : parsedReadyId;
                if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
                {
                    var ready = string.Equals(parts[1], "1", StringComparison.Ordinal);
                    lock (_sync)
                    {
                        var state = GetOrCreateRemoteLocked(effectiveId.Value);
                        state.Ready = ready;
                        state.HasRemote = true;
                        _hasRemote = true;
                        if (_primaryRemoteId == 0)
                            _primaryRemoteId = effectiveId.Value;
                    }

                    ReadySync.ReceiveRemoteReady(effectiveId.Value, ready);

                    if (_role == NetRole.Host && senderId.HasValue)
                        forwardLine = BuildReadyLine(effectiveId.Value, ready);
                }
            }

            return true;
        }

        if (line.StartsWith("COOPID|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["COOPID|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var coopPayload);
            if (forceSenderId)
                effectiveId = senderId;

            ParseCoopStatePayload(coopPayload, out var coopId, out var hasContinueSave);
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.CoopId = coopId;
                    state.HasContinueSave = hasContinueSave;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                CoopIdentity.ReceiveRemoteCoopState(effectiveId.Value, coopId, hasContinueSave);

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildCoopStateLine(effectiveId.Value, coopId, hasContinueSave);
            }

            return true;
        }

        if (line.StartsWith("LAUNCHMODE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["LAUNCHMODE|".Length..];
            var parts = payload.Split('|');
            if (parts.Length >= 6 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var actionValue))
            {
                var custom = string.Equals(parts[1], "1", StringComparison.Ordinal);
                var streamEnabled = string.Equals(parts[2], "1", StringComparison.Ordinal);
                var newCoopWorldPrepared = string.Equals(parts[3], "1", StringComparison.Ordinal);
                var coopId = SanitizeProtocolToken(parts[4], 128);
                var hostHasContinueSave = string.Equals(parts[5], "1", StringComparison.Ordinal);

                lock (_sync)
                    _hasRemote = true;

                RunLaunchFlow.ReceiveLaunchMode(
                    actionValue,
                    custom,
                    streamEnabled,
                    newCoopWorldPrepared,
                    coopId,
                    hostHasContinueSave);
            }
            else
            {
                _log.Warning("[NetNode] Malformed LAUNCHMODE line: \"{line}\"", line);
            }

            return true;
        }

        if(line.StartsWith("CTMAP|",StringComparison.Ordinal))
        {
            if(_role==NetRole.Client && line.Length<960000)
            {
                int end=line.IndexOf('|',6);
                if(end>6 && end<10 && int.TryParse(line.AsSpan(6,end-6),out int peer) && peer==id)
                    Interlocked.Exchange(ref travelPacket,line[(end+1)..].TrimEnd('\r','\n'));
            }
            return true;
        }
        if (line.StartsWith("CT1|", StringComparison.Ordinal))
        {
            if (line.Length <= 512 && (_role != NetRole.Host || (senderId is >= 2 and <= PartyLimits.MaxPlayers && IsHostClientHandshakeComplete(senderId.Value))))
            {
                string body = line[4..].TrimEnd('\r','\n');
                PendingRescue?.Admit(line, body);
                QueueTogether(_role == NetRole.Host ? senderId!.Value : 1, body);
            }
            return true;
        }

        if (line.StartsWith("LOBBYSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["LOBBYSTATE|".Length..];
            forwardLine=ReceiveLobbyHeartbeat(payload,senderId);
            return true;
        }

        // Old host catalogs must never be interpreted as data for a local slot.
        if (line.StartsWith("RUNEPROG|", StringComparison.OrdinalIgnoreCase)) return true;

        if (line.StartsWith("HPMULT|", StringComparison.Ordinal))
        {
            if (RoomHealth.TryRead(line.AsSpan("HPMULT|".Length),out var health))
            {
                lock (_sync)
                {
                    if (_disposed) return true;
                    if(!health.NewerThan(_roomHealth))return true;
                    _roomHealth = health;
                    Volatile.Write(ref _combatRuleRevision,health.Revision);
                    _hasRemote = true;
                }
                if(IsCurrentNetworkSession())LobbySession.RequestLobbyMenuRefresh();
            }
            return true;
        }

        if (line.StartsWith("LDESC|", StringComparison.Ordinal))
        {
            var payload = line["LDESC|".Length..];
            lock (_sync) _hasRemote = true;
            LobbySession.ReceiveLevelDesc(payload);
            return true;
        }

        if (line.StartsWith("WRECIPE|",StringComparison.Ordinal))
        {
            if(_role==NetRole.Client)ReceiveNativeWorldRecipe(line[8..]);
            return true;
        }

        if (line.StartsWith("WRECIPEREQ|",StringComparison.Ordinal))
        {
            if(_role==NetRole.Host && senderId is >1 && IsHostClientHandshakeComplete(senderId.Value))ResendNativeWorldRecipe(line[11..]);
            return true;
        }

        if (line.StartsWith("LSEED|", StringComparison.Ordinal))
        {
            if(_role!=NetRole.Client)return true;
            var payload = line["LSEED|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveLevelSeed(payload);
            return true;
        }

        if (line.StartsWith("LGRAPH|", StringComparison.Ordinal))
        {
            if(_role!=NetRole.Client)return true;
            var payload = line["LGRAPH|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveLevelGraph(payload);
            return true;
        }

        if (line.StartsWith("SKIN|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["SKIN|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var skin);
            skin = ClampProtocolText(skin, MaxIdentityFieldChars);
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                int primaryId;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Skin = skin;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                    primaryId = _primaryRemoteId;
                }

                var skinId = effectiveId.Value;
                var skinValue = skin;
                MainThreadPump.EnqueueMainThreadCoalesced(string.Create(CultureInfo.InvariantCulture, $"net:skin:{skinId}"), () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    try
                    {
                        ModEntry.SetClientSkin(skinId, skinValue);
                        if (skinId == primaryId)
                            GameDataSync.ReceiveHeroSkin(skinValue);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning("[NetNode] Failed to handle hero skin: {msg}", ex.Message);
                    }
                });

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("SKIN", effectiveId.Value, skin);
            }
            return true;
        }

        if (line.StartsWith("HEAD|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["HEAD|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var skinHead);
            skinHead = ClampProtocolText(skinHead, MaxIdentityFieldChars);
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                int primaryId;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Head = skinHead;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                    primaryId = _primaryRemoteId;
                }

                var headId = effectiveId.Value;
                var headSkinValue = skinHead;
                MainThreadPump.EnqueueMainThreadCoalesced(string.Create(CultureInfo.InvariantCulture, $"net:head:{headId}"), () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    try
                    {
                        ModEntry.SetClientHeadSkin(headId, headSkinValue);
                        if (headId == primaryId)
                            GameDataSync.ReceiveHeroHeadSkin(headSkinValue);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning("[NetNode] Failed to handle hero skin: {msg}", ex.Message);
                    }
                });

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("HEAD", effectiveId.Value, skinHead);
            }
            return true;
        }

        if (line.StartsWith("GEN|", StringComparison.Ordinal))
        {
            var payload = line["GEN|".Length..];
            lock (_sync) _hasRemote = true;
            LobbySession.ReceiveGeneratePayload(payload);
            return true;
        }

        if (line.StartsWith("CGDATA|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["CGDATA|".Length..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveCustomGameData(payload);
            return true;
        }

        if (line.StartsWith("LEVEL|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["LEVEL|".Length..];
            var partsLevel = payload.Split('|', 3);
            int? parsedId = null;
            if (partsLevel.Length > 1)
            {
                if (partsLevel.Length != 2 ||
                    !int.TryParse(partsLevel[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seat) ||
                    seat is < 1 or > PartyLimits.MaxPlayers) return true;
                parsedId = seat;
            }
            var levelValue = partsLevel[^1];
            if (string.IsNullOrWhiteSpace(levelValue) || levelValue.Length > MaxIdentityFieldChars) return true;
            var effectiveId = forceSenderId ? senderId : parsedId ?? senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    // LEVEL is sent during map generation. It is not a position packet.
                    // Never let the next map inherit a coordinate from the previous one.
                    if (!string.Equals(state.LevelId,levelValue,StringComparison.Ordinal))
                    {
                        state.HasPosition = false;
                        state.HasRoom = state.HasAnim = state.HasHeadAnim = false;
                        state.RoomLevelId = null;
                        state.RoomId = null;
                        // Keep LastPositionSequence to reject reordered Steam packets.
                    }
                    state.LevelId = levelValue;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                // Other guests must also retire this player's old pose before the next coordinate.
                if (forceSenderId)
                    forwardLine = BuildTaggedLine("LEVEL", effectiveId.Value, levelValue);
            }
            return true;
        }

        if (line.StartsWith("ZROOM|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["ZROOM|".Length..];
            if (!TryParseRoomPayload(payload, out var parsedId, out var roomLevelValue, out var roomIdValue))
                return true;
            var effectiveId = forceSenderId ? senderId : parsedId ?? senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.RoomLevelId = roomLevelValue;
                    state.RoomId = roomIdValue;
                    state.HasRoom = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildRoomLine(effectiveId.Value, roomLevelValue, roomIdValue);
            }
            return true;
        }

        if (line.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseAnimPayload(payload, out var parsedId, out var animName, out var q, out var gFlag);
            var effectiveId = parsedId ?? senderId;
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Anim = animName;
                    state.AnimQueue = q;
                    state.AnimG = gFlag;
                    state.HasAnim = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildAnimLine(effectiveId.Value, animName, q, gFlag);
            }
            return true;
        }


        if (line.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseHeadAnimPayload(payload, out var parsedId, out var animName);
            var effectiveId = parsedId ?? senderId;
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.HeadAnim = animName;
                    state.HasHeadAnim = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildHeadAnimLine(effectiveId.Value, animName);
            }
            return true;
        }

        if (line.StartsWith("INV|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            if (!TryParseWeaponPayload(payload, false, out var parsedId, out var kind, out var slot,
                    out var permanentId, out var ammo, out _)) return true;
            var effectiveId = forceSenderId ? senderId : parsedId ?? senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.WeaponKind = kind;
                    state.WeaponSlot = slot;
                    state.WeaponPermanentId = permanentId;
                    state.WeaponAmmo = ammo ?? int.MinValue;
                    state.HasWeaponUpdate = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildWeaponLine("INV", effectiveId.Value, kind, slot, permanentId, ammo);
            }
            return true;
        }

        if (line.StartsWith("ATK|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            if (!TryParseWeaponPayload(payload, true, out var parsedId, out var kind, out var slot,
                    out var permanentId, out var ammo, out var action)) return true;
            var effectiveId = forceSenderId ? senderId : parsedId ?? senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    _pendingAttacks.AddBounded(new RemoteAttack(effectiveId.Value, kind, slot, permanentId, ammo, action));
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildAttackLine(effectiveId.Value, kind, slot, permanentId, ammo, action);
            }
            return true;
        }

        if (line.StartsWith("HP|", StringComparison.OrdinalIgnoreCase))
        {
            if (!PlayerHealthFrame.TryParse(line.AsSpan(3), out var parsedId, out var health))
                return true;
            var effectiveId = forceSenderId ? senderId : parsedId ?? senderId;
            if (effectiveId is >= 1 and <= PartyLimits.MaxPlayers)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Life = health.Life;
                    state.MaxLife = health.MaxLife;
                    state.Lif = health.Lif;
                    state.BonusLife = health.BonusLife;
                    state.Recover = health.Recover;
                    state.HealthReceivedMs = Environment.TickCount64;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = health.Encode(effectiveId.Value);
            }
            return true;
        }

        // Mob traffic is pure parse + enqueue and never touches the Haxe runtime, so it is handled
        // by one shared core that both this ordered main-thread path and the network-thread fast
        // path can call. Whichever path reaches a given line first is the only one that runs it.
        if (TryHandleMobTrafficLineCore(line, senderId, forceSenderId, out var mobForwardLine))
        {
            forwardLine = mobForwardLine;
            return true;
        }

        if (line.StartsWith("SPAWNANCHOR|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var parts = line["SPAWNANCHOR|".Length..].Split('|');
            if (parts.Length >= 3 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var anchorCx) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var anchorCy))
            {
                var anchorLevel = ClampProtocolText(parts[2], MaxIdentityFieldChars);
                lock (_sync)
                {
                    _latestHostSpawnAnchor = new HostSpawnAnchor(anchorCx, anchorCy, anchorLevel);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("EXITCOMMIT|", StringComparison.OrdinalIgnoreCase))
        {
            // Host-authored transition decision. A client must never originate one, and the host
            // must never adopt one: accepting a client-origin commit would let a peer drag the
            // whole party through a door it alone decided on.
            if (_role == NetRole.Host)
                return true;

            var payload = line["EXITCOMMIT|".Length..];
            if (TryParseExitCommitPayload(payload, out var commit))
            {
                lock (_sync)
                {
                    _pendingExitTransitionCommits.AddBounded(commit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("EXITREADY|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["EXITREADY|".Length..];
            if (TryParseExitReadyPayload(payload, senderId, forceSenderId, out var state))
            {
                lock (_sync)
                {
                    _pendingExitReadyStates.AddBounded(state);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildExitReadyLine(state);
            }
            return true;
        }

        if (line.StartsWith("PDOWN|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["PDOWN|".Length..];
            if (TryParsePlayerDownPayload(payload, senderId, forceSenderId, out var state))
            {
                lock (_sync)
                {
                    _pendingPlayerDownStates.AddBounded(state);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildPlayerDownLine(state);
            }
            return true;
        }

        if (line.StartsWith("PREVIVE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["PREVIVE|".Length..];
            if (TryParsePlayerRevivePayload(payload, senderId, forceSenderId, out var request))
            {
                lock (_sync)
                {
                    _pendingPlayerReviveRequests.AddBounded(request);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildPlayerReviveLine(request);
            }
            return true;
        }

        // Retired before decoding. Old positional packets must not re-enter
        // gameplay even when a cached transport is draining after a reconnect.
        if (line.StartsWith("BOSSCINE|",StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("BOSSHEROTELE|",StringComparison.OrdinalIgnoreCase)) return true;

        if (line.StartsWith("INTERDOOR|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERDOOR|".Length..];
            if (TryParseInterDoorPayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterDoorEvents.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERDOOR|{ev.UserId}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.Action}|{(ev.Broken ? 1 : 0)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERELEV|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERELEV|".Length..];
            if (TryParseInterElevatorPayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterElevatorEvents.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                {
                    forwardLine =
                        $"INTERELEV|{ev.UserId.ToString(CultureInfo.InvariantCulture)}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.Sequence.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
                }
            }
            return true;
        }

        if (line.StartsWith("INTERELEVSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERELEVSTATE|".Length..];
            if (TryParseInterElevatorStatePayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterElevatorStateEvents.AddBounded(ev with {Connection=InteractionLease(ev.UserId)});
                    _hasRemote = true;
                }

                // Client messages request a stop. Only the host publishes car positions.
            }
            return true;
        }

        if (line.StartsWith("INTERPLATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERPLATE|".Length..];
            if (TryParseInterPressurePlatePayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterPressurePlateEvents.AddBounded(ev with {Connection=InteractionLease(ev.UserId)});
                    _hasRemote = true;
                }

                // A RushTier edge is a request: the host publishes the one accepted
                // native selection after resolving its hotel. Never relay an unconfirmed choice.
                if (_role==NetRole.Host && senderId.HasValue && ev.Kind!=InterActivatorKind.RushTier &&
                    BuildInterPressurePlateLine(ev) is {} relay) forwardLine=relay+"\n";
            }
            return true;
        }

        if (line.StartsWith("INTERCHEST|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERCHEST|".Length..];
            if (TryParseInterTreasureChestPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterTreasureChestEvents.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERCHEST|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERVINELADDER|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERVINELADDER|".Length..];
            if (TryParseInterVineLadderPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterVineLadderEvents.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERVINELADDER|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERTELEPORT|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERTELEPORT|".Length..];
            if (TryParseInterTeleportPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterTeleportEvents.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERTELEPORT|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERBREAK|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERBREAK|".Length..];
            if (TryParseInterBreakableGroundPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterBreakableGroundEvents.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERBREAK|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERPORTAL|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERPORTAL|".Length..];
            if (TryParseInterPortalPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    _pendingInterPortalEvents.AddBounded(ev);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERPORTAL|{ev.Action}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.Equals("DIED", StringComparison.OrdinalIgnoreCase))
        {
            // Legacy room-wide instruction. A member can only announce their own
            // PDOWN state. Never turn a peer's death into a party-wide command.
            if (_role == NetRole.Client && IsCurrentNetworkSession())
                GameDataSync.TriggerRemoteDeath(this);
            return true;
        }

        if (line.Equals("KICK", StringComparison.Ordinal))
        {
            return false;
        }

        if (line.Equals("BYE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (TryParsePositionLine(line, senderId, out var remoteId, out var cx, out var cy, out var dir, out var hasDir, out var positionLevelId, out var positionSequence))
        {
            if (forceSenderId && senderId.HasValue)
                remoteId = senderId.Value;
            if (remoteId is < 1 or > PartyLimits.MaxPlayers ||
                !PositionWire.Valid(cx,cy,positionLevelId,positionSequence)) return true;
            int forwardDir = dir;
            lock (_sync)
            {
                var state = GetOrCreateRemoteLocked(remoteId);

                // Steam movement uses the intentionally-unreliable realtime channel, which may
                // deliver an older packet after the player has already crossed a passage. Without
                // an ordering fence that old coordinate could win and briefly place the remote
                // shell inside geometry from the new world. Protocol 19 position packets carry a
                // monotonic sender sequence; ignore any packet older than the last accepted one.
                if (!PositionWire.Newer(positionSequence,state.LastPositionSequence))
                    return true;
                state.LastPositionSequence = positionSequence;

                var prevX = state.X;
                var hadRemote = state.HasRemote;
                state.X = cx;
                state.Y = cy;
                state.HasPosition = true;
                state.PositionReceivedMs = Environment.TickCount64;
                if (!string.IsNullOrWhiteSpace(positionLevelId))
                    state.LevelId = ClampProtocolText(positionLevelId, MaxIdentityFieldChars);
                if (hasDir)
                {
                    state.Dir = dir;
                }
                else if (hadRemote && cx != prevX)
                {
                    state.Dir = cx < prevX ? -1 : 1;
                }
                state.HasRemote = true;
                _hasRemote = true;
                if (_primaryRemoteId == 0)
                    _primaryRemoteId = remoteId;
                forwardDir = state.Dir;
                // A surviving guest observes this host for the entire session.
                // Slot reuse resets only the client's inbound sequence. Number
                // accepted forwards on the host, under the same ordering lock.
                if (forceSenderId)
                    positionSequence = Interlocked.Increment(ref _nextPositionSequence);
            }
            if (_role == NetRole.Host && senderId.HasValue)
                forwardLine = BuildPosLine(remoteId, cx, cy, forwardDir, positionLevelId, positionSequence);
        }

        return true;
    }
}
