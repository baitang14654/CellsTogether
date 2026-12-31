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
        private sealed record SpawnAnnounce(Mob Mob,long Next,int Remaining);
        private static readonly Dictionary<int,SpawnAnnounce> hostSpawnAnnouncements=new();
        private static readonly List<NetNode.MobRegistryEntry> spawnBurst=new();
        private static readonly Dictionary<int,(int X,int Y)> clientShrineOrigins=new();

        internal static void RememberHostShrineReplica(Mob mob,int x,int y)
        {
#if TOGETHER_QA
            if(Environment.GetEnvironmentVariable("QA6410_LEGACY_SHRINE")=="1") return;
#endif
            if(!IsHostAuthorityForNetIds() || mob.destroyed || x is <0 or >50000 || y is <0 or >50000)return;
            var origin=new ShrineOrigin(x,y);
            hostShrineOrigin.AddOrUpdate(mob,origin);
            var key=ResidentKey(mob);
            if(key.Item1!=0 && GetResidentScope(mob._level,LobbySession.NetRef,GetNativeGenerationToken(mob._level)) is {} scope)
            {
                var shrines=scope.Shrines??=[];
                if(shrines.Count<128 || shrines.ContainsKey(key))shrines[key]=origin;
#if TOGETHER_QA
                Serilog.Log.Information("[QA655] Captured shrine at={X},{Y} generation={Gen} uid={Uid}",x,y,scope.Token,key.Item2);
#endif
            }
            if(!SameNativeMobLevel(mob._level,currentLevel))return;
            if(TryGetMobSyncId(mob,out int id) && id>0)
            {
                AnnounceRuntimeMob(id,mob,4);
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

        // A skill, targeting hook or health calculation can request an id
        // before Level.registerEntity is drained. At that point EnsureMobTracked
        // will later find the mob already tracked. Queue its birth with the id
        // allocation itself so the first attack has a matching native actor.
        private static void AnnounceRuntimeMob(int id,Mob mob,int repeats=RuntimeSpawnRegistryResendCount)
        {
            if(id<=0)return;
            if(hostSpawnAnnouncements.Count>=256 && !hostSpawnAnnouncements.ContainsKey(id))
            {
                QueueHostMobRegistryAfterRebuild();
                return;
            }
            if(hostSpawnAnnouncements.TryGetValue(id,out var prior))
                repeats=Math.Max(prior.Remaining,repeats);
            hostSpawnAnnouncements[id]=new(mob,0,repeats);
        }

        private static void FlushRuntimeRegistry(NetNode net,int gen)
        {
            if(hostSpawnAnnouncements.Count==0)return;
            long now=Environment.TickCount64;
            spawnBurst.Clear();
            lock(Sync)
            {
                foreach(var (id,row) in hostSpawnAnnouncements.ToArray())
                {
                    if(now<row.Next)continue;
                    if(!IdToMob.TryGetValue(id,out var mob) || !IsSameNativeEntity(row.Mob,mob) ||
                       mob.destroyed || !SameNativeMobLevel(mob._level,currentLevel) || IsFinalDeath(gen,id))
                    {hostSpawnAnnouncements.Remove(id);continue;}
                    if(spawnBurst.Count>=24)break;
                    // Wait through constructor registration, bounded by retries.
                    bool alive=mob.life>0;
                    if(alive)
                    {
                        spawnBurst.Add(BuildRegistryEntry(mob,id,gen,BuildMobStateTypeSignature(mob),GetWorldX(mob),GetWorldY(mob)));
                        if(row.Next==0)
                            EnqueueHostMobDirtyLocked(id,HostMobDirtyFlags.State|HostMobDirtyFlags.ForceState);
                    }
                    if(row.Remaining<=1)hostSpawnAnnouncements.Remove(id);
                    else hostSpawnAnnouncements[id]=row with{Next=now+(row.Next==0?145:360),Remaining=row.Remaining-1};
                }
            }
            if(spawnBurst.Count==0)return;
            net.SendMobRegistry(gen,spawnBurst);
#if TOGETHER_QA
            Serilog.Log.Information("[RelayQA] Runtime births gen={Gen} ids={Ids}",gen,
                string.Join(',',spawnBurst.Select(r=>r.NetId)));
#endif
            spawnBurst.Clear();
        }

        private static bool IsHostAuthorityForNetIds() =>
            LobbySession.NetRef?.DrivesCombat == true;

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

        private static void FlushHostMobRegistry(NetNode net,bool beforeRestore=false)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            FlushRuntimeRegistry(net,identityToken);
            var frame = GetCurrentFrame(null);
            lock (Sync)
            {
                if (s_lastHostMobRegistryToken != identityToken)
                {
                    s_lastHostMobRegistryToken = identityToken;
                    s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                    s_lastHostMobRegistrySendFrame = -99999.0;
                }

                if (!beforeRestore && (s_hostMobRegistryResendsRemaining <= 0 ||
                    frame - s_lastHostMobRegistrySendFrame < HostAuthoritativeBootstrapResyncIntervalFrames))
                    return;

                s_lastHostMobRegistrySendFrame = frame;
                if(s_hostMobRegistryResendsRemaining>0)s_hostMobRegistryResendsRemaining--;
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

            try { ApplyRegistry(entries, wireRegistry:true); }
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

        private static int BindRejoiningNativesLocked(List<NetNode.MobRegistryEntry> entries)
        {
            if(GetResidentScope(currentLevel,LobbySession.NetRef,s_levelIdentityToken) is not
               {Rejoining:true,Starts:{Count:>0} starts} scope)return 0;
            var batch=new FloorRebind<Mob>(s_levelIdentityToken);
            foreach(var e in entries)
                batch.Claim(e.Generation,e.NetId,e.Type,e.X,e.Y,e.HasShrineOrigin);
            int remaining=0;
            foreach(var mob in trackedMobs)
            {
                if(mob.destroyed || MobToId.TryGetValue(mob,out _) ||
                   !starts.TryGetValue(ResidentKey(mob),out var placement) ||
                   !IsStateRebindCandidateLocked(mob) || !Transferable(mob) ||
                   !DoesMobMatchStateType(mob,placement.Site.Type+"|"+placement.Site.Class))continue;
                remaining++;
                batch.Candidate(placement,mob);
            }
            int count=0;
#if TOGETHER_QA
            var accepted=new List<int>();
#endif
            foreach(var (id,mob) in batch.Matches())
            {
                if(IdToMob.ContainsKey(id) || s_registryBindReservedScratch.Contains(mob) ||
                   !TryRebindTrackedMobSyncIdLocked(mob,id))continue;
                s_registryBindReservedScratch.Add(mob);
                count++;
#if TOGETHER_QA
                accepted.Add(id);
                var birth=starts[ResidentKey(mob)].Site;
                if(Math.Abs(mob.cx-birth.X)>8 || Math.Abs(mob.cy-birth.Y)>8)
                    Serilog.Log.Information("[FloorBindQA] moved uid={Uid} id={Id} spawn={X},{Y} live={A},{B}",
                        mob.__uid,id,birth.X,birth.Y,mob.cx,mob.cy);
#endif
            }
            // Runtime announcements may reach us before the complete roster.
            // Keep birth matching until all eligible residents are bound or
            // the authoritative recovery checkpoint closes this handover.
            if(count>0 && count==remaining)scope.Rejoining=false;
#if TOGETHER_QA
            Serilog.Log.Information("[FloorBindQA] births={Births} claims={Claims} matched={Count} gen={Gen}",
                starts.Count,entries.Count,count,s_levelIdentityToken);
            Serilog.Log.Information("[FloorDirectQA] {Row:l}",System.Text.Json.JsonSerializer.Serialize(
                new {gen=s_levelIdentityToken,accepted,offers=entries.Select(e=>new {id=e.NetId,type=e.Type,x=e.X,y=e.Y})}));
#endif
            return count;
        }

        private static RegistryApplySummary ApplyRegistry(
            IReadOnlyList<NetNode.MobRegistryEntry> entries,
            bool isFullAuthoritativeRepair = false,
            int authoritativeDeathCount = 0,
            bool wireRegistry = false)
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
                    // A registry repair may omit the original shrine anchor.
                    // Keep it for this floor, even if native attachment failed.
                    if (clientShrineOrigins.TryGetValue(entry.NetId, out var origin))
                    {
                        if (entry.HasShrineOrigin && origin != (entry.ShrineX, entry.ShrineY))
                            continue;
                        if (!entry.HasShrineOrigin)
                            entry = new(entry.NetId, entry.Generation, entry.Type, entry.X, entry.Y, origin.X, origin.Y);
                    }
                    else if (entry.HasShrineOrigin)
                    {
                        clientShrineOrigins[entry.NetId] = (entry.ShrineX, entry.ShrineY);
                        // A plain sample can reach the guest before the elite's
                        // registry row. Vacate a provisional spatial binding,
                        // leaving the native mob for its own later registration.
                        if (IdToMob.TryGetValue(entry.NetId, out var guessed) &&
                            guessed is { destroyed:false, elite:false } && DoesMobMatchStateType(guessed, entry.Type))
                        {
                            InvalidateTrackedSyncCacheLocked(entry.NetId, "shrine_origin");
                            ClearPerSyncIdCachesLocked(entry.NetId);
                        }
                    }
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

                // A prior simulator can have patrolled far outside the spatial
                // radius. Reserve unambiguous native starts before proximity can
                // consume a different member of the same species.
                if(wireRegistry && validEntries.Count>0)
                    boundExisting+=BindRejoiningNativesLocked(validEntries);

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

                    if(WaitForNativeSummonLocked(entry))continue;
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

    #if TOGETHER_QA
                    QaBeastBinding(spawned, entry.NetId, "registry-spawn");
#endif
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

#if TOGETHER_QA
                dx = QaEyeBirthDistance(mob, netId, dx);
#endif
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
