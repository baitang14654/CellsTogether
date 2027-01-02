using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Captured only on the host main thread, with the live native level identity
    // still in force. No game/run serializer, no actual player's attributes.
    internal static bool TryCapturePausedMobCheckpoint(Level level,int generation,out string payload,out int count)
    {
        payload="";
        count=0;
        if(!MultiplayerSettingsStorage.EnableMobsSync || LobbySession.NetRef is not {IsAlive:true,IsHost:true})return false;
        var rows=new List<NetNode.MobStateSnapshot>();
        lock(Sync)
        {
            if(!s_levelIdentityReady || s_levelIdentityToken!=generation || !SameNativeMobLevel(currentLevel,level) ||
                level.destroyed || IsSyncQuiescedForTransition())return false;
            foreach(var (id,mob) in IdToMob.OrderBy(p=>p.Key))
            {
                if(retired.ContainsKey(id) || !IsSyncMob(mob) || !SameNativeMobLevel(mob._level,level) || mob.life<=0)continue;
                var type=BuildMobStateTypeSignature(mob);
                if(string.IsNullOrEmpty(type))return false;
                double x=GetWorldX(mob),y=GetWorldY(mob),frame=GetCurrentFrame(mob);
                if(!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(frame) || mob.life>mob.maxLife)return false;
                rows.Add(new(id,x,y,NormalizeDir(mob.dir),mob.life,mob.maxLife,BuildAnimPayload(mob),
                    type,BuildHostMobStatePayload(mob),generation,frame));
            }
            foreach(var (id,dead) in retired.OrderBy(p=>p.Key))
            {
                if(dead.Generation!=generation)continue;
                // A native boss death can drive a cinematic and release gates. It is
                // not safe to reproduce that by silently dropping a replica.
                if(BossSyncHelpers.IsBossTypeSignature(dead.Type))return false;
                rows.Add(new(id,dead.X,dead.Y,0,0,-1,"",dead.Type,"",generation));
            }
        }
        count=rows.Count;
        if(count>WorldRecoveryTicket.MaxRows)return false;
        if(count==0)payload="-";
        else if(MobWireBinary.TryBuildMobStatesBinary(rows,out var bytes) && bytes!=null)payload=Convert.ToBase64String(bytes);
        return payload.Length is >0 and <=120000;
    }

    // A validated recovery checkpoint is intentionally not an ordinary delta.
    // It reconstitutes approved live replicas, quietly retires old mobs, and
    // verifies that the actual game objects (not just a manifest) exist.
    internal static bool TryApplyPausedMobCheckpoint(Level level,int generation,string payload,int count)
    {
        if(!MultiplayerSettingsStorage.EnableMobsSync || LobbySession.NetRef is not {IsAlive:true,IsHost:false})return false;
        var rows=new List<NetNode.MobStateSnapshot>();
        if(count==0 ? payload!="-" : !MobWireBinary.TryParseMobStatesBase64(payload,rows))return false;
        if(rows.Count!=count || rows.Any(r=>r.Generation!=generation || r.Index<=0 ||
            !double.IsFinite(r.X) || !double.IsFinite(r.Y) || !double.IsFinite(r.Time) ||
            string.IsNullOrEmpty(r.Type) || r.Type.Length>256 ||
            (r.MaxLife==-1 ? r.Life!=0 || BossSyncHelpers.IsBossTypeSignature(r.Type) : r.Life<1 || r.MaxLife<r.Life)) ||
            rows.Select(r=>r.Index).Distinct().Count()!=rows.Count)return false;

        lock(Sync)
        {
            if(!s_levelIdentityReady || s_levelIdentityToken!=generation || !SameNativeMobLevel(currentLevel,level) ||
                level.destroyed || IsSyncQuiescedForTransition())return false;
        }
        var alive=rows.Where(row=>row.MaxLife>0).ToArray();
        var dead=rows.Where(row=>row.MaxLife==-1).ToArray();
        var aliveIds=alive.Select(row=>row.Index).ToHashSet();
        var removals=new List<Mob>();
        // Prevent an old delta/absence notice from invalidating a host-issued
        // live entry; truly confirmed native deaths stay irreversible.
        lock(Sync)
        {
            if(alive.Any(row=>IsConfirmedDeath(generation,row.Index)))return false;
            ResetRoster();
            foreach(var row in dead)
            {
                if(TryGetTrackedMobBySyncIdLocked(row.Index,out var known) && known!=null &&
                    DoesMobMatchStateType(known,row.Type) && !BossSyncHelpers.IsBossEncounterCombatant(known))
                    removals.Add(known);
                confirmedDead.Add(row.Index);
                s_clientMobLifecycle.MarkDead(generation,row.Index);
            }
        }
        foreach(var mob in removals.Distinct())
            if(!mob.destroyed){DropPausedCheckpointReplica(mob);}
        ApplyRegistry(alive.Select(RepairRegistryEntry).ToArray(),isFullAuthoritativeRepair:true);
        ApplyIncomingHostMobStates(alive);

        removals.Clear();
        lock(Sync)
        {
            foreach(var row in alive)
            {
                if(!TryGetTrackedMobBySyncIdLocked(row.Index,out var local) || local==null || local.destroyed ||
                    !SameNativeMobLevel(local._level,level) || !DoesMobMatchStateType(local,row.Type) ||
                    local.life!=row.Life || local.maxLife!=row.MaxLife ||
                    clientLastReportedMobLife.GetValueOrDefault(local,-1)!=row.Life)return false;
            }
            foreach(var mob in trackedMobs)
            {
                if(!IsSyncMob(mob) || mob.destroyed || !SameNativeMobLevel(mob._level,level) || !IsMobHostileToPlayers(mob) ||
                    BossSyncHelpers.IsBossEncounterCombatant(mob) || IsBossOwnedTransientPart(mob) || mob is dc.en.mob.MariaCat)
                    continue;
                if(MobToId.TryGetValue(mob,out var id) && aliveIds.Contains(id))continue;
                removals.Add(mob);
            }
        }
        // There is a complete, frozen host roster, not a camera-limited delta.
        // Remove ordinary false replicas without a native death, loot or kill count.
        foreach(var mob in removals.Distinct())
            if(!mob.destroyed && !DropPausedCheckpointReplica(mob))return false;
        Log.Information("[WorldBarrier] Bound {Live} real native replicas, recorded {Dead} prior deaths and retired {Orphans} local extras",
            alive.Length,dead.Length,removals.Count);
        return true;
    }

    private static bool DropPausedCheckpointReplica(Mob mob)
    {
        try {mob.destroy();return mob.destroyed || !SameNativeMobLevel(mob._level,currentLevel);}
        catch(Exception e){Log.Debug(e,"[WorldBarrier] Could not retire a non-authoritative replica");return false;}
    }
}
