using dc.en;
using Serilog;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Host IDs are monotonic. Never let a delayed packet for an actual death
    // rebind a nearby living enemy of the same type. Temporary unregister is distinct.
    private static readonly Dictionary<int,NetNode.MobDie> retired = [];
    private static readonly HashSet<int> confirmedDead = [], echoDeaths = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob,System.Runtime.CompilerServices.StrongBox<int>> clientDeathKiller=new();
    private static readonly Dictionary<Mob,long> clientAwaitingKillOwner=[];

    private static bool IsOtherPlayersKill() =>
        LobbySession.NetRef is {IsAlive:true} n &&
        (deathOwner!=0 ? deathOwner!=n.id : n.DrivesCombat && IsReplayingRemotePlayerHit);

    private static void ProcessClientKillOwnerTimeouts()
    {
        if(clientAwaitingKillOwner.Count==0)return;
        var now=Environment.TickCount64;
        foreach(var (m,until) in clientAwaitingKillOwner.ToArray())
        {
            if(m.destroyed || !SameNativeMobLevel(m._level,currentLevel)) {clientAwaitingKillOwner.Remove(m);continue;}
            if(now<until)continue;
            clientAwaitingKillOwner.Remove(m);
            if(m.life<=0)ForceNonBossAuthoritativeDeath(m);
        }
    }
    private static readonly Dictionary<int,long> echoAt = [];
    private static readonly MobHitOwners remoteHitter = new();
    private static int deathOwner;
    private static Mob? clientKillNotificationMob;
    private static bool clientKillNotified;

    private static void HookClientMobKillNotification(Hook_Mob.orig_notifyHeroOfDeath orig, Mob mob)
    {
        if (IsClient(LobbySession.NetRef) && IsSyncMob(mob))
        {
            if (Volatile.Read(ref authoritativeClientMobDieDepth)<=0) return;
            if (AreLikelySameNativeMobProxy(clientKillNotificationMob,mob))
            {
                if (clientKillNotified) return;
                clientKillNotified=true;
            }
        }
        orig(mob);
    }
    private static readonly RecoveryWindow misses = new();
    private static ProgressPages recoveryPages = new();
    private static long nextJoin;
    private static int joins;
    private static long nextReply, nextCheckpoint, snapshotSerial;
    private static int replyMode, requestedId;
    private static readonly Dictionary<int,NetNode.MobRegistryEntry> checkpoint = [];
    private static readonly Dictionary<int,double> lastFullTime = [];
    private static readonly Dictionary<int,double> lastHostHpTime = [];

    private static bool AcceptHostHpTime(int id,double frame)
    {
        if(!TogetherRules.IsFreshHostHealthFrame(lastHostHpTime.GetValueOrDefault(id),frame)) return false;
        if(frame>0) lastHostHpTime[id]=frame;
        return true;
    }

    private static void ResetRecovery()
    {
        arenaRepair=null;
        retired.Clear();
        confirmedDead.Clear();
        echoDeaths.Clear();
        echoAt.Clear();
        clientDeathKiller.Clear();
        clientShrineOrigins.Clear();
        hostSpawnAnnouncements.Clear();
        spawnBurst.Clear();
        clientAwaitingKillOwner.Clear();
        remoteHitter.Clear();
        checkpoint.Clear();
        lastFullTime.Clear();
        lastHostHpTime.Clear();
        misses.Reset();
        nextJoin=joins=0;
        s_clientMobLifecycle.Clear();
        recoveryPages=new();
        ResetRoster();
        ResetReplicaPlacement();
        nextReply=nextCheckpoint=replyMode=requestedId=0;
        s_diagLastResolveFailLogFrame=-99999;
    }

    private static bool IsConfirmedDeath(int gen,int id) =>
        gen==s_levelIdentityToken && (confirmedDead.Contains(id) || retired.ContainsKey(id) ||
        s_clientMobLifecycle.IsDead(gen,id));

    private static bool IsFinalDeath(int gen,int id) =>
        IsConfirmedDeath(gen,id) || (gen==s_levelIdentityToken && rosterFence.Absent(id));

    private static bool CheckRetired(int id)
    {
        if (!IsFinalDeath(s_levelIdentityToken,id)) return false;
        if (retired.ContainsKey(id) && Environment.TickCount64>=echoAt.GetValueOrDefault(id))
        {
            if (echoDeaths.Add(id) && echoAt.ContainsKey(id))
                misses.Observe(id,Environment.TickCount64);
        }
        return true;
    }

    private static void NoteMissing(int id)
    {
        if (id>0 && !IsFinalDeath(s_levelIdentityToken,id))
            misses.Observe(id,Environment.TickCount64);
    }

