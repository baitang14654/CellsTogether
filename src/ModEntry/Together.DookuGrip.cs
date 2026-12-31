using dc;
using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using HParticle = dc.libs.heaps.HParticle;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Tween = dc.libs.misc.Tween;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Only one first-form Dracula exists in this arena. Keep the gameplay
    // link on the main thread. A probe is never retained between updates.
    private sealed record DrainLink(NetNode Net,Dooku Boss,GripAttempt Grip,GhostKing? Remote,Hero? Local)
    {
        internal (OldMobSkill Skill,Action Play)? Pending;
        internal DrainSwirl? Swirl;
    }
    private DrainLink? drain;

    // #29304 creates a 1000-frame loop. Both #29307 and #29309 interrupt
    // without a local Hero, bypassing the normal 300 ms outro and #29312.
    // A spectator has no DrainLink and must never acquire a victim to fix FX.
    private sealed record DrainSwirl(Dooku Boss,HParticle Particle,Tween Alpha,double Stamp)
    {
        internal bool Live => !Particle.killed && Particle.data7==Stamp &&
            Particle.animId?.ToString()=="fxAtkSoulDrain";

        private void Detach()
        {
            // #29306 writes through the boss's *current* field. Stop only
            // this cast's tween, even if a second prepare replaced the slot.
            Alpha.endWithoutCallbacks();
            if(SameNativeProxy(Boss.grabFxAlpha,Alpha))
            {
                Boss.grabFxAlpha=null;
                if(SameNativeProxy(Boss.grabAtkFx,Particle))Boss.grabAtkFx=null;
            }
        }

        internal void GuardPoolReuse()
        {
            // #2230 pc96..102 also fires onKill on early pool eviction.
            // Stop the spectator's fade-in before that very same frame's
            // reset can assign its slot to another effect.
            if(Particle.onKill==null)
                Particle.onKill=new HlAction(()=>{if(Particle.data7==Stamp)Detach();});
        }

        internal void End(bool fade=false)
        {
            Detach();
            if(!Live || SameNativeProxy(Boss.grabAtkFx,Particle))return; // native outro owns it
            if(!fade || Particle.a<=0){Particle.kill();return;}
            // #2259 + updatePart pc593..661 fade and recycle this particle
            // on the game clock. No delayed closure can touch a reused slot.
            Particle.setFadeS(Particle.a,0,.30);
            Particle.rLifeF=0;
        }
    }
    private long drainSwirlSerial;
    private DrainSwirl? ClaimDrainSwirl(Dooku b)
    {
        // #2248 resets all eight scratch values to NaN on every pool reuse.
        // #3821 and #29304 leave data7 unused for this specific animation.
        if(b.grabFxAlpha is not {from:0,to:1,done:false} alpha ||
           b.grabAtkFx is not {killed:false,animLoop:true,maxLifeF:1000} p ||
           p.animId?.ToString()!="fxAtkSoulDrain" || !double.IsNaN(p.data7) ||
           !SameNativeProxy(p.batch,b.sbDookuFx))return null;
        double stamp=-(++drainSwirlSerial);
        p.data7=stamp;
        return new(b,p,alpha,stamp);
    }

    // A replica whose charge was interrupted can re-prepare inside the
    // finish replay. This fresh, still transparent loop has no future tick
    // of its own. Keep the original visible swirl for its normal fade.
    internal void DiscardDrainReprepare(Dooku b,Tween? before)
    {
        if(b.grabbedHero==null && !SameNativeProxy(before,b.grabFxAlpha))
            ClaimDrainSwirl(b)?.End();
    }

    private sealed record DrainView(NetNode Net,long Run,CombatSeat Seat,long Lease,int Mob,int Target,
        long Prepare,long Until,DrainSwirl Swirl);
    private DrainView? drainView;

    private void CloseDrainView(bool fade=false)
    {
        var view=drainView;
        drainView=null;
        view?.Swirl.End(fade);
    }

    internal void LeaveDrainPosition(Dooku boss)
    {
        if(drainView is {} view && SameNativeProxy(view.Swirl.Boss,boss))CloseDrainView();
    }

    private void ObserveDrain(NetNode n,Dooku b,int index,int target,long seq,long now)
    {
        CloseDrainView();
        if(b.grabbedHero!=null || ClaimDrainSwirl(b) is not {} swirl)return;
        if(index<=0 || seq<=0 || target==n.id || ListeningGroup(n,now) is not {} seat ||
           !seat.Contains(target) || seat.World.Map!="DookuArena" || seat.Owner==n.id)
        {swirl.End();return;}
        swirl.GuardPoolReuse();
        drainView=new(n,actorEpoch,seat,n.MobLease(seat.Owner),index,target,seq,now+7000,swirl);
    }

    private void TickDrainView(long now)
    {
        if(drainView is not {} view)return;
        var n=view.Net;
        var b=view.Swirl.Boss;
        if(n!=_net || !n.IsAlive || n.DrivesCombat || view.Run!=actorEpoch || now>=view.Until ||
           view.Lease<=0 || view.Lease!=n.MobLease(view.Seat.Owner) || ListeningGroup(n,now)!=view.Seat ||
           b.destroyed || b.life<=0 || !b.started || !SameNativeProxy(b._level,me?._level) ||
           b._level?.game?.curCine is {destroyed:false} || !SameNativeProxy(MobSync.ApiTryGetMobBySyncId(view.Mob),b) ||
           !view.Swirl.Live || !SameNativeProxy(b.grabAtkFx,view.Swirl.Particle) ||
           b.getChargingOldSkill() is {} next && next.id?.ToString()!="soulEater")
            CloseDrainView();
    }

    private bool LiveDrain(DrainLink link,long now)
    {
        var (n,b,g,remote,hero)=link;
        if(n!=_net || b.destroyed || b.life<=0 || !SameNativeProxy(b._level,me?._level) ||
           !SameNativeProxy(MobSync.ApiTryGetMobBySyncId(g.Boss),b) ||
           ListeningGroup(n,now) is not {} group ||
           !g.Current(actorEpoch,group,n.id,n.MobLease(g.Owner ? g.Target : group.Owner),n.DrivesCombat,now))
            return false;
        return g.Owner
            ? remote is {destroyed:false,life:>0} && !IsEntityDownedForCombat(remote) &&
              SameNativeProxy(remote._level,b._level) && (!n.IsHost || ConfirmedSeatMember(n,group,g.Target)) &&
              SameNativeProxy(remote,MobSync.RemoteDrainActor(g.Target))
            : !_localFakeDead && hero is {destroyed:false,life:>0} && SameNativeProxy(me,hero) &&
              SameNativeProxy(b.grabbedHero,hero);
    }

    private static void SendGripNote(DrainLink link,GripNote note)
    {
        string msg=link.Grip.Packet(note);
#if TOGETHER_QA
        if(note==GripNote.Caught && Instance?.QaDelayGrip(msg)==true)return;
#endif
        if(link.Grip.Owner)link.Net.SendTogetherTo(link.Grip.Target,msg);
        else link.Net.SendTogether(msg);
#if TOGETHER_QA
        Serilog.Log.Information("[GripLinkQA] send {Note} at={At}",msg,Environment.TickCount64);
#endif
    }

    internal void DookuCommitted(Dooku b,int index,int target,long seq,string skill,bool authored)
    {
        if(_net is not {IsAlive:true} n || n.DrivesCombat!=authored)return;
        long now=Environment.TickCount64;
        if(skill=="@oldcc:grab")
        {
            CloseDrainView();
            // #29302 returned immediately for a GhostKing on the simulator.
            // Keep the real simulator Hero on its own normal native path.
            if(target==0 && authored)FinishEmptyGrab(b);
            if(authored==(target==n.id) || target<=0)return;
            if(drain!=null)DropDrain(true);
            bool caught=!authored && SameNativeProxy(b.grabbedHero,me) &&
                b.forcedNextAttack is DookuAction.SoulEater && me is {destroyed:false,life:>0} &&
                me.hasAffect(80) && !_localFakeDead;
            if(ListeningGroup(n,now) is not {} group)
            {
                if(authored)FinishEmptyGrab(b);
                else if(caught)ReleaseReplicaGrip(b,me);
                return;
            }
            var g=new GripAttempt(actorEpoch,group,index,target,seq,
                n.MobLease(authored ? target : group.Owner),authored,now);
            var link=new DrainLink(n,b,g,authored ? MobSync.RemoteDrainActor(target) : null,authored?null:me);
            if(!authored && !caught)
            {
                if(SameNativeProxy(b.grabbedHero,me))ReleaseReplicaGrip(b,me);
                if(g.Current(actorEpoch,group,n.id,n.MobLease(group.Owner),false,now))
                    SendGripNote(link,GripNote.Missed);
                return;
            }
            drain=link;
            if(!LiveDrain(link,now)){DropDrain(true);return;}
#if TOGETHER_QA
            Logger.Information("[GripLinkQA] arm owner={Owner} turn={Turn} target={Peer} at={At}",authored,seq,target,now);
#endif
            if(!authored)SendGripNote(link,GripNote.Caught);
            return;
        }
        if(!authored && skill=="@oldcc:soulEater" && drainView is {} view &&
           SameNativeProxy(view.Swirl.Boss,b) && seq>view.Prepare)
            CloseDrainView(view.Mob==index && view.Target==target);
        if(drain is not {} d || !SameNativeProxy(d.Boss,b))
        {
            if(!authored && skill=="@oldprep:soulEater")ObserveDrain(n,b,index,target,seq,now);
            return;
        }
        if(skill=="@oldprep:soulEater")
        {
            d.Swirl?.End();
            d.Swirl=ClaimDrainSwirl(b);
            if(!LiveDrain(d,now) || !d.Grip.Drain(target,seq,now))DropDrain(true);
        }
        else if(skill=="@oldcc:soulEater")
        {
            // Leave the real #29309 release tween and hit ledger untouched.
            if(d.Swirl is {} swirl && SameNativeProxy(swirl.Alpha,b.grabFxAlpha))swirl.End(true);
            if(!authored && SameNativeProxy(b.grabbedHero,d.Local))ReleaseReplicaGrip(b,d.Local);
            drain=null;
        }
    }

    private void ReceiveDooku(NetNode n,int sender,string[] fields)
    {
        long now=Environment.TickCount64;
#if TOGETHER_QA
        if(qaGripCancel && n.IsHost && drain==null && fields[0]=="gripContact")
        {
            qaGripDiscardAt=now;
            GripLog($"discard packet={string.Join('|',fields)} sender={sender} at={now}");
        }
#endif
        if(drain is not {} d || d.Net!=n || !LiveDrain(d,now) ||
           !d.Grip.Receive(sender,fields,now,out var note))return;
#if TOGETHER_QA
        Logger.Information("[GripLinkQA] receive {Note} sender={Peer} at={At}",d.Grip.Packet(note),sender,now);
#endif
        if(note!=GripNote.Caught){DropDrain(false);return;}
        var b=d.Boss;
        if(b.curAction is not DookuAction.Grab || b.grabbedHero!=null ||
           !MobSync.TryGetSafeSpatialHeroProbe(d.Remote,b._level,out var body) ||
           System.Math.Abs((double)body.cx-b.cx)>9 || System.Math.Abs((double)body.cy-b.cy)>9)
        {
            DropDrain(true);
            return;
        }
        // v35 #29302 pc136..152,254..270. The native target already ran
        // the actual area, hit result, controls and pose. Rejoin the boss
        // state machine at its original forced transition, with its own
        // lockAiAfter, level and multiplier. Never synthesize an HP tick.
        b.spr.get_anim().play("atkSoulDrainGrab".AsHaxeString(),null,null)
            .play("atkSoulDrainGrabLoop".AsHaxeString(),99999,true);
        b.setDepth(Const.Class.DP_ROOM_MAIN);
        b.aTarget=d.Remote;
        b.nemesisTarget=d.Remote;
        b.forcedNextAttack=NativeBossActions.Dracula(b,10) ?? new DookuAction.SoulEater();
        double wait=b.getOldSkillInfos("grab".AsHaxeString()).lockAiAfter;
        b.resetAndWait(Ref<double>.From(ref wait),Ref<bool>.Null);
    }

    private static void FinishEmptyGrab(Dooku b)
    {
        if(b.destroyed || b.life<=0 || b.curAction is not DookuAction.Grab || b.grabbedHero!=null)return;
        b.spr.get_anim().play("atkSoulDrainMissed".AsHaxeString(),null,null)
            .play("idle".AsHaxeString(),99999,true);
        double wait=b.getOldSkillInfos("grab".AsHaxeString()).lockAiAfter*(b.bossLevel>=3?b.speedMultiplier:1.0);
        b.resetAndWait(Ref<double>.From(ref wait),Ref<bool>.Null);
    }

    private static void ReleaseReplicaGrip(Dooku b,Hero? hero)
    {
        if(hero is not {destroyed:false} || b.destroyed || !SameNativeProxy(b.grabbedHero,hero))return;
        if(b.forcedNextAttack is DookuAction.SoulEater)b.forcedNextAttack=null;
        if(b.getChargingOldSkill() is {} skill && skill.id?.ToString()=="soulEater")skill.interrupt();
        // #29313 already cleaned up if the native charge existed. A cancelled
        // grab can also precede prepare. Clear the exact stale hand binding
        // even after the native control timer itself has expired (#10980).
        if(!SameNativeProxy(b.grabbedHero,hero))return;
        b.grabbedHero=null;
        if(!SameNativeProxy(hero,me) || !SameNativeProxy(hero._level,b._level) ||
           hero._level is not {destroyed:false} level || hero.life<=0 || IsEntityDownedForCombat(hero))return;
        if(hero.hasAffect(80) && level.game.curCine is not {destroyed:false})hero.unlockControls();
        hero.spr?.get_anim()?.stopWithStateAnims();
        hero.removeAllAffects(80);
        hero.setDepth(Const.Class.DP_ROOM_MAIN_HERO);
    }

    private void DropDrain(bool tell)
    {
        CloseDrainView();
        if(drain is not {} d)return;
        drain=null;
        d.Swirl?.End();
        var b=d.Boss;
#if TOGETHER_QA
        Logger.Information("[GripLinkQA] release owner={Owner} phase={Phase} turn={Turn} send={Tell} at={At}",
            d.Grip.Owner,d.Grip.Phase,d.Grip.Turn,tell,Environment.TickCount64);
#endif
        if(tell && d.Net==_net && d.Net.IsAlive)
            SendGripNote(d,d.Grip.Owner ? GripNote.Cancel : GripNote.Dropped);
        if(b.destroyed || b._level is not {destroyed:false} level ||
           !SameNativeProxy(level,me?._level))return;
        if(!d.Grip.Owner){ReleaseReplicaGrip(b,d.Local);return;}
        if(b.grabbedHero!=null || b.life<=0)return;
        if(b.forcedNextAttack is DookuAction.SoulEater)b.forcedNextAttack=null;
        if(b.getChargingOldSkill() is {} skill && skill.id?.ToString()=="soulEater")skill.interrupt();
        else FinishEmptyGrab(b);
    }

    internal bool LocalDrainPose(Dooku boss) =>
        drain is {Local:not null} d && SameNativeProxy(boss,d.Boss) && !d.Grip.Owner &&
        LiveDrain(d,Environment.TickCount64);

    internal GhostKing? DrainTarget(Dooku boss) =>
        drain is {Remote:{} remote} d && d.Grip.Phase is GripPhase.Held or GripPhase.Draining &&
        SameNativeProxy(boss,d.Boss) && LiveDrain(d,Environment.TickCount64) ? remote : null;

    internal bool DeferReplicaDrain(Dooku b,int peer,long seq,Action finish)
    {
        if(drain is not {} d || d.Grip.Owner || !SameNativeProxy(b,d.Boss))return false;
        long now=Environment.TickCount64;
        if(!LiveDrain(d,now)){DropDrain(true);return true;}
        if(!d.Grip.AcceptFinish(peer,seq,now))return true;
        if(b.getChargingOldSkill() is not OldMobSkill skill || skill.id?.ToString()!="soulEater")
        {DropDrain(true);return true;}
        d.Pending=(skill,finish);
#if TOGETHER_QA
        Logger.Information("[DrainWaitQA] received seq={Seq} left={Frames} at={At}",seq,skill.chargeF,now);
#endif
        RunDrainFinish(d,now);
        return true;
    }

    private void RunDrainFinish(DrainLink d,long now)
    {
        if(d.Pending is not {} pending)return;
        var live=d.Boss.getChargingOldSkill();
        switch(d.Grip.Completion(SameNativeProxy(live,pending.Skill),live?.chargeF??0,now))
        {
            case GripFinish.Waiting:return;
            case GripFinish.Cancel:DropDrain(true);return;
            default:
                d.Pending=null;
#if TOGETHER_QA
                Logger.Information("[DrainWaitQA] playing at={At}",now);
#endif
                pending.Play();
                return;
        }
    }

    private void TickDrain(long now)
    {
        TickDrainView(now);
        if(drain is not {} d)return;
        if(!LiveDrain(d,now)){DropDrain(true);return;}
        if(d.Pending!=null){RunDrainFinish(d,now);return;}
        if(d.Grip.Owner && d.Grip.Phase==GripPhase.Waiting && d.Boss.curAction is not DookuAction.Grab)
            DropDrain(true);
    }
}
