using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.tool.skill;
using dc.tool._Cooldown;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #4456 depends on local AI readiness, aim and cooldowns. At low
    // health this can rebuild both hook skills through #4448 several
    // seconds after the other peer has actually completed its cinematic.
    private const string KeeperStage="@timeKeeper:phase";
    private const int KeeperRainClock=1788870656;
    [ThreadStatic] private static TimeKeeper? openingKeeperStage,insideKeeperRise;
    private static readonly ConditionalWeakTable<dc.pr.Level,CdInst> replicaRainLocks=new();

    private static bool FollowsKeeper(TimeKeeper b) =>
        b.bossLevel>=1 && LobbySession.NetRef is {DrivesCombat:false} n &&
        b._level?.map?.id?.ToString()=="TopClockTower" && EarlyBossLive(b,n) &&
        IsSameNativeEntity(b,b._level.boss);

    private static int KeeperStageWord(TimeKeeper b,int stage) =>
        0x1b000000 | stage | (b.bossRushModifiers?.enabled==true?4:0) |
        (b.bossRushModifiers is {enabled:true,heal:>0}?8:0);

    private static void ReceiveKeeperStage(TimeKeeper b,long seq,int? word,int peer,int dir,
        bool area,double x,double y)
    {
        int stage=word.GetValueOrDefault()&3;
        if(seq<=0 || area || dir is not (-1 or 1) || stage is not (2 or 3) || !FollowsKeeper(b) ||
           LobbySession.NetRef is not {LocalSeat:{} seat} n || seat.Owner!=peer || !seat.Contains(n.id) ||
           n.MobLease(peer)<=0 || !ImpactPosition(b,x,y) || word!=KeeperStageWord(b,stage) ||
           b.bossLevel>=stage || !b.initDone || b.spr?._animManager==null ||
           b.cd?.fastCheck==null || b.delayer==null || b._level?.game?.hero is not {destroyed:false} hero ||
           b._level.viewport==null || !IsSameNativeEntity(hero,ModEntry.me) ||
           BossStateSync.TryGetLastSyncedBossPhase(b,out int latest) && latest>stage)return;
        // The ordinary hand-off goes through #4448 exactly once. A newly
        // attached player may have missed stage two. Do not play an old
        // blast immediately before playing the current cutscene.
        if(IsMobCulledLocally(b))PromoteMobToSyncVisibleState(b);
        if(IsMobCulledLocally(b))return;
        PlaceReplicaFeet(b,x,y);
        b.dir=dir;
        if(b.nemesisTarget is not {destroyed:false,life:>0})b.nemesisTarget=hero;
        WithClientNetworkAttackReplayContext(b,()=>
        {
            b.bossLevel=stage-1;
            b.bossLevelUp();
        });
    }

    private static void InstallKeeperStages()
    {
        Hook_TimeKeeper.onBossLevelUp+=(orig,b)=>
        {
            if(b.bossLevel is not (2 or 3) || !EarlyBossLive(b,LobbySession.NetRef) ||
               b._level?.map?.id?.ToString()!="TopClockTower")
            {orig(b);return;}
            bool host=LobbySession.NetRef!.DrivesCombat;
            int phase=b.bossLevel,word=KeeperStageWord(b,phase);
            if(host)PublishEarlyBody(b,KeeperStage,word,GetWorldX(b),GetWorldY(b));
            var prior=openingKeeperStage;
            openingKeeperStage=host?null:b;
            try{orig(b);}
            finally{openingKeeperStage=prior;}
#if TOGETHER_QA
            QaKeeperStage(b,"entered",host,phase,word);
#endif
        };
        // @30103 is the only anonymous five-second task in #7464. The
        // authoritative Boss Rush heal already arrives via life snapshots.
        // Keep the vanilla queue, speech, viewport tracking, and animation.
        dc.libs.Hook_Delayer.addS+=(orig,d,id,cb,seconds)=>
        {
            if(openingKeeperStage is {bossLevel:3,bossRushModifiers:{enabled:true,heal:>0}} b &&
               id==null && seconds==5 && ModEntry.SameNativeProxy(b.delayer,d))
            {
#if TOGETHER_QA
                QaKeeperStage(b,"healDelegated",false,3,KeeperStageWord(b,3));
#endif
                return;
            }
            orig(d,id,cb,seconds);
        };
        // #7454 and @30096 must still clean the effects. The actual
        // levelUpRadius windup and release each have their own network cue.
        Hook_TimeKeeper.doLevelUp+=(orig,b)=>
        {
            // #7454 PC6..23 removes circleShuriken without firing it.
            // The same twelve blades can now form the level-up field.
            // Retire the old receipt only after the native cancellation.
            var smoke=KeeperRingOf(b);
            bool transferring=smoke is {Closed:false,Rise:false} && smoke.Bound(b) &&
                HasMobCooldownKey(b,SmokeClock);
            var prior=insideKeeperRise;
            insideKeeperRise=FollowsKeeper(b)?b:null;
            try{orig(b);}
            finally{insideKeeperRise=prior;}
            if(transferring && !b.destroyed && smoke is {Closed:false} && !HasMobCooldownKey(b,SmokeClock))
                smoke.Closed=true;
        };
        Hook_OldSkill.prepare+=(orig,s,data)=>
        {
            if(insideKeeperRise is {} b && ModEntry.SameNativeProxy(s,b.levelUpRadiusAttk) &&
               IsSameNativeEntity(s.owner,b))return false;
            return orig(s,data);
        };
    }

    private static void TickKeeperWithoutLocalRain(TimeKeeper b,Hook_TimeKeeper.orig_fixedUpdate orig)
    {
        // #7468 PC1130 reads nemesisTarget.cx before constructing a sword.
        // Claim only the timer lookup for this tick, without registering
        // a second tickable cooldown or changing the phase in any callback.
        if(b.bossLevel!=3 || !FollowsKeeper(b) || b.cd?.fastCheck is not {} map ||
           map.exists(KeeperRainClock)){orig(b);return;}
        var hold=replicaRainLocks.GetValue(b._level,_=>new CdInst(KeeperRainClock,1));
        map.set(KeeperRainClock,hold);
        try{orig(b);}
        finally
        {
            if(map.get(KeeperRainClock) is CdInst slot && ModEntry.SameNativeProxy(slot,hold))
                map.remove(KeeperRainClock);
        }
    }
#if TOGETHER_QA
    private static void QaKeeperStage(TimeKeeper b,string kind,bool host,int phase,int word)
    {
        var row=new {kind,host,phase,word,id=ApiTryGetSyncId(b),at=Environment.TickCount64,
            current=b.bossLevel,smokeScheduled=HasMobCooldownKey(b,SmokeClock),b.nDashAttk,b.nFrontAttk,b.nShurikenAttk,
            ready=b.bigFrontAttk!=null && b.hookAttack!=null};
        Serilog.Log.Information("[KeeperStageQA] {Row:l}",System.Text.Json.JsonSerializer.Serialize(row));
    }
#endif
}
