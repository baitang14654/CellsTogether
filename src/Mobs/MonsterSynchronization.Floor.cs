using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static bool Transferable(Mob m)=>!m.destroyed && !m.elite && IsSyncMob(m) &&
        m is not (dc.en.mob.MariaCat or dc.en.mob.ShopMimic) &&
        IsMobHostileToPlayers(m) && !IsEphemeralBranchChildMob(m) &&
        !BossSyncHelpers.IsBossEncounterCombatant(m) && !IsBossOwnedTransientPart(m);

    // Only index the once-per-level native post-create list. Runtime summons,
    // duplicate spawn sites and hidden replacement actors have no safe key.
    private static void IndexFloorSpawns(Level level,NetNode? net)
    {
        if(net is not {IsAlive:true} || level.isSubLevel || !MultiplayerSettingsStorage.EnableMobsSync ||
           level.entities is not {} entities || ModEntry.Instance is not {} mod)return;
        var world=ModEntry.CurrentNativeWorld(level);
        if(!world.IsValid || world.Branch!=0 || GetResidentScope(level,net,world.Generation) is not {} scope ||
           scope.Starts!=null)return;
        var sites=new Dictionary<FloorSpawn,Mob?>();
        for(int i=0;i<entities.length && i<6000;i++)
        {
            if(entities.getDyn(i) is not Mob {life:>0} m || !Transferable(m) || !SameNativeMobLevel(m._level,level))continue;
            var key=new FloorSpawn(GetMobTypeIdSafe(m),GetMobRuntimeClassKeySafe(m),m.cx,m.cy);
            if(key.Valid && !sites.TryAdd(key,m))sites[key]=null;
        }
        scope.Starts=[];
        foreach(var (site,mob) in sites)
        {
            if(mob==null || ResidentKey(mob) is not {Item1:not 0} identity)continue;
            scope.Starts[identity]=new(site,GetWorldX(mob),GetWorldY(mob));
            int health=mod.PreviousFloorHealth(net,world,site);
            if(health<FloorProgress.Full)ApplySpawnHealth(mob,site,health);
        }
#if TOGETHER_QA
        Log.Information("[RelayQA] Indexed {Count} initial spawns in {Grid}",scope.Starts.Count,world.Summary());
#endif
    }

    private static FloorSpawn? FloorOrigin(Mob? mob,NetNode? net)
    {
        if(net is not {DrivesCombat:true} || ModEntry.Instance?.FreeRoutes!=true ||
           mob is not {destroyed:false,elite:false} || !SameNativeMobLevel(mob._level,currentLevel) ||
           GetResidentScope(currentLevel,net,s_levelIdentityToken)?.Starts is not {} starts ||
           !starts.TryGetValue(ResidentKey(mob),out var origin))return null;
        return origin.Site;
    }

    internal static void ApplyRetainedSpawns(NetNode net,NativeWorldWitness grid,
        FloorProgress history,Dictionary<FloorSpawn,int> changes)
    {
        if(!net.DrivesCombat || !grid.SameGrid(ModEntry.CurrentNativeWorld(currentLevel)) ||
           GetResidentScope(currentLevel,net,grid.Generation)?.Starts is not {} starts)return;
        // Native destroy() mutates trackedMobs. Copy once, outside callbacks,
        // instead of repeatedly scanning the registry for every saved site.
        Mob[] actors;
        lock(Sync)actors=trackedMobs.ToArray();
        bool changed=false;
        foreach(var mob in actors)
        {
            if(mob.destroyed || !starts.TryGetValue(ResidentKey(mob),out var placement) ||
               !changes.ContainsKey(placement.Site) || !Transferable(mob))continue;
            ApplySpawnHealth(mob,placement.Site,history.Get(grid,placement.Site));
            changed=true;
        }
        if(changed)ScheduleRecovery(2,1);
    }

    private static void ApplySpawnHealth(Mob m,FloorSpawn site,int hp)
    {
        // Destroy the newly generated duplicate without onDie, kill credit,
        // drops or callbacks to the progression/achievement system.
        if(hp==0)
        {
            if(DropPausedCheckpointReplica(m))
                Log.Information("[Relay] Suppressed previously defeated spawn {Key}",site);
            return;
        }
        int restored=FloorProgress.Restore(m.life,m.maxLife,hp);
        if(restored>0 && restored<m.life)m.life=restored;
    }
}
