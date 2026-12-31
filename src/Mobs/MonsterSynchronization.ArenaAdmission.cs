using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static void InstallArenaHold()
    {
        // #2386 and #2387 consult #1124 before dispatching to a
        // derived boss implementation. PreUpdate has its own hook.
        Hook_Mob.canUpdate += (orig,m)=>ModEntry.Instance?.HoldArenaMob(m)!=true && orig(m);
        dc.en.inter.Hook_DookuBreakableFloor.fixedUpdate += (orig,pad)=>
        {
            if(ModEntry.Instance?.ArenaHazardsHeld(pad)!=true)orig(pad);
        };
    }

    // A registry proves identity only. Composite encounters also need the
    // completed repair (including retired parts) from the current driver.
    private static (CombatSeat Seat,long Until,int[] Actors)? arenaRepair;

    private static void RememberArenaRepair(NetNode n,int generation,List<NetNode.MobStateSnapshot> rows)
    {
        if(n.DrivesCombat || n.LocalSeat is not {Arena:>0} seat || seat.World.Generation!=generation)return;
        var candidates=rows.Where(r=>r.MaxLife>0 && r.Life>0).Select(r=>r.Index).Distinct().ToArray();
        arenaRepair=(seat,Environment.TickCount64+6000,candidates);
    }

    internal static void RetireArenaCopy(Mob mob)
    {
        if(mob.destroyed || mob.life<=0 || !SameNativeMobLevel(mob._level,ModEntry.me?._level))return;
        RunWithSuppressedMobDieSend(mob.destroy);
        lock(Sync)RemoveTrackedMobLocked(mob,"completed_arena");
    }

    internal static bool ArenaBarBound(NetNode n,Mob mob)
    {
        lock(Sync)return !n.DrivesCombat && n.LocalSeat is {Arena:>0} seat &&
            seat.World.Generation==s_levelIdentityToken && SameNativeMobLevel(mob._level,currentLevel) &&
            TryGetGuestBoundMobLocked(mob,out _,out _);
    }

    // Only promotion to driver changes the native AI level. Vanilla
    // Boss.bossLevelUp (#4448) also screams and runs scene/part callbacks;
    // those already happened. Rebuild just the level-dependent skills.
    private static long arenaSkillWarning;
    internal static bool RestoreArenaLevel(NetNode n,Mob mob,ArenaFrame frame)
    {
        if(!n.DrivesCombat || mob is not dc.en.mob.Boss b || frame.NativeLevel is not {} level ||
            b.bossLevel>=level)return true;
        bool built=s_dynamicBossSkillBuiltLevel.TryGetValue(b,out var old) && old.Value==level;
        if(!built && HasLocalQueuedOrChargingSkill(b))return false;
        int prior=b.bossLevel;
        b.bossLevel=level;
        if(built)return true;
        try
        {
            b.initSkills();
            s_dynamicBossSkillBuiltLevel.GetOrCreateValue(b).Value=level;
            return true;
        }
        catch(Exception ex)
        {
            if(!b.destroyed)b.bossLevel=prior;
            if(Environment.TickCount64>=arenaSkillWarning)
            {
                arenaSkillWarning=Environment.TickCount64+5000;
                Serilog.Log.Warning("[Together] Failed to restore native level {Level} for {Boss}: {Reason}",level,b.GetType().Name,ex.Message);
            }
            return false;
        }
    }

    internal static bool ArenaBound(NetNode n,Mob mob)
    {
        lock(Sync)
        {
            if(mob.destroyed || mob.life<=0 || !SameNativeMobLevel(mob._level,currentLevel) ||
                !TryGetGuestBoundMobLocked(mob,out int id,out _))return false;
            if(n.DrivesCombat)return true;
            if(n.LocalSeat is not {Arena:>0} seat || seat.World.Generation!=s_levelIdentityToken)return false;
            if(seat.World.Map is not ("Giant" or "SwampHeart" or "BeholderPit" or "Throne" or
                "GardenerStage" or "Lighthouse" or "DookuArena"))return true;
            if(arenaRepair is not {} seen || seen.Seat!=seat || Environment.TickCount64>seen.Until ||
                !seen.Actors.Contains(id))return false;
            foreach(int actor in seen.Actors)
            {
                if(IsFinalDeath(s_levelIdentityToken,actor))continue;
                if(!IdToMob.TryGetValue(actor,out var part) || part.destroyed || part.life<=0 ||
                    !SameNativeMobLevel(part._level,currentLevel))return false;
            }
            return true;
        }
    }
}
