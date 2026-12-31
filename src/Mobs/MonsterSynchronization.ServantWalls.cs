using dc.en.mob;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #7194 has three callers. Only #7210 represents an impact.
    // #27123 may independently mount a wall on arrival from a warp.
    private const string ServantWall="@tw:wall";
    private sealed record ClimbWindow(NetNode Net,CombatSeat Seat,long Lease,int Uid,int Id,int Open,
        int Key,long Until);
    private static readonly ConditionalWeakTable<AmazonBase,ClimbWindow> servantClimbs=new();
    [ThreadStatic] private static AmazonBrutal? spinningSister;

    private static void BeginServantClimb(AmazonBrutal b,int? key,long seq)
    {
        if(seq is <=0 or >int.MaxValue || key is not >0 || LeapActor(b) is not {} owner ||
           LobbySession.NetRef is not {} n || ModEntry.Instance?.ServantSeat(n,b) is not {} seat)return;
        servantClimbs.AddOrUpdate(owner,new(n,seat,n.MobLease(seat.Owner),b.__uid,ApiTryGetSyncId(b),
            (int)seq,key.Value,Environment.TickCount64+5400));
    }

    private static ClimbWindow? ServantClimb(AmazonBrutal b,NetNode n)
    {
        if(b is not {initDone:true,life:>0,destroyed:false,playingDeathAnim:false,playingPotionAnim:false,
            manager:{destroyed:false},spr:{destroyed:false},cd:{},move:{},_level:{destroyed:false,map:{}}} ||
           LeapActor(b) is not {} owner || !servantClimbs.TryGetValue(owner,out var d) ||
           d.Net!=n || d.Uid!=b.__uid || d.Id!=ApiTryGetSyncId(b) ||
           d.Seat!=ModEntry.Instance?.ServantSeat(n,b) || d.Lease!=n.MobLease(d.Seat.Owner) || d.Lease<=0 ||
           d.Until<Environment.TickCount64 || !SameNativeMobLevel(b._level,currentLevel) ||
           HasResidentBranchPresentation(b))return null;
        return d;
    }

    private static void InstallServantWalls()
    {
        Hook_AmazonBrutal.dashPhaseSpinning+=(orig,b)=>
        {
            var prior=spinningSister;
            spinningSister=b;
            try{orig(b);}
            finally{spinningSister=prior;}
        };
        Hook_AmazonBrutal.startClimbing+=(orig,b)=>
        {
            if(LobbySession.NetRef is not {IsAlive:true} n){orig(b);return;}
            bool hit=spinningSister!=null && IsSameNativeEntity(b,spinningSister);
            if(!n.DrivesCombat)
            {
                // Neither local wall proximity nor the replica's RNG deck
                // tells us whether #27123 selected a climb.
                if((hit && ServantClimb(b,n)!=null ||
                    servantTravel is {} t && IsSameNativeEntity(t.Owner,b)) &&
                    ModEntry.Instance?.ServantSeat(n,b)!=null)return;
                orig(b);
                return;
            }
            if(!hit || ServantClimb(b,n) is not {} climb || b.spinning ||
               CaptureServantAim(b,"@oldcc:dashAtk")!=climb.Key || !MayPublishAttack(n,b) ||
               !TryGetCurrentLevelIdentityToken(out int token)){orig(b);return;}
            double x=GetWorldX(b),y=GetWorldY(b);
            var map=b._level.map;
            if(!LighthouseCue.Impact(climb.Key,map.wid,map.hei,x,y,out _,out int face)){orig(b);return;}
            // #7194 can queue tpAwayFromHero synchronously. The hit has
            // to precede that new charge in the actor's sequence.
            servantClimbs.Remove(ServantRoomKey(b));
            PublishHostMobAttack(n,b,ServantWall,false,climb.Open,climb.Id,token,1,x,y,face);
            orig(b);
#if TOGETHER_QA
            RecordServantClimb(b,climb);
#endif
        };
    }

    private static void CommitServantGrip(AmazonBrutal b,int key,long seq,double x,double y,int face)
    {
        if(b is not {initDone:true,life:>0,destroyed:false,playingDeathAnim:false,
            manager:{destroyed:false},spr:{destroyed:false},cd:{},move:{},_level:{destroyed:false,map:{} map}} ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false} n ||
           ModEntry.Instance?.ServantSeat(n,b)==null || !SameNativeMobLevel(b._level,currentLevel) ||
           HasResidentBranchPresentation(b) || !LighthouseCue.WarpArrival(key,map.wid,map.hei,x,y,out _,out _,out _) ||
           Math.Abs(GetWorldX(b)-x)>36 || Math.Abs(GetWorldY(b)-y)>36)return;
        // Outside servantTravel: the native random startClimbing is
        // suppressed inside the warp, this is the committed one.
        b.wallSide=(face<0?"right":"left").AsHaxeString();
        b.nextIsTPBool=false;
        WithClientNetworkAttackReplayContext(b,()=>b.startClimbing());
#if TOGETHER_QA
        TowerRecord(b,"mount","teleport",seq,new {key,b.spinning,b.onWall,side=b.wallSide?.ToString(),b.nextIsTPBool});
#endif
    }

    private static void ReceiveServantClimb(AmazonBrutal b,int? open,long seq,
        int peer,bool area,double x,double y,int dir)
    {
        if(area || peer!=1 || open is not >0 || seq<=open || seq-open>40 || dir is not (-1 or 1) ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false} n ||
           ServantClimb(b,n) is not {} d || d.Open!=open)return;
        var map=b._level.map;
        string side;
        {
            if(!LighthouseCue.Impact(d.Key,map.wid,map.hei,x,y,out side,out int face) || face!=dir ||
               !LighthouseCue.ReadWall(d.Key,map.wid,map.hei,out _,out int wx,out int wy))return;
            b.targetWallPos=new Hashlink.Virtuals.virtual_x_y_<int,int>{x=wx,y=wy};
            // #7210 pc63..83. The final y is the actor's row when
            // reaching the wall, not necessarily the original aim row.
            b.cancelVelocities();
            PlaceReplicaFeet(b,x,y);
            b.walking=false;
            b.spinning=false;
            b.move.stop();
        }
        servantClimbs.Remove(ServantRoomKey(b));
        b.wallSide=side.AsHaxeString();
        b.nextIsTPBool=false;
        WithClientNetworkAttackReplayContext(b,()=>b.startClimbing());
#if TOGETHER_QA
        RecordServantClimb(b,d);
#endif
    }

#if TOGETHER_QA
    private static void RecordServantClimb(AmazonBrutal b,ClimbWindow d)=>
        TowerRecord(b,"wall","dashAtk",d.Open,
            new {key=d.Key,b.spinning,b.onWall,side=b.wallSide?.ToString(),b.nextIsTPBool});
#endif
}
