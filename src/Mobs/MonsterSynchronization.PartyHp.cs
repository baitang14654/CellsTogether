using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static NetNode? scaledPartySession;
    private static int scaledPartyPlayers,scaledPartyGeneration;

    internal static void RefreshArenaHealth(NetNode net,dc.pr.Level level)
    {
        if(!net.DrivesCombat || ModEntry.ResumingLevel || !MultiplayerSettingsStorage.EnableMobsSync)return;
        Mob[] roster;
        lock(Sync)roster=trackedMobs.ToArray();
        foreach(var m in roster)
        {
            if(m.destroyed || m.life<=0 || !SameNativeMobLevel(m._level,level) || !BossSyncHelpers.IsBossMob(m))continue;
            BossHpScaling.EnsureScaled(m);
            QueueHostMobDirty(m,HostMobDirtyFlags.State|HostMobDirtyFlags.ForceState);
        }
    }

    private static void RescaleHostPartyOnRosterChange(NetNode net)
    {
        if(!net.DrivesCombat || !LobbySession._inActualRun || ModEntry.ResumingLevel ||
            !TryGetCurrentLevelIdentityToken(out int generation)) return;
        int party=net.CombatPartySize;
        if(scaledPartySession==net && scaledPartyPlayers==party && scaledPartyGeneration==generation) return;
        scaledPartySession=net;
        scaledPartyPlayers=party;
        scaledPartyGeneration=generation;
        Mob[] roster;
        lock(Sync) roster=trackedMobs.Where(m=>m!=null && !m.destroyed && m.life>0).ToArray();
        foreach(var mob in roster)
        {
            BossHpScaling.EnsureScaled(mob);
            QueueHostMobDirty(mob,HostMobDirtyFlags.State|HostMobDirtyFlags.ForceState);
        }
    }
}
