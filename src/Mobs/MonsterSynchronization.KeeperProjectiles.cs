using dc.en;
using dc.en.bu;
using dc.en.mob.boss;
using dc.tool._Cooldown;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // These two callbacks are synchronous. Neither this context nor a
    // projectile reference survives its own committed OldSkill.execute.
    private sealed class KeeperTrajectory(TimeKeeper b,OldSkill skill,long seq,int key,double x,double y)
    {
        internal readonly TimeKeeper Boss=b;
        internal readonly OldSkill Skill=skill;
        internal readonly int Key=key;
        internal readonly long Seq=seq;
        internal readonly double X=x,Y=y;
        internal KeeperDartCue Dart;
        internal KeeperSmokeCue Smoke;
        internal TimeKeeperShuriken? Body;
        internal bool Placed;
        internal bool Owns(TimeKeeper b,OldSkill? skill) =>
            IsSameNativeEntity(Boss,b) && ModEntry.SameNativeProxy(Skill,skill) &&
            IsSameNativeEntity(b,Skill.owner);
    }

    [ThreadStatic] private static KeeperTrajectory? keeperTrajectory;
    private const int SmokeClock=1759510528;

    private static void ReplayKeeperTrajectory(TimeKeeper b,ClientMobAttackIntent intent,long seq,
        double x,double y,Action<ClientMobAttackIntent> play)
    {
        if(intent.RequiresTargetInArea || intent.TargetUserId is <1 or >PartyLimits.MaxPlayers || intent.AttackDir is not (1 or -1) ||
           seq is <=0 or >int.MaxValue || LobbySession.NetRef is not {DrivesCombat:false} n ||
           !EarlyBossLive(b,n) || IsMobCulledLocally(b) || !ImpactPosition(b,x,y))return;
        bool smoke=intent.SkillId==EarlyBossCue.Smoke;
        var cast=smoke ? b.smokeBombAttk : b.shurikenShootAttk;
        if(cast==null || !IsSameNativeEntity(b,cast.owner) ||
           !TryGetMobOldSkill(b,smoke ? "smokeBomb" : "shuriken",out var resolved) ||
           !ModEntry.SameNativeProxy(cast,resolved))return;
        int raw=intent.Data.GetValueOrDefault();
        var route=new KeeperTrajectory(b,cast,seq,raw,x,y);
        if(smoke)
        {
            if(b.get_pf() is not {} pf ||
               !KeeperSmokeCue.Read(raw,b.cd.baseFps,pf.walkY,pf.left,pf.wid,x,y,out route.Smoke))return;
        }
        else if(!KeeperDartCue.Read(raw,out route.Dart))return;
        var old=keeperTrajectory;
        keeperTrajectory=route;
        try
        {
            // Only the existing chain/cell key reaches the OldSkill path.
            int phase=KeeperReleasePhase(b);
            AtKeeperPhase(b,phase,()=>play(new(intent.SkillId,false,smoke ? route.Smoke.Cell : route.Dart.Chain,
                intent.TargetUserId,smoke ? intent.AttackDir : route.Dart.Direction)));
            if(smoke && route.Placed)OpenKeeperRing(b,n,phase,false,seq);
        }
        finally{keeperTrajectory=old;}
    }

    private static int FinishKeeperSmoke(KeeperMove move)
    {
        var b=move.Boss;
        if(!move.Used || b.cd?.fastCheck?.get(SmokeClock) is not CdInst {k:SmokeClock} timer ||
           !b.circleShurikenAreVisible())return 0;
        int key;
        if(move.Seq==0)
            key=KeeperSmokeCue.Pack(b.cx,timer.frames,b.cd.baseFps);
        else
        {
            if(keeperTrajectory is not {} route || route.Seq!=move.Seq || !route.Placed ||
               !route.Owns(b,b.smokeBombAttk))return 0;
            key=route.Key;
            // @30079 still constructs the original timer, shows the blades
            // and draws its own random number. Change only that timer.
            timer.frames=route.Smoke.Frames;
        }
#if TOGETHER_QA
        QaEarlyBody("smokeLand",b,b,key,move.Seq,(int)b.cd.baseFps,timer.frames,
            key>0 && EarlyBossCue.Cell(EarlyBossCue.Smoke,b.cx,b.cy)==move.Key);
#endif
        return key;
    }

    private static int FinishKeeperDart(KeeperChain chain,int step)
    {
        var b=chain.Boss;
        if(chain.Dart is not {destroyed:false,initDone:true} shot || !IsSameNativeEntity(b,shot.be) ||
           !SameNativeMobLevel(shot._level,b._level))return 0;
        double dx=shot.ox-GetWorldX(b);
        if(Math.Abs(Math.Abs(dx)-40)>1e-5)return 0;
        int key=KeeperDartCue.Pack(step,dx<0 ? -1 : 1,GetWorldY(b)-shot.oy,shot.ang);
#if TOGETHER_QA
        QaKeeperDart(b,shot,key,0);
#endif
        return key;
    }

    private static void InstallKeeperProjectiles()
    {
        InstallKeeperRings();
#if TOGETHER_QA
        InstallKeeperDartEvidence();
#endif
        Hook__TimeKeeperShuriken.__constructor__+=(orig,shot,b,attack,angle,speed)=>
        {
            if(keeperTrajectory is {Body:null,Dart.Chain:>0} route && route.Owns(b,b.shurikenShootAttk))
            {
                // Apply the angle to #22262 before #4907 computes both
                // velocity components and Together.Shots sees the bullet.
                orig(shot,b,attack,route.Dart.Angle,speed);
                route.Body=shot;
                return;
            }
            orig(shot,b,attack,angle,speed);
            if(executingKeeperChain is {Dart:null} chain && chain.Owns(b,"shuriken"))
                chain.Dart=shot;
#if TOGETHER_QA
            else QaKeeperRingSlot(b,shot);
#endif
        };
        Hook_Bullet.initOrigin+=(orig,shot,x,y)=>
        {
            // #4907 PC155 runs before Body is assigned. Only @30048 PC268
            // can match. #7444's circular volley uses setPosPixel directly.
            if(keeperTrajectory is not {Placed:false,Body:{} dart} route ||
               !IsSameNativeEntity(shot,dart) || !route.Owns(route.Boss,route.Boss.shurikenShootAttk))
            {orig(shot,x,y);return;}
            route.Placed=true;
            orig(shot,route.X+route.Dart.Direction*40,route.Y-route.Dart.Height);
#if TOGETHER_QA
            QaKeeperDart(route.Boss,dart,route.Key,route.Seq);
#endif
        };
    }
}
