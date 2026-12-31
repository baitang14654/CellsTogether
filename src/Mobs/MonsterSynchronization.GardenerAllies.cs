using dc.en.mob.boss;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed record GardenFork(long Cast,int Stroke,double Frame,long Lease);
    [ThreadStatic] private static GardenerBoss? replayingGardenAlly;

    private static void InstallGardenRecruit()
    {
        Hook_GardenerBoss.createMushMob+=(orig,b)=>
        {
            if(LobbySession.NetRef is not {} n || !EarlyBossLive(b,n)){orig(b);return;}
            // #9375 pc231 runs 400-900 ms after the fork. By then the
            // replica may have moved a cell. Its own timer still handles
            // the ceiling and bounce, but cannot spawn a separate mob.
            if(!n.DrivesCombat && !IsSameNativeEntity(replayingGardenAlly,b))return;
            var book=GardenState(b,n);
            var fork=book.Fork;
            book.Fork=null;
            int before=b.mobs.length;
            orig(b);
            var ally=b.mobs.length==before+1?b.mobs.getDyn(before) as dc.en.Mob:null;
#if TOGETHER_QA
            QaGardenAlly(b,ally,fork?.Cast??0);
#endif
            if(!n.DrivesCombat || fork==null || b.nbPitchFork!=fork.Stroke ||
               GetCurrentFrame(b)-fork.Frame is <0 or >300 ||
               ally is not {destroyed:false,initDone:true,life:>0} ||
               ally.cx!=b.cx || ally.cy!=b.roomFloorY || !SameNativeMobLevel(b._level,ally._level))return;
            int key=GardenerCue.AllyKey(fork.Cast,fork.Stroke,b.bossRushModifiers?.spawnPitcher==true);
            PublishEarlyBody(b,GardenerCue.Recruit,key,(ally.cx+.5)*24,(ally.cy+.5)*24);
        };
    }

    private static void ReceiveGardenAlly(GardenerBoss b,GardenBook book,int? key,long seq,
        double x,double y,long lease)
    {
        if(book.Fork is not {} fork || fork.Lease!=lease || b.mobs==null || b.tw==null ||
           !GardenerCue.AllyCell(key,fork.Cast,fork.Stroke,b.bossRushModifiers?.spawnPitcher==true,seq,
               GetCurrentFrame(b)-fork.Frame,x,y,b.roomFloorY,b._level.map.wid,out int col))return;
        book.Last=seq;
        int originalX=b.cx,originalIndex=b.nbPitchFork;
        var previous=replayingGardenAlly;
        try
        {
            // #9404 creates the true Pitcher/ThrowableMushroom, ownership,
            // two growth tweens and the native spawn burst. #9421 reads
            // cx directly. Do not move the boss or update its physics.
            replayingGardenAlly=b;
            b.cx=col;
            b.nbPitchFork=fork.Stroke;
            WithClientNetworkAttackReplayContext(b,()=>b.createMushMob());
        }
        finally
        {
            replayingGardenAlly=previous;
            book.Fork=null;
            if(!b.destroyed){b.cx=originalX;b.nbPitchFork=originalIndex;}
        }
    }
}
