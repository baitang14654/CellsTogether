using System.Runtime.CompilerServices;
using dc.en.mob;
using dc.tool.skill.mobSkill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #7079 and #7253 can stop updating the replica's jump when that
    // participant is already a screen ahead. #7141 does more than move
    // the sprite: it retires two timers, restores gravity, applies the
    // local bump and runs the original finish callback.
    private const string ServantLanded="@tw:land",ServantJumpCut="@tw:leapCut";
    private sealed class ServantLeap(AmazonBase actor,TeleJump jump,NetNode n,CombatSeat seat,
        int open,int key,int id)
    {
        internal readonly int Uid=actor.__uid,Open=open,Key=key,Id=id;
        internal readonly TeleJump Native=jump;
        private readonly long birth=Environment.TickCount64,lease=n.MobLease(seat.Owner);
        internal bool Ended,Confirmed;
        internal long WaitUntil;
        internal int Warp;
        internal bool Matches(AmazonBase s,NetNode net)=>n==net && net.IsAlive && seat==ModEntry.Instance?.ServantSeat(n,s) &&
            n.MobLease(seat.Owner)==lease && lease>0 && Environment.TickCount64-birth is >=0 and <=5000 &&
            s is {destroyed:false,life:>0,initDone:true,manager:{destroyed:false},cd:{},spr:{destroyed:false}} &&
            s.__uid==Uid && SameOriginalSkill(s.teleJump,Native) && SameNativeMobLevel(s._level,currentLevel) &&
            SameNativeMobLevel(s._level,ModEntry.me?._level) && IsSameNativeEntity(s,ApiTryGetMobBySyncId(Id));
    }

    private static readonly ConditionalWeakTable<AmazonBase,ServantLeap> servantLeaps=new();
    private static AmazonBase? LeapActor(AmazonBase s)=>
        ApiTryGetMobBySyncId(ApiTryGetSyncId(s)) is AmazonBase key && IsSameNativeEntity(s,key)?key:null;

    private static void TrackServantLeap(AmazonBase s,int key,long seq,bool warp)
    {
        if(seq is <=0 or >int.MaxValue || s.teleJump is not {jumpData:{jumpTo:{}}} jump ||
           s._level?.map is not {} map || !LighthouseCue.ReadTarget(key&~(3<<28),map.wid,map.hei,out _,out _,out _) ||
           LobbySession.NetRef is not {} n || ModEntry.Instance?.ServantSeat(n,s) is not {} seat ||
           LeapActor(s) is not {} owner)return;
        if(warp)
        {
            if(servantLeaps.TryGetValue(owner,out var active) && !active.Ended && active.Matches(s,n) &&
               seq>active.Open)active.Warp=key;
            return;
        }
        if(!s.hasGravity && jump.jumpData.jumpRatio<1)
            servantLeaps.AddOrUpdate(owner,new(s,jump,n,seat,(int)seq,key,ApiTryGetSyncId(s)));
    }

    // Survival #7079 pc78..99 can retire the jump before #7142 reaches
    // #7141. A local timer may have run a few frames faster. Settle the
    // same launch only, without an extra bump or a synthetic landing.
    private static void ObserveServantJumpCut(AmazonSurvival s,NetNode n,ServantLeap hop)
    {
        if(hop.Ended || hop.Warp!=0 || !hop.Matches(s,n) || !s.needResetFromPos ||
           HasMobCooldownKey(s,73400320) || HasMobCooldownKey(s,511705088) ||
           hop.Native.jumpData is not {jumpRatio:>=0 and <1} || !MayPublishAttack(n,s) ||
           !TryGetCurrentLevelIdentityToken(out int identity))return;
        hop.Ended=true;
        double x=GetWorldX(s),y=GetWorldY(s);
        PublishHostMobAttack(n,s,ServantJumpCut,false,hop.Open,hop.Id,identity,n.id,x,y,NormalizeDir(s.dir));
#if TOGETHER_QA
        TowerRecord(s,"jumpCut","teleportJump",hop.Open,new {hop.Key,x,y,clock=HasMobCooldownKey(s,73400320)});
#endif
    }

    private static void RestoreServantJumpCut(AmazonSurvival s,int? open,long seq,int peer,bool area,double x,double y)
    {
        if(area || peer!=1 || open is not >0 || seq<=open || seq-open>80 ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false} n ||
           LeapActor(s) is not {} owner || !servantLeaps.TryGetValue(owner,out var hop) ||
           hop.Open!=open || hop.Ended || hop.Warp!=0 || !hop.Matches(s,n) ||
           s._level?.map is not {} map || s.playingPotionAnim || s.playingDeathAnim ||
           !double.IsFinite(x) || !double.IsFinite(y) || x<0 || y<0 || x>=map.wid*24.0 || y>map.hei*24.0 ||
           HasResidentBranchPresentation(s) || ModEntry.IsRecoveryBarrierBlocking(n))return;
        hop.Ended=true;
        RemoveMobCooldownKey(s,73400320);
        s.needResetFromPos=true;
        s.setPosPixel(x,y);
