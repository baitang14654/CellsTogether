using System.Runtime.CompilerServices;
using dc.en.mob;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #7019 opens the doors while playingPotionAnim can still be true.
    // Both #27162 and #27271 may already be leaving for the next chase.
    private static bool AfterServantDose(AmazonBase s,string skill) =>
        skill=="teleport" && s is (AmazonSurvival or AmazonTactic) &&
        !s.hasFight && !s.inThirdBossFight && s.manager is {destroyed:false,openedDoors:true} &&
        s.currentBossRoom?.rType?.ToString()=="Boss" && s._level?.game?.isBossRush()==false;

    // The final-room catwalk can be out of view. Place only the committed
    // cell while hidden. Never wake an actor or run skills while culled.
    private sealed record HiddenWarp(NetNode Net,CombatSeat Seat,long Lease,int Id,int Uid,
        ClientMobAttackIntent Packet,long Seq,double X,double Y,int Face,long Until);
    private static readonly ConditionalWeakTable<AmazonBase,HiddenWarp> hiddenWarps=new();

    private static long lastHiddenWarpDeadline;

    private static bool LiveServantScene(AmazonBase s,NetNode n,CombatSeat seat,int id) =>
        n==LobbySession.NetRef && n is {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} &&
        n.LocalSeat==seat && seat is {Epoch:>0,Owner:>=1 and <=PartyLimits.MaxPlayers,Count:>=2} && seat.Owner!=n.id &&
        seat.Contains(n.id) && seat.Contains(seat.Owner) && n.MobLease(seat.Owner)>0 &&
        LobbySession._inActualRun && !ModEntry.IsRecoveryBarrierBlocking(n) &&
        s is {destroyed:false,life:>0,initDone:true,playingDeathAnim:false,playingPotionAnim:false,
            manager:{destroyed:false},spr:{destroyed:false},cd:{},
            _level:{destroyed:false,map:{},game:{}} level} && !HasResidentBranchPresentation(s) &&
        SameNativeMobLevel(level,currentLevel) && seat.World.Map=="Lighthouse" &&
        seat.World.SameGrid(ModEntry.CurrentNativeWorld(level)) && id>0 && ApiTryGetSyncId(s)==id &&
        IsSameNativeEntity(s,ApiTryGetMobBySyncId(id)) && SameNativeMobLevel(level,ModEntry.me?._level);

    private static bool CanRestoreWarp(AmazonBase s,NetNode n,CombatSeat seat,int id) =>
        LiveServantScene(s,n,seat,id) && s.inThirdBossFight;

    // The catwalk exceeds the viewport even in room 2. The same can
    // happen between landings in a chase. Only wake a committed, live
    // member of this floor's roster in the hero's current encounter.
    private static void WakeServantInScene(AmazonBase s,ClientMobAttackIntent packet,long seq)
    {
        if(seq<=0 || packet.RequiresTargetInArea || packet.AttackDir is not (-1 or 1) ||
           !IsServantCommit(s,RootAttackSkill(packet.SkillId)) ||
           !packet.SkillId.StartsWith("@old",StringComparison.Ordinal) ||
           LobbySession.NetRef is not {LocalSeat:{} seat} n || !seat.Contains(packet.TargetUserId) ||
           !LiveServantScene(s,n,seat,ApiTryGetSyncId(s)) || !s.didIntroduce ||
           s.manager is not {} manager || !IsSameNativeEntity(s,s switch
           {
               AmazonSurvival => manager.amazonSurvival, AmazonTactic => manager.amazonTactic,
               AmazonBrutal => manager.amazonBrutal, _ => null
           }) || s.move==null || s.spr?._animManager==null || s._level?.fx==null ||
           ModEntry.me is not {destroyed:false,life:>0} h)return;
        var map=s._level.map;
        if(map.getRoomAt(h.cx,h.cy) is not {} local)return;
        var here=map.getRoomAt(s.cx,s.cy);
        var above=s.cy>0?map.getRoomAt(s.cx,s.cy-1):null;
        bool arena=s.currentBossRoom is {} room && local.id==room.id &&
                   (here?.id==room.id || above?.id==room.id);
        if(!arena && (s._level.game.isBossRush() || !manager.chaseStarted || manager.noChase ||
           s.fledChase || s.hidden || s.inFirstBossFight || s.inSecondBossFight || s.inThirdBossFight ||
           here==null && above==null || Math.Abs(s.cy-h.cy)>46 || Math.Abs(s.cx-h.cx)>48))return;
        PromoteMobToSyncVisibleState(s);
#if TOGETHER_QA
        TowerRecord(s,"arenaWake",packet.SkillId,seq,new {room=local.id,arena,s.cx,s.cy,awake=!IsMobCulledLocally(s)});
#endif
    }

    private static void HoldHiddenWarp(AmazonBase s,ClientMobAttackIntent packet,long seq,double x,double y,int face)
    {
        if(seq<=0 || packet.RequiresTargetInArea || packet.AttackDir is not (-1 or 1) ||
           packet.SkillId!=(s is AmazonBrutal?"@oldexec:teleport":"@oldcc:teleport") ||
           LobbySession.NetRef is not {LocalSeat:{} seat} n || !seat.Contains(packet.TargetUserId))return;
        int id=ApiTryGetSyncId(s);
        if(!CanRestoreWarp(s,n,seat,id) || s._level.map is not {} map ||
           !LighthouseCue.WarpArrival(packet.Data,map.wid,map.hei,x,y,out int cx,out int cy,out double xr) ||
           s.currentBossRoom is not {} room || map.getRoomAt(cx,cy)?.id!=room.id)return;
        s.setPosCase(cx,cy,xr,1.0);
        lastHiddenWarpDeadline=Environment.TickCount64+550;
        hiddenWarps.AddOrUpdate(ServantRoomKey(s),new(n,seat,n.MobLease(seat.Owner),id,s.__uid,
            packet,seq,x,y,face,lastHiddenWarpDeadline));
#if TOGETHER_QA
        TowerRecord(s,"warpCell","teleport",seq,new {cx,cy,xr,x,y,key=packet.Data});
#endif
    }

    private static void FinishVisibleWarp(AmazonBase? s,long next=0)
    {
        if(lastHiddenWarpDeadline<Environment.TickCount64 || s==null || s.destroyed ||
           s.life<=0 || !s.inThirdBossFight)return;
        var actor=ServantRoomKey(s);
        if(!hiddenWarps.TryGetValue(actor,out var prior))return;
        bool current=prior.Uid==s.__uid && Environment.TickCount64<=prior.Until &&
            CanRestoreWarp(s,prior.Net,prior.Seat,prior.Id) &&
            prior.Net.MobLease(prior.Seat.Owner)==prior.Lease &&
            System.Math.Abs(GetWorldX(s)-prior.X)<24 && System.Math.Abs(GetWorldY(s)-prior.Y)<24;
        bool active=current && !IsMobCulledLocally(s);
        if(current && !active && next==0)return;
        hiddenWarps.Remove(actor);
        if(!active || next!=0 && next<=prior.Seq)return;
        WithClientNetworkAttackReplayContext(s,()=>ProcessServantTravel(s,prior.Packet,prior.Seq,prior.X,prior.Y,prior.Face));
    }

    private static void SetServantArrival(AmazonBase s,double x,double y,int? key)
    {
        if(s.destroyed || s.life<=0 || !s.initDone || s.playingDeathAnim ||
           s._level?.map is not {} map || !SameNativeMobLevel(s._level,currentLevel) ||
           !LighthouseCue.WarpArrival(key,map.wid,map.hei,x,y,out int cx,out int cy,out double xr) ||
           s.cx!=cx || s.cy!=cy)return;
        s.setPosCase(cx,cy,xr,1.0);
    }
}
