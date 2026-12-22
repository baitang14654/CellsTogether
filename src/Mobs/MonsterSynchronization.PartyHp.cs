using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static NetNode? scaledPartySession;
    private static int scaledPartyPlayers,scaledPartyGeneration;

    private static void RescaleHostPartyOnRosterChange(NetNode net)
    {
        if(!net.IsHost || !LobbySession._inActualRun || ModEntry.ResumingLevel ||
            !TryGetCurrentLevelIdentityToken(out int generation)) return;
        int party=1+NetNode.ConnectedClientCount;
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
