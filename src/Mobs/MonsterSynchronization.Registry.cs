using System;
using System.Collections.Generic;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Host-owned NetId registry. Native game entity ids and client entity-list indexes are never
    /// identities. The host assigns monotonic NetIds per level generation; clients only bind local
    /// <see cref="Mob"/> references to those NetIds via MOBREG or a one-shot type+spawn state bind.
    /// </summary>
    public partial class MobsSynchronization
    {
        /// <summary>One-shot bind radius for unbound locals matching a host registry/state entry.</summary>
        private const double ClientRegistryBindMaxDistancePx = 24.0 * 8.0;

        private static readonly List<NetNode.MobRegistryEntry> s_mobRegistryScratch = new();
        private static int s_lastHostMobRegistryToken;
        private static double s_lastHostMobRegistrySendFrame = -99999.0;
        private static int s_hostMobRegistryResendsRemaining;
        private sealed class ShrineOrigin(int x,int y){internal readonly int X=x,Y=y;}
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob,ShrineOrigin> hostShrineOrigin=new();
        private sealed record ShrineAnnounce(Mob Mob,long Next,int Remaining);
        private static readonly Dictionary<int,ShrineAnnounce> hostShrineAnnouncements=new();
        private static readonly List<NetNode.MobRegistryEntry> hostShrineBurst=new();
        private static readonly Dictionary<int,(int X,int Y)> clientShrineOrigins=new();

        internal static void RememberHostShrineReplica(Mob mob,int x,int y)
        {
#if TOGETHER_QA
            if(Environment.GetEnvironmentVariable("QA6410_LEGACY_SHRINE")=="1") return;
#endif
            if(!IsHostAuthorityForNetIds() || mob.destroyed || x is <0 or >50000 || y is <0 or >50000)return;
            hostShrineOrigin.Remove(mob);
            hostShrineOrigin.Add(mob,new(x,y));
            if(!SameNativeMobLevel(mob._level,currentLevel))return;
            if(TryGetMobSyncId(mob,out int id) && id>0)
            {
                hostShrineAnnouncements[id]=new(mob,0,4);
#if TOGETHER_QA
                if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "roof6410" or "rune6410")
                    Serilog.Log.Information("[QA6410][SHRINE] original host shrine {X},{Y} assigned live id={Id} type={Type}",x,y,id,mob.GetType().Name);
#endif
            }
        }

        private static NetNode.MobRegistryEntry BuildRegistryEntry(Mob mob,int id,int gen,string type,double x,double y) =>
            hostShrineOrigin.TryGetValue(mob,out var origin)?new(id,gen,type,x,y,origin.X,origin.Y):new(id,gen,type,x,y);

#if TOGETHER_QA
        internal static bool Qa6410IsShrineMob(Mob mob,int x,int y)=>
            hostShrineOrigin.TryGetValue(mob,out var o) && o.X==x && o.Y==y;
