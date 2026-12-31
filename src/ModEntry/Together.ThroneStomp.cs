using dc.en.mob.boss;
using ModCore.Utilities;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly ThroneStompWindow throneStomps=new();
    private int throneStompSeq;
    private KingsHand? playingThroneStomp;

    private CombatSeat? ThroneRoute(NetNode n,KingsHand boss,long now,out int id)
    {
        id=0;
        if(n!=_net || !n.IsAlive || !n.HasRemote || !LobbySession._inActualRun || !MayMergeNativeWorld(n) ||
           IsRecoveryBarrierBlocking(n) || boss.destroyed || boss.life<=0 ||
           me?._level is not {destroyed:false,map:{},fx:{}} level || !SameNativeProxy(boss._level,level) ||
           !SameNativeProxy(level.boss,boss) || actorEpoch<=0 || string.IsNullOrEmpty(CurrentWorldScope) ||
           ListeningGroup(n,now) is not {Epoch:>0,Count:>=2} seat || !seat.Contains(seat.Owner) ||
           !seat.Contains(n.id) || n.DrivesCombat!=(seat.Owner==n.id) ||
           !n.DrivesCombat && (!CombatSourceOnThisFloor() || n.MobLease(seat.Owner)<=0))return null;
        id=MobSync.ApiTryGetSyncId(boss);
        return id>0 && SameNativeProxy(boss,MobSync.ApiTryGetMobBySyncId(id))?seat:null;
    }

    private bool SuppressThroneStomp(KingsHand boss) =>
        _net is {IsAlive:true,DrivesCombat:false} n &&
        ThroneRoute(n,boss,Environment.TickCount64,out _)!=null;

    private void PublishThroneStomp(KingsHand boss,int kind,double x,double y)
    {
        long now=Environment.TickCount64;
        if(_net is not {DrivesCombat:true} n || ThroneRoute(n,boss,now,out int id) is not {} seat)return;
        var map=boss._level.map;
        var point=new ThroneStomp(++throneStompSeq,kind,x,y);
        if(!point.Fits(map.wid,map.hei,boss.cx,boss.cy) || !throneStomps.Take(actorEpoch,seat,id,point.Seq,now))return;
        string data=point.Encode(CurrentWorldScope,seat,actorEpoch,id);
        for(int peer=2;peer<=4;peer++)
            if(peer!=n.id && seat.Contains(peer) && (!n.IsHost || ConfirmedSeatMember(n,seat,peer)))
                n.SendTogetherTo(peer,data);
#if TOGETHER_QA
        LogThroneStomp(boss,id,point);
#endif
    }

    private void ReceiveThroneStomp(NetNode n,int sender,string[] p)
    {
        long now=Environment.TickCount64;
        if(sender!=1 || n.DrivesCombat || me?._level?.boss is not KingsHand boss ||
           ThroneRoute(n,boss,now,out int id) is not {} seat ||
           !ThroneStomp.Read(p,CurrentWorldScope,seat,actorEpoch,id,sender,n.id,out var point))return;
        var level=boss._level;
        if(!point.Fits(level.map.wid,level.map.hei,boss.cx,boss.cy) ||
           !throneStomps.Take(actorEpoch,seat,id,point.Seq,now))return;
        var previous=playingThroneStomp;
        playingThroneStomp=boss;
        try
        {
#if TOGETHER_QA
            BeginThroneStomp(boss);
#endif
            if(point.Kind==ThroneStomp.Core)
            {
                // #10478 pc0..24 only. Do not reroll Std.random or retain a
                // second set of @29703 delayed closures on the replica.
                level.fx.khStompCore(point.X,point.Y,5840463,16711680);
                level.viewport.bumpAng(-1.57,8);
                level.viewport.shakeS(.2,2,2.5);
            }
            else
            {
                // #10504 draws at (scx+.5,scy+1) but tests against scx.
                // It also owns the native victim cooldown, tags 7 and 9,
                // local damage roll, knockback and active-skill cancel.
                string key=point.Kind==ThroneStomp.Global?"globalStomp":"ccStomp2";
                if(boss.getOldSkillInfos(key.AsHaxeString()) is not {props:{}} inf)return;
                boss.stompHit(inf,point.X,(int)point.Y);
            }
#if TOGETHER_QA
            LogThroneStomp(boss,id,point);
#endif
        }
        finally
        {
            playingThroneStomp=previous;
#if TOGETHER_QA
            EndThroneStomp();
#endif
        }
    }

    private void InstallThroneStomp()
    {
#if TOGETHER_QA
        InstallThroneProbe();
#endif
        InstallStandards();
        Hook_KingsHand.globalStomp+=(orig,boss,inf,x,y,cx,cy)=>
        {
            if(SuppressThroneStomp(boss))return;
#if TOGETHER_QA
            BeginThroneStomp(boss);
            try
            {
#endif
                orig(boss,inf,x,y,cx,cy);
                PublishThroneStomp(boss,ThroneStomp.Core,x,y);
#if TOGETHER_QA
            }
            finally{EndThroneStomp();}
#endif
        };
        Hook_KingsHand.stompHit+=(orig,boss,inf,x,y)=>
        {
            if(SameNativeProxy(boss,playingThroneStomp)){orig(boss,inf,x,y);return;}
            if(SuppressThroneStomp(boss))return;
            int kind=inf.id?.ToString() switch
            {
                "globalStomp"=>ThroneStomp.Global,
                "ccStomp2"=>ThroneStomp.Combo,
                _=>-1
            };
#if TOGETHER_QA
            BeginThroneStomp(boss);
            try
            {
#endif
                orig(boss,inf,x,y);
                PublishThroneStomp(boss,kind,x,y);
#if TOGETHER_QA
            }
            finally{EndThroneStomp();}
#endif
        };
    }
}
