using dc.pr;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    internal static void RefreshCombatRoster(NetNode n,int generation)
    {
        if(!MultiplayerSettingsStorage.EnableMobsSync || generation!=s_levelIdentityToken)return;
        if(n.DrivesCombat)
        {
            nextRosterAt=0;
            QueueHostMobRegistryAfterRebuild();
            ScheduleRecovery(2,1);
        }
        else n.SendTogether($"repair|{generation}|2|1");
    }

    // Called on Boot.update only. Release this mod's locks before dropping
    // the replica table. Never unlock a native script's own AI lock.
    internal static void ChangeCombatOwner(NetNode n,Level? level,CombatSeat? prior,CombatSeat? next)
    {
        n.ClearMobSyncQueues();
        if (!n.DrivesCombat && ModEntry.clients is {} players)
            foreach (var player in players)
                if (player!=null) ReleaseHybridPosition(player);
        if(level is not {destroyed:false,entities:not null} || !SameNativeMobLevel(level,currentLevel) ||
           !MultiplayerSettingsStorage.EnableMobsSync)return;
        var w=ModEntry.CurrentNativeWorld(level);
        lock(Sync)
        {
            foreach(var m in trackedMobs.ToArray())
            {
                if(m.destroyed || !SameNativeMobLevel(m._level,level))continue;
                if(n.DrivesCombat && prior is {Count:>1} && prior.World.SameGrid(w) &&
                    prior.Owner!=n.id && TryGetGuestBoundMobLocked(m,out _,out _))
                    Bosses.BossHpScaling.AdoptSaved(m,ModEntry.CaptureCurrentHealth(n,prior.Count));
                TryUnlockClientMobAiAuthority(m);
            }
            residentPresentationLevel=null;
            residentPresentationWorld=default;
            residentPresentationIds.Clear();
            residentPresentationUntil=0;
            residentConcealment.Clear();
            if(GetResidentScope(level,n,w.Generation) is {} scope)
            {
                scope.Rejoining=!n.DrivesCombat && prior is {Delegated:true} && prior.World.SameGrid(w);
                scope.Identities.Clear();
            }
            // Never copy an expired authority's IDs into the next table.
            IdToMob.Clear();
            MobToId.Clear();
        }
        if(RebuildMobArray(level,forceResumeRebuild:true) && !n.DrivesCombat)
            n.SendTogether($"repair|{w.Generation}|2|1");
    }
}
