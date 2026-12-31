using dc.en;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Queen #29902 starts throwHero inside the victim's native grab. Its
    // charging and completion functions (#29905, #29907) read grabbedHero
    // directly. Do not create a second charge on anyone else's machine.
    private sealed record QueenLink(NetNode Net,Queen Boss,GripAttempt Grip,GhostKing? Remote,
        Hero? Local,int Level);
    private QueenLink? hand;

    private bool LiveQueen(QueenLink link,long now)
    {
        var (n,q,g,remote,hero,phase)=link;
        if(n!=_net || !n.IsAlive || q.destroyed || q.life<=0 || q.bossLevel!=phase ||
           !SameNativeProxy(q._level,me?._level) || !SameNativeProxy(MobSync.ApiTryGetMobBySyncId(g.Boss),q) ||
           ListeningGroup(n,now) is not {} group ||
           !g.Current(actorEpoch,group,n.id,n.MobLease(g.Owner ? g.Target : group.Owner),n.DrivesCombat,now))
            return false;
        return g.Owner
            ? q.grabbedHero==null && remote is {destroyed:false,life:>0} && !IsEntityDownedForCombat(remote) &&
              SameNativeProxy(remote._level,q._level) && (!n.IsHost || ConfirmedSeatMember(n,group,g.Target)) &&
              SameNativeProxy(remote,MobSync.RemoteDrainActor(g.Target))
            : !_localFakeDead && hero is {destroyed:false,life:>0} && SameNativeProxy(me,hero);
    }

    private static void SendQueenNote(QueenLink d,GripNote note)
    {
        string msg=d.Grip.Packet(note);
        if(d.Grip.Owner)d.Net.SendTogetherTo(d.Grip.Target,msg);
        else d.Net.SendTogether(msg);
#if TOGETHER_QA
        Serilog.Log.Information("[QueenHandQA] send {Note} at={At}",msg,Environment.TickCount64);
#endif
    }

    internal void QueenCommitted(Queen q,int index,int target,long seq,bool authored)
    {
        if(_net is not {IsAlive:true} n || n.DrivesCombat!=authored)return;
        if(authored && target==0 && q is {destroyed:false,life:>0,grabbedHero:null})
            q.spr?.get_anim()?.play("grabMiss".AsHaxeString(),null,null);
        if(authored==(target==n.id) || target<=0)return;
        long now=Environment.TickCount64;
        bool caught=!authored && SameNativeProxy(q.grabbedHero,me) &&
            q.throwHeroSkill?.isCharging()==true && me is {destroyed:false,life:>0} && !_localFakeDead;
        if(hand!=null)DropQueenHand(true);
        if(ListeningGroup(n,now) is not {} group)
        {
            if(!authored)ReleaseQueen(q,me);
            return;
        }
        var g=new GripAttempt(actorEpoch,group,index,target,seq,
            n.MobLease(authored ? target : group.Owner),authored,now,queen:true);
        var d=new QueenLink(n,q,g,authored?MobSync.RemoteDrainActor(target):null,authored?null:me,q.bossLevel);
        if(!authored && !caught)
        {
            ReleaseQueen(q,me);
            if(g.Current(actorEpoch,group,n.id,n.MobLease(group.Owner),false,now))
                SendQueenNote(d,GripNote.Missed);
            return;
        }
        hand=d;
        if(!LiveQueen(d,now)){DropQueenHand(true);return;}
#if TOGETHER_QA
        Logger.Information("[QueenHandQA] arm owner={Owner} turn={Turn} target={Peer} at={At}",authored,seq,target,now);
#endif
        if(!authored)SendQueenNote(d,GripNote.Caught);
    }

    internal bool QueenWaiting(Queen q) => hand is {Remote:not null} d &&
        SameNativeProxy(d.Boss,q) && LiveQueen(d,Environment.TickCount64);

    private void ReceiveQueenHand(NetNode n,int sender,string[] fields)
    {
        long now=Environment.TickCount64;
        if(hand is not {} d || d.Net!=n || !LiveQueen(d,now) ||
           !d.Grip.Receive(sender,fields,now,out var note))return;
#if TOGETHER_QA
        Logger.Information("[QueenHandQA] receive {Note} sender={Peer} at={At}",d.Grip.Packet(note),sender,now);
#endif
        if(!d.Grip.Owner){DropQueenHand(false);return;}
        if(note!=GripNote.Caught)hand=null;
        // Only mirror the pose. The original local events decide hit, stun,
        // damage, throw velocity and the actual instant controls are returned.
        var q=d.Boss;
        var anim=q.spr?.get_anim();
        if(anim==null)return;
        if(note==GripNote.Missed){anim.play("grabMiss".AsHaxeString(),null,null);return;}
        var skill=q.getOldSkillInfos("throwHero".AsHaxeString());
        if(note==GripNote.Caught)
        {
            q.stopHandSmoke();
            anim.play(skill.chargeAnim,null,null)?.stopOnLastFrame(Ref<bool>.Null);
        }
        if(note==GripNote.Thrown)anim.play(skill.execAnim,null,null);
    }

    private static void ReleaseQueen(Queen q,Hero? hero)
    {
        if(q.destroyed || hero is not {destroyed:false} || !SameNativeProxy(q.grabbedHero,hero) ||
           !SameNativeProxy(hero,me) || !SameNativeProxy(hero._level,q._level) ||
           hero._level is not {destroyed:false})return;
        if(q.throwHeroSkill?.isCharging()==true)q.throwHeroSkill.interrupt();
        if(SameNativeProxy(q.grabbedHero,hero))q.releaseGrabbedHero();
    }

    private void DropQueenHand(bool tell)
    {
        if(hand is not {} d)return;
        hand=null;
        if(tell && d.Net==_net && d.Net.IsAlive)
            SendQueenNote(d,d.Grip.Owner ? GripNote.Cancel : GripNote.Dropped);
        if(!d.Grip.Owner)ReleaseQueen(d.Boss,d.Local);
    }

    // #8712 covers interrupts and early releases. #29907 sets the hand to
    // null directly on a normal throw. Both apply affect 8 to the victim.
    internal void QueenInterrupted(Queen q,bool simulator)
    {
        if(hand is not {} d || d.Grip.Owner!=simulator || !SameNativeProxy(q,d.Boss))return;
        hand=null;
        if(d.Net==_net && d.Net.IsAlive)
            SendQueenNote(d,simulator ? GripNote.Cancel : GripNote.Dropped);
    }

    private void TickQueenHand(long now)
    {
        if(hand is not {} d)return;
        if(!LiveQueen(d,now)){DropQueenHand(true);return;}
        if(d.Grip.Owner)return;
        if(d.Boss.grabbedHero==null)
        {
            hand=null;
            SendQueenNote(d,d.Local!.hasAffect(8) ? GripNote.Thrown : GripNote.Dropped);
            return;
        }
        if(!SameNativeProxy(d.Boss.grabbedHero,d.Local) || d.Boss.throwHeroSkill?.isCharging()!=true)
            DropQueenHand(true);
    }
}
