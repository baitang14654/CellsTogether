using dc.en;
using dc.en.mob;
using HaxeProxy.Runtime;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // #27282 creates one AttackData and N delayed #27284 closures. Keep those
    // exact closures (and the shared #27283 hit gate). Never run a second
    // selection against the guest's Hero or fabricate an N-arrow barrage.
    private sealed class AirVolley(NetNode n,CombatSeat seat,AmazonTactic a,int owner,int seq,int count)
    {
        internal readonly NetNode Net=n;
        internal readonly CombatSeat Seat=seat;
        internal readonly AmazonTactic Archer=a;
        internal readonly int Uid=a.__uid,Owner=owner;
        internal readonly long Lease=n.MobLease(seat.Owner),Born=Environment.TickCount64;
        internal readonly HlAction?[] Callbacks=new HlAction?[count];
        internal int Cast=seq,Next,Spent;
        internal bool Current(NetNode net,long now)=>net==Net && Instance?.ServantSeat(net,Archer)==Seat &&
            net.MobLease(Seat.Owner)==Lease && now-Born is >=0 and <=1800 &&
            Archer is {destroyed:false,life:>0} && Uid==Archer.__uid &&
            SameNativeProxy(Archer._level,me?._level) && SameNativeProxy(Archer,MobSync.ApiTryGetMobBySyncId(Owner));
    }

    private sealed record PendingAir(AirVolley Volley,ShotPoint Origin,CoopVisual Image,int Uid,double Frame);

    private sealed class BowRelease(AirVolley volley,int slot,bool replica)
    {
        internal readonly AirVolley Volley=volley;
        internal readonly int Slot=slot;
        internal readonly bool Replica=replica;
        internal Bullet? Body;
        internal ServantArrow Arrow;
    }

    [ThreadStatic] private static AirVolley? schedulingAir;
    [ThreadStatic] private static BowRelease? firingAir;
    private AirVolley? pendingAir;
    private readonly Dictionary<(int Owner,int Cast),AirVolley> servantVolleys=[];
    private sealed record EarlyAir(int Peer,int Owner,int Cast,long At,string[] Packet);
    private readonly Dictionary<int,EarlyAir> earlyAir=[];

    // Wire delivery maps an authenticated simulator to sender 1. The
    // lease and spatial actor still belong to the actual current owner.
    private static bool ServantSimulator(CombatSeat seat)=>seat.MotionOwner==0 && seat.Contains(seat.Owner) &&
        (seat.Owner==1 || seat.Arena>0 && seat.World.Map=="Lighthouse");
    internal CombatSeat? ServantSeat(NetNode n,AmazonBase a)=>
        n==_net && n.IsAlive && n.HasRemote && Area is ("Lighthouse" or "BR_Lighthouse") &&
        a is {destroyed:false,life:>0,_level:{destroyed:false} l} && SameNativeProxy(l,me?._level) &&
        !IsRecoveryBarrierBlocking(n) && MayMergeNativeWorld(n) &&
        ListeningGroup(n,Environment.TickCount64) is {Epoch:>0,Count:>=2} s && ServantSimulator(s) &&
        s.Contains(n.id) && n.LeadsEnemyActions==(n.id==s.Owner) && n.MobLease(s.Owner)>0
            ?s:null;

    // Gone and the first sample may arrive in the same network drain.
    // Never manufacture an impact or revive a body. Permit the single
    // original physics step already taken by this slot on the owner.
    private bool HoldServantStep(NetNode n,int sender,int id,string marker,long now)
    {
        if(sender!=1 || n.LocalSeat is not {} seat || !ServantSimulator(seat) || n.DrivesCombat ||
           !boundShots.TryGetValue(id,out var obj) || obj is not Bullet {destroyed:false} b ||
           !projectiles.TryGetValue(b,out var shot) || shot.Air is not {} a || shot.Id!=id ||
           !a.AwaitFirstStep(marker,now-shot.Born,shot.AirStepped) || locallyTurned(b) ||
           b.atk?.source is not AmazonTactic {destroyed:false} bow ||
           ServantSeat(n,bow)==null || !SameNativeProxy(b._level,bow._level) ||
           MobSync.ApiTryGetSyncId(bow)!=shot.Owner)return false;
        hostShotMotion.Remove(id);
        HideShot(id);
        shot.LastAirStep=true;
        shot.AirFinalFrame=b._level.ftime;
#if TOGETHER_QA
        MobSync.QaAirStep(bow,a,id,b);
#endif
        return true;
    }

    private void InstallServantVolley()
    {
        Hook_Bullet.fixedUpdate+=(orig,b)=>
        {
            if(ArenaHazardsHeld(b) && (b.atk?.source is dc.en.Mob || projectiles.ContainsKey(b)))return;
            if(projectiles.Count!=0 && projectiles.TryGetValue(b,out var flight) && flight.Air!=null)
            {
                if(flight.LastAirStep && (b.destroyed || !SameNativeProxy(b._level,me?._level) ||
                    !ServantArrow.StepPending(flight.AirStepped,b._level.ftime-flight.AirFinalFrame,
                        Environment.TickCount64-flight.Born)))return;
                if(flight.AirLaunch is {} launch && !b.destroyed)
                    PublishFirstAirStep(b,flight,launch);
                flight.AirStepped=true;
            }
            if(fireInCombat && TryPartyShot(b,out var start))
            {
                orig(b);
                if(!b.destroyed)CheckPartyShot(b,start);
            }
            else orig(b);
        };
        dc.libs.Hook_Delayer.addS+=(orig,d,name,cb,delay)=>
        {
            if(schedulingAir is not {} cast || name!=null || cb==null || !(delay is >=0 and <2) ||
               cast.Next>=cast.Callbacks.Length || !SameNativeProxy(d,cast.Archer.delayer))
            {
                orig(d,name,cb,delay);
                return;
            }
            int slot=cast.Next++;
            if(cast.Net.LeadsEnemyActions)
                orig(d,name,new HlAction(()=>HostAirRelease(cast,slot,cb)),delay);
            else cast.Callbacks[slot]=cb;
        };
        // Distance from the local Hero must not cancel an already released
        // native shot in the climb. The exception lives only inside #27284.
        Hook_AmazonBase.inBossRoom+=(orig,actor)=>firingAir is {Replica:true} r &&
            SameNativeProxy(actor,r.Volley.Archer) || orig(actor);
    }

    private void ClearServantVolleys()
    {
        pendingAir=null;
        servantVolleys.Clear();
        earlyAir.Clear();
    }

    private void PruneServantVolleys(long now)
    {
        if(pendingAir is {} pending && now-pending.Born>1800)pendingAir=null;
        foreach(var (k,v) in earlyAir)if(now-v.At>400)earlyAir.Remove(k);
        foreach(var (k,v) in servantVolleys)if(now-v.Born>1800)servantVolleys.Remove(k);
    }

    internal void ScheduleAirVolley(AmazonTactic a,int seq,Action execute)
    {
        if(_net is not {} n || ServantSeat(n,a) is not {} seat || n.LeadsEnemyActions!=(seq==0))
        {execute();return;}
        int owner=MobSync.ApiTryGetSyncId(a);
        int count=a.bossRushModifiers.modifiersEnabled ? a.tacticBossRushModifiers.airShootArrowCount :
            a.bossRushModifiers.enabled?2:3;
        if(owner<=0 || count is <1 or >ServantArrow.Max){execute();return;}
        var prior=schedulingAir;
        var cast=new AirVolley(n,seat,a,owner,seq,count);
        schedulingAir=cast;
        try {execute();}
        finally {schedulingAir=prior;}
        if(cast.Next!=count)return;
        if(seq==0){pendingAir=cast;return;}
        servantVolleys[(owner,seq)]=cast;
        if(earlyAir.Count==0)return;
        long now=Environment.TickCount64;
        foreach(var (id,r) in earlyAir.ToArray())
        {
            if(r.Owner!=owner || r.Cast!=seq)continue;
            earlyAir.Remove(id);
            if(now-r.At<=400)ReceiveShot(n,r.Peer,r.Packet);
        }
    }

    internal void CommitAirVolley(AmazonTactic a,int seq)
    {
        var cast=pendingAir;
        pendingAir=null;
        if(seq>0 && cast!=null && SameNativeProxy(a,cast.Archer))cast.Cast=seq;
    }

    private void ObserveAirArrow(AmazonTactic a,Bullet b)
    {
        if(firingAir is not {Body:null} r || !SameNativeProxy(a,r.Volley.Archer))return;
        r.Body=b;
        r.Arrow=new(r.Volley.Cast,r.Slot,(int)Math.Round((a.cx+a.xr)*384),
            (int)Math.Round((a.cy+a.yr)*384),LighthouseCue.Angle(a.angle),
            a.dir*(!a.airShoot?18:a.airShootIsDownAnim?-5:28));
    }

    private void HostAirRelease(AirVolley cast,int slot,HlAction cb)
    {
        var prior=firingAir;
        var r=new BowRelease(cast,slot,false);
        firingAir=r;
        try {cb.Invoke();}
        finally {firingAir=prior;}
        long now=Environment.TickCount64;
        if(cast.Cast<=0 || _net is not {LeadsEnemyActions:true} n || !cast.Current(n,now))return;
#if TOGETHER_QA
        MobSync.QaAirCallback(cast.Archer,cast.Cast,slot,r.Body,cast.Callbacks.Length);
#endif
        // #27284 can create the arrow just before a Hero hit clears the
        // room's projectiles. Do not let a peer fly a cancelled body. Freeze
        // the bow sample here and publish it on entry to the first native
        // physics step, before that step can hit a wall or player.
        if(r.Body is not {destroyed:false} b || !projectiles.TryGetValue(b,out var shot) || shot.Id<=0 ||
           CurrentWorldScope.Length==0 || cast.Archer._level?.map is not {} map)return;
        var p=shot.Point(b);
        var frame=CaptureVisual(shot.Id,"",b);
        if(p.Owner!=cast.Owner || !r.Arrow.Launch(shot.Id,p,frame.Group,b.dx,b.dy,map.wid,map.hei))return;
        shot.Air=r.Arrow;
        shot.AirLaunch=new(cast,p,frame,b.__uid,cast.Archer._level.ftime);
#if TOGETHER_QA
        MobSync.QaAirBind(cast.Archer,r.Arrow,shot.Id,b);
#endif
    }

    private static bool DiscardPendingArrow(NativeShot shot,long now)
    {
        if(shot.AirStepped || shot.Sent!=0 || shot.AirLaunch is not {} pending || shot.Air is not {} key)
            return false;
        shot.AirLaunch=null;
#if TOGETHER_QA
        MobSync.QaAirDiscard(pending.Volley.Archer,key,shot.Id,pending.Uid,pending.Frame,now-shot.Born);
#endif
        return true;
    }

    private void PublishFirstAirStep(Bullet b,NativeShot shot,PendingAir launch)
    {
        long now=Environment.TickCount64;
        shot.AirLaunch=null;
        if(_net is not {LeadsEnemyActions:true} n || !launch.Volley.Current(n,now) ||
           !SameNativeProxy(b._level,launch.Volley.Archer._level) || launch.Uid!=b.__uid ||
           shot.Owner!=launch.Volley.Owner || shot.Id<=0 || shot.Sent!=0 || shot.AirStepped ||
           CurrentWorldScope.Length==0 || locallyTurned(b))
        {
            projectiles.Remove(b);
            return;
        }
        boundShots[shot.Id]=b;
        shotLedger.Observe(shot.Id,launch.Origin,now);
        shot.Sent=now;
        SendShotSample(n,b,shot,launch.Origin,launch.Image);
    }

    private bool BindServantArrow(NetNode n,int sender,int id,ShotPoint p,CoopVisual image,
        ServantArrow key,double dx,double dy,long now,string[] packet)
    {
        if(sender!=1 || Area is not ("Lighthouse" or "BR_Lighthouse") || n.LocalSeat is not {} seat || !ServantSimulator(seat) || n.DrivesCombat ||
           MobSync.ApiTryGetMobBySyncId(p.Owner) is not AmazonTactic {destroyed:false} a ||
           !SameNativeProxy(a._level,me?._level) || a._level?.map is not {} map)return false;
        if(boundShots.TryGetValue(id,out var bound))
            return projectiles.TryGetValue(bound,out var paired) && paired.Id==id &&
                paired.Owner==p.Owner && paired.Air==key && image.Group=="amazonArrow";
        if(ShotInUse(id) || hostShotMotion.ContainsKey(id) ||
           !key.Launch(id,p,image.Group,dx,dy,map.wid,map.hei))return false;
        if(!servantVolleys.TryGetValue((p.Owner,key.Cast),out var cast))
        {
            if(earlyAir.Count<16)earlyAir.TryAdd(id,new(sender,p.Owner,key.Cast,now,packet));
            return false;
        }
        if(!cast.Current(n,now) || a.playingPotionAnim || a.playingDeathAnim ||
           Math.Abs((a.cx+a.xr)*24-key.X)>720 || Math.Abs((a.cy+a.yr)*24-key.Y)>720 ||
           !key.Take(cast.Next,ref cast.Spent) || cast.Callbacks[key.Slot] is not {} cb)return false;
        cast.Callbacks[key.Slot]=null;
        var r=new BowRelease(cast,key.Slot,true);
        var prior=firingAir;
        var save=(a.cx,a.cy,a.xr,a.yr,a.angle,a.telejumping,a.acrossBossRoomAirShootForced,
            a.airShootTargetX,a.airShootTargetY,a.dir,a.airShoot,a.airShootIsDownAnim);
        try
        {
            firingAir=r;
            a.cx=(int)(key.X/24);a.xr=key.X/24-a.cx;
            a.cy=(int)(key.Y/24);a.yr=key.Y/24-a.cy;
            a.dir=key.Direction;
            a.airShoot=key.Airborne;
            a.airShootIsDownAnim=key.Down;
            a.telejumping=true;
            a.acrossBossRoomAirShootForced=false;
            a.airShootTargetX=a.get_shootStartX()-256*Math.Cos(key.Angle);
            a.airShootTargetY=a.get_shootStartY()-256*Math.Sin(key.Angle);
            cb.Invoke();
        }
        finally
        {
            firingAir=prior;
            (a.cx,a.cy,a.xr,a.yr,a.angle,a.telejumping,a.acrossBossRoomAirShootForced,
                a.airShootTargetX,a.airShootTargetY,a.dir,a.airShoot,a.airShootIsDownAnim)=save;
        }
        if(r.Body is not {destroyed:false} arrow)return false;
        if(!projectiles.TryGetValue(arrow,out var local) || local.Id!=0)
        {if(!locallyTurned(arrow))arrow.destroy();return false;}
        local.Id=id;
        local.Owner=p.Owner;
        local.Air=key;
        boundShots[id]=arrow;
#if TOGETHER_QA
        MobSync.QaAirBind(a,key,id,arrow);
#endif
        return true;
    }
}