#if TOGETHER_QA
    internal static void ProbeHit(NetNode n,Mob mob)
    {
        if (!TryGetMobSyncId(mob,out int id)) return;
        var ev=new NetNode.MobEventUpdate(id,GetSyncX(mob),GetSyncY(mob),0,
            SingleEvent($"hit|0|{mob.maxLife*4}"),BuildMobStateTypeSignature(mob),s_levelIdentityToken);
        n.SendMobEvents(SingleUpdate(ev));
        Log.Information("[QA6] sent guest hit id={Id}",id);
    }
    internal static void ProbeRepair(NetNode n,int tier) =>
        n.SendTogether($"repair|{s_levelIdentityToken}|{tier}|1");
#endif
    private static void ScheduleRecovery(int mode,int id)
    {
        if (replyMode>0 && requestedId!=id) mode=System.Math.Max(2,mode);
        replyMode=System.Math.Max(mode,replyMode);
        requestedId=id;
    }

    private static void FlushRecovery(NetNode n)
    {
        if (IsSyncQuiescedForTransition() || !TryGetCurrentLevelIdentityToken(out var gen)) return;
        var now=Environment.TickCount64;
        if (misses.Take(now,out var mode,out var id))
        {
            if (n.DrivesCombat) ScheduleRecovery(mode,id);
            else n.SendTogether($"repair|{gen}|{mode}|{id}");
        }
        if (!n.DrivesCombat)
        {
            // The initial host burst may end while this client is still loading.
            if (now>=nextJoin && trackedMobs.Count>0 && (joins==0 ||
                (joins<4 && IdToMob.Count*10<trackedMobs.Count*9)))
            {
                joins++;
                nextJoin=now+3000;
                n.SendTogether($"repair|{gen}|2|1");
            }
            return;
        }
        SendAuthoritativeRoster(n,gen,now);
        foreach (var key in echoDeaths)
        {
            if (!retired.TryGetValue(key,out var d)) continue;
            echoAt[key]=now+1500;
            n.SendMobDie(key,d.X,d.Y,gen,d.Type,d.KillerId);
        }
        echoDeaths.Clear();
        if (now>=nextCheckpoint && !misses.Busy(now) && replyMode==0)
        {
            // Only keep the identity/position baseline. Restoring old HP or
            // phase scripts would undo kills and could award a second drop.
            checkpoint.Clear();
            foreach (var (key,state) in hostLastSentMobStatesBySyncId)
                if (!retired.ContainsKey(key))
                    checkpoint[key]=new(key,gen,state.Type,state.X,state.Y);
            nextCheckpoint=now+3000;
        }
        if (replyMode==0 || now<nextReply) return;
        int tier=replyMode;
        replyMode=0;
        nextReply=now+(tier==1 ? 800 : 4000);
        // A delegated peer purges its old queues when it gives up authority.
        // The bootstrap resends can all predate that transition. Prefix the
        // rate-limited full reply with the existing reliable birth table.
        if(tier>=2 && ModEntry.Instance?.FreeRoutes==true &&
           GetResidentScope(currentLevel,n,gen)?.Starts is {Count:>0})
            FlushHostMobRegistry(n,beforeRestore:true);
        var rows=new List<NetNode.MobStateSnapshot>();
        foreach (var (key,mob) in IdToMob.ToArray())
        {
            if (tier==1 && key!=requestedId || retired.ContainsKey(key) || !IsSyncMob(mob)) continue;
            if (!TryBuildHostMobDeltaSnapshot(mob,key,true,out var send,out var state,out _) ||
                !send || state.Life<=0) continue;
            if (tier==3 && checkpoint.TryGetValue(key,out var prior) && prior.Type==state.Type)
                rows.Add(new(key,prior.X,prior.Y,0,0,-2,"",prior.Type,"",gen));
            rows.Add(state);
        }
        foreach (var (key,dead) in retired)
            if (tier!=1 || key==requestedId)
                rows.Add(new(key,dead.X,dead.Y,dead.KillerId,0,-1,"",dead.Type,"",gen));
        if (!MobWireBinary.TryBuildMobStatesBinary(rows,out var data) || data==null) return;
        var wire=Convert.ToBase64String(data);
        if (wire.Length>120000)
        {
            QueueHostMobRegistryAfterRebuild();
            foreach (var row in rows)
                if (row.MaxLife>0) EnqueueHostMobDirtyLocked(row.Index,HostMobDirtyFlags.ForceState);
            foreach (var key in retired.Keys) echoDeaths.Add(key);
            return;
        }
        foreach (var part in ProgressPages.Encode(wire,++snapshotSerial,$"restore|{gen}|{tier}"))
            n.SendTogether(part);
        Log.Information("[Together] Sent mob repair tier={Tier} rows={Rows} gen={Gen}",tier,rows.Count,gen);
    }

    internal static bool ReceiveRecovery(NetNode n,int sender,string[] p)
    {
        if (p[0] is not ("credit" or "repair" or "restore")) return false;
        if ((n.DrivesCombat ? !n.IsCombatFollower(sender) : sender!=1) ||
            p.Length<4 || !int.TryParse(p[1],out var gen) || gen<=0 || gen!=s_levelIdentityToken ||
            IsSyncQuiescedForTransition() || !SameNativeMobLevel(currentLevel,ModEntry.me?._level) ||
            !int.TryParse(p[2],out var number)) return true;
        if (p[0]=="credit")
        {
            // A legacy separate credit cannot add counted kills or reduce curse again.
            return true;
        }
        if (number is <1 or >3) return true;
        if (n.DrivesCombat)
        {
            if (p[0]=="repair" && int.TryParse(p[3],out var id) && id>0 && (number>=2 || id<nextRuntimeSyncId))
                ScheduleRecovery(number,id);
            return true;
        }
        if (p[0]!="restore" || p.Length!=7 || recoveryPages.Read(p,"restore") is not {} wire) return true;
        var rows=new List<NetNode.MobStateSnapshot>();
        if (!MobWireBinary.TryParseMobStatesBase64(wire,rows) || rows.Any(r=>r.Generation!=gen || r.Index<=0 ||
            !double.IsFinite(r.X) || !double.IsFinite(r.Y))) return true;
        // CT1 and MOBREG are drained by different parts of the main loop.
        // Restore coordinates are live positions, including the tier-3
        // checkpoint. They are never evidence of an actor's birth.
        if(GetResidentScope(currentLevel,n,gen) is {Rejoining:true} residence)
        {
            ConsumeIncomingMobRegistry(n);
            if(number>=2)residence.Rejoining=false;
        }
        var deaths=new List<NetNode.MobDie>();
        var live=new List<NetNode.MobStateSnapshot>();
        var bind=new List<NetNode.MobRegistryEntry>();
        foreach (var row in rows)
        {
            if (row.MaxLife==-1 ? IsConfirmedDeath(gen,row.Index) : IsFinalDeath(gen,row.Index)) continue;
            if (row.MaxLife==-1)
                deaths.Add(new(1,row.Index,row.X,row.Y,gen,row.Type,row.Dir));
            else if (row.MaxLife==-2 && number==3)
            {
                // Re-bind existing locals at their last consistent coordinates first.
                lock (Sync)
                    if (!IdToMob.ContainsKey(row.Index))
                        TryBindUnboundMobByTypeAndSpawnLocked(row.Index,row.Type,row.X,row.Y,null,out _);
            }
            else if (row.MaxLife>0 && row.Life>0 && row.Time>=lastFullTime.GetValueOrDefault(row.Index))
            {
                bind.Add(RepairRegistryEntry(row));
                live.Add(row);
            }
        }
        if (deaths.Count>0) ApplyIncomingMobDies(deaths);
        RegistryApplySummary summary = default;
        if (bind.Count>0 || (number>=2 && deaths.Count>0))
            summary = ApplyRegistry(bind, isFullAuthoritativeRepair: number >= 2, authoritativeDeathCount: deaths.Count);
        if (live.Count>0) ApplyIncomingHostMobStates(live);
        if(number>=2)RememberArenaRepair(n,gen,rows);
        Log.Information(
            "[Together] Applied mob repair tier={Tier} live={Live} deaths={Dead} gen={Gen} tracked={Tracked} bound={Bound} spatial={Spatial} reused={Reused} spawned={Spawned} pruned={Pruned}",
            number, live.Count, deaths.Count, gen,
            summary.TrackedAfter, summary.BoundAfter, summary.BoundSpatial, summary.ReusedUnbound, summary.SpawnedReplicas, summary.PrunedOrphans);
        return true;
    }
}
