using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.tool.mv;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class KeeperDashTrack(TimeKeeper b,NetNode net,MvWalk move,OldSkill skill,
        HaxeProxy.Runtime.HaxeProxyBase jump,long seq,double y)
    {
        internal readonly TimeKeeper Boss=b;
        internal readonly NetNode Net=net;
        internal readonly CombatSeat? Seat=net.LocalSeat;
        internal readonly dc.pr.Level Floor=b._level;
        internal readonly OldSkill Skill=skill;
        internal readonly MvWalk Move=move;
        internal readonly HaxeProxy.Runtime.HaxeProxyBase Jump=jump;
        internal readonly long Seq=seq,At=Environment.TickCount64;
        internal readonly double Frame=GetCurrentFrame(b),Y=y;

        internal bool Live(TimeKeeper owner) =>
            Net==LobbySession.NetRef && !Net.DrivesCombat && Net.LocalSeat==Seat &&
            EarlyBossLive(owner,Net) && SameNativeMobLevel(owner._level,Floor) &&
            owner.isDashing && owner.curDashAttk==1 && IsSameNativeEntity(owner,Boss) &&
            ModEntry.SameNativeProxy(owner.dashAttk,Skill) && IsSameNativeEntity(owner,Skill.owner) &&
            ModEntry.SameNativeProxy(owner.get_mvWalk(),Move) &&
            (Move.curJump is not {} current || ModEntry.SameNativeProxy(current,Jump)) &&
            KeeperDashCue.Live(Seq,GetCurrentFrame(owner)-Frame,Environment.TickCount64-At);
    }

    private static readonly ConditionalWeakTable<TimeKeeper,KeeperDashTrack> keeperDashes=new();

    private static KeeperDashTrack? CurrentKeeperDash(TimeKeeper b)
    {
        if(b is not {destroyed:false,_level:{destroyed:false}} ||
           !keeperDashes.TryGetValue(KeeperActor(b),out var t))return null;
        if(t.Live(b))return t;
        keeperDashes.Remove(KeeperActor(b));
        return null;
    }

    // #21239 PCs 58..78 tests dy==0 after checking map collision. A
    // force-snap can have left the replica falling even after setPosCase.
    // This runs solely inside @30083 on the ordered guest release.
    private static void GroundKeeperRelease(TimeKeeper b,MvWalk move)
    {
        if(b is not {isDashing:true,curDashAttk:1,hasGravity:true,yr:1} ||
           LobbySession.NetRef is not {DrivesCombat:false} net || !EarlyBossLive(b,net) ||
           b.dashAttk is not {} skill || !IsSameNativeEntity(skill.owner,b) ||
           move.curJump!=null || b.isUnconscious() || b.hasAffect(23) ||
           !ReplicaFloor(b._level,b.cx,b.cy+1,GetWorldY(b)))return;
        b.dy=b.bdy=0;
    }

    private static void TrackKeeperDash(TimeKeeper b,MvWalk move,long seq)
    {
        if(seq<=0 || LobbySession.NetRef is not {DrivesCombat:false} net || !EarlyBossLive(b,net) ||
           b.dashAttk is not {} skill || !IsSameNativeEntity(skill.owner,b) ||
           move.curJump is not {hei:0} jump || !KeeperDashCue.SameFloor(jump.y,GetWorldY(b),b.dy))return;
        var actor=KeeperActor(b);
        keeperDashes.Remove(actor);
        keeperDashes.Add(actor,new KeeperDashTrack(b,net,move,skill,jump,seq,jump.y));
    }

    // During this particular horizontal jump, a force-snap to the same
    // verified walkable row must not move the native hitbox 18px upwards.
    private static bool KeeperDashOnFloor(TimeKeeper b,double x,double y,double dy) =>
        b.isDashing && CurrentKeeperDash(b) is {} t && !b.isUnconscious() &&
        KeeperDashCue.SameFloor(t.Y,y,dy) &&
        double.IsFinite(x) && x>=24 && x<b._level.map.wid*24.0 &&
        ReplicaFloor(b._level,(int)(x/24),(int)(y/24),y);

    // #7452 can synchronously prepare the next stroke on the host while
    // #7468 on the guest is still finishing an earlier one. Close just
    // that stroke before starting a new one, never advance a local combo.
    private static void FinishPriorKeeperDash(TimeKeeper b,long seq,string skill,double y)
    {
        if(!b.isDashing || CurrentKeeperDash(b) is not {} prev ||
           !KeeperDashCue.Next(prev.Seq,seq,skill,prev.Y,y) || b.isUnconscious() || b.hasAffect(23))return;
        if(prev.Move.curJump!=null)prev.Move.cancelJump();
        if(prev.Live(b))b.endDash(true);
    }

    private static void InstallKeeperDashes()
    {
        Hook_TimeKeeper.endDash+=(orig,b,forceEnd)=>
        {
            var dash=CurrentKeeperDash(b);
#if TOGETHER_QA
            bool watch=b.isDashing && EarlyBossLive(b,LobbySession.NetRef);
#endif
            if(dash!=null)keeperDashes.Remove(KeeperActor(b));
            orig(b,forceEnd);
#if TOGETHER_QA
            if(watch)QaEarlyBody("dashEnd",b,b,0,dash?.Seq??0,target:b.curDashAttk,
                speed:forceEnd ? 1 : 0,active:!b.isDashing);
#endif
        };
    }
}
