using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using dc.en.mob.boss.collector;
using dc.tool.skill;
using ModCore.Utilities;
using Math=System.Math;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class CollectorSeries(Collector c,NetNode n,CombatSeat seat,long actor,CollectorCastCue cue)
    {
        internal readonly NetNode Net=n;
        internal readonly CombatSeat Seat=seat;
        internal readonly long Lease=n.MobLease(seat.Owner),Actor=actor;
        internal readonly int Id=ApiTryGetSyncId(c),Uid=c.__uid;
        internal CollectorCastCue Cue=cue;
        internal long Seq;
        internal int Peer;
        internal double Frame;
        internal OldSkill? Windup;
        internal CollectorEnergyBall? Ball;
        internal bool Dynamic;
    }
    private static readonly ConditionalWeakTable<Collector,CollectorSeries> collectorSeries=new();
    [ThreadStatic] private static CollectorSeries? collectorStarting,collectorReleasing;
    private sealed class CollectorLaunch(Collector c)
    {
        internal readonly Collector Boss=c;
        internal int Heading=-1;
    }
    [ThreadStatic] private static CollectorLaunch? collectorLaunch;

    private static CollectorCastCue? CollectorCastOf(Collector c,OldSkill? skill)
    {
        if(skill is null or OldMobSkill || skill.owner is not Collector owner ||
           !IsSameNativeEntity(c,owner) || c._level?.map?.id?.ToString()!="Observatory")return null;
        return skill.id?.ToString() switch
        {
            "fireWalls" when SameOriginalSkill(skill,c.fireWallsSkill)=>new(CollectorCast.Walls,c.phase,c.curFW),
            "laserBeam" when SameOriginalSkill(skill,c.laserBeamSkill)=>new(CollectorCast.Laser,c.phase,c.curLaser),
            "energyBall" when SameOriginalSkill(skill,c.energyBallSkill)=>new(CollectorCast.Energy,c.phase,c.curEB),
            _=>null
        };
    }

    private static OldSkill? CollectorSlot(Collector c,CollectorCast kind)=>kind switch
    {
        CollectorCast.Walls=>c.fireWallsSkill,
        CollectorCast.Laser=>c.laserBeamSkill,
        CollectorCast.Energy=>c.energyBallSkill,
        _=>null
    };

    private static bool HasCollectorCast(Collector c,OldSkill? skill)=>
        skill!=null && collectorSeries.TryGetValue(CollectorKey(c),out var row) &&
        row.Windup!=null && SameOriginalSkill(row.Windup,skill);

    // #29170 takes the angle to the target *at release*, which may differ
    // from the observer's interpolated position. Carry only that heading.
    private static int? CaptureCollectorCast(Collector c,CollectorCastCue cue,Action original)
    {
        if(cue.Kind!=CollectorCast.Energy){original();return cue.Encode();}
        var prior=collectorLaunch;
        var launch=collectorLaunch=new(c);
        // A missing launch is an invalid tagged release, never an untagged
        // legacy execute that could bypass the held-object checks.
        try{original();return (cue with {Heading=launch.Heading}).Encode()??-1;}
        finally{collectorLaunch=prior;}
    }

    private static void SendCollectorStage(Collector c,OldSkill skill,CollectorEdge edge)
    {
        if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} n ||
           ModEntry.Instance is not {PassageRoom:>0} mod || mod.CollectorSeriesSeat(n,c) is not {} seat ||
           CollectorCastOf(c,skill) is not {} cue || cue.Encode() is not int data)return;
        TrySendHostMobAttack(c,cue.Mark(edge,mod.PassageRoom,seat.Epoch),false,data,null,n.id);
    }

    private static bool CurrentCollectorSeries(Collector c,CollectorSeries row)=>
        !c.destroyed && c.life>0 && c.__uid==row.Uid && c.phase==row.Cue.Phase &&
        row.Id>0 && IsSameNativeEntity(c,ApiTryGetMobBySyncId(row.Id)) &&
        LiveCollector(c,out var n,out var seat) && n==row.Net && seat==row.Seat &&
        n.MobLease(seat.Owner)==row.Lease && row.Lease>0 &&
        ModEntry.Instance?.PassageRoom==row.Actor && c._level.ftime-row.Frame is >=0 and <=900;

    private static bool LaserStageReady(Collector c)
    {
        if(c._level is not {destroyed:false,viewport:{tw:{}}} l ||
           l.entitiesByClass?.get(38199) is not dc.hl.types.ArrayObj {length:>=0 and <=256} spikes ||
           c.laserBeamArea==null || c.fxLaserBeam==null ||
           c.getOldSkillInfos("laserBeam".AsHaxeString())?.props?.count is not (>=1 and <=15))return false;
        for(int i=0;i<spikes.length;i++)
            if(spikes.getDyn(i) is not dc.en.ltrap.TriggeredSpikes {destroyed:false} s ||
               !SameNativeMobLevel(s._level,l))return false;
        return true;
    }

    private static void DropCollectorSeries(Collector c,CollectorSeries row)
    {
        collectorSeries.Remove(c);
        var windup=row.Windup;
        row.Windup=null;
        if(c.destroyed || c.__uid!=row.Uid || !SameNativeMobLevel(c._level,currentLevel))return;
        if(windup!=null && SameOriginalSkill(windup,CollectorSlot(c,row.Cue.Kind)))
        {
            windup.hasDynamicCharge=row.Dynamic;
            // #29159 also retracts the room's spikes. A destroyed level
            // must never enter the native viewport or trigger callbacks.
            if(windup.chargeF>0 && (row.Cue.Kind!=CollectorCast.Laser || LaserStageReady(c)) &&
               (row.Cue.Kind!=CollectorCast.Energy || row.Ball is {destroyed:false} ball &&
                IsSameNativeEntity(ball.coll,c) && SameNativeMobLevel(ball._level,c._level)))
                windup.interrupt();
            else windup.chargeF=0;
        }
        if(row.Ball is {destroyed:false} held && IsSameNativeEntity(held.coll,c) &&
           SameNativeMobLevel(held._level,c._level))held.destroy();
        if(row.Cue.Kind==CollectorCast.Laser && c.mode is BCMode.LaserBeam && LaserStageReady(c))
            c.endLaserBeamPhase(true);
        else if(row.Cue.Kind==CollectorCast.Walls && c.mode is BCMode.FireWalls ||
                row.Cue.Kind==CollectorCast.Energy && c.mode is BCMode.EnergyBall)c.mode=new BCMode.Idle();
    }

    private static bool CollectorOrigin(Collector c,double x,double y)
    {
        if(!double.IsFinite(x) || !double.IsFinite(y) || c._level?.map is not {} map ||
           x<0 || y<0 || x>=map.wid*24.0 || y>=map.hei*24.0 ||
           Math.Abs(x-GetWorldX(c))>480 || Math.Abs(y-GetWorldY(c))>288 ||
           map.getRoomAt((int)(x/24),Math.Max(0,(int)((y-.02)/24))) is not {} room ||
           map.getRoomAt(c.cx,c.cy)?.id!=room.id)return false;
        PlaceReplicaFeet(c,x,y);
        return true;
    }

    private static bool PrepareCollectorCast(Collector c,OldSkill skill,CollectorSeries row)
    {
        // #29155, #29160 and #29180 decrement before the owner sends
        // @oldprep. #7667 and #7669 draw a random count. Do not reroll it.
        if(skill.chargeF>0 || skill.chargeMaxF<=0)return false;
        int before=row.Cue.Remaining+1;
        if(row.Cue.Kind==CollectorCast.Laser)c.curLaser=before;
        else if(row.Cue.Kind==CollectorCast.Walls){c.mode=new BCMode.FireWalls();c.curFW=before;}
        else {c.mode=new BCMode.EnergyBall();c.curEB=before;}
        row.Windup=skill;
        row.Dynamic=skill.hasDynamicCharge;
        skill.coolDownF=0;
        // Keep the native charge animation and particle callbacks. #1527
        // clamps dynamic charges at .01 until the verified release.
        skill.hasDynamicCharge=true;
        var prior=collectorStarting;
        collectorStarting=row;
        try
        {
            return skill.prepare(null) && skill.chargeF>0 && CollectorCastOf(c,skill)==row.Cue &&
                (row.Cue.Kind!=CollectorCast.Energy || row.Ball is {destroyed:false});
        }
        finally{collectorStarting=prior;}
    }

    private static void ReceiveCollectorCast(Collector source,ClientMobAttackIntent intent,long seq,double x,double y)
    {
        if(!LiveCollector(source,out var n,out var seat) || ModEntry.Instance is not {} mod ||
           mod.CollectorSeriesSeat(n,source)!=seat ||
           !CollectorCastCue.Read(intent.SkillId,intent.Data,intent.RequiresTargetInArea,intent.TargetUserId,seq,
                mod.PassageRoom,seat,n.id,source.phase,out var cue,out var edge))return;
        var c=CollectorKey(source);
        int id=ApiTryGetSyncId(c);
        if(id<=0 || !IsSameNativeEntity(c,ApiTryGetMobBySyncId(id)) ||
           CollectorSlot(c,cue.Kind) is not {} skill || CollectorCastOf(c,skill)?.Kind!=cue.Kind ||
           c.battleZone is not {height:>0} || c.cd==null)return;
        collectorSeries.TryGetValue(c,out var row);
        if(row!=null && !CurrentCollectorSeries(c,row))
        {DropCollectorSeries(c,row);row=null;}
        if(row==null)
        {
            if(edge!=CollectorEdge.BeginLaser && (edge!=CollectorEdge.Prepare || cue.Kind==CollectorCast.Laser))return;
            if(cue.Kind==CollectorCast.Laser && (!LaserStageReady(c) ||
               c.getOldSkillInfos("laserBeam".AsHaxeString()).props.count!=cue.Remaining))return;
            if(cue.Kind==CollectorCast.Walls && cue.Remaining is not (>=2 and <=4))return;
            if(cue.Kind==CollectorCast.Energy &&
               (c.getOldSkillInfos("energyBall".AsHaxeString())?.props?.count is not int count ||
                count is <1 or >14 || Math.Abs(cue.Remaining-count)>1))return;
            row=new(c,n,seat,mod.PassageRoom,cue);
            collectorSeries.Add(c,row);
        }
        else if(!row.Cue.Allows(cue,edge,row.Windup!=null,row.Seq,seq))return;
        row.Frame=c._level.ftime;
        row.Seq=seq;
        row.Cue=cue;
        try
        {
            if(edge==CollectorEdge.Interrupt){DropCollectorSeries(c,row);return;}
            if(edge==CollectorEdge.End)
            {
                collectorSeries.Remove(c);
                if(cue.Kind==CollectorCast.Laser && c.mode is BCMode.LaserBeam && LaserStageReady(c))
                    c.endLaserBeamPhase(false);
                if(cue.Kind==CollectorCast.Energy && c.mode is BCMode.EnergyBall)c.endEnergyBallPhase();
                return;
            }
            RegisterClientNetworkAttackExecuted(c);
            TryWakeMobForForcedSimulation(c);
            if(edge==CollectorEdge.BeginLaser)
            {
                // #7665 moves the camera, lifts the caster and extends
                // TriggeredSpikes before the first OldSkill exists on wire.
                c.initLaserBeamPhase();
                return;
            }
            if(intent.AttackDir is not (-1 or 1) ||
               !TryResolveClientExecuteTargetEntity(c,intent.TargetUserId,out var target) ||
               !CollectorOrigin(c,x,y))
            {DropCollectorSeries(c,row);return;}
            row.Peer=intent.TargetUserId;
            NoteClientAttackCommit(c,intent);
            c.aTarget=target;
            c.dir=intent.AttackDir;
            if(edge==CollectorEdge.Prepare)
            {
                if(!PrepareCollectorCast(c,skill,row))DropCollectorSeries(c,row);
                return;
            }
            if(!SameOriginalSkill(skill,row.Windup) || skill.chargeF<=0 ||
               cue.Kind==CollectorCast.Energy && (row.Ball is not {destroyed:false} held ||
                   !SameNativeMobLevel(held._level,c._level) || !IsSameNativeEntity(held.coll,c)))
            {DropCollectorSeries(c,row);return;}
            var previous=c.nemesisTarget;
            var prior=collectorReleasing;
            collectorReleasing=row;
            try
            {
                c.nemesisTarget=target;
                // @29181 positions and scales the *same* held ball that
                // @29182 dereferences. Never release after a missed prepare.
                if(cue.Kind==CollectorCast.Energy)skill.dynOnCharging?.Invoke(1);
                skill.chargeF=0;
                skill.hasDynamicCharge=row.Dynamic;
                WithReplicaNativeEffectTransaction(c,()=>
                    ReplayHostCommittedFinish(skill,()=>skill.execute(null)));
            }
            finally{collectorReleasing=prior;c.nemesisTarget=previous;}
            row.Windup=null;
            if(row.Ball!=null || cue.Kind==CollectorCast.Walls && cue.Remaining==0)
                DropCollectorSeries(c,row);
        }
        catch(Exception ex)
        {
            DropCollectorSeries(c,row);
            HandleClientSkillReplayException(c,skill,"Collector."+cue.Name,ex);
        }
    }

    private static void InstallCollectorSeries()
    {
        Hook_Collector.initLaserBeamPhase+=(orig,c)=>
        {
            orig(c);
            SendCollectorStage(c,c.laserBeamSkill,CollectorEdge.BeginLaser);
#if TOGETHER_QA
            ModEntry.Instance?.QaCollectorLaser(c,"lift");
#endif
        };
        Hook_Collector.endLaserBeamPhase+=(orig,c,interrupt)=>
        {
            orig(c,interrupt);
            SendCollectorStage(c,c.laserBeamSkill,interrupt?CollectorEdge.Interrupt:CollectorEdge.End);
#if TOGETHER_QA
            ModEntry.Instance?.QaCollectorLaser(c,interrupt?"abort":"land");
#endif
        };
        Hook_Collector.endEnergyBallPhase+=(orig,c)=>
        {
            orig(c);
            SendCollectorStage(c,c.energyBallSkill,CollectorEdge.End);
        };
        Hook_OldSkill.interrupt+=(orig,skill)=>
        {
            if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true}){orig(skill);return;}
            var c=skill.owner as Collector;
            bool abort=c!=null && skill.chargeF>0 &&
                CollectorCastOf(c,skill)?.Kind is CollectorCast.Walls or CollectorCast.Energy;
            orig(skill);
            if(abort)SendCollectorStage(c!,skill,CollectorEdge.Interrupt);
        };
        Hook__CollectorEnergyBall.__constructor__+=(orig,ball,c,x,y)=>
        {
            orig(ball,c,x,y);
            if(collectorStarting is {Cue.Kind:CollectorCast.Energy,Ball:null} row &&
               IsSameNativeEntity(c,ApiTryGetMobBySyncId(row.Id)))row.Ball=ball;
        };
        Hook_CollectorEnergyBall.launchTo+=(orig,ball,target)=>
        {
            orig(ball,target);
            if(collectorLaunch is {} shot && IsSameNativeEntity(shot.Boss,ball.coll))
                shot.Heading=CollectorCastCue.Direction(ball.dx,ball.dy);
            else if(collectorReleasing is {Cue.Kind:CollectorCast.Energy} row && IsSameNativeEntity(ball,row.Ball))
            {
                double speed=Math.Sqrt(ball.dx*ball.dx+ball.dy*ball.dy);
                if(!double.IsFinite(speed) || speed<=0)return;
                ball.dx=Math.Cos(row.Cue.Angle)*speed;
                ball.dy=Math.Sin(row.Cue.Angle)*speed;
                row.Ball=null;
            }
#if TOGETHER_QA
            ModEntry.Instance?.QaCollectorLaunch(ball,target);
#endif
        };
        Hook_Collector.fixedUpdate+=(orig,boss)=>
        {
            var c=CollectorKey(boss);
            if(!collectorSeries.TryGetValue(c,out var row)){orig(boss);return;}
            if(!CurrentCollectorSeries(c,row))
            {DropCollectorSeries(c,row);orig(boss);return;}
            // #7689 tracks the named player while hovering. The room's
            // game.hero stays bound to this machine's real player.
            if(row.Cue.Kind==CollectorCast.Laser && row.Peer>0 &&
               TryResolveClientExecuteTargetEntity(c,row.Peer,out var target))
            {
                var previous=c.nemesisTarget;
                c.nemesisTarget=target;
                try{orig(boss);}
                finally{c.nemesisTarget=previous;}
            }
            else orig(boss);
        };
        Hook_Collector.dispose+=(orig,c)=>
        {
            var key=CollectorKey(c);
            if(collectorSeries.TryGetValue(key,out var row))DropCollectorSeries(key,row);
            orig(c);
        };
#if TOGETHER_QA
        ModEntry.InstallCollectorSeriesProbe();
#endif
    }
}