#if TOGETHER_QA
        TowerRecord(s,"jumpCut","teleportJump",hop.Open,new {hop.Key,x,y,clock=HasMobCooldownKey(s,73400320)});
#endif
    }

    private static void InstallServantLanding()
    {
        Hook_AmazonSurvival.postUpdate+=(orig,s)=>
        {
            if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} n || s.destroyed ||
               s.cd==null || !HasMobCooldownKey(s,73400320) || LeapActor(s) is not {} actor ||
               !servantLeaps.TryGetValue(actor,out var pending) || pending.Ended)
            {orig(s);return;}
            orig(s);
            if(!s.destroyed && s.life>0 && servantLeaps.TryGetValue(actor,out var still) &&
               ReferenceEquals(pending,still))ObserveServantJumpCut(s,n,pending);
        };
        // Scripted chase jumps reuse a TeleJump without sending oldcc.
        // A previous committed leap must never claim the scripted landing.
        Hook_TeleJump.defaultOnExecute+=(orig,j,ratio)=>
        {
            if(j.owner is AmazonBase s && LeapActor(s) is {} actor &&
               servantLeaps.TryGetValue(actor,out var old) && SameOriginalSkill(old.Native,j))
                servantLeaps.Remove(actor);
            orig(j,ratio);
        };
        Hook_TeleJump.onJumpEnd+=(orig,j)=>
        {
            if(j.owner is not AmazonBase s || LobbySession.NetRef is not {IsAlive:true} n ||
               LeapActor(s) is not {} owner || !servantLeaps.TryGetValue(owner,out var hop) ||
               !hop.Matches(s,n) || !SameOriginalSkill(j,hop.Native) || j.jumpData?.jumpTo is not {} dest)
            {orig(j);return;}
            if(hop.Ended){orig(j);return;}
            if(!n.DrivesCombat && !hop.Confirmed && s is AmazonSurvival && hop.Warp==0)
            {
                // Wait briefly for the matching land/cut. A stale connection
                // cannot hold the actor forever. New executions revoke this hop.
                long now=Environment.TickCount64;
                if(hop.WaitUntil==0)hop.WaitUntil=now+420;
                if(now<hop.WaitUntil){j.jumpData.jumpRatio=.99999;return;}
            }
            hop.Ended=true;
            double x=dest.x,y=dest.y;
            orig(j);
            if(n.DrivesCombat && !s.destroyed && s.hasGravity && MayPublishAttack(n,s) &&
               TryGetCurrentLevelIdentityToken(out int identity) &&
               LighthouseCue.JumpLanding(hop.Key,hop.Warp,x,y))
                PublishHostMobAttack(n,s,ServantLanded,false,hop.Open,hop.Id,identity,n.id,x,y,NormalizeDir(s.dir));
#if TOGETHER_QA
            TowerRecord(s,"leapDone","teleportJump",hop.Open,new {x,y,s.hasGravity,hop.Warp});
#endif
        };
    }

    private static void RestoreServantLanding(AmazonBase s,int? open,long seq,int peer,bool area,double x,double y)
    {
        if(area || peer!=1 || open is not >0 || seq<=open || seq-open>80 ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false} n ||
           LeapActor(s) is not {} owner || !servantLeaps.TryGetValue(owner,out var hop) ||
           hop.Open!=open || !hop.Matches(s,n) || !LighthouseCue.JumpLanding(hop.Key,hop.Warp,x,y) ||
           hop.Native.jumpData is not {jumpTo:{} dest} data || System.Math.Abs(dest.x-x)>.01 ||
           System.Math.Abs(dest.y-y)>.01)return;
#if TOGETHER_QA
        TowerRecord(s,"leapArrival","teleportJump",hop.Open,new {seq,x,y,hop.Ended,s.hasGravity,
            ratio=data.jumpRatio,culled=IsMobCulledLocally(s)});
#endif
        // #27162 can restore gravity and clear both timers while the
        // overwritten jump is still pending. #7141 itself checks both for
        // null. Require the exact warp endpoints and the host receipt above.
        if(hop.Ended || s.playingDeathAnim || s.playingPotionAnim ||
           s._level is not {destroyed:false,game:{hero:{destroyed:false}},fx:{}} ||
           HasResidentBranchPresentation(s) || ModEntry.IsRecoveryBarrierBlocking(n) ||
           hop.Warp==0 && hop.WaitUntil==0 && (s.hasGravity ||
               !HasMobCooldownKey(s,73400320) && !HasMobCooldownKey(s,511705088)) ||
           hop.Native.onJumpEnd is not {} end || data.jumpRatio is <0 or >=1)return;
        hop.Confirmed=true;
        data.jumpRatio=1;
        WithClientNetworkAttackReplayContext(s,()=>end.Invoke());
    }
}