#endif

        private static string AppendShrineOrigin(Mob mob,string body)=>hostShrineOrigin.TryGetValue(mob,out var o)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture,$"{body}{(body.Length>0?".":"")}so:{o.X}:{o.Y}") : body;

        private static NetNode.MobRegistryEntry RepairRegistryEntry(NetNode.MobStateSnapshot s)
        {
            if(!string.IsNullOrEmpty(s.StatePayload))
                foreach(var field in Uri.UnescapeDataString(s.StatePayload).Split('.'))
                {
                    if(!field.StartsWith("so:",StringComparison.Ordinal))continue;
                    var parts=field.Split(':');
                    if(parts.Length==3 && int.TryParse(parts[1],out var x) && int.TryParse(parts[2],out var y) &&
                        x is >=0 and <=50000 && y is >=0 and <=50000)
                        return new(s.Index,s.Generation,s.Type,s.X,s.Y,x,y);
                }
            return new(s.Index,s.Generation,s.Type,s.X,s.Y);
        }

        private static void FlushHostShrineRegistry(NetNode net,int gen)
        {
            if(hostShrineAnnouncements.Count==0)return;
            long now=Environment.TickCount64;
            hostShrineBurst.Clear();
            foreach(var (id,row) in hostShrineAnnouncements.ToArray())
            {
                if(row.Mob.destroyed || row.Mob.life<=0 || row.Mob._level!=currentLevel ||
                    !TryGetMobSyncId(row.Mob,out var currentId) || currentId!=id)
                {hostShrineAnnouncements.Remove(id);continue;}
                if(now<row.Next || hostShrineBurst.Count>=12)continue;
                hostShrineBurst.Add(BuildRegistryEntry(row.Mob,id,gen,BuildMobStateTypeSignature(row.Mob),GetWorldX(row.Mob),GetWorldY(row.Mob)));
                if(row.Remaining<=1)hostShrineAnnouncements.Remove(id);
                else hostShrineAnnouncements[id]=row with{Next=now+360,Remaining=row.Remaining-1};
            }
            if(hostShrineBurst.Count>0)net.SendMobRegistry(gen,hostShrineBurst);
            hostShrineBurst.Clear();
        }

        private static bool IsHostAuthorityForNetIds() =>
            LobbySession.NetRef?.IsHost == true;

        /// <summary>
        /// Host assigns NetIds in walk order (assignment order only). Clients track unbound mobs
        /// and wait for MOBREG / state packets — they never invent NetIds from list index.
        /// </summary>
        private static void AssignHostNetIdsForRebuildLocked(IReadOnlyList<Mob> candidateTrackedMobs,int generation)
        {
            // Continue the session-monotonic allocator instead of restarting at 0. See the note in
            // ResetMobTrackingStateLocked: an id must never be reused for a different enemy, because
            // a same-level rebuild produces an identical wire generation and cannot fence the reuse.
            for (var i = 0; i < candidateTrackedMobs.Count; i++)
            {
                var mob = candidateTrackedMobs[i];
                if (mob == null)
                    continue;

                trackedMobs.Add(mob);
                trackedMobIndices[mob] = trackedMobs.Count - 1;

                if (!IsHostAuthorityForNetIds())
                    continue;

                var netId=GetHostResidentMobIdLocked(mob,generation);
                MobToId[mob] = netId;
                IdToMob[netId] = mob;
                StampHostBossNetIdLocked(mob, netId);
            }
        }

        private static void StampHostBossNetIdLocked(Mob mob, int netId)
        {
            if (mob == null || netId < 0)
                return;

            try
            {
                if (!BossSyncHelpers.IsBossMob(mob))
                    return;
            }
            catch
            {
                return;
            }

            // Fold boss bid into the same NetId space for this level generation.
            // EntityId is 1-based on the wire (0 = none). NetId remains 0-based in maps.
            var entityId = netId + 1;
            s_hostBossIdentities.Remove(mob);
            s_hostBossIdentities.Add(mob, new HostBossIdentity { EntityId = entityId });
            TrackHostPrimaryBossLocked(mob, entityId);
        }

        private static void QueueHostMobRegistryAfterRebuild()
        {
            if (!IsHostAuthorityForNetIds())
                return;

            lock (Sync)
            {
                s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                s_lastHostMobRegistryToken = s_levelIdentityToken;
                s_lastHostMobRegistrySendFrame = -99999.0;
            }
        }

        /// <summary>
        /// Re-arms the MOBREG broadcast after a runtime mob registration, without disturbing a
        /// bootstrap burst that is still in flight.
        /// </summary>
        /// <remarks>
        /// A single resend is not enough: a client that is mid-level-load (generation not ready yet)
        /// or that loses the packet ends up with a host-only mob forever — states for its NetId fail
        /// resolution and, being non-boss, are dropped without replica creation. MOBREG is
        /// idempotent on the client, so a short burst is cheap insurance.
        /// </remarks>
        private static void MarkHostMobRegistryDirtyForRuntimeSpawn()
        {
            if (!IsHostAuthorityForNetIds())
                return;

            lock (Sync)
            {
                if (s_hostMobRegistryResendsRemaining < RuntimeSpawnRegistryResendCount)
                    s_hostMobRegistryResendsRemaining = RuntimeSpawnRegistryResendCount;
            }
        }

        private static void FlushHostMobRegistry(NetNode net)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            FlushHostShrineRegistry(net,identityToken);
            var frame = GetCurrentFrame(null);
            lock (Sync)
            {
                if (s_lastHostMobRegistryToken != identityToken)
                {
                    s_lastHostMobRegistryToken = identityToken;
                    s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                    s_lastHostMobRegistrySendFrame = -99999.0;
                }

                if (s_hostMobRegistryResendsRemaining <= 0)
                    return;

                if (frame - s_lastHostMobRegistrySendFrame < HostAuthoritativeBootstrapResyncIntervalFrames)
                    return;

                s_lastHostMobRegistrySendFrame = frame;
                s_hostMobRegistryResendsRemaining--;
                BuildHostMobRegistryEntriesLocked(identityToken, s_mobRegistryScratch);
            }

            if (s_mobRegistryScratch.Count == 0)
                return;

            net.SendMobRegistry(identityToken, s_mobRegistryScratch);
            s_mobRegistryScratch.Clear();
        }

        private static void BuildHostMobRegistryEntriesLocked(int generation, List<NetNode.MobRegistryEntry> dst)
        {
            PruneInvalidTrackedMobsLocked();
            dst.Clear();
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || !MobToId.TryGetValue(mob, out var netId) || netId <= 0)
                    continue;

                double x;
                double y;
                try
                {
                    if (mob.destroyed || !SameNativeMobLevel(mob._level, currentLevel))
                        continue;
                    x = GetWorldX(mob);
                    y = GetWorldY(mob);
                }
                catch
                {
                    continue;
                }

                var type = BuildMobStateTypeSignature(mob);
                if(!BossSyncHelpers.IsBossEncounterCombatant(mob) && TryGetResidentOrigin(mob,generation,out double ox,out double oy))
                {x=ox;y=oy;}
                dst.Add(BuildRegistryEntry(mob,netId,generation,type,x,y));
            }
        }

        private static void ConsumeIncomingMobRegistry(NetNode net)
        {
            if (!net.TryConsumeMobRegistry(out var entries) || entries == null || entries.Count == 0)
                return;

            try { ApplyRegistry(entries); }
            finally { NetNode.ReleaseConsumedList(entries); }
        }

        internal readonly struct RegistryApplySummary
        {
            public int BoundExisting { get; init; }
            public int BoundSpatial { get; init; }
            public int ReusedUnbound { get; init; }
            public int SpawnedReplicas { get; init; }
            public int PrunedOrphans { get; init; }
            public int TrackedAfter { get; init; }
            public int BoundAfter { get; init; }
        }

        private static RegistryApplySummary ApplyRegistry(
            IReadOnlyList<NetNode.MobRegistryEntry> entries,
            bool isFullAuthoritativeRepair = false,
            int authoritativeDeathCount = 0)
        {
            var rejectedCount = 0;
            var rejectedGeneration = 0;
            var boundExisting = 0;
            var boundSpatial = 0;
            var reusedUnbound = 0;
            var spawnedReplicas = 0;
            List<(Mob Mob, double X, double Y)>? repositionedMobs = null;
            List<NetNode.MobRegistryEntry>? entriesToSpawn = null;
            var unmatchedEntries = new List<NetNode.MobRegistryEntry>();

            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                // Reserved set: group-spawned mobs (Flies, Bats) sit at identical coordinates.
                // Binding must consume each local candidate at most once per batch, otherwise
                // two registry entries grab the same mob and its twin stays unbound forever
                // ("mob exists only for one player"). With consumption in place the ambiguity
                // gap check is also relaxed inside TryBind (see reservedMobs handling there):
                // identical-position same-type candidates are interchangeable.
                s_registryBindReservedScratch.Clear();

                // Pre-pass: deduplicate entries by NetId (multiple queued MOBREG bursts can arrive
                // in one TryConsumeMobRegistry batch; latest coordinates win) and reserve all
                // already-bound live entries so later passes never touch or double-spawn them.
                var dedupedByNetId = new Dictionary<int, NetNode.MobRegistryEntry>(entries.Count);
                var dedupedOrder = new List<int>(entries.Count);
                for (var i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (entry.NetId <= 0 || IsFinalDeath(entry.Generation, entry.NetId) || rosterFence.Absent(entry.NetId))
                        continue;
                    if (!ShouldAcceptPacketGenerationLocked(entry.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if(entry.HasShrineOrigin)clientShrineOrigins[entry.NetId]=(entry.ShrineX,entry.ShrineY);
                    if (!dedupedByNetId.ContainsKey(entry.NetId))
                        dedupedOrder.Add(entry.NetId);
                    dedupedByNetId[entry.NetId] = entry;
                }

                var validEntries = new List<NetNode.MobRegistryEntry>(dedupedOrder.Count);
                for (var i = 0; i < dedupedOrder.Count; i++)
                {
                    var entry = dedupedByNetId[dedupedOrder[i]];
                    if (TryGetTrackedMobBySyncIdLocked(entry.NetId, out var already) &&
                        already != null &&
                        (DoesMobMatchStateType(already, entry.Type) ||
                         (IsStateRebindCandidateLocked(already) && MappingOwnsSyncIdLocked(already, entry.NetId) &&
                          TrySplitStateTypeSignature(entry.Type, out var expectedTypeId, out _) &&
                          !string.IsNullOrWhiteSpace(expectedTypeId) &&
                          string.Equals(GetMobTypeIdSafe(already), expectedTypeId, StringComparison.OrdinalIgnoreCase))))
                    {
                        s_registryBindReservedScratch.Add(already);
                        boundExisting++;
                        continue;
                    }

                    validEntries.Add(entry);
                }

                // Pass 1: tight spatial bind within ClientRegistryBindMaxDistancePx (8 tiles).
                for (var i = 0; i < validEntries.Count; i++)
                {
                    var entry = validEntries[i];
                    if (IdToMob.TryGetValue(entry.NetId, out var alreadyBound) &&
                        alreadyBound != null &&
                        DoesMobMatchStateType(alreadyBound, entry.Type))
                    {
                        s_registryBindReservedScratch.Add(alreadyBound);
                        continue;
                    }
                    if(entry.HasShrineOrigin)
                    {
                        // A named native shrine spawn is never interchangeable with an
                        // unrelated map enemy of the same species near the same tile.
                        unmatchedEntries.Add(entry);
                        continue;
                    }
                    if (TryBindUnboundMobByTypeAndSpawnLocked(
                            entry.NetId,
                            entry.Type,
                            entry.X,
                            entry.Y,
                            reservedMobs: s_registryBindReservedScratch,
                            out var bound) &&
                        bound != null)
                    {
                        s_registryBindReservedScratch.Add(bound);
                        boundSpatial++;
                        MobSyncTrace.LogBindSyncId(
                            "mobreg_bind",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            entry.X,
                            entry.Y);
                        continue;
                    }

                    unmatchedEntries.Add(entry);
                }

                // Pass 2: for full authoritative repairs, reuse any remaining unbound same-type
                // non-boss local mob (nearest first, any distance) before spawning a brand-new
                // replica. This handles host mobs that patrolled > 8 tiles or shifted rooms on
                // slightly divergent client placement without doubling the client enemy roster.
                for (var i = 0; i < unmatchedEntries.Count; i++)
                {
                    var entry = unmatchedEntries[i];
                    if (IdToMob.TryGetValue(entry.NetId, out var alreadyBound) &&
                        alreadyBound != null &&
                        DoesMobMatchStateType(alreadyBound, entry.Type))
                    {
                        s_registryBindReservedScratch.Add(alreadyBound);
                        continue;
                    }
                    if (isFullAuthoritativeRepair && !entry.HasShrineOrigin &&
                        !IsBossRelatedEntity(entry.Type) &&
                        TryBindNearestUnboundNonBossMobAnyDistanceLocked(
                            entry.NetId,
                            entry.Type,
                            entry.X,
                            entry.Y,
                            s_registryBindReservedScratch,
                            out var reused) &&
                        reused != null)
                    {
                        s_registryBindReservedScratch.Add(reused);
                        reusedUnbound++;
                        repositionedMobs ??= new List<(Mob, double, double)>();
                        repositionedMobs.Add((reused, entry.X, entry.Y));
                        MobSyncTrace.LogBindSyncId(
                            "mobreg_reuse",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            entry.X,
                            entry.Y);
                        continue;
                    }

                    // Duplicate guard for incremental MOBREG packets: if an UNBOUND same-type
                    // candidate still sits near this entry, defer instead of doubling.
                    if (!isFullAuthoritativeRepair && !entry.HasShrineOrigin &&
                        HasUnboundSameTypeCandidateNearLocked(entry.Type, entry.X, entry.Y))
                    {
                        MobSyncTrace.LogBindSyncId(
                            "mobreg_defer_unbound_candidate",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            entry.X,
                            entry.Y);
                        continue;
                    }

                    entriesToSpawn ??= new List<NetNode.MobRegistryEntry>();
                    entriesToSpawn.Add(entry);
                }
            }

            // Construct missing replicas OUTSIDE lock(Sync): Mob.Class.create calls Level.registerEntity
            // and native HashLink init hooks, which must not run re-entrantly while holding Sync.
            if (entriesToSpawn != null && entriesToSpawn.Count > 0)
            {
                var createdPairs = new List<(NetNode.MobRegistryEntry Entry, Mob? Spawned)>(entriesToSpawn.Count);
                for (var i = 0; i < entriesToSpawn.Count; i++)
                {
                    var entry = entriesToSpawn[i];
                    var spawned = TryCreateClientMobReplica(entry.Type, entry.X, entry.Y,entry.ShrineX,entry.ShrineY);
                    createdPairs.Add((entry, spawned));
                }

                List<Mob>? obsoleteSpawned = null;
                lock (Sync)
                {
                    for (var i = 0; i < createdPairs.Count; i++)
                    {
                        var (entry, spawned) = createdPairs[i];
                        if (spawned == null)
                            continue;

                        RemovePendingMobRegistrationLocked(spawned);
                        var stillAlive = false;
                        try
                        {
                            stillAlive = !spawned.destroyed && SameNativeMobLevel(spawned._level, currentLevel) &&
                                SameNativeMobLevel(currentLevel, ModEntry.me?._level) &&
                                IsPacketGenerationCurrentLocked(entry.Generation) &&
                                !IsFinalDeath(entry.Generation, entry.NetId) &&
                                !rosterFence.Absent(entry.NetId) &&
                                !IdToMob.ContainsKey(entry.NetId);
                        }
                        catch { }
                        if (!stillAlive)
                        {
                            obsoleteSpawned ??= new List<Mob>();
                            obsoleteSpawned.Add(spawned);
                            continue;
                        }

                        if (!TryRebindTrackedMobSyncIdLocked(spawned, entry.NetId))
                        {
                            obsoleteSpawned ??= new List<Mob>();
                            obsoleteSpawned.Add(spawned);
                            continue;
                        }

                        s_registryBindReservedScratch.Add(spawned);
                        spawnedReplicas++;

                        MobSyncTrace.LogBindSyncId(
                            "mobreg_spawn",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            entry.X,
                            entry.Y);
                        Tools.GameTrace.Event("mob", "client spawned replica netId={NetId} type={Type} x={X:F0} y={Y:F0}", entry.NetId, entry.Type, entry.X, entry.Y);
                    }
                }

                if (obsoleteSpawned != null)
                {
                    for (var i = 0; i < obsoleteSpawned.Count; i++)
                    {
                        try
                        {
                            var extra = obsoleteSpawned[i];
                            if (!extra.destroyed && extra._level is { destroyed: false })
                                extra.destroy();
                        }
                        catch { }
                    }
                }
            }

            lock (Sync)
            {
                // A repair contains heal/placement rows, not proof of complete absence.
                // Despawn decisions use two complete host rosters in ReceiveAuthoritativeRoster.
                s_registryBindReservedScratch.Clear();
            }

            // Perform native HashLink position snaps and orphan teardown outside lock(Sync).
            if (repositionedMobs != null)
            {
                for (var i = 0; i < repositionedMobs.Count; i++)
                {
                    var item = repositionedMobs[i];
                    try
                    {
                        if (!item.Mob.destroyed && double.IsFinite(item.X) && double.IsFinite(item.Y))
                            PlaceReplicaFeet(item.Mob,item.X,item.Y);
                    }
                    catch
                    {
                    }
                }
            }

            int trackedAfter;
            int boundAfter;
            lock (Sync)
            {
                trackedAfter = trackedMobs.Count;
                boundAfter = IdToMob.Count;
            }

            return new RegistryApplySummary
            {
                BoundExisting = boundExisting,
                BoundSpatial = boundSpatial,
                ReusedUnbound = reusedUnbound,
                SpawnedReplicas = spawnedReplicas,
                TrackedAfter = trackedAfter,
                BoundAfter = boundAfter
            };
        }

        private static bool TryBindNearestUnboundNonBossMobAnyDistanceLocked(
            int netId,
            string? type,
            double x,
            double y,
            HashSet<Mob> reservedMobs,
            out Mob? bound)
        {
            bound = null;
            if (netId <= 0 || string.IsNullOrWhiteSpace(type) || !double.IsFinite(x) || !double.IsFinite(y))
                return false;

            Mob? best = null;
            var bestDistanceSq = double.MaxValue;
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || reservedMobs.Contains(mob) || MobToId.ContainsKey(mob))
                    continue;
                if (BossSyncHelpers.IsBossMob(mob) || IsBossOwnedTransientPart(mob))
                    continue;
                if (!IsStateRebindCandidateLocked(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, type))
                    continue;

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - x;
                    dy = GetWorldY(mob) - y;
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < bestDistanceSq)
                {
                    bestDistanceSq = distanceSq;
                    best = mob;
                }
            }

            if (best == null)
                return false;

            if (!TryRebindTrackedMobSyncIdLocked(best, netId)) return false;
            bound = best;
            return true;
        }

        private static readonly HashSet<Mob> s_registryBindReservedScratch = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// True when an unbound, type-matching tracked mob sits within the registry bind radius of
        /// (x,y) — i.e. a future MOBREG bind can still claim this entry without a replica spawn.
        /// </summary>
        private static bool HasUnboundSameTypeCandidateNearLocked(string? type, double x, double y)
        {
            if (string.IsNullOrWhiteSpace(type) || !double.IsFinite(x) || !double.IsFinite(y))
                return false;

            var maxDistanceSq = ClientRegistryBindMaxDistancePx * ClientRegistryBindMaxDistancePx;
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || s_registryBindReservedScratch.Contains(mob))
                    continue;
                if (MobToId.ContainsKey(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, type))
                    continue;

                try
                {
                    var dx = GetWorldX(mob) - x;
                    var dy = GetWorldY(mob) - y;
                    if (dx * dx + dy * dy <= maxDistanceSq)
                        return true;
                }
                catch
                {
                }
            }

            return false;
        }

        /// <summary>
        /// One-shot bind for an unbound local mob: matching type + nearest spawn within distance.
        /// Never steals a healthy NetId mapping from another living mob.
        /// </summary>
        private static bool TryBindUnboundMobByTypeAndSpawnLocked(
            int netId,
            string? type,
            double x,
            double y,
            HashSet<Mob>? reservedMobs,
            out Mob? bound)
        {
            bound = null;
            if (netId <= 0 || string.IsNullOrWhiteSpace(type))
                return false;
            if (!double.IsFinite(x) || !double.IsFinite(y))
                return false;

            var maxDistanceSq = ClientRegistryBindMaxDistancePx * ClientRegistryBindMaxDistancePx;
            QuantizeWorldPositionToCells(x, y, out var entryCx, out var entryCy);
            var bestDistanceSq = double.MaxValue;
            var secondBestDistanceSq = double.MaxValue;
            Mob? best = null;
            var bestCellExact = false;
            var secondBestCellExact = false;
            var candidateCount = 0;

            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || (reservedMobs != null && reservedMobs.Contains(mob)))
                    continue;
                if (!IsStateRebindCandidateLocked(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, type))
                    continue;

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - x;
                    dy = GetWorldY(mob) - y;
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
                var cellExact = mobCx == entryCx && mobCy == entryCy;

                var isBound = MobToId.TryGetValue(mob, out _);
                if (isBound)
                {
                    // Already owned by another NetId. Do NOT treat a same-cell bound mob as a
                    // host wrapper duplicate: Dead Cells legitimately spawns multiple enemies
                    // (e.g. BatKamikaze packs) on the exact same grid cell, and host identity
                    // deduplication uses exact native HashlinkPointer equality.
                    continue;
                }

                candidateCount++;
                var prefer = best == null ||
                             (cellExact && !bestCellExact) ||
                             (cellExact == bestCellExact && distanceSq < bestDistanceSq);
                if (prefer)
                {
                    if (best != null)
                    {
                        secondBestDistanceSq = bestDistanceSq;
                        secondBestCellExact = bestCellExact;
                    }
                    bestDistanceSq = distanceSq;
                    bestCellExact = cellExact;
                    best = mob;
                }
                else if (cellExact == bestCellExact && distanceSq < secondBestDistanceSq)
                {
                    secondBestDistanceSq = distanceSq;
                    secondBestCellExact = cellExact;
                }
            }

            if (best == null)
                return false;

            if (candidateCount > 1 &&
                secondBestDistanceSq < double.MaxValue &&
                secondBestCellExact == bestCellExact)
            {
                var gap = Math.Sqrt(secondBestDistanceSq) - Math.Sqrt(bestDistanceSq);
                // Registry batch binds pass a reservation set: identical-position same-type
                // candidates (group spawns like Flies) are interchangeable, and the reservation
                // guarantees each local mob is consumed by at most one NetId in the batch. The
                // ambiguity gap check would otherwise permanently refuse both entries.
                if (reservedMobs == null && !IsBossRelatedEntity(type) && gap < ClientStateRebindMinimumGapPx)
                    return false;
            }

            if (!TryRebindTrackedMobSyncIdLocked(best, netId)) return false;
            bound = best;
            return true;
        }
    }
}
