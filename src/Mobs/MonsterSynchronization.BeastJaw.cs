using System.Runtime.CompilerServices;
using dc.en.bu;
using dc.en.mob.boss;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #8946 checks its own cooldown and the distance of its interpolated
    // body from the opposite wall. Equal wind-up and wall do not imply
    // equal shot times or even equal counts. Keep vanilla movement and
    // consume only actual #8918 releases from this committed crossing.
    private sealed class BeastJawCast(NetNode net,CombatSeat seat,DookuBeast boss,int id,
                                      int wall,int peer,int dir,int open)
    {
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly DookuBeast Boss=boss;
        internal readonly int Id=id,Uid=boss.__uid,Phase=boss.bossLevel,Generation=s_levelIdentityGeneration;
        internal readonly int Wall=wall,Peer=peer,Dir=dir,Open=open;
        internal readonly long Lease=net.MobLease(seat.Owner);
        internal readonly double Start=boss.delayer.now;
        internal readonly BeastJawCue.Playback Playback=new(open);
        internal int Ordinal;
    }

    private sealed class BeastJawLaunch(DookuBeast boss,double x,double y,bool replay)
    {
        internal readonly DookuBeast Boss=boss;
        internal readonly double X=x,Y=y;
        internal readonly bool Replay=replay;
        internal DookuBFireBall? Ball;
    }
    private static readonly ConditionalWeakTable<dc.pr.Level,BeastJawCast> beastJawCasts=new();
    [ThreadStatic] private static BeastJawLaunch? firingBeastJaw;

    private static bool BeastJawArena(DookuBeast b,NetNode n,CombatSeat seat,int peer) =>
        n==LobbySession.NetRef && n.IsAlive && n.HasRemote && !n.LeadsResidentMotion &&
        LobbySession._inActualRun && !ModEntry.IsRecoveryBarrierBlocking(n) &&
        seat is {MotionOwner:0,Epoch:>0,Count:>=2} && seat==ModEntry.Instance?.BeastShotSeat(n,b) && seat.Contains(n.id) &&
        seat.Contains(peer) && seat.Contains(seat.Owner) && n.MobLease(seat.Owner)>0 &&
        n.DrivesCombat==(seat.Owner==n.id) && seat.World.Map=="DookuArena" &&
        b is {destroyed:false,life:>0,sprite:not null,head:not null,delayer:{fps:>0},
              fireBallInf:not null,_level:{destroyed:false,map:not null} l} &&
        SameNativeMobLevel(l,currentLevel) && l.map.id?.ToString()=="DookuArena" &&
        !(b.life==1 && b.onLastAnimEnd==null && b.aiLocked()) &&
        seat.World.SameGrid(ModEntry.CurrentNativeWorld(l)) && !HasResidentBranchPresentation(b);

    private static bool LiveBeastJaw(DookuBeast b,BeastJawCast cast) =>
        BeastJawArena(b,cast.Net,cast.Seat,cast.Peer) &&
        cast.Lease==cast.Net.MobLease(cast.Seat.Owner) && cast.Generation==s_levelIdentityGeneration &&
        cast.Id==ApiTryGetSyncId(b) && cast.Uid==b.__uid && cast.Phase==b.bossLevel &&
        IsSameNativeEntity(b,cast.Boss) && IsSameNativeEntity(ApiTryGetMobBySyncId(cast.Id),b) &&
        cast.Wall==BeastWallData(b,b.pickedWallIdx) && b.delayer.now>=cast.Start &&
        b.delayer.now-cast.Start<=11*b.delayer.fps;

    private static bool BeastJawOrigin(DookuBeast b,double x,double y) =>
        b._level?.map is {} map && b.wallPos is {length:2} walls &&
        walls.getDyn(0) is dc.tool.CPoint a && walls.getDyn(1) is dc.tool.CPoint c &&
        BeastJawCue.Origin(x,y,map.wid,map.hei,a.cx,a.cy,c.cx,c.cy);

    private static int ArmBeastJaw(DookuBeast b,NetNode n,int peer,int dir,long seq)
    {
#if TOGETHER_QA
        QaBeastRoute(b,"arm-enter",BeastJawCue.Open,seq);
#endif
        if(currentLevel is not {} level || ModEntry.Instance?.BeastShotSeat(n,b) is not {} seat || !BeastJawArena(b,n,seat,peer) ||
           seq is <=0 or >BeastJawCue.MaxOpen || dir is not (-1 or 1) ||
           b.pickedWallIdx!=(dir==1?1:0) || !b.isOnFireballTravel() ||
           !TryGetMobSyncId(b,out int id) || id<=0)return 0;
        int wall=BeastWallData(b,b.pickedWallIdx);
        if(wall<=0)return 0;
        beastJawCasts.AddOrUpdate(level,new(n,seat,b,id,wall,peer,dir,(int)seq));
#if TOGETHER_QA
        QaBeastRoute(b,"armed",BeastJawCue.Open,seq,wall);
#endif
        return wall;
    }

    private static void StartClientBeastJaw(DookuBeast b,ClientMobAttackIntent i,long seq)
    {
        var n=LobbySession.NetRef;
        if(n is not {DrivesCombat:false,LocalSeat:{} seat} || !BeastVariantLive(b,n) ||
           !BeastJawArena(b,n,seat,i.TargetUserId) || seq is <=0 or >BeastJawCue.MaxOpen ||
           i.AttackDir is not (-1 or 1) || i.RequiresTargetInArea || i.Data is not >0)return;
        int wall=i.AttackDir==1?1:0;
        if(i.Data!=BeastWallData(b,wall) || !TryResolveClientExecuteTargetEntity(b,i.TargetUserId,out _))return;
        var clean=new ClientMobAttackIntent(i.SkillId,false,null,i.TargetUserId,i.AttackDir);
        NoteClientAttackCommit(b,clean);
        var action=ClientAreaCompletion(b,"fireBall",false);
        if(action.HasExecuted)return;
        // A late recipient may have missed the separate warning. If the
        // original needs prepare here, select the same #29392 wall.
        var prior=beastWarning;
        beastWarning=new(b,null){Wall=wall};
        try
        {
#if TOGETHER_QA
            QaBeastRoute(b,"jaw-dispatch",i.SkillId,seq,i.Data);
#endif
            ProcessClientOldSkillExecute(b,"fireBall",clean,seq);
#if TOGETHER_QA
            QaBeastRoute(b,action.HasExecuted?"jaw-finish":"jaw-skipped",i.SkillId,seq,i.Data);
#endif
            if(action.HasExecuted)ArmBeastJaw(b,n,i.TargetUserId,i.AttackDir,seq);
        }
        finally {beastWarning=prior;}
    }

    private static void InstallBeastJaw()
    {
        // Override only the synchronous head coordinates of this replay.
        // #8904/#8905 still derive the real jaw; #8918 still owns the
        // native damage, projectile, audio, #29416 and attached spit FX.
        Hook_DookuBeast.get_headX+=(orig,b)=>firingBeastJaw is {Replay:true} shot &&
            IsSameNativeEntity(b,shot.Boss)?shot.X:orig(b);
        Hook_DookuBeast.get_headY+=(orig,b)=>firingBeastJaw is {Replay:true} shot &&
            IsSameNativeEntity(b,shot.Boss)?shot.Y:orig(b);
        Hook__DookuBFireBall.__constructor__+=(orig,ball,from,attack,angle,speed,color)=>
        {
            orig(ball,from,attack,angle,speed,color);
            if(firingBeastJaw is {Ball:null} shot && from is DookuBeast b &&
               IsSameNativeEntity(b,shot.Boss))shot.Ball=ball;
        };
        Hook_DookuBeast.createFireBall+=(orig,b)=>
        {
            if(firingBeastJaw is {Replay:true} active && IsSameNativeEntity(b,active.Boss))
            {orig(b);return;}
            if(currentLevel is not {} level || !beastJawCasts.TryGetValue(level,out var cast) ||
               !IsSameNativeEntity(b,cast.Boss))
            {orig(b);return;}
            if(!LiveBeastJaw(b,cast))
            {
                // Even a retired crossing can leave cooldown work on
                // #8946. Never resurrect a local projectile on a follower
                // after a phase, seat, lease or generation change. The
                // next accepted opening replaces this per-level guard.
                if(LobbySession.NetRef is {IsAlive:true,DrivesCombat:false} &&
                   SameNativeMobLevel(b._level,currentLevel))return;
                beastJawCasts.Remove(level);
                orig(b);
                return;
            }
            if(!cast.Net.DrivesCombat)return;
            var prior=firingBeastJaw;
            var shot=new BeastJawLaunch(b,b.get_headX(),b.get_headY(),false);
            firingBeastJaw=shot;
            try {orig(b);}
            finally {firingBeastJaw=prior;}
            // #8918 may return before constructing a projectile, for
            // example during a cinematic. Such a tick has no wire event.
            if(shot.Ball is not {destroyed:false} ball || !LiveBeastJaw(b,cast) ||
               !IsSameNativeEntity(ball.atk?.source,b) || !BeastJawOrigin(b,shot.X,shot.Y) ||
               !MayPublishAttack(cast.Net,b) || !TryGetCurrentLevelIdentityToken(out var token))return;
            int key=BeastJawCue.Pack(cast.Open,cast.Ordinal+1);
            if(key<=0)return;
            cast.Ordinal++;
#if TOGETHER_QA
            ModEntry.Instance?.QaBeastJaw(b,ball,cast.Open,cast.Ordinal,cast.Wall,cast.Dir,cast.Peer,shot.X,shot.Y);
#endif
            PublishHostMobAttack(cast.Net,b,BeastJawCue.Pulse,false,key,cast.Id,token,
                cast.Peer,shot.X,shot.Y,cast.Dir);
        };
    }

    // #8946:97–138 plays atkFireballEnd when the local body eventually
    // reaches the opposite wall. #8912:1–5 would then consume the *next*
    // skill's onLastAnimEnd callback (e.g. @29360 stomp). Once the newer
    // action is accepted, retire only the follower's old travel as in
    // #8946:704–723. Do not force a wall position, strike or animation.
    private static void FinishPriorBeastJaw(DookuBeast b,long seq,string next)
    {
        if(currentLevel is not {} level || !beastJawCasts.TryGetValue(level,out var cast) ||
           cast.Net.DrivesCombat || !LiveBeastJaw(b,cast) || !cast.Playback.Close(seq))return;
        const int travel=1637875712;
        var cd=b.cd;
        if(cd?.fastCheck?.get(travel) is dc.tool._Cooldown.CdInst {k:travel} move && cd.cdList.remove(move))
        {
            move.frames=0;
            cd.fastCheck.remove(travel);
            b.frict=.3;
#if TOGETHER_QA
            QaBeastRoute(b,"jaw-close",next,seq,cast.Open);
#endif
        }
    }

    private static void ReceiveBeastJaw(DookuBeast b,int? data,int peer,int dir,long seq,double x,double y)
    {
        if(currentLevel is not {} level || !beastJawCasts.TryGetValue(level,out var cast) ||
           cast.Net.DrivesCombat || !LiveBeastJaw(b,cast) || peer!=cast.Peer || dir!=cast.Dir ||
           !BeastJawOrigin(b,x,y) || b._level.game?.curCine is {destroyed:false} ||
           !cast.Playback.Accept(data,seq,out int ordinal))return;
        // The local wall threshold may already have released the head
        // lock. Restore it only during the single native #8918 call.
        var head=b.head;
        double angle=head.targetAngle;
        int facing=b.dir;
        var prior=firingBeastJaw;
        var shot=new BeastJawLaunch(b,x,y,true);
        firingBeastJaw=shot;
        try
        {
            b.dir=dir;
            head.targetAngle=dir==1?65:115;
            b.createFireBall();
#if TOGETHER_QA
            if(shot.Ball is {destroyed:false} ball && IsSameNativeEntity(ball.atk?.source,b))
                ModEntry.Instance?.QaBeastJaw(b,ball,cast.Open,ordinal,cast.Wall,dir,peer,x,y);
#endif
        }
        catch(Exception e){Log.Warning(e,"[MobsSync] Beast jaw failed seq={Seq} ordinal={Ordinal}",seq,ordinal);}
        finally
        {
            firingBeastJaw=prior;
            if(!b.destroyed)
            {
                b.dir=facing;
                if(ModEntry.SameNativeProxy(b.head,head))head.targetAngle=angle;
            }
        }
    }
}
