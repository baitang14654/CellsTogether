using System.Globalization;
using dc;
using dc.en;
using dc.hl.types;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Mobs.Levelinit;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {

        private static VolleySnapshot? ConsumeIncomingHostMobStates(NetNode net)
        {
            if (!net.TryConsumeMobStates(out var states))
                return null;

            try
            {
                MobSyncTrace.LogRecvStates("hostStatesFromHost", states);
                if (IsSyncQuiescedForTransition())
                    return null;
                return ApplyIncomingHostMobStates(states,withAttacks:true);
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        private static void ConsumeIncomingHostMobMoves(NetNode net)
        {
            if (!net.TryConsumeMobMoves(out var moves))
                return;

            try
            {
                MobSyncTrace.LogRecvMoves("hostMovesFromHost", moves);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingHostMobMoves(moves);
            }
            finally
            {
                NetNode.ReleaseConsumedList(moves);
            }
        }

        private static void ConsumeIncomingClientMobStates(NetNode net)
        {
            if (!net.TryConsumeMobStates(out var states))
                return;

            try
            {
                MobSyncTrace.LogRecvStates("clientAffectFromClient", states);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingClientMobStatesOnHost(states);
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        private static void ApplyIncomingClientMobStatesOnHost(IReadOnlyList<NetNode.MobStateSnapshot> states)
        {
            if (states == null || states.Count == 0)
                return;

            s_clientAffectAppliesScratch.Clear();
            s_latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                // Queues append chunked packets. Process newest-to-oldest and accept one state
                // per sync id so a delayed older chunk cannot overwrite the latest affect state.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    if (!ShouldAcceptPacketGenerationLocked(state.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!s_latestPacketSyncIdsScratch.Add(state.Index))
                        continue;

                    if (CheckRetired(state.Index)) continue;
                    var mob = ResolveMobBySyncIdLocked(state.Index);
                    if (mob == null)
                        continue;
                    if (string.IsNullOrEmpty(state.StatePayload))
                        continue;

                    s_clientAffectAppliesScratch.Add(new PendingClientAffectApply(state.Index, mob, state.StatePayload));
                }
            }

            LogRejectedPacketGeneration("clientStateOnHost", rejectedCount, rejectedGeneration);
            s_latestPacketSyncIdsScratch.Clear();

            for (int i = 0; i < s_clientAffectAppliesScratch.Count; i++)
            {
                var entry = s_clientAffectAppliesScratch[i];
                ApplyClientReportedAffectStateOnHost(entry.SyncId, entry.Mob, entry.StatePayload);
            }

            s_clientAffectAppliesScratch.Clear();
        }

        private static void ApplyClientReportedAffectStateOnHost(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;
            if (BossSyncHelpers.IsBossMob(mob))
                return;

            if (!TryDecodeStatePayloadFromWire(wirePayload, out var payload))
                return;

            lock (Sync)
            {
                if (hostLastAppliedClientAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, payload, StringComparison.Ordinal))
                {
                    return;
                }

                hostLastAppliedClientAffectPayloadBySyncId[mobSyncId] = payload;
            }

            // Client status reports are not authoritative over the host's complete affect list.
            // Track only affects that this client path actually created, so an empty/different client
            // payload cannot prune native elite phase, invulnerability, stun or mutation state.
            ApplyClientOwnedAffectPayloadOnHost(mobSyncId, mob, payload);
        }

        private static void ApplyClientOwnedAffectPayloadOnHost(int mobSyncId, Mob mob, string payload)
        {
            if (mob == null || mob.destroyed || mobSyncId < 0)
                return;

            var desired = ParseAffectStatePayload(payload);
            HashSet<int>? previousOwned;
            lock (Sync)
            {
                hostClientOwnedAffectIdsByMob.TryGetValue(mob, out previousOwned);
            }

            // The common path is an unchanged or empty owned-affect set. Avoid copying two
            // HashSets for every client state packet; the dictionary value is replaced, never
            // mutated in place, so it is safe to inspect it outside the lock.
            if (previousOwned == null || previousOwned.Count == 0)
                return;

            HashSet<int>? nextOwned = null;
            foreach (var affectId in previousOwned)
            {
                if (desired.Contains(affectId))
                    continue;

                nextOwned ??= new HashSet<int>(previousOwned);
                try
                {
                    mob.removeAllAffects(affectId);
                    nextOwned.Remove(affectId);
                }
                catch
                {
                    // Keep ownership if removal failed so a later state can retry safely.
                }
            }

            // No differences means no dictionary write and no allocation.
            if (nextOwned == null)
                return;

            // Do not create new host affects from client presence reports. Client combat prediction
            // previously called setAffectS(..., 99999) here and permanently froze mobs after hits
            // during charge/attack (both peers). Host already applies damage via MOBHIT.

            lock (Sync)
            {
                if (nextOwned.Count > 0)
                    hostClientOwnedAffectIdsByMob[mob] = nextOwned;
                else
                    hostClientOwnedAffectIdsByMob.Remove(mob);
            }
        }

        private static bool ShouldAcceptHostPositionFrameLocked(int syncId, double incomingFrame, bool forceWhenUntimed)
        {
            if (syncId < 0)
                return false;

            if (!double.IsFinite(incomingFrame) || incomingFrame <= 0.0)
            {
                if (forceWhenUntimed || !clientLastAcceptedHostPositionFrameBySyncId.ContainsKey(syncId))
                    return true;
                return false;
            }

            if (clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out var lastFrame) &&
                incomingFrame + 0.001 < lastFrame)
            {
                return false;
            }

            if (!clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out lastFrame) || incomingFrame > lastFrame)
                clientLastAcceptedHostPositionFrameBySyncId[syncId] = incomingFrame;
            return true;
        }

        private static readonly Dictionary<int, NetNode.MobStateSnapshot> pendingHostStates = new();

        private static VolleySnapshot? ApplyIncomingHostMobStates(IReadOnlyList<NetNode.MobStateSnapshot> states,
            bool withAttacks=false)
        {
            if (states == null || states.Count == 0)
                return null;
            VolleySnapshot? snapshot=null;

            s_hostStateAppliesScratch.Clear();
            s_usedTrackedMobsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();

                // A stalled client can receive a full snapshot followed by several
                // deltas in one tick. Fold them before resolving bodies. Dropping
                // by arrival order alone loses both damage and omitted metadata.
                pendingHostStates.Clear();
                for (int i = 0; i < states.Count; i++)
                {
                    var row = states[i];
                    if (!ShouldAcceptPacketGenerationLocked(row.Generation, ref rejectedCount, ref rejectedGeneration) ||
                        IsFinalDeath(row.Generation, row.Index)) continue;
                    if ((row.Time > 0 || row.Life > 0) && row.Time < lastFullTime.GetValueOrDefault(row.Index))
                        continue;
                    pendingHostStates[row.Index] = pendingHostStates.TryGetValue(row.Index, out var previous)
                        ? previous.WithDelta(row) : row;
                }

                // Preserve reverse arrival order between distinct entities.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    if (states[i].Generation != s_levelIdentityToken ||
                        !pendingHostStates.Remove(states[i].Index, out var state)) continue;
                    if (!string.IsNullOrWhiteSpace(state.Type))
                        hostMobTypeBySyncId[state.Index] = state.Type;
                    if (state.Time > 0 && state.Life > 0) lastFullTime[state.Index] = state.Time;
                    var effectiveState = state;
                    if (string.IsNullOrWhiteSpace(effectiveState.Type) &&
                        hostMobTypeBySyncId.TryGetValue(state.Index, out var cachedType) &&
                        !string.IsNullOrWhiteSpace(cachedType))
                    {
                        effectiveState = new NetNode.MobStateSnapshot(
                            state.Index, state.X, state.Y, state.Dir, state.Life, state.MaxLife,
                            state.AnimPayload, cachedType, state.StatePayload, state.Generation,
                            state.Time, state.Dx, state.Dy);
                    }

                    var mob = ResolveTrackedMobForIncomingStateLocked(effectiveState, s_usedTrackedMobsScratch);
                    if (mob == null)
                    {
                        if (state.Life>0) NoteMissing(state.Index);
                        s_diagMissingSyncPackets++;
                        LogFocusSyncLifecycleLocked(state.Index, "STATE_DROP", "resolve_null");
                        continue;
                    }
                    if (state.Index == ClientFocusDesyncSyncId && MobSyncTrace.Enabled)
                        LogFocusSyncLifecycleLocked(state.Index, "STATE_APPLY", $"life={state.Life}");
                    if (state.Life > 0)
                        s_clientMobLifecycle.MarkActive(state.Generation, state.Index);

                    s_usedTrackedMobsScratch.Add(mob);
                    var incomingDir = NormalizeDir(state.Dir);
                    clientLastReportedMobLife[mob] = state.Life;
                    clientAuthoritativeStateSeenSyncIds.Add(state.Index);

                    var hasPreviousTarget = clientMobTargets.TryGetValue(mob, out var previousTarget);
                    var positionFresh = ShouldAcceptHostPositionFrameLocked(
                        state.Index,
                        state.Time,
                        forceWhenUntimed: !hasPreviousTarget || state.Life <= 0);
                    // lastFullTime already rejects stale full snapshots. A newer
                    // MOBMOVE carries no effect bits and cannot cancel a reveal.
                    bool effectsFresh = positionFresh ||
                        (hasPreviousTarget && state.Time > 0 && state.Life > 0 && !BossSyncHelpers.IsBossMob(mob));
                    s_hostStateAppliesScratch.Add(new PendingHostStateApply(
                        state.Index,
                        mob,
                        state.Life,
                        state.MaxLife,
                        positionFresh ? incomingDir : 0,
                        effectsFresh ? state.StatePayload ?? string.Empty : string.Empty,
                        state.Time));
                    if (!positionFresh && hasPreviousTarget)
                    {
                        if (effectsFresh && TryDecodeStatePayloadFromWire(state.StatePayload, out var effects))
                            clientMobTargets[mob] = previousTarget.WithStatus(state.Life, state.MaxLife, effects);
                        continue;
                    }

                    var mergedAnimPayload = state.AnimPayload ?? string.Empty;
                    var hasExplicitStatePayload = TryDecodeStatePayloadFromWire(state.StatePayload, out var mergedStatePayload);
                    if (hasPreviousTarget)
                    {
                        if (string.IsNullOrEmpty(mergedAnimPayload))
                            mergedAnimPayload = previousTarget.AnimPayload;
                        if (!hasExplicitStatePayload)
                            mergedStatePayload = previousTarget.StatePayload;
                    }

                    // See ApplyIncomingHostMobMoves: the horizontal snap flag must not persist
                    // across packets or interpolation dies after the first teleport. Vertical
                    // snap stays latched only while no horizontal teleport is also in flight.
                    var forcePositionSnap =
                        ShouldForceClientMobPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            state.X,
                            state.Y,
                            state.AnimPayload);
                    var forceVerticalPositionSnap =
                        (hasPreviousTarget && previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                        ShouldForceClientMobVerticalPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            state.X,
                            state.Y,
                            state.AnimPayload,
                            state.Dy);

                    var hasAuthoritativeStatePayload =
                        hasExplicitStatePayload ||
                        (hasPreviousTarget && previousTarget.HasAuthoritativeStatePayload);

                    clientMobTargets[mob] = new ClientMobState(
                        state.X,
                        state.Y,
                        incomingDir,
                        state.Life,
                        state.MaxLife,
                        mergedAnimPayload,
                        mergedStatePayload,
                        state.Time,
                        state.Dx,
                        state.Dy,
                        GetCurrentFrame(mob),
                        forcePositionSnap,
                        forceVerticalPositionSnap,
                        hasAuthoritativeStatePayload,
                        !hasPreviousTarget ? 0 : ReplicaGait.Step(previousTarget.Strides,
                            state.Time-previousTarget.Time,state.X-previousTarget.X,state.Y-previousTarget.Y,
                            state.Dx,state.Dy,forcePositionSnap || forceVerticalPositionSnap));
                }
            }

            LogRejectedPacketGeneration("hostStateOnClient", rejectedCount, rejectedGeneration);

            s_usedTrackedMobsScratch.Clear();

            for (int i = 0; i < s_hostStateAppliesScratch.Count; i++)
            {
                var entry = s_hostStateAppliesScratch[i];
                if (entry.Dir != 0)
                {
                    try { entry.Mob.dir = entry.Dir; } catch { }
                }
                if(entry.MaxLife>0 && (AcceptHostHpTime(entry.SyncId,entry.HostFrame) ||
                    entry.Life==0 && entry.HostFrame<=0 && !BossSyncHelpers.IsBossMob(entry.Mob)))
                {
                    if(entry.Life>0 || entry.Mob is not dc.en.mob.ThrowableMushroom body ||
                       !HoldFlyingHardyZero(body,entry.SyncId,entry.MaxLife))
                        ApplyAuthoritativeLifeState(entry.Mob, entry.Life, entry.MaxLife);
                }
                // Never postpone death, damage, registration, or ordinary
                // snapshots (including recovery and paused checkpoints).
                if(withAttacks && snapshot==null && VolleySnapshot.Hold(entry) is {} staged)
                    snapshot=staged;
                else ApplyAuthoritativeAffectState(entry.SyncId, entry.Mob, entry.StatePayload);
            }

            s_hostStateAppliesScratch.Clear();
            return snapshot;
        }

        private static void ApplyIncomingHostMobMoves(IReadOnlyList<NetNode.MobMoveSnapshot> moves)
        {
            if (moves == null || moves.Count == 0)
                return;

            s_latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();

                for (int i = moves.Count - 1; i >= 0; i--)
                {
                    var move = moves[i];
                    if (!ShouldAcceptPacketGenerationLocked(move.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!s_latestPacketSyncIdsScratch.Add(move.Index))
                        continue;

                    if (IsFinalDeath(move.Generation,move.Index)) continue;
                    var mob = ResolveTrackedMobBySyncIdLocked(move.Index);
                    if (mob == null && LobbySession.NetRef?.LocalSeat is {MotionOwner:>0})continue;
                    if (mob == null &&
                        TryRecoverTombstonedSyncIdLocked(move.Index, null, move.X, move.Y, out var moveRecovered) &&
                        moveRecovered != null)
                    {
                        mob = moveRecovered;
                    }
                    if (mob == null)
                    {
                        s_diagMissingSyncPackets++;
                        LogFocusSyncLifecycleLocked(move.Index, "MOVE_DROP", "resolve_null");
                        continue;
                    }
                    if (!AcceptResidentAction(mob,move.Index,move.Generation) ||
                        !ShouldAcceptHostPositionFrameLocked(move.Index, move.Time, forceWhenUntimed: false))
                        continue;

                    if (move.ResidentFocus != 0) ApplyResidentFocus(mob,move.ResidentFocus);
                    var mergedAnimPayload = move.AnimPayload ?? string.Empty;
                    if (clientMobTargets.TryGetValue(mob, out var previousTarget))
                    {
                        if (string.IsNullOrEmpty(mergedAnimPayload))
                            mergedAnimPayload = previousTarget.AnimPayload;

                        // ForcePositionSnap must describe THIS packet's discontinuity only.
                        // Carrying the previous flag forward (|=) pinned the mob to hard-snap on
                        // every subsequent frame after one teleport — permanently killing
                        // interpolation and making high-BC blink enemies stutter for the rest of
                        // the fight. The vertical flag is still latched (a fall-through recovery
                        // must persist until the mob is grounded), but the horizontal snap is
                        // recomputed fresh each packet.
                        var forcePositionSnap =
                            ShouldForceClientMobPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                move.X,
                                move.Y,
                                move.AnimPayload);
                        var forceVerticalPositionSnap =
                            (previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                            ShouldForceClientMobVerticalPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                move.X,
                                move.Y,
                                move.AnimPayload,
                                move.Dy);

                        clientMobTargets[mob] = new ClientMobState(
                            move.X,
                            move.Y,
                            NormalizeDir(move.Dir),
                            previousTarget.Life,
                            previousTarget.MaxLife,
                            mergedAnimPayload,
                            previousTarget.StatePayload,
                            move.Time,
                            move.Dx,
                            move.Dy,
                            GetCurrentFrame(mob),
                            forcePositionSnap,
                            forceVerticalPositionSnap,
                            previousTarget.HasAuthoritativeStatePayload,
                            ReplicaGait.Step(previousTarget.Strides,move.Time-previousTarget.Time,
                                move.X-previousTarget.X,move.Y-previousTarget.Y,move.Dx,move.Dy,
                                forcePositionSnap || forceVerticalPositionSnap));
                    }
                }
            }

            LogRejectedPacketGeneration("hostMoveOnClient", rejectedCount, rejectedGeneration);
            s_latestPacketSyncIdsScratch.Clear();
        }

        private static bool ShouldForceClientMobPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            string? animPayload)
        {
            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            return ShouldTreatMobMoveAsTeleport(sourceX, sourceY, targetX, targetY, animPayload);
        }

        private static bool ShouldForceClientMobVerticalPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            string? animPayload,
            double hostDy)
        {
            // Never vertically relocate a mob on the same packet that created/repaired its mapping.
            // Wait for an established target first so a distant same-type fallback cannot be placed
            // below the wrong floor.
            if (!hasPreviousTarget || !IsTeleportLikeAnimPayload(animPayload))
                return false;

            var hostVelocityYPx = ToPredictionPixelsPerFrame(hostDy);
            if (!double.IsFinite(hostVelocityYPx) ||
                System.Math.Abs(hostVelocityYPx) > ClientTeleportVerticalSnapMaxHostVerticalSpeedPx)
            {
                return false;
            }

            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            // Every confirmed gravity-mob teleport receives the safe-above-floor landing path,
            // including mostly horizontal teleports. Keeping the client's old Y while moving to a
            // different floor profile is what allowed the entity to start inside solid tiles.
            var horizontalDelta = System.Math.Abs(targetX - sourceX);
            var verticalDelta = System.Math.Abs(targetY - sourceY);
            return verticalDelta >= ClientTeleportVerticalSnapMinimumDeltaPx ||
                   horizontalDelta >= ClientTeleportAnimSnapDistancePx;
        }

        private static bool TryGetClientMobSnapSource(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            out double sourceX,
            out double sourceY)
        {
            sourceX = 0.0;
            sourceY = 0.0;
            if (mob == null || !double.IsFinite(targetX) || !double.IsFinite(targetY))
                return false;

            if (hasPreviousTarget)
            {
                // Prefer the mob's ACTUAL rendered position as the teleport source. The last
                // target may not have been reached yet (grounded mobs converge over several
                // frames), so measuring from the target under-reports the real visual jump and
                // can miss a blink that happens mid-correction. Fall back to the previous target
                // only when the live position is unreadable.
                double liveX, liveY;
                try
                {
                    liveX = GetWorldX(mob);
                    liveY = GetWorldY(mob);
                }
                catch
                {
                    liveX = double.NaN;
                    liveY = double.NaN;
                }

                if (double.IsFinite(liveX) && double.IsFinite(liveY))
                {
                    // Use whichever source is FARTHER from the target, so neither a lagging
                    // render position nor a stale target can hide a genuine discontinuity.
                    var targetToPrevSq =
                        (previousTarget.X - targetX) * (previousTarget.X - targetX) +
                        (previousTarget.Y - targetY) * (previousTarget.Y - targetY);
                    var targetToLiveSq =
                        (liveX - targetX) * (liveX - targetX) +
                        (liveY - targetY) * (liveY - targetY);

                    if (targetToLiveSq >= targetToPrevSq)
                    {
                        sourceX = liveX;
                        sourceY = liveY;
                    }
                    else
                    {
                        sourceX = previousTarget.X;
                        sourceY = previousTarget.Y;
                    }
                }
                else
                {
                    sourceX = previousTarget.X;
                    sourceY = previousTarget.Y;
                }
            }
            else
            {
                try
                {
                    sourceX = GetWorldX(mob);
                    sourceY = GetWorldY(mob);
                }
                catch
                {
                    return false;
                }
            }

            return double.IsFinite(sourceX) && double.IsFinite(sourceY);
        }

        private static bool ShouldTreatMobMoveAsTeleport(
            double sourceX,
            double sourceY,
            double targetX,
            double targetY,
            string? animPayload)
        {
            if (!double.IsFinite(sourceX) || !double.IsFinite(sourceY) ||
                !double.IsFinite(targetX) || !double.IsFinite(targetY))
            {
                return false;
            }

            var dx = targetX - sourceX;
            var dy = targetY - sourceY;
            var absDx = System.Math.Abs(dx);
            var absDy = System.Math.Abs(dy);
            var distanceSq = dx * dx + dy * dy;

            if (IsTeleportLikeAnimPayload(animPayload))
            {
                return distanceSq >=
                       ClientTeleportAnimSnapDistancePx * ClientTeleportAnimSnapDistancePx;
            }

            // A large vertical delta by itself is usually a normal fall, drop attack, elevator
            // movement, or knock-back. Only classify an unlabelled discontinuity as a teleport when
            // it is strongly horizontal. This keeps gravity/collision vanilla and prevents the
            // client from being placed through a floor by a false teleport snap.
            if (absDx >= ClientTeleportHorizontalSnapDistancePx &&
                absDy <= ClientTeleportUnlabelledMaxVerticalDeltaPx &&
                absDx >= absDy * ClientTeleportHorizontalDominanceRatio)
            {
                return true;
            }

            // Magnitude backstop: an unlabelled jump this large in either axis cannot be ordinary
            // per-frame motion, so treat it as a teleport even without horizontal dominance. This
            // is what catches high-BC blink enemies that warp diagonally or straight up/down and
            // carry no teleport anim token. Flyers get the whole delta; gravity mobs keep their
            // safe-landing path (this only decides that a discontinuity occurred).
            return distanceSq >=
                   ClientTeleportUnlabelledMagnitudeSnapDistancePx * ClientTeleportUnlabelledMagnitudeSnapDistancePx;
        }

        private static bool IsTeleportLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("teleport", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("warp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("blink", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsJumpLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("jump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("leap", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("pounce", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("hop", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void ApplyAuthoritativeAffectState(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;

            if (!TryDecodeStatePayloadFromWire(wirePayload, out var safePayload))
                return;

            // Affects run vanilla calls (setAffectS etc.) on the mob; never do that on a mob
            // culled locally on a client (same .cx hazard class as culled deaths/attacks).
            // Checked BEFORE the dedupe cache so the payload re-applies once the mob wakes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            // A cinematic or an unfinished native spawn can defer one
            // posture. Recheck the next fresh state before affect dedupe.
            if(mob is dc.en.mob.boss.Giant or dc.en.mob.AmazonTactic or dc.en.mob.AmazonBrutal)
                RunWithSuppressedClientAffectDirty(()=>ApplyTowerPose(mob,safePayload));

            bool duplicate;
            lock (Sync)
            {
                var sameMob = clientLastAppliedHostAffectMobBySyncId.TryGetValue(mobSyncId, out var lastMob) &&
                              ReferenceEquals(lastMob, mob);
                duplicate = sameMob &&
                    clientLastAppliedHostAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, safePayload, StringComparison.Ordinal);
                if (!duplicate)
                {
                    clientLastAppliedHostAffectPayloadBySyncId[mobSyncId] = safePayload;
                    clientLastAppliedHostAffectMobBySyncId[mobSyncId] = mob;
                }
            }
            if (duplicate)
            {
                if (safePayload.Contains("bhit:1", StringComparison.Ordinal))
                    RunWithSuppressedClientAffectDirty(() => BossStateSync.ReleaseStalePhaseProtection(mob, safePayload));
                return;
            }

            bool complete = true;
            RunWithSuppressedClientAffectDirty(() =>
            {
                if (BossSyncHelpers.IsBossMob(mob))
                {
                    BossStateSync.ApplyBossStateFromPayload(mob, safePayload);
                    foreach(var effect in ParseAffectStatePayload(safePayload))
                        if(TimedControl.Supports(effect))ApplySyncedAffectPresence(mob,effect,safePayload);
                    MarkClientBossPresentationLease(mob);
                    return;
                }

                if (!IsHost(LobbySession.NetRef))
                {
                    ParseMobMetaStateCore(safePayload, out var isElite, out var isHidden, out var isRevealInvuln);
                    ApplyClientMobMetaState(mob, isElite, isHidden, isRevealInvuln);
                }

                complete = ApplyExplicitAffectPayload(mob, safePayload);
                BossStateSync.ApplyBossStateFromPayload(mob, safePayload);
            });

            // A partial native change is not a receipt. On wake, retry only the
            // differences in the current actor; a replacement may already own this ID.
            if (!complete)
            {
                lock (Sync)
                {
                    if (clientLastAppliedHostAffectMobBySyncId.GetValueOrDefault(mobSyncId) == mob &&
                        clientLastAppliedHostAffectPayloadBySyncId.GetValueOrDefault(mobSyncId) == safePayload)
                        clientLastAppliedHostAffectPayloadBySyncId.Remove(mobSyncId);
                }
            }
        }

        private static void ApplyClientMobMetaState(Mob mob, bool isElite, bool isHidden, bool isRevealInvuln)
        {
            if (mob == null || mob.destroyed)
                return;

            try
            {
                if (isElite && !mob.elite)
                {
                    // Preserve Host's authoritative HP across setElite(true), which calls vanilla initLife
                    // and adds Affect 33 (EliteSleep). Pass disableEliteSkill=true so the client replica
                    // never runs autonomous elite skills (e.g. unsynced ShieldPylons); ApplyExplicitAffectPayload
                    // immediately afterwards clears Affect 33 if Host's elite is already awake.
                    var prevLife = mob.life;
                    var prevMaxLife = mob.maxLife;
                    mob.setElite(true);
                    if (prevMaxLife > 0)
                    {
                        mob.maxLife = prevMaxLife;
                        mob.life = System.Math.Clamp(prevLife, 0, prevMaxLife);
                    }
                }
            }
            catch
            {
            }

            try
            {
                ApplyNativeConcealment(mob,isHidden);
            }
            catch
            {
            }

            if (!isRevealInvuln)
                RemoveMobCooldownKey(mob, MobRevealInvulnCdKey);
        }

        private static void RunWithSuppressedClientAffectDirty(Action action)
        {
            if (action == null)
                return;

            suppressClientAffectDirtyDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressClientAffectDirtyDepth--;
            }
        }

        private static bool ApplyExplicitAffectPayload(Mob mob, string payload)
        {
            if (mob == null || mob.destroyed) return false;
            var desired = ParseAffectStatePayload(payload);
            bool complete = PruneMissingSyncedAffects(mob, desired, out var slots);

            // A resident page can beat the local AI to the transition. A
            // plain setAffectS(34) then prevents #1121 (or #8851) forever.
            // Replay the native presentation once on the live client. The
            // dormant host has no viewport. Do not bump nearby players.
            if (slots > EliteNoAngerAffectId && desired.Contains(EliteAngerAffectId) && IsClient(LobbySession.NetRef) &&
                ShouldReplayEliteAnger(mob.elite, mob.life, mob.hasAffect(EliteAngerAffectId),
                    desired.Contains(EliteNoAngerAffectId) || mob.hasAffect(EliteNoAngerAffectId)))
                mob.eliteAnger(HaxeProxy.Runtime.Ref<bool>.Null);

            // Entity.hasAffect (#873) indexes the native slots directly.
            foreach (var affectId in desired)
                if (affectId < slots)
                    complete &= ApplySyncedAffectPresence(mob, affectId, payload);
            return complete;
        }

        private static bool PruneMissingSyncedAffects(Mob mob, HashSet<int> desired, out int slots)
        {
            slots = 0;
            List<int>? stale = null;
            try
            {
                var affects = mob.getAllAffects();
                if (affects == null) return false;
                slots = affects.length;
                var elite = mob.elite;
                for (int i = 0; i < slots; i++)
                    if (ShouldPruneSyncedMobAffect(elite, i, desired.Contains(i)) &&
                        TryGetDynLength(affects.getDyn(i)) > 0)
                        (stale ??= new List<int>()).Add(i);
            }
            catch { return false; }

            bool complete = true;
            if (stale != null)
                foreach (var id in stale)
                    try { mob.removeAllAffects(id); }
                    catch { complete = false; }
            return complete;
        }

        private static bool ApplySyncedAffectPresence(Mob mob, int affectId, string payload)
        {
            if (mob == null || mob.destroyed || affectId < 0) return false;
            bool timed = TimedControl.Supports(affectId);
            double seconds = timed ? TimedControl.Remaining(payload, affectId) : AuthoritativeAffectPresenceSeconds;
            if (seconds <= 0) return true;

            try
            {
                if (!mob.hasAffect(affectId))
                {
                    // Host duration already reflects resistance. #888 would apply it again.
                    mob.setAffectS(affectId, seconds, HaxeProxy.Runtime.Ref<double>.Null, timed ? true : null);
                }
                else if (timed)
                {
                    // #885 rescales existing frames without restarting the control.
                    // Ignore differences within the host's 50 ms quantization.
                    var current = mob.getHighestAffectDurationS(affectId);
                    if (double.IsFinite(current) && current > 0 && System.Math.Abs(current - seconds) > 0.05)
                        mob.multiplyAffect(affectId, seconds / current);
                }
                return true;
            }
            catch { return false; }
        }

        private static HashSet<int> ParseAffectStatePayload(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return new HashSet<int>();

            // Do not retain unusually large/corrupt payloads. Normal affect signatures are short
            // and repeat frequently, making this cache much cheaper than Split + HashSet per packet.
            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (s_affectPayloadParseCache.TryGetValue(payload, out var cached))
                        return cached;
                }
            }

            var affects = new HashSet<int>();
            var decoded = payload;
            try { decoded = Uri.UnescapeDataString(decoded); } catch { }
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                var parts = decoded.Split('.', StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    var token = parts[i]?.Trim();
                    if (string.IsNullOrWhiteSpace(token))
                        continue;

                    var idPart = token;
                    var separator = token.IndexOf(':');
                    if (separator > 0)
                        idPart = token[..separator];

                    if (int.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 0)
                        affects.Add(id);
                }
            }

            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (!s_affectPayloadParseCache.ContainsKey(payload))
                    {
                        s_affectPayloadParseCache[payload] = affects;
                        s_affectPayloadParseCacheOrder.Enqueue(payload);
                        while (s_affectPayloadParseCacheOrder.Count > AffectPayloadParseCacheLimit)
                        {
                            var oldest = s_affectPayloadParseCacheOrder.Dequeue();
                            s_affectPayloadParseCache.Remove(oldest);
                        }
                    }
                }
            }

            return affects;
        }

        private static int TryGetDynLength(object? dynArray)
        {
            if (dynArray is not ArrayObj ao)
                return 0;

            try
            {
                return ao.length;
            }
            catch
            {
                return 0;
            }
        }

        private static void ConsumeIncomingHostMobAttacks(NetNode net,VolleySnapshot? snapshot)
        {
            // Quiesce check before dequeue so reliable attack events survive a level transition
            // instead of being drained and discarded (invisible attacks after doors).
            if (IsSyncQuiescedForTransition())
                return;

#if TOGETHER_QA
            if (!net.QaTakeAttacks(snapshot==null && !qaEyeDelayed,out var attacks))
#else
            if (!net.TryConsumeMobAttacks(out var attacks))
#endif
                return;

            try
            {
                MobSyncTrace.LogRecvAttacks("hostAttacksFromHost", attacks);
                ApplyIncomingHostMobAttacks(attacks,snapshot);
            }
            finally
            {
                NetNode.ReleaseConsumedList(attacks);
            }
        }

        private static void ApplyIncomingHostMobAttacks(IReadOnlyList<NetNode.MobAttack> attacks,VolleySnapshot? snapshot)
        {
            if (attacks == null || attacks.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            for (int i = 0; i < attacks.Count; i++)
            {
                var attack = attacks[i];
                snapshot?.Before(attacks,i);
                Mob? mob = null;
                lock (Sync)
                {
                    if (!ShouldAcceptPacketGenerationLocked(attack.Generation, ref rejectedCount, ref rejectedGeneration))
                    {
#if TOGETHER_QA
                        ModEntry.Qa660Dispatch(attack,"generation",s_levelIdentityToken);
#endif
                        continue;
                    }
                    if (IsFinalDeath(attack.Generation,attack.Index))
                    {
#if TOGETHER_QA
                        ModEntry.Qa660Dispatch(attack,"final-death",s_levelIdentityToken);
#endif
                        continue;
                    }
                    if(LobbySession.NetRef?.LocalSeat is {MotionOwner:>0})
                    {
                        mob=ResolveTrackedMobBySyncIdLocked(attack.Index);
                        if(!AcceptResidentAction(mob,attack.Index,attack.Generation))continue;
#if TOGETHER_QA
                        ModEntry.QaResidentCast(mob!,attack.SkillId,attack.TargetUserId,false);
#endif
                    }
                    else mob = ResolveTrackedMobForIncomingAttackLocked(attack);
                    // Dormant client tombstone: the host is pushing an attack for a sync id whose
                    // local replica was removed without a confirmed death. Recreate it so the attack
                    // has a target to apply to instead of being buffered/dropped.
                    if (mob == null &&
                        TryRecoverTombstonedSyncIdLocked(attack.Index, attack.Type, attack.X, attack.Y, out var attackRecovered) &&
                        attackRecovered != null)
                    {
                        mob = attackRecovered;
                    }
                    // Phase 3: deterministically drop a replayed / out-of-order boss attack whose
                    // sequence was already applied for this stable identity. Pure check only — the
                    // high-water mark is advanced *after* the attack is actually queued below.
                    if (mob != null && IsReplayedBossAttackLocked(mob, attack.AttackSeq))
                    {
#if TOGETHER_QA
                        ModEntry.Qa660Dispatch(attack,"replay",s_levelIdentityToken,mob);
#endif
                        continue;
                    }
#if TOGETHER_QA
                    ModEntry.Qa660Dispatch(attack,mob==null?"unresolved":"accepted",s_levelIdentityToken,mob);
#endif
                }

                if (mob == null || AwaitHardyPair(mob,attack))
                {
                    QueuePendingClientBossAttack(attack);
                    Tools.GameTrace.Event("mob", "client attack buffered (unresolved) syncId={SyncId} skill={Skill}", attack.Index, attack.SkillId);
                    continue;
                }

#if TOGETHER_QA
                // Duplicate two *received* frames in the actual unresolved
                // queue. Only the simulator creates the original packets.
                if(ModEntry.Instance?.QaGripBuffer==true && mob is dc.en.mob.boss.Dooku &&
                   attack.SkillId is "@oldcc:grab" or "@oldcc:soulEater" && attack.AttackSeq>0)
                {
                    QueuePendingClientBossAttack(attack);
                    QueuePendingClientBossAttack(attack);
                    Log.Information("[PendingQA] queued id={Id} seq={Seq} skill={Name} copies=2",
                        attack.Index,attack.AttackSeq,attack.SkillId);
                    continue;
                }
#endif
                // Native boss attacks are not atomic: their projectiles, phase transitions, landing
                // motion, cleanup and dialogue often run for many later updates.  The client queue
                // guard still prevents the replica from choosing unrelated attacks, while the
                // presentation lease below lets the host-selected skill finish its vanilla lifecycle.
#if TOGETHER_QA
                ModEntry.Qa651Wire(mob,attack.Index,attack.SkillId,attack.TargetUserId,attack.Dir,attack.AttackSeq,false);
#endif
                PlaceClientSpatialBossAtCommittedOrigin(mob,attack.SkillId,attack.X,attack.Y);
                TryQueueClientMobAttack(mob, attack.SkillId, attack.RequiresTargetInArea, attack.Data, attack.TargetUserId, attack.Dir, attack.AttackSeq,attack.X,attack.Y);
                // Phase 3 fix: only now that the attack was dispatched to the client attack
                // processor is the sequence considered applied. An attack that was buffered (mob
                // unresolved) never reaches here, so a legitimate retry is not blocked.
                lock (Sync)
                {
                    MarkBossAttackAppliedLocked(mob, attack.AttackSeq);
                }
            }

            LogRejectedPacketGeneration("hostAttackOnClient", rejectedCount, rejectedGeneration);
        }

        /// <summary>
        /// Buffers an attack whose sync id did not resolve this frame so a later retry can still
        /// play it. Bosses need this across phase rebuilds; NORMAL mobs need it too — a runtime
        /// spawn whose MOBREG has not landed yet (or a mid-rebind wrapper churn) previously dropped
        /// the attack outright, which is the "mob never attacks on one client" symptom. The retry
        /// window is short (see ClientPendingBossAttackRetryFrames) and the cap evicts oldest, so
        /// non-boss buffering cannot starve bosses in practice.
        /// </summary>
        private static void QueuePendingClientBossAttack(NetNode.MobAttack attack)
        {
            lock (Sync)
            {
                if (clientPendingBossAttacks.Count >= ClientPendingBossAttackLimit)
                    clientPendingBossAttacks.RemoveAt(0);

                clientPendingBossAttacks.Add(new PendingClientBossAttack(
                    attack,
                    GetCurrentFrame(null) + ClientPendingBossAttackRetryFrames));
            }
        }

        private static void RetryPendingClientBossAttacks()
        {
            s_resolvedClientBossAttacksScratch.Clear();
            var frame = GetCurrentFrame(null);

            lock (Sync)
            {
                for (var i = clientPendingBossAttacks.Count - 1; i >= 0; i--)
                {
                    var pending = clientPendingBossAttacks[i];
                    if (pending.Attack.Generation != s_levelIdentityToken ||
                        frame > pending.ExpiresAtFrame)
                    {
                        clientPendingBossAttacks.RemoveAt(i);
                        continue;
                    }

                    var mob = ResolveTrackedMobForIncomingAttackLocked(pending.Attack);
                    if (mob == null || AwaitHardyPair(mob,pending.Attack,true))
                        continue;

                    clientPendingBossAttacks.RemoveAt(i);
                    // Phase 3: a fresher packet may already have applied this (or a newer) sequence
                    // while it was buffered; drop the stale replay instead of double-firing. Pure
                    // check — the mark is advanced only after the attack is queued below.
                    if (IsReplayedBossAttackLocked(mob, pending.Attack.AttackSeq))
                        continue;
                    s_resolvedClientBossAttacksScratch.Add(new ResolvedClientBossAttack(mob, pending.Attack));
                }
            }

            // Reverse the scratch list because pending entries were removed newest-to-oldest.
            for (var i = s_resolvedClientBossAttacksScratch.Count - 1; i >= 0; i--)
            {
                var resolved = s_resolvedClientBossAttacksScratch[i];
                // Scratch was collected before any dispatch advanced the
                // entity's watermark. Recheck each item after the prior
                // sibling, including an identical buffered finish.
                lock(Sync)
                {
                    if(resolved.Attack.Generation!=s_levelIdentityToken ||
                       resolved.Mob.destroyed || IsReplayedBossAttackLocked(resolved.Mob,resolved.Attack.AttackSeq))
                    {
#if TOGETHER_QA
                        if(ModEntry.Instance?.QaGripBuffer==true)
                            Log.Information("[PendingQA] ignored id={Id} seq={Seq} skill={Name}",
                                resolved.Attack.Index,resolved.Attack.AttackSeq,resolved.Attack.SkillId);
#endif
                        continue;
                    }
                }
#if TOGETHER_QA
                ModEntry.Qa651Wire(resolved.Mob,resolved.Attack.Index,resolved.Attack.SkillId,resolved.Attack.TargetUserId,
                    resolved.Attack.Dir,resolved.Attack.AttackSeq,false);
#endif
                PlaceClientSpatialBossAtCommittedOrigin(resolved.Mob,resolved.Attack.SkillId,resolved.Attack.X,resolved.Attack.Y);
                TryQueueClientMobAttack(
                    resolved.Mob,
                    resolved.Attack.SkillId,
                    resolved.Attack.RequiresTargetInArea,
                    resolved.Attack.Data,
                    resolved.Attack.TargetUserId,
                    resolved.Attack.Dir, resolved.Attack.AttackSeq,resolved.Attack.X,resolved.Attack.Y);
                // Phase 3 fix: sequence is applied only after the buffered attack was dispatched.
                lock (Sync)
                {
                    MarkBossAttackAppliedLocked(resolved.Mob, resolved.Attack.AttackSeq);
                }
            }

            s_resolvedClientBossAttacksScratch.Clear();
        }

        private static void ConsumeIncomingMobDraws(NetNode net)
        {
            if (!net.TryConsumeMobDraws(out var draws))
                return;

            try
            {
                MobSyncTrace.LogRecvDraws("clientDrawsFromClient", draws);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingMobDraws(draws);
            }
            finally
            {
                NetNode.ReleaseConsumedList(draws);
            }
        }

        private static void ApplyIncomingMobDraws(IReadOnlyList<NetNode.MobDraw> draws)
        {
            if (draws == null || draws.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = draws.Count - 1; i >= 0; i--)
                {
                    var draw = draws[i];
                    if (!ShouldAcceptPacketGenerationLocked(draw.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    if (CheckRetired(draw.MobIndex)) continue;
                    var mob = ResolveTrackedMobBySyncIdLocked(draw.MobIndex);
                    if (mob == null) NoteMissing(draw.MobIndex);
                    if (mob == null)
                        continue;

                    if (!IsSyncMob(mob))
                        continue;

                    TryApplyHostDrawRequestLocked(mob, draw);
                }
            }

            LogRejectedPacketGeneration("clientDrawOnHost", rejectedCount, rejectedGeneration);
        }

        private static void TryApplyHostDrawRequestLocked(Mob mob, NetNode.MobDraw draw)
        {
            if (mob == null)
                return;

            if (TryGetMobSyncId(mob, out var drawSyncId) && drawSyncId >= 0)
            {
                SetHostClientInterestLocked(drawSyncId, draw.UserId, !draw.IsOutOfGame, draw.IsOnScreen);
                if (!draw.IsOutOfGame)
                {
                    EnqueueHostMobDirtyLocked(drawSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    if (draw.IsOnScreen)
                        TryWakeMobForForcedSimulation(mob);
                }
            }
        }

        private static void TryQueueClientMobAttack(Mob mob, string skillId, bool requiresTargetInArea, int? data, int targetUserId, int attackDir, long attackSeq,double attackX,double attackY)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            // A zero-life ordinary enemy may linger for a few frames before its death
            // notification. A queued swing must not reactivate it during that interval.
            if (mob.destroyed || mob.life<=0 && !BossSyncHelpers.IsBossMob(mob)) return;
            if (skillId==ContactAttackPacketSkillId && !AcceptNumberedContact(mob,attackSeq)) return;

            if(mob is dc.en.mob.Pitcher pitcher)
            {
                if(PitcherCue.Known(skillId))
                {
                    ReceiveHardy(pitcher,skillId,data,requiresTargetInArea,targetUserId,attackDir,attackSeq,attackX,attackY);
                    return;
                }
                if(PitcherCue.Vanilla(RootAttackSkill(skillId)))return;
            }
            if(skillId==KeeperStage)
            {
                if(mob is dc.en.mob.boss.TimeKeeper stageClock)
                    ReceiveKeeperStage(stageClock,attackSeq,data,targetUserId,attackDir,requiresTargetInArea,attackX,attackY);
                return;
            }
            if(mob is dc.en.mob.boss.TimeKeeper hookClock &&
               (skillId==KeeperHookCue.Cancel || KeeperHookCue.Known(skillId) && data is >0))
            {
                ReceiveKeeperHook(hookClock,skillId,data,requiresTargetInArea,targetUserId,attackDir,
                    attackSeq,attackX,attackY);
                return;
            }
            if(mob is dc.en.mob.boss.GardenerBoss garden && GardenHeader(skillId,data))
            {
                ReceiveGardenerCast(garden,skillId,data,requiresTargetInArea,targetUserId,attackDir,
                    attackSeq,attackX,attackY);
                return;
            }
            if(skillId is ArenaImpactCue.Roar or ArenaImpactCue.Stage ||
               skillId==ArenaImpactCue.Wave && mob is dc.en.mob.boss.Beholder && data is >0xffff)
            {
                ReceiveArenaImpact(mob,skillId,data,requiresTargetInArea,targetUserId,
                    attackSeq,attackX,attackY,attackDir);
                return;
            }
            if(skillId is TickBladeCue.Aim or TickBladeCue.Cancel)
            {
                if(mob is dc.en.mob.boss.MamaTick blade)
                    ReceiveBladeMark(blade,skillId,data,attackSeq,requiresTargetInArea,targetUserId,attackDir);
                return;
            }
            if(skillId is GiantGridOrder.Event or GiantGridOrder.Ring)
            {
                if(mob is dc.en.mob.boss.giant.HandBase gun)
                    ReceiveGiantColumn(gun,attackSeq,data,targetUserId,requiresTargetInArea,skillId==GiantGridOrder.Ring);
                return;
            }
            if(skillId==GiantRain.Event)
            {
                if(mob is dc.en.mob.boss.Giant giantRain)
                    ReceiveGiantRock(giantRain,data,attackSeq,targetUserId,requiresTargetInArea);
                return;
            }
            if(skillId is SideDrop or SideFloor)
            {
                if(mob is dc.en.mob.boss.giant.SecondaryHand falling)
                    ReceiveSideFall(falling,skillId,data,attackSeq,requiresTargetInArea,targetUserId,attackX,attackY);
                return;
            }
            if(skillId==GiantSlam)
            {
                if(mob is dc.en.mob.boss.giant.Hand fist)
                    ReceiveGiantSlam(fist,data,attackSeq,requiresTargetInArea,targetUserId,attackX,attackY);
                return;
            }
            if(skillId==EarlyArenaCue.Drop)
            {
                if(mob is dc.en.mob.boss.MamaTick spitter)
                    ReceiveTickDrop(spitter,data,attackSeq,requiresTargetInArea,targetUserId,attackDir,attackX,attackY);
                return;
            }
            if(skillId==EarlyArenaCue.Arm)
            {
                if(mob is dc.en.mob.boss.MamaTick tickWave)
                    ReceiveTickArm(tickWave,data,attackSeq,requiresTargetInArea,targetUserId,attackX);
                return;
            }
            if(skillId=="@tick:cancel")
            {
                if(mob is dc.en.mob.boss.MamaTick cancel)
                    ReceiveTickCancel(cancel,data,attackSeq,requiresTargetInArea,targetUserId);
                return;
            }
            if(skillId is EyeSweepCue.Cross or EyeSweepCue.Close)
            {
                if(mob is dc.en.mob.boss.BeholderTtcl appendage)
                    ReceiveEyeSweep(appendage,skillId,data,requiresTargetInArea,targetUserId,attackDir,
                        attackSeq,attackX,attackY);
                return;
            }
            if(skillId is EyeVolleyCue.Step or EyeVolleyCue.RingStep or EyeVolleyCue.Close)
            {
                if(mob is dc.en.mob.boss.Beholder eye)
                    ReceiveEyeStep(eye,skillId,data,requiresTargetInArea,targetUserId,attackSeq,attackX,attackY);
                return;
            }
            if(ArenaWire(mob,skillId,data) && !EarlyArenaLive(mob,LobbySession.NetRef))return;
            if(skillId==ServantWall)
            {
                if(mob is dc.en.mob.AmazonBrutal b)
                    ReceiveServantClimb(b,data,attackSeq,targetUserId,requiresTargetInArea,attackX,attackY,attackDir);
                return;
            }
            if(skillId==ServantJumpCut)
            {
                if(mob is dc.en.mob.AmazonSurvival stopped)
                    RestoreServantJumpCut(stopped,data,attackSeq,targetUserId,requiresTargetInArea,attackX,attackY);
                return;
            }
            if(skillId==ServantLanded)
            {
                if(mob is dc.en.mob.AmazonBase landing)
                    RestoreServantLanding(landing,data,attackSeq,targetUserId,requiresTargetInArea,attackX,attackY);
                return;
            }
            if(skillId is KeeperRingCue.Live or KeeperRingCue.Release)
            {
                if(mob is dc.en.mob.boss.TimeKeeper circleOwner)
                    ReceiveKeeperRing(circleOwner,skillId,data,attackSeq,attackX,attackY,requiresTargetInArea,targetUserId);
                return;
            }
            if(skillId is EarlyBossCue.Rain or EarlyBossCue.Seed)
            {
                ReceiveEarlyBody(mob,skillId,data,requiresTargetInArea,targetUserId,attackSeq,attackX,attackY);
                return;
            }
            if(mob is dc.en.mob.boss.TimeKeeper clock && skillId is ("@oldprep:dash" or EarlyBossCue.Dash) &&
               !PlaceKeeperDash(clock,skillId,data,attackDir,attackSeq,attackX,attackY))return;
            if(skillId==DookuLevelCue)
            {
                if(mob is dc.en.mob.boss.Dooku nextLevel && attackSeq>0 && data is 2 or 3 &&
                   !requiresTargetInArea && targetUserId==(LobbySession.NetRef?.LocalSeat?.Owner??1))
                    ApplyDookuLevel(nextLevel,data.Value);
                return;
            }
            if(skillId==DookuPattern.Stop)
            {
                if(mob is dc.en.mob.boss.Dooku chain)
                    ReceiveGridStop(chain,attackSeq,data,targetUserId,requiresTargetInArea);
                return;
            }
            if(skillId is BeastWaveCue.Pulse or BeastLanes.Ordinary ||
               skillId.StartsWith(BeastLanes.Prefix,StringComparison.Ordinal))
            {
                if(mob is dc.en.mob.boss.DookuBeast swarm && !requiresTargetInArea)
                    WithClientNetworkAttackReplayContext(swarm,()=>
                        ReceiveBeastWave(swarm,skillId,data,targetUserId,attackDir,attackSeq));
                return;
            }
            if(skillId==BeastPillarCue.Pulse)
            {
                // The camera can leave the boss while both players fall.
                // ReceiveBeastPillar verifies the live cue, bound boss and
                // lease before touching the native, always-updated column.
                if(mob is dc.en.mob.boss.DookuBeast flame && !requiresTargetInArea)
                    WithClientNetworkAttackReplayContext(flame,()=>
                        ReceiveBeastPillar(flame,data,targetUserId,attackSeq,attackX,attackY));
                return;
            }
            if(skillId==BeastJawCue.Pulse)
            {
                if(mob is dc.en.mob.boss.DookuBeast jaw && !requiresTargetInArea && !IsMobCulledLocally(jaw))
                    WithClientNetworkAttackReplayContext(jaw,()=>
                        ReceiveBeastJaw(jaw,data,targetUserId,attackDir,attackSeq,attackX,attackY));
                return;
            }
            if(skillId==BeastFinalCue)
            {
                if(mob is dc.en.mob.boss.DookuBeast beast && IsClient(LobbySession.NetRef) &&
                   attackSeq>0 && targetUserId==(LobbySession.NetRef?.LocalSeat?.Owner??1) && !requiresTargetInArea && (data??0)==0)
                {
#if TOGETHER_QA
                    ModEntry.Instance?.QaBeastFinal(beast,attackSeq,false);
#endif
                    CancelBeastGrip(beast,attackSeq);
                }
                return;
            }

            if(mob is dc.en.mob.Shield shield && skillId==OldSkillChargeCompletePacketPrefix+"dash")
            {
                if(data is >0)
                {
                    var state=shieldParries.GetOrCreateValue(shield);
                    if(data.Value<=state.LastDash)return;
                    state.LastDash=data.Value;
                    state.PendingDash=targetUserId==LobbySession.NetRef?.id?data.Value:0;
                }
                data=null;
            }
            if(mob is dc.en.mob.boss.Dooku afterLevel && attackSeq>0 && ReplicaDooku(afterLevel) &&
               (skillId.StartsWith(OldSkillChargeCompletePacketPrefix,StringComparison.Ordinal) ||
                skillId.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal)))
                RetireEarlierTaunt(afterLevel);
            if(mob is dc.en.mob.boss.Dooku mover &&
               skillId is ("@oldcc:teleport" or "@oldprep:teleport" or "@oldcc:shadowStep" or "@oldprep:shadowStep"))
            {
                if(attackSeq<=0 || requiresTargetInArea || targetUserId is <0 or >PartyLimits.MaxPlayers ||
                   data is not (null or 0) || !ReplicaDooku(mover) || IsMobCulledLocally(mover))return;
                if(skillId.StartsWith(OldSkillChargeCompletePacketPrefix,StringComparison.Ordinal) &&
                   !TryPrepareStep(mover,attackX,attackY,skillId=="@oldcc:shadowStep"))return;
            }
            DookuBatVolley? bats=null;
            if(mob is dc.en.mob.boss.Dooku caster && skillId==DookuBatVolley.Finish)
            {
                if(!IsResidentFollower(LobbySession.NetRef) && caster._level?.map?.id?.ToString()=="DookuArena")
                {
                    if(requiresTargetInArea || targetUserId is <0 or >PartyLimits.MaxPlayers || !ReplicaDooku(caster))return;
                    var map=caster._level.map;
                    bats=DookuBatVolley.Open(data,attackSeq,attackX,attackY,map.wid,map.hei);
                    if(bats==null)return;
                }
                data=null; // The seed is a wire value. OldMobSkill expects null.
            }
            var intent = new ClientMobAttackIntent(skillId, requiresTargetInArea, data, targetUserId, attackDir);
            if(mob is dc.en.mob.boss.KingsHand bomber && skillId is ("grenade" or "@oldprep:grenade" or "@oldcc:grenade")
               && !HasResidentBranchPresentation(bomber))
            {
                // @29690 queues the next pair before the current one finishes.
                if(skillId=="grenade" || IsMobCulledLocally(bomber))return;
                MarkClientBossSkillCallbackLease(bomber);
                WithClientNetworkAttackReplayContext(bomber,()=>
                    ReceiveThroneGrenades(bomber,intent,attackSeq,attackX,attackY));
                return;
            }
            if(mob is dc.en.mob.boss.TimeKeeper rising && skillId==KeeperRingCue.Rise && data is >0)
            {
                ReplayKeeperRise(rising,data,attackSeq,attackX,attackY,requiresTargetInArea,targetUserId,attackDir,
                    ()=>WithClientNetworkAttackReplayContext(mob,()=>ProcessClientMobAttackIntent(mob,
                        new(skillId,false,null,targetUserId,attackDir),attackSeq)));
                return;
            }
            if(mob is dc.en.mob.boss.TimeKeeper shooter && skillId is (KeeperDartCue.Wire or EarlyBossCue.Smoke) &&
               EarlyBossLive(shooter,LobbySession.NetRef))
            {
                ReplayKeeperTrajectory(shooter,intent,attackSeq,attackX,attackY,clean=>
                    WithClientNetworkAttackReplayContext(mob,()=>ProcessClientMobAttackIntent(mob,clean,attackSeq)));
                return;
            }
            if(mob is dc.en.mob.boss.Beholder preview && skillId=="@oldprep:dash" &&
               EarlyArenaLive(preview,LobbySession.NetRef) &&
               !PlaceEyePreview(preview,data,attackSeq,attackX,attackY,targetUserId,requiresTargetInArea))return;
            if(mob is dc.en.mob.boss.Queen reply && QueenReply.Stage(skillId,RootAttackSkill(skillId)) &&
               !HasResidentBranchPresentation(reply))
            {
                if(IsMobCulledLocally(reply))return;
                MarkClientBossSkillCallbackLease(reply);
                WithClientNetworkAttackReplayContext(reply,()=>
                    ReceiveQueenReply(reply,intent,attackSeq,attackX,attackY));
                return;
            }
            if(mob is dc.en.mob.boss.Beholder firing && skillId is (EyeVolleyCue.Ring or EyeVolleyCue.Mega) &&
               EarlyArenaLive(firing,LobbySession.NetRef) && !PlaceEyeVolley(firing,intent,attackSeq,attackX,attackY))return;
            if(mob is dc.en.mob.Medusa snake && MedusaStage.Handles(skillId) &&
               !HasResidentBranchPresentation(snake))
            {
                if(IsMobCulledLocally(snake))return;
                MarkClientBossSkillCallbackLease(snake);
                WithClientNetworkAttackReplayContext(snake,()=>
                    ReceiveMedusa(snake,intent,attackSeq,attackX,attackY));
                return;
            }
            if (BossSyncHelpers.IsBossMob(mob))
            {
                MarkClientBossSkillCallbackLease(mob);
                // Force boss entity sync when attack starts to ensure projectiles/tentacles are in sync
                if (TryGetMobSyncId(mob, out var mobSyncId))
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            }
            if(mob is dc.en.mob.boss.KingsHand banner && skillId==ThroneStandard.Cast &&
               data is not (null or 0) && !HasResidentBranchPresentation(banner))
            {
                if(requiresTargetInArea || targetUserId is <0 or >PartyLimits.MaxPlayers || attackDir is not (-1 or 1) ||
                   IsMobCulledLocally(banner))return;
                var clean=new ClientMobAttackIntent(skillId,false,null,targetUserId,attackDir);
                WithClientNetworkAttackReplayContext(banner,()=>ModEntry.Instance?.ReplayStandards(
                    banner,attackSeq,data,()=>ProcessClientMobAttackIntent(banner,clean,attackSeq)));
                return;
            }
            if(skillId is CollectorDrinkCue.Begin or CollectorDrinkCue.Done or CollectorDrinkCue.Lost)
            {
                if(mob is dc.en.mob.boss.Collector drinker)
                    WithClientNetworkAttackReplayContext(mob,()=>
                        ReceiveDrink(drinker,skillId,data,targetUserId,requiresTargetInArea,attackSeq,attackX,attackY));
                return;
            }
            if(skillId.StartsWith(CollectorSpikeCue.Prefix,StringComparison.Ordinal))
            {
                if(mob is dc.en.mob.boss.Collector portal)
                    WithClientNetworkAttackReplayContext(mob,()=>ReceiveSpike(portal,intent,attackSeq));
                return;
            }
            if(mob is dc.en.mob.boss.Collector collectorCaster && CollectorCastCue.Handles(skillId,data))
            {
                WithClientNetworkAttackReplayContext(mob,()=>
                    ReceiveCollectorCast(collectorCaster,intent,attackSeq,attackX,attackY));
                return;
            }
            if(mob is dc.en.mob.boss.Collector lift && data is not (null or 0) &&
               skillId is (CollectorRoomPrepare or CollectorRoomFinish or CollectorDoors or CollectorReturn))
            {
                // The origin snapshot can already be in the next chamber.
                // A pending switch owns this move even outside the old view.
                WithClientNetworkAttackReplayContext(mob,()=>
                    ReceiveCollectorRoom(lift,skillId,data,requiresTargetInArea,targetUserId,attackSeq));
                return;
            }
            if(mob is dc.en.mob.boss.KingsHand king && ThroneWave.Handles(skillId) &&
               data is not (null or 0))
            {
                WithClientNetworkAttackReplayContext(king,()=>
                    ReceiveThroneWave(king,skillId,data,requiresTargetInArea,targetUserId,attackSeq));
                return;
            }
            if(mob is dc.en.mob.boss.Queen queen)
            {
                // A host's local throw is already visible via normal actor
                // snapshots. Its bare skill has no valid victim on spectators.
                if(skillId is "@oldprep:throwHero" or "@oldexec:throwHero")return;
                if(skillId=="@oldcc:grabHero")
                {
                    PlayQueenGrab(queen,targetUserId,attackDir,attackSeq,
                        ()=>WithClientNetworkAttackReplayContext(mob,()=>ProcessClientMobAttackIntent(mob,intent)));
                    return;
                }
            }
            if(mob is dc.en.mob.boss.Dooku dooku && skillId is "@oldcc:grab" or "@oldprep:soulEater" or "@oldcc:soulEater")
            {
                PlayDookuCommit(dooku,targetUserId,attackDir,attackSeq,skillId,
                    ()=>WithClientNetworkAttackReplayContext(mob,()=>ProcessClientMobAttackIntent(mob,intent)));
                return;
            }
            if(mob is dc.en.mob.boss.MamaTick bladeOwner && skillId is (TickBladeCue.Prepare or TickBladeCue.Finish) &&
               data is not (null or 0))
            {
                ReplayTickBlade(bladeOwner,intent,attackSeq,clean=>WithClientNetworkAttackReplayContext(mob,
                    ()=>ProcessClientMobAttackIntent(mob,clean,attackSeq)));
                return;
            }
            if(mob is dc.en.mob.boss.MamaTick tick && EarlyArenaLive(tick,LobbySession.NetRef) &&
               (RootAttackSkill(skillId)=="impale" || skillId is "@oldcc:change position" or "@oldcc:spit"))
            {
                ReplayTick(tick,intent,attackSeq,attackX,attackY,clean=>WithClientNetworkAttackReplayContext(mob,
                    ()=>ProcessClientMobAttackIntent(mob,clean,attackSeq)));
                return;
            }
            if(mob is dc.en.mob.boss.BeholderTtcl arm && skillId=="@oldcc:sweep" &&
               EarlyArenaLive(arm,LobbySession.NetRef))
            {
                ReplayEyeSweep(arm,intent,attackSeq,clean=>WithClientNetworkAttackReplayContext(mob,
                    ()=>ProcessClientMobAttackIntent(mob,clean,attackSeq)));
                return;
            }
            WithClientNetworkAttackReplayContext(mob, () => ProcessClientMobAttackIntent(mob, intent, attackSeq,bats,attackX,attackY));
            if(mob is dc.en.mob.boss.Dooku grid)OpenDookuGrid(grid,skillId,attackSeq);
        }

        private static void ProcessClientMobAttackIntent(Mob mob, ClientMobAttackIntent intent, long attackSeq=0,
            DookuBatVolley? bats=null,double originX=double.NaN,double originY=double.NaN)
        {
            if (mob == null || string.IsNullOrWhiteSpace(intent.SkillId))
                return;

            var skillId = intent.SkillId;
            if(mob is dc.en.mob.AmazonBase waking && attackSeq>0)FinishVisibleWarp(waking,attackSeq);
            int warpFace=0;
            if(mob is dc.en.mob.AmazonBrutal && skillId=="@oldexec:teleport")
            {
                if(!LighthouseCue.SplitWarp(intent.Data,out int cell,out warpFace))return;
                intent=new(skillId,intent.RequiresTargetInArea,cell,intent.TargetUserId,intent.AttackDir);
            }
            var traceRoute = ResolveClientAttackRouteForTrace(skillId);
            _ = TryGetMobSyncId(mob, out var traceSyncId);
#if TOGETHER_QA
            TowerWire(mob,skillId,intent.TargetUserId,intent.AttackDir,attackSeq,intent.Data,false);
            if(mob is dc.en.mob.AmazonBase jumper && IsServantTravel(jumper,RootAttackSkill(skillId)))
                ObserveServantTravel(jumper,intent,attackSeq);
#endif

            if(mob is dc.en.mob.AmazonBase resident && IsMobCulledLocally(resident))
                WakeServantInScene(resident,intent,attackSeq);
            if(mob is dc.en.mob.Werewolf add && BeastArenaAdd(add))
            {
                // #28511 queues the next claw before sending this claw's
                // completion. Wait for its own prepare or a teleport may
                // leave that speculative charge blocking the next attack.
                if(skillId is "chain 1" or "chain 2")return;
                RestoreWolfForCast(add,intent,attackSeq);
            }
            if(mob is dc.en.mob.Harpy arrival && IsMobCulledLocally(arrival))
                WakeBeastArrival(arrival,intent,attackSeq);
            // Never replay remote mob attacks on mobs that are culled locally: contact/skill
            // replays run vanilla combat code on a never-initialized mob (same hazard class as
            // the culled-death .cx fatal). A locally-culled mob is far from the local hero, so
            // the replay is off-screen and its target is out of reach here anyway; position/life
            // still sync via state snapshots.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
            {
                if(mob is dc.en.mob.AmazonBase hidden && IsServantTravel(hidden,"teleport"))
                    HoldHiddenWarp(hidden,intent,attackSeq,originX,originY,warpFace);
                MobSyncTrace.LogClientAttackRoute("skipped_culled_" + traceRoute, traceSyncId, skillId);
                return;
            }

            if(ProcessServantTravel(mob,intent,attackSeq,originX,originY,warpFace))return;
            if(mob is dc.en.mob.Werewolf wolf && ReplayBeastJump(wolf,intent,attackSeq))return;
            if(mob is dc.en.mob.Harpy harpy && ReceiveHarpyFlight(harpy,intent,attackSeq))return;
            // Skip generic teleport-class skills (e.g. Mage360 aggrTeleport). Their vanilla
            // implementation defers post-arrival logic that reads the target's grid coords
            // (.cx) frames after prepare() returns - outside any try/catch we can place - and
            // on replayed copies the target reference is not guaranteed across the wind-up.
            // Confirmed via trace: route=oldSkillPrepare skillId=@oldprep:aggrTeleport logged
            // immediately before the Null access .cx fatal. The teleport's position change
            // still arrives via move snapshots; only the local wind-up VFX is dropped.
            // Dooku's validated @29285 is synchronous and checks aTarget for null.
            if (skillId.IndexOf("teleport", StringComparison.OrdinalIgnoreCase) >= 0 &&
                !(mob is dc.en.mob.boss.Dooku step && attackSeq>0 && ReplicaDooku(step) &&
                  skillId is ("@oldprep:teleport" or "@oldcc:teleport")))
            {
                MobSyncTrace.LogClientAttackRoute("skipped_teleport_" + traceRoute, traceSyncId, skillId);
                return;
            }

            if(mob is dc.en.mob.boss.Dooku queued && skillId is ("cc1" or "cc2") && ReplicaDooku(queued))return;
            if(ProcessBeastWarning(mob,intent,attackSeq))return;
            if(mob is dc.en.mob.AmazonBase && IsServantCommit(mob,RootAttackSkill(skillId)))
            {
                if(mob is dc.en.mob.AmazonTactic aiming && skillId is ("@oldprep:shoot" or "@twcancel:shoot"))
                    TrackServantRail(aiming,intent,attackSeq);
                if(mob is dc.en.mob.AmazonTactic archer && skillId is ("@twcancel:shoot" or "@twcancel:airShoot"))
                {
                    MirrorServantInterrupt(archer,skillId,attackSeq);
                    return;
                }
                // @27112 queues atkB before atkA finishes, @27106 queues
                // atkC before atkB finishes. Mob.fixedUpdate #1130 later
                // publishes a real prepare for each. Never start on queue.
                if(!skillId.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal) &&
                   !skillId.StartsWith(OldSkillChargeCompletePacketPrefix,StringComparison.Ordinal))return;
                if(ServantNeedsAim(mob,RootAttackSkill(skillId)) &&
                   (attackSeq<=0 || intent.Data is not >0 || intent.TargetUserId is <1 or >PartyLimits.MaxPlayers))return;
            }

            // Never bind a grid on a culled actor. A queued name is not permission to
            // pop the guest's RNG deck. Use the host-selected native cells for the windup
            // and recheck them on completion; never pass the wire signature as skill data.
            if(mob is dc.en.mob.boss.giant.HandBase hand)
            {
                var stage=CoopCombatScopeRules.HandGridCue(skillId);
                if(stage==CoopCombatScopeRules.GridCue.Ignore)return;
                if(stage is CoopCombatScopeRules.GridCue.Prepare or CoopCombatScopeRules.GridCue.Finish)
                {
                    bool bound=BindHandGrid(hand,intent.Data);
#if TOGETHER_QA
                    Log.Information("[QA660] Giant grid phase={Phase} signature={Key} bound={Bound}",stage,intent.Data,bound);
#endif
                    if(!bound)return;
                    intent=new(skillId,intent.RequiresTargetInArea,null,intent.TargetUserId,intent.AttackDir);
                }
            }
            if(mob is dc.en.mob.boss.Dooku volley && DookuPattern.IsGrid(RootAttackSkill(skillId).Trim()))
            {
                if(!DookuPattern.HasCue(skillId) || attackSeq<=0)return;
                if(!BindDookuPattern(volley,skillId.EndsWith(":magmaBall",StringComparison.Ordinal),
                   intent.Data.GetValueOrDefault()))
                {
                    Log.Warning("[MobsSync] No matching Dracula pattern skill={Skill} seq={Seq} key={Key}",
                        skillId,attackSeq,intent.Data);
                    return;
                }
#if TOGETHER_QA
                Log.Information("[DookuPatternQA] bound skill={Skill} seq={Seq} key={Key}",skillId,attackSeq,intent.Data);
#endif
                intent=new(skillId,intent.RequiresTargetInArea,null,intent.TargetUserId,intent.AttackDir);
            }
            if(mob is dc.en.mob.boss.DookuBeast && BeastCue.Required(RootAttackSkill(skillId).Trim()) &&
               !skillId.StartsWith(OldSkillChargeCompletePacketPrefix,StringComparison.Ordinal))return;
            MobSyncTrace.LogClientAttackRoute(traceRoute, traceSyncId, skillId);
            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ||
                skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal) ||
                skillId.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
            {
                if(mob is dc.en.mob.boss.MamaTick swing && skillId.StartsWith("@oldprep:",StringComparison.Ordinal) &&
                   TickBladeCue.Slash(RootAttackSkill(skillId)) && intent.Data is not (null or 0))
                {
                    if(!PrepareTickSwing(swing,intent,attackSeq))return;
                    intent=new(skillId,false,null,intent.TargetUserId,intent.AttackDir);
                }
                else if(!UsingTickSkill(mob,RootAttackSkill(skillId),out _))
                    EnsureDynamicBossSkill(mob, RootAttackSkill(skillId));
            }
            // @29822 queues the following slash before the preceding
            // finish is broadcast. #1130 sends its real windup afterwards.
            if(mob is dc.en.mob.boss.MamaTick && skillId is ("slash 2" or "slash 3") &&
               EarlyArenaLive(mob,LobbySession.NetRef))return;
            // #4959 PC1069..1077 completes these zero-charge skills *inside*
            // prepareOnOwnerTarget. The trailing prepare isn't a new windup.
            if(attackSeq>0 && mob is dc.en.mob.boss.Queen && !HasResidentBranchPresentation(mob) &&
               skillId.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal) &&
               QueenInstantSkill(mob,RootAttackSkill(skillId)))return;
            NoteClientAttackCommit(mob,intent,attackSeq);

            if (mob is dc.en.mob.boss.Queen && !skillId.StartsWith('@'))
                return; // native combo queues the next move before the previous finish.
            if (string.Equals(skillId, ContactAttackPacketSkillId, StringComparison.Ordinal))
            {
                ProcessClientContactAttack(mob, intent);
                return;
            }

            if (skillId.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillExecute(mob, skillId[OldSkillExecutePacketPrefix.Length..], intent, attackSeq);
                return;
            }

            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillPrepare(mob, skillId[OldSkillPreparePacketPrefix.Length..], intent,attackSeq);
                return;
            }

            if (skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
            {
                if(mob is dc.en.mob.boss.death.Death reaper && skillId=="@oldcc:scytheThrow" &&
                   intent.Data is not (null or 0))
                {
                    if(attackSeq<=0 || intent.RequiresTargetInArea || intent.AttackDir is not (-1 or 1) ||
                       intent.TargetUserId is <1 or >PartyLimits.MaxPlayers || reaper._level?.map is not {} map ||
                       map.id?.ToString()!="DeathArena" || ScytheFlight.Read(intent.Data,map.hei) is not {} flight)return;
                    var clean=new ClientMobAttackIntent(skillId,false,null,intent.TargetUserId,intent.AttackDir);
                    WithScythe(reaper,flight,()=>ProcessClientOldSkillExecute(reaper,"scytheThrow",clean,attackSeq));
                    return;
                }
                if((mob is dc.en.mob.HauntedArmor && skillId=="@oldcc:throw" ||
                    mob is dc.en.mob.BoneThrower && skillId=="@oldcc:ThrowBone") && BeastArenaAdd(mob) &&
                   intent.Data is not (null or 0))
                {
                    var value=mob is dc.en.mob.HauntedArmor?BeastAxeSpeed.Read(intent.Data):
                        BeastBoneArc.Read(intent.Data,intent.AttackDir);
                    if(attackSeq<=0 || intent.RequiresTargetInArea || intent.AttackDir is not (-1 or 1) ||
                       intent.TargetUserId is <1 or >PartyLimits.MaxPlayers || value is not {} parameter)return;
                    var clean=new ClientMobAttackIntent(skillId,false,null,intent.TargetUserId,intent.AttackDir);
                    WithAddLaunch(mob,parameter,()=>ProcessClientOldSkillExecute(mob,
                        skillId[OldSkillChargeCompletePacketPrefix.Length..],clean,attackSeq));
                    return;
                }
                ProcessClientOldSkillExecute(mob, skillId[OldSkillChargeCompletePacketPrefix.Length..], intent, attackSeq,bats);
                return;
            }

            if (skillId.StartsWith(NewSkillExecutePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientNewSkillExecute(mob, skillId[NewSkillExecutePacketPrefix.Length..], intent);
                return;
            }

            ProcessClientOldSkillQueue(mob, intent);
        }

        private static string ResolveClientAttackRouteForTrace(string skillId)
        {
            if (string.Equals(skillId, ContactAttackPacketSkillId, StringComparison.Ordinal))
                return "contact";

            if (skillId.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
                return "oldSkillExecute";

            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
                return "oldSkillPrepare";

            if (skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
                return "oldSkillChargeComplete";

            if (skillId.StartsWith(NewSkillExecutePacketPrefix, StringComparison.Ordinal))
                return "newSkillExecute";

            return "oldSkillQueue";
        }

        private static void ProcessClientContactAttack(Mob mob, ClientMobAttackIntent intent)
        {
            TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
            TryWakeMobForForcedSimulation(mob);

            // A direct contact against the host is not an extra hit against the guest.
            // Ambient area damage (ring, flame, projectiles) does not use this packet.
            if(intent.TargetUserId!=LobbySession.NetRef?.id ||
               !TryResolveClientDirectPlayerCombatTarget(mob,intent.TargetUserId,out var target) ||
               target!=ModEntry.me || IsDirectionalMelee(mob,"@contact") &&
               IsStrictlyBehindCommittedSwing(GetWorldX(target),GetWorldX(mob),NormalizeDir(intent.AttackDir)))return;

            RegisterClientNetworkAttackExecuted(mob);

            try
            {
                mob.contactAttack(target);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client contactAttack failed for mob");
            }
        }

        internal static bool MissingHandPattern(Mob mob,string skill) =>
            skill=="shootGrid" && mob is dc.en.mob.boss.giant.HandBase hand &&
            hand.shootGrid is not { wid:>0, hei:>0, grid:{length:>0} };

        private static void ProcessClientOldSkillExecute(Mob mob, string rawSkillId, ClientMobAttackIntent intent, long attackSeq=0,
            DookuBatVolley? bats=null)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            int swipeArea=0;
            if(mob is dc.en.mob.boss.MamaTick swipe && TickBladeCue.Slash(normalizedSkillId) &&
               intent.Data is not (null or 0))
            {
                if(attackSeq<=0 || !EarlyArenaLive(swipe,LobbySession.NetRef) ||
                   !TickBladeCue.Area(intent.SkillId,intent.Data))return;
                swipeArea=intent.Data.Value;
                intent=new(intent.SkillId,intent.RequiresTargetInArea,null,intent.TargetUserId,intent.AttackDir);
            }
            int sideFall=0;
            if(mob is dc.en.mob.boss.giant.SecondaryHand side && normalizedSkillId=="stomp" &&
               intent.SkillId=="@oldcc:stomp" && intent.Data is not (null or 0))
            {
                if(attackSeq is <=0 or >int.MaxValue || intent.Data is not (SideWaiting or SideReady) ||
                   !InGiantBattle(side.giant,LobbySession.NetRef))return;
                sideFall=intent.Data.Value;
                intent=new(intent.SkillId,intent.RequiresTargetInArea,null,intent.TargetUserId,intent.AttackDir);
            }
            ShoulderCharge? giantCharge=null;
            if(mob is dc.en.mob.boss.giant.HandBase arm && normalizedSkillId=="chargeSuper" &&
               intent.SkillId=="@oldcc:chargeSuper" && intent.Data is not (null or 0))
            {
                if(attackSeq<=0 || !ShoulderCharge.Read(intent.Data,arm.right,
                      arm is dc.en.mob.boss.giant.SecondaryHand,out var value))return;
                giantCharge=value;
                intent=new(intent.SkillId,intent.RequiresTargetInArea,null,intent.TargetUserId,intent.AttackDir);
            }
            int chain=0;
            if(mob is dc.en.mob.boss.Dooku slash && normalizedSkillId=="cc1" &&
               intent.SkillId=="@oldcc:cc1" && ReplicaDooku(slash) && intent.Data is not (null or 0))
            {
                if(attackSeq<=0 || intent.Data is not (EndsWithB or FinishesWithC))return;
                chain=intent.Data.Value;
                intent=new(intent.SkillId,intent.RequiresTargetInArea,null,intent.TargetUserId,intent.AttackDir);
            }
            bool plainHostFinish=IsHostSequencedPlainBossSkill(mob,normalizedSkillId);
            if(plainHostFinish && !intent.SkillId.StartsWith(OldSkillExecutePacketPrefix,StringComparison.Ordinal))return;
            if(HasReplicaVolley(mob,normalizedSkillId))return;
            bool committed=TryGetReplicaCompletion(mob,normalizedSkillId,out var action);
#if TOGETHER_QA
            if(mob is dc.en.mob.boss.MamaTick diagnostic)
                QaTickRelease(diagnostic,normalizedSkillId,attackSeq,committed,committed && action.HasExecuted);
#endif
            if(mob is dc.en.mob.boss.Dooku && normalizedSkillId=="batVolley" &&
               (intent.SkillId!=DookuBatVolley.Finish || (bats!=null && !committed)))return;
            BeastCue cue=default;
            var beast=mob as dc.en.mob.boss.DookuBeast;
            bool needsCue=beast!=null && BeastCue.Required(normalizedSkillId);
            CommittedAreaBook? sweep=null;
            if(needsCue)
            {
                if(!committed || attackSeq<=0 || intent.SkillId!=OldSkillChargeCompletePacketPrefix+normalizedSkillId ||
                   intent.TargetUserId is <1 or >PartyLimits.MaxPlayers || !BeastCue.TryRead(normalizedSkillId,intent.Data,out cue))
                {
                    Log.Warning("[MobsSync] Missing DookuBeast cue skill={Skill} seq={Seq}",normalizedSkillId,attackSeq);
                    return;
                }
                if(normalizedSkillId=="headLaser" &&
                   (!clientCommittedArea.TryGetValue(mob,out sweep) ||
                    !cue.CanFollow(attackSeq,sweep.LastSweep,sweep.LastSweepData,action.HasExecuted)))return;
            }
            bool queenInstant=committed && attackSeq>0 && QueenInstantSkill(mob,normalizedSkillId);
            if(!plainHostFinish && !queenInstant && sweep==null &&
               (committed ? action.HasExecuted : ShouldSkipClientOldSkillExecuteFromMarker(mob, normalizedSkillId)))
                return;

            // Never enter a native skill on a detached or transitioning entity.
            if (mob == null || mob.destroyed || mob._level == null ||
                (currentLevel != null && !SameNativeMobLevel(mob._level, currentLevel)))
                return;

            // HandBase chooses the pattern on its own AI turn. A host attack marker
            // can arrive without that turn on the guest. Keep host visuals and shots
            // instead of executing the native callback with a missing pattern.
            if (MissingHandPattern(mob,normalizedSkillId))
            {
                lock (Sync) clientQueuedOldSkillMarkers.Remove(mob);
                return;
            }

            var replayKey = BuildMobStateTypeSignature(mob) + "|" + normalizedSkillId;
            lock (Sync)
            {
                // Self-healing blocklist: a (boss type, skill) pair that ever threw is never
                // replayed again this session. The anim payload still shows the attack visually;
                // only the crashing native re-execution stops.
                if (s_poisonedOldSkillReplays.Contains(replayKey))
                    return;
            }

            try
            {
                if(!TryGetMobOldSkill(mob,normalizedSkillId,out var resolved))return;
                if(plainHostFinish)
                {
                    // These originals are plain OldSkill, not OldMobSkill. The
                    // existing received sequence high-water guard admits each
                    // legitimate throw/strike even during the same volley.
                    if(resolved is OldMobSkill || resolved.owner is not Mob owner || !IsSameNativeEntity(owner,mob))return;
                    if(BeastAddFinish(mob,normalizedSkillId))
                    {
                        if(attackSeq<=0 || intent.RequiresTargetInArea)return;
                        if(mob is dc.en.mob.Merman)
                        {
                            if(intent.Data is (-1 or 1))resolved.data=intent.Data;
                            // A prior protocol build can supply direction only on prepare.
                            else if(intent.Data!=null || resolved.data is not (-1 or 1) || resolved.chargeF<=0)return;
                        }
                    }
                    RegisterClientNetworkAttackExecuted(mob);
                    TrySetClientMobAttackTarget(mob,intent.TargetUserId,intent.AttackDir,forceRetarget:true);
                    TryWakeMobForForcedSimulation(mob);
                    if(!TryResolveClientExecuteTargetEntity(mob,intent.TargetUserId,out _))return;
                    if(VerticalBeastLance(mob,normalizedSkillId))
                        ReleaseBeastLance(mob,resolved,normalizedSkillId,attackSeq);
                    else if(mob is dc.en.mob.boss.Beholder eye && normalizedSkillId=="dash")
                        ReplayEyeDashFinish(eye,resolved,intent.Data);
                    else if(mob is dc.en.mob.boss.Beholder firing && intent.SkillId is (EyeVolleyCue.Ring or EyeVolleyCue.Mega) &&
                            EarlyArenaLive(firing,LobbySession.NetRef))
                        ReplayEyeVolley(firing,resolved,intent,attackSeq);
                    else if(mob is dc.en.mob.boss.TimeKeeper clock && normalizedSkillId is ("smokeBomb" or "dash"))
                        ReplayKeeperMove(clock,resolved,intent,attackSeq);
                    else if(mob is dc.en.mob.boss.TimeKeeper comboKeeper && normalizedSkillId is ("front" or "shuriken") &&
                            EarlyBossLive(comboKeeper,LobbySession.NetRef))
                        ReplayKeeperChain(comboKeeper,resolved,normalizedSkillId,intent.Data,false);
                    else if(mob is dc.en.mob.boss.Collector collector && normalizedSkillId==MobSyncPlainSkillPolicy.CollectorLob)
                        ReplayCollectorThrow(collector,resolved,intent.Data);
                    else ReplayHostCommittedFinish(resolved,()=>resolved.execute(null));
                    lock(Sync)clientQueuedOldSkillMarkers.Remove(mob);
                    return;
                }
                if(resolved is not OldMobSkill oldSkill)return;
                if(queenInstant && mob is dc.en.mob.boss.Queen queen)
                {
                    ReplayQueenInstant(queen,oldSkill,normalizedSkillId,intent,attackSeq);
                    return;
                }

                bool bladeChain=committed && attackSeq>0 && mob is dc.en.mob.AmazonBrutal &&
                    LighthouseCue.IsBladeChain(normalizedSkillId);
                if (TryGetChargingOldSkillId(mob, out var chargingOldSkillId,bladeChain))
                {
                    if (!string.Equals(chargingOldSkillId, normalizedSkillId, StringComparison.Ordinal) &&
                        !(mob is dc.en.mob.AmazonBase && committed && attackSeq>0 && oldSkill.chargeF>0 &&
                          IsServantCommit(mob,normalizedSkillId)))
                    {
#if TOGETHER_QA
                        if(mob is dc.en.mob.boss.giant.HandBase && normalizedSkillId=="shootGrid")
                            Log.Information("[QA660] Giant grid finish held by native charge {Other}",chargingOldSkillId);
#endif
                        return;
                    }
                }

                if(committed && intent.TargetUserId==0 && ReplicaEmptyGrab(mob,normalizedSkillId))
                {
                    if(oldSkill.owner is not Mob actual || !IsSameNativeEntity(actual,mob) || mob.life<=0)return;
                    RegisterClientNetworkAttackExecuted(mob);
                    // The original owner fell between prepare and contact.
                    // Complete the windup once without reacquiring a victim.
                    WithReplicaNativeEffectTransaction(mob,()=>
                    {
                        oldSkill.chargeF=0;
                        ReplayHostCommittedFinish(oldSkill,()=>oldSkill.execute(null));
                    });
                    lock(Sync)clientQueuedOldSkillMarkers.Remove(mob);
                    return;
                }
                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (intent.TargetUserId>0 && ResolveClientAttackTargetEntity(mob,intent.TargetUserId)==null)return;

                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out var finishTarget))
                    return;

                if(needsCue)
                {
                    if(oldSkill.owner is not Mob owner || !IsSameNativeEntity(owner,mob) ||
                       !BindBeastCue(beast!,normalizedSkillId,intent.Data,cue))
                    {
                        Log.Warning("[MobsSync] No local DookuBeast match skill={Skill} seq={Seq} data={Data}",
                            normalizedSkillId,attackSeq,intent.Data);
                        return;
                    }
                    if(sweep!=null)
                    {
                        sweep.LastSweep=attackSeq;
                        sweep.LastSweepData=intent.Data.GetValueOrDefault();
                        if(action.HasExecuted)sweep.Skills[normalizedSkillId]=new();
                    }
                    // These cues select live native objects. OldMobSkill itself expects null.
                    intent=new(intent.SkillId,intent.RequiresTargetInArea,null,intent.TargetUserId,intent.AttackDir);
                }

                if(mob is dc.en.mob.AmazonTactic rail && normalizedSkillId=="shoot")
                {
                    if(!committed || !FinishServantRail(rail,oldSkill,attackSeq))return;
                }
                else if (!TryGetChargingOldSkillId(mob, out _,bladeChain))
                {
                    if(ServantNeedsAim(mob,normalizedSkillId))
                    {
                        if(!PrepareServantAim(mob,oldSkill,normalizedSkillId,intent,finishTarget))return;
                    }
                    else if(committed && attackSeq>0 && mob is dc.en.mob.AmazonSurvival &&
                            normalizedSkillId is ("cc" or "cc2"))
                    {
                        if(intent.TargetUserId is <1 or >PartyLimits.MaxPlayers || intent.AttackDir is not (-1 or 1))return;
                        mob.aTarget=finishTarget;
                        mob.dir=intent.AttackDir;
                        if(!BeginServantCharge(oldSkill,intent.Data,false))return;
                    }
                    else if(mob is dc.en.mob.boss.Dooku late && normalizedSkillId is ("teleport" or "shadowStep"))
                        PrepareDookuFade(late,oldSkill);
                    else if(DirectRushPrepare(oldSkill))oldSkill.prepare(null);
                    else if (oldSkill is OldMobSkill oldMobSkill && TryExecuteClientOldSkillNativeLike(oldMobSkill, intent.Data))
                    { }
                    else
                    {
                        oldSkill.prepare(intent.Data);
                    }
                }

                if(ServantNeedsAim(mob,normalizedSkillId) &&
                   !BindServantAim(mob,normalizedSkillId,intent,finishTarget,true))return;
                if(committed && mob is dc.en.mob.boss.giant.HandBase hand &&
                   !BindGiantHandAction(hand,normalizedSkillId,sideFall))return;
                if(giantCharge is {} shoulder && (!committed || mob is not dc.en.mob.boss.giant.HandBase fist ||
                   !ApplyGiantCharge(fist,shoulder)))return;

                // Preparing may run user callbacks and replace the live handle.
                if(!IsSameNativeEntity(oldSkill.owner,mob))return;

                // An authored strike or area blast may play its telegraph
                // locally, but only the host's explicit finish authorizes
                // execution. Do not also fire the independent charge callback.
                WithReplicaNativeEffectTransaction(mob,()=>
                {
                    if(committed && mob is dc.en.mob.Shield shield && normalizedSkillId=="dash" &&
                       !HasResidentBranchPresentation(shield))
                    {
                        oldSkill.chargeF=0;
                        shield.dir=intent.AttackDir;
                        if(!HasMobCooldownKey(shield,ShieldDashKey))InvokeOldSkillChargeComplete(oldSkill);
                    }
                    else if(committed && WaitForAuthoritativeCharge(mob,normalizedSkillId))
                    {
                        if(mob is dc.en.mob.boss.Dooku arrival && normalizedSkillId is ("teleport" or "shadowStep"))
                        {
                            CloseDookuFade(arrival,false);
                            arrival.aTarget=finishTarget;
                        }
                        if (mob is dc.en.mob.boss.Behemoth && ArenaImpactCue.BridgeSkill(normalizedSkillId) ||
                            mob is dc.en.mob.boss.death.Death && normalizedSkillId=="scytheThrow")
                        {
                            mob.aTarget = finishTarget;
                            if (intent.AttackDir is -1 or 1) mob.dir = intent.AttackDir;
                        }
                        if((mob is dc.en.mob.HauntedArmor && normalizedSkillId=="throw" ||
                            mob is dc.en.mob.BoneThrower && normalizedSkillId=="ThrowBone" ||
                            mob is dc.en.mob.Werewolf && WolfStrike(normalizedSkillId) ||
                            mob is dc.en.mob.Merman && normalizedSkillId=="shoot") && BeastArenaAdd(mob))
                        {
                            mob.aTarget=finishTarget;
                            if(intent.AttackDir is -1 or 1)mob.dir=intent.AttackDir;
                        }
                        if(mob is dc.en.mob.boss.Queen && QueenReply.Regular(normalizedSkillId))
                        {
                            mob.aTarget=finishTarget;
                            if(intent.AttackDir is -1 or 1)mob.dir=intent.AttackDir;
                        }
                        // Native prepareOnOwnerTarget/charge callbacks can face the local
                        // Hero again. Restore this authored melee's verified actor/facing
                        // at its actual finish, after any fallback native preparation.
                        if(mob is dc.en.mob.AmazonBase && IsServantCommit(mob,normalizedSkillId) && intent.TargetUserId>0)
                        {
                            mob.aTarget=finishTarget;
                            if(intent.AttackDir is -1 or 1)mob.dir=intent.AttackDir;
                        }
                        if(mob is dc.en.mob.boss.MamaTick tick && playingTick is {} cast &&
                           IsSameNativeEntity(tick,cast.Boss))
                        {
                            if(cast.Kind==EarlyArenaCue.Spit)tick.dir=intent.AttackDir;
                            ArmTickEffects(tick,oldSkill,intent.SkillId,cast.Key,cast.Seq);
                        }
                        oldSkill.chargeF=0;
                        if(normalizedSkillId=="charge" && mob is dc.en.mob.Harpy bird &&
                           releasingHarpy is {} flight && IsSameNativeEntity(bird,flight.Actor))
                        {
                            if(!ReleaseHarpyFlight(bird,flight,intent,finishTarget,oldSkill))return;
                        }
                        else if(BindEarlyRelease(mob,oldSkill,normalizedSkillId,intent.AttackDir))
                            InvokeOldSkillChargeComplete(oldSkill);
                    }
                    else if(!committed)InvokeOldSkillChargeComplete(oldSkill);
#if TOGETHER_QA
                    Qa660MamaGate(mob,oldSkill,committed?"dispatch-committed":"dispatch-unscoped");
#endif
                    // @29255 can face the local Hero again during fallback
                    // preparation. Use the finish direction for every column.
                    if(committed && mob is dc.en.mob.boss.Dooku volley && DookuPattern.IsGrid(normalizedSkillId) &&
                       intent.AttackDir is -1 or 1)
                        volley.lockedDir=intent.AttackDir;
                    // #4962 reads this before the native charge reset. Only
                    // restore the actual rectangle from this skill; never
                    // copy host coordinates or force a hit on a local hero.
                    if(committed && swipeArea!=0)
                    {
                        if(oldSkill.areas is not {length:1} list || list.getDyn(0) is not dc.tool.Area {relativeTo:null} rect ||
                           !IsSameNativeEntity(mob,oldSkill.owner))return;
                        oldSkill.chargeArea=swipeArea==TickBladeCue.Strike?rect:null;
                        if(mob is dc.en.mob.boss.MamaTick water)
                            RememberTickWake(water,intent.AttackDir,rect.widPx);
                    }
                    if(MissingHandPattern(mob,normalizedSkillId))return;
                    if(committed && beast!=null && normalizedSkillId=="grab")
                        ReplayHostCommittedFinish(oldSkill,()=>ReplayBeastGrabLanding(beast,cue,
                            intent.TargetUserId,attackSeq,()=>oldSkill.execute(null)));
                    else if(committed)
                    {
                        if(chain!=0 && mob is dc.en.mob.boss.Dooku middle)
                            ReplayHostCommittedFinish(oldSkill,()=>MirrorDookuSlash(middle,oldSkill,chain));
                        else if(mob is dc.en.mob.AmazonTactic bow && normalizedSkillId=="airShoot" &&
                                attackSeq is >0 and <=int.MaxValue &&
                                ModEntry.Instance is {} flightOwner)
                            ReplayHostCommittedFinish(oldSkill,()=>flightOwner.ScheduleAirVolley(bow,(int)attackSeq,()=>oldSkill.execute(null)));
                        else if(mob is dc.en.mob.Merman && normalizedSkillId=="shoot" &&
                                intent.SkillId=="@oldcc:shoot" && BeastArenaAdd(mob))
                        {
                            if(attackSeq<=0 || intent.RequiresTargetInArea || intent.TargetUserId is <1 or >PartyLimits.MaxPlayers ||
                               intent.AttackDir is not (-1 or 1))return;
                            ReplayHostCommittedFinish(oldSkill,()=>WithAddLaunch(mob,null,
                                ()=>oldSkill.execute(null),intent.AttackDir,attackSeq));
                        }
                        else ReplayHostCommittedFinish(oldSkill,()=>oldSkill.execute(null));
                        if(action.HasExecuted && mob is dc.en.mob.AmazonBrutal blade && normalizedSkillId=="dashAtk")
                            BeginServantClimb(blade,intent.Data,attackSeq);
                        if(action.HasExecuted && mob is dc.en.mob.boss.giant.HandBase gun && normalizedSkillId is ("shootGrid" or "bulletHell"))
                            TrackGiantGrid(gun,attackSeq,false,normalizedSkillId=="bulletHell");
                        if(action.HasExecuted && sideFall!=0 && mob is dc.en.mob.boss.giant.SecondaryHand extra &&
                           ArmSideFall(extra,attackSeq,false)!=0 && sideFall==SideReady &&
                           GiantAction(extra.giant,0) is {} rest)
                            extra.curAction=rest; // #7765 must also wait for the first confirmed descent.
                        if(action.HasExecuted && mob is dc.en.mob.boss.giant.Hand fist && normalizedSkillId=="stompHell")
                            TrackGiantStomps(fist,attackSeq,false);
                        if(mob is dc.en.mob.boss.Dooku arrived && normalizedSkillId is ("teleport" or "shadowStep") &&
                           action.HasExecuted && intent.AttackDir is -1 or 1)arrived.dir=intent.AttackDir;
                        if(normalizedSkillId=="pillar" && action.HasExecuted && mob is dc.en.mob.boss.Dooku fire)
                            BindDookuFlames(fire,attackSeq);
                        if(bats!=null && action.HasExecuted && mob is dc.en.mob.boss.Dooku caster)
                            StartDookuBats(caster,ApiTryGetSyncId(caster),attackSeq,bats);
                    }
                    else oldSkill.execute(null);
                });
                lock (Sync)
                {
                    clientQueuedOldSkillMarkers.Remove(mob);
                }
            }
            catch (Exception ex)
            {
                bool poisoned;
                int failures;
                lock (Sync)
                {
                    s_oldSkillReplayFailures.TryGetValue(replayKey, out failures);
                    failures++;
                    s_oldSkillReplayFailures[replayKey] = failures;
                    poisoned = failures >= OldSkillReplayPoisonThreshold;
                    if (poisoned)
                        s_poisonedOldSkillReplays.Add(replayKey);
                }

                if (poisoned)
                    Log.Warning(ex, "[MobsSync] Client oldSkill execute failed {Failures}x (replay poisoned for this session): {SkillId}", failures, normalizedSkillId);
                else
                    Log.Warning(ex, "[MobsSync] Client oldSkill execute failed ({Failures}/{Threshold}), will retry: {SkillId}", failures, OldSkillReplayPoisonThreshold, normalizedSkillId);
            }
        }

        private static readonly HashSet<string> s_poisonedOldSkillReplays = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> s_oldSkillReplayFailures = new(StringComparer.Ordinal);
        /// <summary>
        /// Failures allowed per (type, skill) before the replay is poisoned for the session. One
        /// transient failure (mob mid-transition, detached level) used to disable the attack
        /// permanently — that is the "attack became invisible" symptom. Repeated failures mean the
        /// native body genuinely crashes on replay and must stay blocked.
        /// </summary>
        private const int OldSkillReplayPoisonThreshold = 3;

        private static void ProcessClientOldSkillPrepare(Mob mob, string rawSkillId, ClientMobAttackIntent intent,long sequence=0)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            try
            {
                if (!TryGetMobOldSkill(mob, normalizedSkillId, out var oldSkill))
                    return;

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (intent.TargetUserId>0 && ResolveClientAttackTargetEntity(mob,intent.TargetUserId)==null)return;

                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out var prepareTarget))
                    return;

                if(mob is dc.en.mob.Werewolf angry && intent.SkillId==WolfRagePrep && BeastArenaAdd(angry))
                {
                    if(oldSkill is not OldMobSkill roar || !SameOriginalSkill(roar,angry.rampageSkl) ||
                       !IsSameNativeEntity(roar.owner,angry) || !IsClientNetworkAttackReplayAllowed(angry) ||
                       intent.Data is not null || !LiveWolfCast(angry,intent,sequence,out _))return;
                    // EncounterSequence.Component orders this add separately
                    // from the boss. #20663 can send another real rampage
                    // without a release between the two preparations.
#if TOGETHER_QA
                    ModEntry.Instance?.QaPackRageLag(angry,roar,sequence);
#endif
                    var previous=new ReplicaWindup(roar.chargeF,roar.coolDownF);
                    bool started=previous.Begin(sequence,roar.active,roar.chargeMaxF,roar.chargeMul,
                        (charge,cooldown)=>{roar.chargeF=charge;roar.coolDownF=cooldown;},()=>
                        {
                            angry.aTarget=prepareTarget;
                            angry.dir=intent.AttackDir;
                            return roar.prepare(null);
                        });
#if TOGETHER_QA
                    ModEntry.Instance?.QaPackRageResult(angry,sequence,previous.Charge,previous.Cooldown,started);
#endif
                    return;
                }
                if(ServantNeedsAim(mob,normalizedSkillId))
                {
                    if(oldSkill is OldMobSkill aimed)
                        PrepareServantAim(mob,aimed,normalizedSkillId,intent,prepareTarget);
                    return;
                }
                if(mob is dc.en.mob.AmazonBase && IsServantCommit(mob,normalizedSkillId) &&
                   oldSkill is OldMobSkill serving && IsSameNativeEntity(serving.owner,mob))
                {
                    // #27167 only chooses facing. #4959 would re-run that
                    // choice against the local Hero and could also cancel
                    // the windup when the host is outside the local area.
                    bool ball=mob is dc.en.mob.AmazonSurvival && normalizedSkillId is ("cc" or "cc2");
                    if(ball && (intent.TargetUserId is <1 or >PartyLimits.MaxPlayers || intent.AttackDir is not (-1 or 1) ||
                        serving.chargeMaxF<=0 || serving.chargeMul<=0))return;
                    mob.aTarget=prepareTarget;
                    if(intent.AttackDir is -1 or 1)mob.dir=intent.AttackDir;
                    BeginServantCharge(serving,intent.Data,!ball);
                    return;
                }
                if(mob is dc.en.mob.boss.Dooku shifting && normalizedSkillId is ("teleport" or "shadowStep") &&
                   oldSkill is OldMobSkill nativeStep)
                {
                    PrepareDookuFade(shifting,nativeStep);
                    return;
                }
                if(DirectRushPrepare(oldSkill))
                {
                    oldSkill.prepare(null);
                    return;
                }
                if(mob is dc.en.mob.boss.Beholder preview && normalizedSkillId=="dash" &&
                   oldSkill is not OldMobSkill && EarlyArenaLive(preview,LobbySession.NetRef))
                {
                    ReplayEyePreview(preview,oldSkill,intent.Data);
                    return;
                }
                if (oldSkill is OldMobSkill oldMobSkill && TryExecuteClientOldSkillNativeLike(oldMobSkill, intent.Data))
                    return;

                if(mob is dc.en.mob.boss.TimeKeeper comboKeeper && normalizedSkillId is ("front" or "shuriken") &&
                   oldSkill is not OldMobSkill && EarlyBossLive(comboKeeper,LobbySession.NetRef))
                {
                    ReplayKeeperChain(comboKeeper,oldSkill,normalizedSkillId,intent.Data,true);
                    return;
                }
                if(mob is dc.en.mob.boss.TimeKeeper b && normalizedSkillId=="dash" && oldSkill is not OldMobSkill)
                    PrepareKeeperDash(b,oldSkill,intent.AttackDir);
                if (!oldSkill.prepare(intent.Data))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client oldSkill prepare failed: {SkillId}", normalizedSkillId);
            }
        }

        private static void ProcessClientNewSkillExecute(Mob mob, string rawSkillId, ClientMobAttackIntent intent)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            try
            {
                // Read the actual object once. A replacement between the name
                // check and execute may belong to a different cast or owner.
                var charging = mob.getChargingNewSkill();
                var skill = (charging ?? mob.getSkill(normalizedSkillId.AsHaxeString())) as MobSkill;
                if (skill == null || !string.Equals(skill.id?.ToString(), normalizedSkillId, StringComparison.Ordinal) ||
                    !IsSameNativeEntity(skill.owner, mob)) return;

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out var target)) return;

                if (charging == null)
                {
                    // v35 #1707 -> #1656 executes inline at zero charge and returns
                    // false when not ready. #1658 applies damage on every call.
                    if (!skill.prepare(intent.Data) || !(skill.chargeMaxF > 0)) return;
                    if (!IsSameNativeEntity(skill.owner, mob) ||
                        !TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out var current) ||
                        !IsSameNativeEntity(target,current)) return;
                }
                skill.execute(null);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client newSkill execute failed: {SkillId}", normalizedSkillId);
            }
        }

        private static void ProcessClientOldSkillQueue(Mob mob, ClientMobAttackIntent intent)
        {
            try
            {
                if (IsQueuedOrChargingOldSkillId(mob, intent.SkillId))
                    return;

                var haxeSkillId = intent.SkillId.AsHaxeString();
                if (!mob.hasOldSkill(haxeSkillId) || mob.getOldSkill(haxeSkillId) is not OldMobSkill oldSkill ||
                    !MatchesLocalSkill(mob,oldSkill,intent.SkillId)) return;

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (intent.TargetUserId>0 && ResolveClientAttackTargetEntity(mob,intent.TargetUserId)==null)return;

                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                    return;

                WithClientNetworkQueuedAttackContext(mob, () =>
                {
                    mob.queueAttack(oldSkill, intent.RequiresTargetInArea, intent.Data);
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client oldSkill queue failed: {SkillId}", intent.SkillId);
            }
        }

        private static void InvokeOldSkillChargeComplete(OldSkill oldSkill) => oldSkill.dynOnChargeComplete?.Invoke();

        private static bool TryExecuteClientOldSkillNativeLike(OldMobSkill oldSkill, int? data)
        {
            if (oldSkill == null)return false;
            // HL 4959 is not a query: even rejected prepares can call
            // onBeforePrepare, change cooldowns, or cancel delayed turning.
            // A thrown callback may have partially applied; let the enclosing
            // per-intent error handler stop instead of entering it a second time.
            return CoopCombatScopeRules.PrepareDistinctNativeModes(oldSkill,data,
                static (skill,mode,value)=>skill.prepareOnOwnerTarget(mode,value));
        }

        // Generic lookup (#1026) searches by id. Never replay the slot of a different
        // native owner after a registry refresh. Explicit field aliases use their own resolver.
        private static bool MatchesLocalSkill(Mob mob,OldSkill skill,string id) =>
            IsSameNativeEntity(skill.owner,mob) &&
            string.Equals(skill.id?.ToString(),id,StringComparison.Ordinal);

        private static bool TryGetMobOldSkill(Mob mob, string normalizedSkillId, out OldSkill oldSkill)
        {
            oldSkill = null!;
            if (mob == null || string.IsNullOrWhiteSpace(normalizedSkillId))
                return false;

            try
            {
                if(UsingTickSkill(mob,normalizedSkillId,out oldSkill) ||
                   BeastFieldSkill(mob,normalizedSkillId,out oldSkill))return true;
                if(MobSyncPlainSkillPolicy.IsCollectorAlias(normalizedSkillId))
                    return mob is dc.en.mob.boss.Collector c && TryGetCollectorSlot(c,normalizedSkillId,out oldSkill);
                var skillId = normalizedSkillId.AsHaxeString();
                if(mob.hasOldSkill(skillId) && mob.getOldSkill(skillId) is OldSkill builtIn &&
                   MatchesLocalSkill(mob,builtIn,normalizedSkillId))
                {
                    oldSkill=builtIn;return true;
                }
                // Queen's dynamic shock wave has a live native field, but does
                // not always appear in the generic skill table for this phase.
                if(mob is dc.en.mob.boss.Queen queen && normalizedSkillId=="shockWave" &&
                   queen.shockWaveAtk is OldMobSkill live && live.owner is Mob owner &&
                   IsSameNativeEntity(owner,mob) && live.id?.ToString()==normalizedSkillId)
                {
                    oldSkill=live;return true;
                }
                return false;
            }
            catch
            {
                oldSkill = null!;
                return false;
            }
        }

        private static bool IsQueuedOrChargingOldSkillId(Mob mob, string expectedSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(expectedSkillId))
                return false;

            if (IsQueuedOldSkillId(mob, expectedSkillId))
                return true;

            if (TryGetChargingOldSkillId(mob, out var chargingOldSkillId) &&
                string.Equals(chargingOldSkillId, expectedSkillId, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static bool IsQueuedOldSkillId(Mob mob, string expectedSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(expectedSkillId))
                return false;

            if (!TryGetQueuedOldSkillId(mob, out var queuedOldSkillId))
                return false;

            return string.Equals(queuedOldSkillId, expectedSkillId, StringComparison.Ordinal);
        }

        private static bool TryGetQueuedOldSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var queued = mob.queuedOldSkill;
                var queuedSkill = queued?.a;
                skillId = queuedSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static bool TryGetChargingOldSkillId(Mob mob, out string skillId,bool bladeChain=false)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var chargingOldSkill = mob.getChargingOldSkill() as OldSkill;
                skillId = chargingOldSkill?.id?.ToString() ?? string.Empty;
                if(bladeChain && mob is dc.en.mob.AmazonBrutal {dashPhase:true} b &&
                   chargingOldSkill is {chargeF:<=0} dash && skillId=="dashAtk")
                {
                    try
                    {
                        skillId=LighthouseCue.ChargeBehindWall(skillId,b.dashPhase,dash.chargeF,BladeCharges(b))??"";
                    }
                    catch { return true; } // Preserve #7203 if the native slots are retiring.
                }
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static bool TryGetChargingNewSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var chargingNewSkill = mob.getChargingNewSkill();
                skillId = chargingNewSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static void RegisterClientQueuedOldSkillMarker(Mob mob, string skillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            lock (Sync)
            {
                clientQueuedOldSkillMarkers[mob] = skillId;
            }
        }

        private static bool ShouldSkipClientOldSkillExecuteFromMarker(Mob mob, string incomingSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(incomingSkillId))
                return false;

            lock (Sync)
            {
                if (!clientQueuedOldSkillMarkers.TryGetValue(mob, out var markerSkillId))
                    return false;

                if (string.Equals(markerSkillId, incomingSkillId, StringComparison.Ordinal))
                {
                    clientQueuedOldSkillMarkers.Remove(mob);
                    // Marker is only meaningful if the mob is still actively queued/charging this skill
                    // (e.g. client-side behavior fired it and the host event would be a duplicate).
                    // If the skill is not queued/charging, the marker is stale from our own replay
                    // and the incoming host event is a fresh attack — do not skip.
                    if (IsQueuedOrChargingOldSkillId(mob, incomingSkillId))
                        return true;
                    return false;
                }

                if (!IsQueuedOrChargingOldSkillId(mob, markerSkillId))
                    clientQueuedOldSkillMarkers.Remove(mob);
            }

            return false;
        }

        private static bool TryGetCurrentClientAttackTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var attackTarget = mob.aTarget;
                if (attackTarget != null && IsPreservablePlayerCombatTargetForMob(mob, attackTarget))
                {
                    target = attackTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryGetCurrentClientNemesisTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var nemesisTarget = mob.nemesisTarget;
                if (nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, nemesisTarget))
                {
                    target = nemesisTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryResolveClientExecuteTargetEntity(Mob mob, int targetUserId, out Entity target)
        {
            target = null!;
            if (mob == null || !IsMobHostileToPlayers(mob))
                return false;

            if (targetUserId>0) return TryResolveClientDirectPlayerCombatTarget(mob,targetUserId,out target);
            if (TryGetCurrentClientAttackTarget(mob, out target))
                return true;
            if (TryGetCurrentClientNemesisTarget(mob, out target))
                return true;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected != null)
            {
                target = detected;
                return true;
            }

            return false;
        }

        private static void TrySetClientMobAttackTarget(Mob mob, int targetUserId, int attackDir, bool forceRetarget = false)
        {
            Entity? target = null;

            lock (Sync)
            {
                if (!forceRetarget &&
                    clientCachedAttackTargetByMob.TryGetValue(mob, out var cached) &&
                    cached != null &&
                    IsPreservablePlayerCombatTargetForMob(mob, cached))
                {
                    target = cached;
                }
            }

            if (target == null)
            {
                target = ResolveClientAttackTargetEntity(mob, targetUserId);

                // Only fall back to "whoever is nearby" when the host named NO target. If the host
                // did name one and we cannot resolve it locally, substituting the local player
                // re-aims an attack that was swung at someone else. That is why dodging behind a
                // boss still connected: the host's boss struck forward at the other player, the
                // replica retargeted the local hero standing behind it, and vanilla attack
                // resolution hit them.
                if (target == null && targetUserId <= 0 && IsMobHostileToPlayers(mob))
                    target = ResolveDetectedClientTargetEntity(mob);

                if (target == null)
                {
                    // Keep the authoritative facing so the swing still looks right, but leave the
                    // replica's attack target alone.
                    try
                    {
                        var hostDir = NormalizeDir(attackDir);
                        if (hostDir != 0)
                            mob.dir = hostDir;
                    }
                    catch
                    {
                    }

                    return;
                }

                lock (Sync)
                {
                    clientCachedAttackTargetByMob[mob] = target;
                }
            }

            var normalizedAttackDir = NormalizeDir(attackDir);
            if (!forceRetarget)
            {
                try
                {
                    if (targetUserId <= 0)
                    {
                        if (mob.aTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.aTarget))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }

                        if (mob.nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.nemesisTarget))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }
                    }
                    else
                    {
                        if (ReferenceEquals(mob.aTarget, target) || ReferenceEquals(mob.nemesisTarget, target))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }
                    }
                }
                catch
                {
                }
            }

            TrySetMobAttackTargetsExact(mob, target, attackDir, forceAttackDir: true);
        }

        private static Entity? ResolveClientAttackTargetEntity(Mob mob, int targetUserId)
        {
            if (!IsMobHostileToPlayers(mob))
                return null;

            if(targetUserId>0)return TryResolveClientDirectPlayerCombatTarget(mob,targetUserId,out var directTarget)?directTarget:null;
            if (TryGetCurrentClientAttackTarget(mob, out var attackTarget))
                return attackTarget;
            if (TryGetCurrentClientNemesisTarget(mob, out var nemesisTarget))
                return nemesisTarget;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected != null)
                return detected;

            return null;
        }

        private static bool TryResolveClientDirectPlayerCombatTarget(Mob mob, int targetUserId, out Entity target)
        {
            target = null!;
            if (mob == null || targetUserId <= 0 || !IsMobHostileToPlayers(mob))
                return false;

            var net = LobbySession.NetRef;
            var localId = net?.id ?? 0;
            if (localId <= 0)
                return false;

            if (targetUserId == localId)
            {
                var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                if (localHero != null && IsPreservablePlayerCombatTargetForMob(mob, localHero))
                {
                    target = localHero;
                    return true;
                }

                return false;
            }

            if (!ModEntry.TryGetClientIndex(localId, targetUserId, out var index) ||
                ModEntry.clientIds[index]!=targetUserId || ModEntry.Instance?.IsKnownPeerWorldDivergent(net!,targetUserId)==true)
                return false;

            // A departing player can leave a live proxy during the door fade.
            // A recent location in another branch invalidates this named target.
            if (net?.LocalSeat is {} group && ModEntry.Instance is {} room &&
                room.TryGetRemoteLocationBranch(targetUserId, out var area, out var branch) &&
                (area != group.World.Map || branch != group.World.Branch))
                return false;
            var client = ModEntry.clients[index];
            if (client == null || !IsPreservablePlayerCombatTargetForMob(mob, client))
                return false;

            target = client;
            return true;
        }

        private static Entity? ResolveDetectedClientTargetEntity(Mob mob)
        {
            if (mob == null)
                return null;
            if (!IsMobHostileToPlayers(mob))
                return null;

            s_clientDetectedTargetsScratch.Clear();
            var hero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (hero != null)
                s_clientDetectedTargetsScratch.Add(hero);

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null)
                    s_clientDetectedTargetsScratch.Add(client);
            }

            Entity? best = null;
            var bestDistSq = double.MaxValue;
            var mx = GetWorldX(mob);
            var my = GetWorldY(mob);

            for (int i = 0; i < s_clientDetectedTargetsScratch.Count; i++)
            {
                var candidate = s_clientDetectedTargetsScratch[i];
                if (candidate == null || ReferenceEquals(candidate, mob))
                    continue;
                if (!IsAcquirablePlayerCombatTargetForMob(mob, candidate, requireDetectArea: true))
                    continue;

                var dx = GetWorldX(candidate) - mx;
                var dy = GetWorldY(candidate) - my;
                var distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = candidate;
                }
            }

            s_clientDetectedTargetsScratch.Clear();
            return best;
        }

        private static bool HasLocalQueuedOrChargingSkill(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                if (mob.queuedSkill != null)
                    return true;
            }
            catch
            {
            }

            try
            {
                if (mob.queuedOldSkill?.a != null)
                    return true;
            }
            catch
            {
            }

            return TryGetChargingOldSkillId(mob, out _) || TryGetChargingNewSkillId(mob, out _);
        }

        private static void RegisterClientNetworkAttackExecuted(Mob mob)
        {
            MarkClientNetworkAttackActive(mob);
        }

        private static bool TryFinalizeHostMobDeath(Mob mob)
        {
            if (mob == null)
                return true;

            try
            {
                if (mob.destroyed)
                    return true;
            }
            catch
            {
            }

            var life = GetMobLifeOrFallback(mob, 1);
            if (life > 0)
                return false;

            try
            {
                mob.life = 0;
                mob.onDie();
            }
            catch
            {
            }

            try
            {
                return mob.destroyed || GetMobLifeOrFallback(mob, 1) <= 0;
            }
            catch
            {
                return true;
            }
        }

        private static bool ShouldReplayIncomingHitWithoutLifeDelta(Mob mob)
        {
            if (mob == null)
                return false;

            var typeId = GetMobTypeIdSafe(mob);
            if (string.Equals(typeId, "mushroom", StringComparison.OrdinalIgnoreCase))
                return true;

            var runtimeClass = GetMobRuntimeClassKeySafe(mob);
            return string.Equals(runtimeClass, "Mushroom", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when this mob is culled on THIS machine (far from the local hero, vanilla is not
        /// simulating it). Client-side, such mobs must not be pushed into vanilla simulation:
        /// their behavior state was never proximity-initialized, and forcing them awake makes vanilla
        /// update null-deref a few frames later (Null access .cx while fighting far from the
        /// host). Returns false on any read failure so callers fall back to existing behavior.
        /// </summary>
        private static bool IsMobCulledLocally(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return mob.isOutOfGame && !mob.isOnScreen;
            }
            catch
            {
                return false;
            }
        }

        private static void TryReplayIncomingSpecialHitReaction(Mob mob, double damageHint = 1.0)
        {
            if (mob == null)
                return;

            // Cosmetic replay only: skip it on clients for mobs culled locally. Running vanilla
            // hit resolution on a sleeping, never-initialized mob is hazardous, and the reaction
            // is off-screen anyway. The authoritative life still arrives via state snapshots.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            try
            {
                ReplicateMobStrike(mob,() =>
                RunWithSuppressedMobHitSend(() =>
                {
                    var safeDamage = double.IsFinite(damageHint) && damageHint > 0.0
                        ? System.Math.Clamp(damageHint, 1.0, System.Math.Max(1.0, GetMobLifeOrFallback(mob, 1) * 8.0))
                        : 1.0;
                    Hero? replaySourceHero = null;
                    if (IsHost(LobbySession.NetRef))
                    {
                        replaySourceHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                        try
                        {
                            if (replaySourceHero != null && replaySourceHero.destroyed)
                                replaySourceHero = null;
                        }
                        catch
                        {
                            replaySourceHero = null;
                        }
                    }

                    var attackUtils = AttackUtils.Class;
                    var createFromHero = attackUtils?.createFromHero;
                    var hit = attackUtils?.hit;
                    if (createFromHero != null && hit != null)
                    {
                        var attack = createFromHero(replaySourceHero, safeDamage, null);
                        if (attack != null)
                        {
                            // Client already resolved its own hero scaling/Combo/perks into damageHint.
                            // Disable host hero scaling here so the host never re-scales with host stats.
                            try { attack.useHeroScaling = false; } catch { }
                            hit(attack, mob);
                            return;
                        }
                    }

                    var createFromHeroAndHit = attackUtils?.createFromHeroAndHit;
                    if (createFromHeroAndHit != null)
                    {
                        _ = createFromHeroAndHit(replaySourceHero, safeDamage, null, mob);
                        return;
                    }
                }));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Special incoming mob hit replay failed");
            }
        }

        private static void TryWakeMobForForcedSimulation(Mob mob)
        {
            if (mob == null)
                return;

            // The wake is required on the authoritative HOST (it must simulate mobs that remote
            // players are fighting). On clients it only served cosmetic hit/death replays; waking
            // a locally culled mob there runs vanilla behavior logic on uninitialized state and crashes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            PromoteMobToSyncVisibleState(mob);
        }

        private static bool ShouldSendHostContactPacket(Mob mob, Entity? target)
        {
            if (mob == null)
                return false;

            var userId = ResolveHostTargetUserId(target ?? ResolveCurrentHostPlayerCombatTarget(mob), LobbySession.NetRef?.id ?? 0);
            if (userId <= 0)
                return false;

            lock (Sync)
            {
                if (!contactNotices.TryGetValue(mob, out var notice))
                    contactNotices[mob] = notice = new ContactNotice();
                return notice.ShouldSend(userId, Environment.TickCount64);
            }
        }

        private static Mob? ResolveMobFromHitLocked(NetNode.MobHit hit)
        {
            if (CheckRetired(hit.MobIndex)) return null;
            var registryMob = ResolveMobBySyncIdLocked(hit.MobIndex);
            var typeMatchesRegistry = MobHitRegistryTypeMatchesLocked(registryMob, hit);

            if (registryMob != null && typeMatchesRegistry)
            {
                if (!MobHitRegistryStillTrustworthyLocked(registryMob, hit))
                {
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "hit",
                        hit.MobIndex,
                        hit.Type ?? string.Empty,
                        BuildMobStateTypeSignature(registryMob),
                        "position_mismatch");
                    // The host DOES own this identity, so the client is not hitting a ghost - the
                    // two simulations have drifted apart far enough that the position no longer
                    // corroborates. Dropping and saying nothing left the client hitting a mob that
                    // could never take damage. Force an authoritative keyframe so the client snaps
                    // back onto the host's position and the NEXT hit corroborates.
                    RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "position_mismatch");
                    return null;
                }

                return registryMob;
            }

            // A type-signature disagreement on a sync id the host still owns is NOT proof that the
            // client is hitting the wrong thing. The sync id is the authoritative identity; the type
            // string is only a bind hint, and it legitimately changes under the host's feet when an
            // elite transforms, a boss swaps in a phase proxy, or a mob is replaced in place. Vetoing
            // the damage there produced exactly the reported symptom: an enemy the client can hit
            // forever and never kill, with the host seeing full HP.
            //
            // Position is what actually disambiguates, so require that instead and let the host's
            // native damage path decide the rest.
            if (registryMob != null && MobHitRegistryStillTrustworthyLocked(registryMob, hit))
            {
                MobSyncTrace.LogFallbackMatchResolved(
                    "hit_type_mismatch_accepted_by_position",
                    hit.MobIndex,
                    hit.Type ?? string.Empty,
                    hit.X,
                    hit.Y,
                    candidateCount: 1,
                    rebound: false);
                // The client's bind hint is stale; a fresh authoritative state carries the new
                // signature so later packets stop mismatching.
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_mismatch_accepted");
                return registryMob;
            }

            var missReason = registryMob == null ? "missing_sync_id" : "type_mismatch";
            s_diagHitResolveFails++;
            MobSyncTrace.LogHitResolveFail(hit.MobIndex, missReason);
            MobSyncTrace.LogIncomingMappingMismatch(
                "hit",
                hit.MobIndex,
                hit.Type ?? string.Empty,
                registryMob != null ? BuildMobStateTypeSignature(registryMob) : string.Empty,
                missReason);

            // Host-side recovery: if the sync-id dictionary was pruned but the actual mob is
            // still alive in the current level, rebind by type + nearby position. This keeps
            // client kills authoritative without reviving a host-only ghost mob later.
            if (registryMob == null &&
                TryResolveHostMissingHitMobLocked(hit, out var fallbackMob, out var candidateCount) &&
                fallbackMob != null)
            {
                if (!TryRebindTrackedMobSyncIdLocked(fallbackMob, hit.MobIndex)) return null;
                MobSyncTrace.LogFallbackMatchResolved(
                    "hit_missing_sync_id",
                    hit.MobIndex,
                    hit.Type ?? string.Empty,
                    hit.X,
                    hit.Y,
                    candidateCount,
                    rebound: true);
                return fallbackMob;
            }

            // Only unresolved missing_sync_id feeds the ghost despawn echo: the host tracks NO mob
            // and cannot find a live local candidate, so the client's same-generation mob at this
            // syncId can only be stale. (type_mismatch means the host DOES have a mob there —
            // echoing a death then could kill a legitimate mob.)
            if (registryMob == null)
            {
                // A dormant client tombstone means the host still owns this sync id and is pushing
                // hits for it. Recreate the replica from the hit's own identity instead of letting
                // missing_sync_id silently drop the damage forever.
                if (TryRecoverTombstonedSyncIdLocked(
                        hit.MobIndex,
                        hit.Type,
                        hit.X,
                        hit.Y,
                        out var tombstoneHitMob) &&
                    tombstoneHitMob != null)
                {
                    // The replica is bound to the sync id, so the incoming hit now resolves to it.
                    return tombstoneHitMob;
                }

                // The id is tombstoned (recovery still cooling down or creation pending). It is NOT
                // a ghost the host has abandoned — skip the death echo or the client would spook
                // itself into despawning the very mob the host is still fighting.
                if (HasClientMobTombstoneLocked(hit.MobIndex))
                    return null;

                NoteMissing(hit.MobIndex);
                RecordGhostHitMissLocked(hit);
            }
            else
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_and_position_mismatch");

            return null;
        }

        /// <summary>
        /// Host side: a client reported damage against a sync id we own but could not corroborate.
        /// Republish that mob's authoritative state so the client's mapping (position, type
        /// signature, HP) is repaired and its next hit resolves.
        /// </summary>
        /// <remarks>
        /// This is the missing half of the ghost-despawn echo. That echo covers "the host has
        /// nothing at this id, kill the client's ghost"; this covers "the host DOES have something,
        /// but the client's picture of it is stale". Without it, an unresolvable hit was a pure
        /// dead end and the mismatch persisted for the lifetime of the mob, which is what turns a
        /// transient desync into a permanently unkillable enemy. Rate-limited per sync id so a
        /// client spamming hits on a genuinely wrong id cannot amplify into a packet storm.
        /// </remarks>
        private static void RequestAuthoritativeHitReconcileLocked(Mob? mob, int syncId, string reason)
        {
            if (mob == null || syncId < 0)
                return;
            if (!IsHost(LobbySession.NetRef))
                return;

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var minTicks = (long)(System.Diagnostics.Stopwatch.Frequency * HitReconcileMinIntervalSeconds);
            if (s_lastHitReconcileTicksBySyncId.TryGetValue(syncId, out var last) &&
                last != 0 &&
                now - last < minTicks)
            {
                return;
            }

            s_lastHitReconcileTicksBySyncId[syncId] = now;
            EnqueueHostMobDirtyLocked(syncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            Log.Information(
                "[MobSync] host hit reconcile syncId={SyncId} reason={Reason}: republishing authoritative state",
                syncId,
                reason);
        }

        private static bool TryResolveHostMissingHitMobLocked(NetNode.MobHit hit, out Mob? uniqueMob, out int candidateCount)
        {
            uniqueMob = null;
            candidateCount = 0;

            if (!IsHost(LobbySession.NetRef))
                return false;
            // Fence retired/sentinel ids. Rebinding onto 0 (or an id the host never issued) is what
            // reintroduced Spinner/Worm/Hurler ownership under syncId=0 on PrisonCourtyard.
            if (hit.MobIndex <= 0 || hit.MobIndex >= nextRuntimeSyncId)
                return false;
            if (string.IsNullOrWhiteSpace(hit.Type))
                return false;
            if (!double.IsFinite(hit.X) || !double.IsFinite(hit.Y))
                return false;

            var level = currentLevel;
            var entities = level?.entities;
            if (entities == null || entities.length <= 0)
                return false;

            var maxDistanceSq = MobHitMissingSyncIdRebindDistancePx * MobHitMissingSyncIdRebindDistancePx;
            var bestDistanceSq = double.MaxValue;
            var secondBestDistanceSq = double.MaxValue;
            var bestCellExact = false;
            var secondBestCellExact = false;
            Mob? bestMob = null;
            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hitCx, out var hitCy);

            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not Mob mob)
                    continue;
                if (!IsStateRebindCandidateLocked(mob) || GetMobLifeOrFallback(mob, 0) <= 0)
                    continue;
                if (!DoesMobMatchStateType(mob, hit.Type))
                    continue;

                // Do not steal a HEALTHY sync id bound to another living mob: that is a host
                // wrapper duplicate of this enemy, still alive under its own id. This fallback
                // only reclaims mobs that are alive locally but lost/unbound in the host registry —
                // including a mob whose reverse mapping points at an id with no (or a stale)
                // forward entry, which is orphaned garbage and safe to rebind.
                if (MobToId.TryGetValue(mob, out var existingSyncId) && existingSyncId != hit.MobIndex)
                {
                    if (IdToMob.TryGetValue(existingSyncId, out var forwardMob) &&
                        ReferenceEquals(forwardMob, mob))
                        continue;
                }

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - hit.X;
                    dy = GetWorldY(mob) - hit.Y;
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (distanceSq > maxDistanceSq)
                    continue;

                GetMobWorldCells(mob, out var mobCx, out var mobCy);
                var cellExact = mobCx == hitCx && mobCy == hitCy;

                candidateCount++;
                var prefer = bestMob == null ||
                             (cellExact && !bestCellExact) ||
                             (cellExact == bestCellExact && distanceSq < bestDistanceSq);
                if (prefer)
                {
                    if (bestMob != null)
                    {
                        secondBestDistanceSq = bestDistanceSq;
                        secondBestCellExact = bestCellExact;
                    }
                    bestDistanceSq = distanceSq;
                    bestCellExact = cellExact;
                    bestMob = mob;
                }
                else if (cellExact == bestCellExact && distanceSq < secondBestDistanceSq)
                {
                    secondBestDistanceSq = distanceSq;
                    secondBestCellExact = cellExact;
                }
            }

            if (bestMob == null || candidateCount <= 0)
                return false;

            if (candidateCount > 1 &&
                secondBestDistanceSq < double.MaxValue &&
                secondBestCellExact == bestCellExact &&
                System.Math.Sqrt(secondBestDistanceSq) - System.Math.Sqrt(bestDistanceSq) < MobFallbackMinimumScoreGap)
            {
                lock (Sync)
                {
                    var currentFrame = (int)GetCurrentFrame(null);
                    if (currentFrame - s_lastAmbiguousFallbackLogFrame >= AmbiguousFallbackLogCooldownFrames)
                    {
                        MobSyncTrace.LogAmbiguousMatchRejected(
                            "hit_missing_sync_id",
                            hit.MobIndex,
                            hit.Type ?? string.Empty,
                            hit.X,
                            hit.Y,
                            candidateCount);
                        s_lastAmbiguousFallbackLogFrame = currentFrame;
                    }
                }
                return false;
            }

            uniqueMob = bestMob;
            return true;
        }

        /// <summary>
        /// Called under <c>Sync</c>. Counts missing_sync_id hits per syncId; once the same syncId
        /// has missed at least <see cref="GhostHitMissMinCount"/> times spanning at least
        /// <see cref="GhostHitMissMinSeconds"/>, queues a life=0 state echo (rate-limited per
        /// syncId). Late hits on freshly killed mobs produce only 1-2 misses and never trigger.
        /// </summary>
        private static void RecordGhostHitMissLocked(NetNode.MobHit hit)
        {
            // Never ghost-echo NetId 0 / negative: 0 is reserved and re-echoing it is what
            // re-seeded the courtyard syncId=0 type thrash after the real owner was gone.
            if (hit.MobIndex <= 0)
                return;

            if (s_ghostHitMissGeneration != hit.Generation)
            {
                s_ghostHitMissBySyncId.Clear();
                s_ghostHitMissGeneration = hit.Generation;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!s_ghostHitMissBySyncId.TryGetValue(hit.MobIndex, out var record))
            {
                record = new GhostHitMissRecord { FirstMissTicks = now };
                s_ghostHitMissBySyncId[hit.MobIndex] = record;
            }

            record.Count++;
            if (record.Count < GhostHitMissMinCount)
                return;
            if (now - record.FirstMissTicks < (long)(System.Diagnostics.Stopwatch.Frequency * GhostHitMissMinSeconds))
                return;
            if (record.LastEchoTicks != 0 &&
                now - record.LastEchoTicks < (long)(System.Diagnostics.Stopwatch.Frequency * GhostHitEchoMinIntervalSeconds))
                return;

            record.LastEchoTicks = now;
            s_ghostDespawnEchoScratch.Add(new NetNode.MobStateSnapshot(
                hit.MobIndex,
                hit.X,
                hit.Y,
                0,
                0,
                0,
                string.Empty,
                hit.Type ?? string.Empty,
                string.Empty,
                hit.Generation));
        }

        /// <summary>
        /// Sends queued ghost despawn echoes. Host only; discards silently on client role.
        /// </summary>
        private static void FlushGhostDespawnEchoes(NetNode? net, bool isHost)
        {
            List<NetNode.MobStateSnapshot>? toSend = null;
            lock (Sync)
            {
                if (s_ghostDespawnEchoScratch.Count == 0)
                    return;

                if (!isHost || net == null || !net.IsAlive)
                {
                    s_ghostDespawnEchoScratch.Clear();
                    return;
                }

                toSend = new List<NetNode.MobStateSnapshot>(s_ghostDespawnEchoScratch);
                s_ghostDespawnEchoScratch.Clear();
            }

            for (int i = 0; i < toSend.Count; i++)
            {
                Log.Warning(
                    "[MobSync] ghost mob despawn echo syncId={SyncId} type={Type}",
                    toSend[i].Index,
                    toSend[i].Type);
            }

            try
            {
                net!.SendMobStates(toSend);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Ghost despawn echo send failed");
            }
        }

        private static bool MobHitRegistryTypeMatchesLocked(Mob? registryMob, NetNode.MobHit hit)
        {
            if (registryMob == null)
                return false;
            if (string.IsNullOrWhiteSpace(hit.Type))
                return true;
            return DoesMobMatchStateType(registryMob, hit.Type);
        }

        private static bool MobHitRegistryStillTrustworthyLocked(Mob mob, NetNode.MobHit hit)
        {
            // Allow normal motion and in-place transformations. A grounded mob
            // sharing the reported column still has to be within the drift limit.
            try
            {
                var dx = GetWorldX(mob) - hit.X;
                var dy = GetWorldY(mob) - hit.Y;
                if (double.IsFinite(dx) && double.IsFinite(dy))
                    return (dx * dx + dy * dy) <= (MobHitTrustedSyncIdDistancePx * MobHitTrustedSyncIdDistancePx);
            }
            catch
            {
            }

            return false;
        }

        private static Mob? ResolveMobFromDieLocked(NetNode.MobDie die)
        {
            lock (Sync)
            {
                var mapped = ResolveMobBySyncIdLocked(die.MobIndex);
                if (mapped != null)
                {
                    if (string.IsNullOrWhiteSpace(die.Type) ||
                        DoesMobMatchStateType(mapped, die.Type) ||
                        (BossSyncHelpers.IsBossMob(mapped) && DoesBossMatchAuthoritativeType(mapped, die.Type)))
                    {
                        return mapped;
                    }

                    // MOBDIE is keyed by the host-owned NetId. An elite may have changed its
                    // native wrapper/type signature before the death packet arrives, and an
                    // elite teleport makes position corroboration unreliable. The mapping has
                    // already passed generation/level validation in ResolveMobBySyncIdLocked;
                    // preserve it and finish vanilla onDie instead of stranding the replica at
                    // zero HP.
                    if (IsStateRebindCandidateLocked(mapped) &&
                        MappingOwnsSyncIdLocked(mapped, die.MobIndex))
                    {
                        MobSyncTrace.LogFallbackMatchResolved(
                            "death_type_mismatch_accepted_by_authoritative_id",
                            die.MobIndex,
                            die.Type,
                            die.X,
                            die.Y,
                            candidateCount: 1,
                            rebound: false);
                        return mapped;
                    }

                    InvalidateTrackedSyncCacheLocked(die.MobIndex, "death_type_mismatch");
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "death",
                        die.MobIndex,
                        die.Type,
                        BuildMobStateTypeSignature(mapped),
                        "type_mismatch");
                }

                // An untyped legacy MOBDIE packet must never let an
                // unrelated missing normal-mob death fall through and select the only boss.
                if (string.IsNullOrWhiteSpace(die.Type))
                    return null;

                // MOBEVENT deaths carry the host type signature.  This is the last-resort path for
                // a boss whose native phase rebuilt the local wrapper between its final HP state
                // and death packet.  Require one unique compatible boss; never guess among Boss
                // Rush encounters.
                Mob? uniqueBoss = null;
                var candidateCount = 0;
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var candidate = trackedMobs[i];
                    if (candidate == null || !IsStateRebindCandidateLocked(candidate) ||
                        !BossSyncHelpers.IsBossMob(candidate) ||
                        !DoesBossMatchAuthoritativeType(candidate, die.Type))
                    {
                        continue;
                    }

                    candidateCount++;
                    uniqueBoss = candidate;
                    if (candidateCount > 1)
                        return null;
                }

                if (uniqueBoss == null)
                    return null;

                if (!TryRebindTrackedMobSyncIdLocked(uniqueBoss, die.MobIndex)) return null;
                return uniqueBoss;
            }
        }

        private static Mob? ResolveMobBySyncIdLocked(int mobIndex)
        {
            var mob = ResolveTrackedMobBySyncIdLocked(mobIndex);
            if (mob == null || !IsSyncMob(mob))
            {
                if (mob == null)
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "tracked_null");
                else
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "not_sync_mob");
                return null;
            }

            try
            {
                if (mob.destroyed || mob._level == null)
                {
                    s_trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(
                        mobIndex,
                        "HIT_RESOLVE",
                        mob.destroyed ? "mapped_but_destroyed" : "mapped_but_level_null");
                    return null;
                }

                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                {
                    s_trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_level_mismatch");
                    return null;
                }
            }
            catch
            {
                s_trackedMobValidationPending = true;
                LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_threw");
                return null;
            }

            return mob;
        }

        private static bool IsKnownRemoteHitSenderOnHost(NetNode? net, int senderId)
        {
            if (!IsHost(net))
                return true;

            var localId = net?.id ?? 0;
            if (senderId <= 0 || senderId == localId ||
                ModEntry.Instance?.IsKnownPeerWorldDivergent(net!, senderId) == true)
                return false;

            if (!ModEntry.TryGetClientIndex(localId, senderId, out var index))
                return false;

            if (index < 0 || index >= ModEntry.clientIds.Length)
                return false;

            return ModEntry.clientIds[index] == senderId;
        }

        private static bool TryGetMobLifeAndMaxSafe(Mob mob, out int life, out int maxLife)
        {
            life = 0;
            maxLife = 1;
            if (mob == null)
                return false;

            try
            {
                life = mob.life;
                maxLife = System.Math.Max(1, mob.maxLife);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int GetMobLifeOrFallback(Mob mob, int fallback)
        {
            if (mob == null)
                return fallback;

            try
            {
                return mob.life < 0 ? 0 : mob.life;
            }
            catch
            {
                return fallback;
            }
        }

        /// <summary>Scale mob HP for multiplayer: +0.5 per player for regular mobs, +2 per player for bosses.</summary>
        private static void ScaleMobHpForMultiplayer(Mob mob)
        {
            BossHpScaling.ScaleForMultiplayer(mob);
        }
    }
}
