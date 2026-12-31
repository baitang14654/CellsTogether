using dc.en.mob.boss;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string DookuLevelCue="@dooku:stage";

    // #10929 sets two thresholds, 80% and 45%. Waiting for a replica's
    // independent #4456 is incorrect because #4446 also depends on the
    // local AI lock. A later #10963 can then trigger the old ascent in
    // the middle of grab -> soulEater and @29232 resets the new charge.
    private static void InstallDookuLevel()
    {
        Hook_Dooku.canLevelUp+=(orig,b)=>!ReplicaDooku(b) && orig(b);
        Hook_Dooku.onBossLevelUp+=(orig,b)=>
        {
            orig(b);
            if(!b.destroyed && b.life>0 && b.started && b.bossLevel is 2 or 3 &&
               b._level?.map?.id?.ToString()=="DookuArena" &&
               LobbySession.NetRef is {IsAlive:true,HasRemote:true,DrivesCombat:true} net &&
               !net.LeadsResidentMotion && MayPublishAttack(net,b))
                TrySendHostMobAttack(b,DookuLevelCue,false,b.bossLevel,fixedGripPeer:net.id);
        };
    }

    // Ordered event for live play. The ordinary boss snapshot takes
    // the very same path after a late join. Always run #4448 once per
    // transition: native skill initialization, lock, scream and taunt.
    internal static bool ApplyDookuLevel(Dooku b,int value)
    {
        if(!ReplicaDooku(b))return false;
        if(value is <1 or >3 || b.bossLevel is <1 or >3)return true;
        while(b.bossLevel<value)
        {
            int old=b.bossLevel;
            RetireEarlierTaunt(b);
            b.bossLevelUp();
            if(b.destroyed || b.bossLevel!=old+1 || b.life<=0)break;
        }
        return true;
    }

    // The simulator has already left the 1.1 second taunt when a new
    // action is accepted. A late replica must not call #10964 from the
    // previous taunt after the real follow-up has begun.
    private static void RetireEarlierTaunt(Dooku b)
    {
        if(b.delayer is not {} delayer)return;
        var tag="onLevelUp".AsHaxeString();
        if(!delayer.hasId(tag))return;
        delayer.cancelById(tag);
        b.unlockAi();
#if TOGETHER_QA
        Serilog.Log.Information("[DookuStageQA] retired old taunt level={Level} id={Id}",b.bossLevel,ApiTryGetSyncId(b));
#endif
    }
}
