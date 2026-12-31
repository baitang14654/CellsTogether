using dc.en;
using dc.en.mob.boss;
using dc.tool.atk;
using ModCore.Utilities;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // One batch belongs to one live boss instance and one room epoch.
    // Only a committed #29935 supplies a guest with its valid slot count.
    private sealed class QueenReturnSession(NetNode net,Queen boss,int id,long run,CombatSeat seat,long lease,int token)
    {
        internal readonly int Phase=MobSync.QueenActionPhase(boss);
        internal readonly NetNode Net=net;
        internal readonly Queen Boss=boss;
        internal readonly int Id=id;
        internal readonly bool Native=net.DrivesCombat;
        internal readonly long Run=run,Lease=lease,Started=Environment.TickCount64;
        internal readonly CombatSeat Seat=seat;
        internal readonly QueenOrbitLedger Ledger=new();
        internal readonly HashSet<QueenArrowId> Introduced=new();
        internal QueenVisit? Visitors;
        internal readonly Dictionary<QueenArrowId,QueenHeldArrow> Arrows=new();
        internal readonly List<QueenWaitingArrow> Waiting=new();
        internal readonly Dictionary<int,(long At,string[] Fields)> Early=new();
        internal bool Receiving,Committed;
        internal QueenBatch Batch=new(token,0);
        internal bool Released;
    }

    private sealed class QueenFlight(QueenReturnSession session,int slot,QueenArrowId source,int arc,bool heroRadius)
    {
        internal readonly QueenReturnSession Session=session;
        internal QueenOrbit Sample(Bullet b)=>new(Session.Run,Session.Seat.Epoch,Session.Batch.Token,slot,
            (int)Math.Clamp(Math.Round(b.bulletDelayF*16),0,9600),b.isHeavy,source,arc,heroRadius);
    }

    private QueenReturnSession? queenReturns;
    private int queenReturnSerial;

    private void ClearQueenReturns()
    {
        SweepQueenArrows(null,Environment.TickCount64);
        queenReturns=null;
        // Collection removal alone would leave a simulated enemy missile
        // running on the spectator after disconnect or owner handover.
        foreach(var (obj,shot) in projectiles.ToArray())
        {
            if(shot.Turn is not {Session.Native:false})continue;
            projectiles.Remove(obj);
            if(shot.Id>0)boundShots.Remove(shot.Id);
            if(!obj.destroyed && obj._level is {destroyed:false} && !locallyTurned(obj))obj.destroy();
        }
    }

    private bool CurrentQueenFlight(NetNode n,QueenReturnSession s,long now) =>
        n==_net && n==s.Net && n.DrivesCombat==s.Native && actorEpoch==s.Run &&
        now-s.Started is >=0 and <=16000 &&
        n.LeadsEnemyActions==n.DrivesCombat && !n.LeadsResidentMotion &&
        (n.DrivesCombat || s.Lease>0 && n.LocalSeat==s.Seat && n.MobLease(s.Seat.Owner)==s.Lease) &&
        SameNativeProxy(s.Boss,MobSync.ApiTryGetMobBySyncId(s.Id)) &&
        SameNativeProxy(s.Boss,s.Boss._level?.boss) && QueenReplySeat(n,s.Boss)==s.Seat;

    internal int? BeginQueenCounters(Queen q,int? guestMarker=null)
    {
        if(_net is not {IsAlive:true,LeadsResidentMotion:false} n || n.DrivesCombat!=(guestMarker==null) ||
           QueenReplySeat(n,q) is not {} seat || n.LeadsEnemyActions!=n.DrivesCombat)return null;
        int id=MobSync.ApiTryGetSyncId(q);
        if(id<=0 || !SameNativeProxy(q,MobSync.ApiTryGetMobBySyncId(id)) || !SameNativeProxy(q,q._level?.boss))
            return null;
        long lease=n.DrivesCombat?0:n.MobLease(seat.Owner);
        int token;
        if(n.DrivesCombat)
        {
            if(queenReturnSerial>=QueenBatch.MaxToken)queenReturnSerial=0;
            token=++queenReturnSerial;
        }
        else if(lease>0 && n.LocalSeat==seat && QueenBatch.Read(guestMarker,out var batch) && batch.Count==0)
            token=batch.Token;
        else return null;
        SweepQueenArrows(null,Environment.TickCount64);
        queenReturns=new(n,q,id,actorEpoch,seat,lease,token){Visitors=Visit(q)};
        return queenReturns.Batch.Pack();
    }

    internal int? EndQueenCounters(Queen q,int? guestMarker=null)
    {
        if(queenReturns is not {Released:false} s || _net is not {} n ||
           n.DrivesCombat!=(guestMarker==null) || !SameNativeProxy(s.Boss,q) ||
           !CurrentQueenFlight(n,s,Environment.TickCount64))return null;
        if(!n.DrivesCombat)
        {
            if(!QueenBatch.Read(guestMarker,out var batch) || batch.Token!=s.Batch.Token)return null;
            s.Batch=batch;
        }
        s.Released=true;
        return s.Batch.Pack();
    }

    internal void CancelQueenCounters(Queen q)
    {
        if(queenReturns is {Released:false} s && SameNativeProxy(s.Boss,q))ForgetQueenCounters(q);
    }

    internal void ForgetQueenCounters(Queen q)
    {
        if(queenReturns is {} s && SameNativeProxy(s.Boss,q))
        {
            SweepQueenArrows(null,Environment.TickCount64);
            queenReturns=null;
        }
    }

    internal void TrackQueenCounter(Queen q,Bullet b)
    {
        if(_net is not {DrivesCombat:true} n || queenReturns is not {Released:false} s ||
           !SameNativeProxy(q,s.Boss) || !CurrentQueenFlight(n,s,Environment.TickCount64) ||
           s.Batch.Count>=QueenBatch.Limit || b is not {destroyed:false} ||
           !SameNativeProxy(b._level,q._level) || !SameNativeProxy(b.parent,q) ||
           !SameNativeProxy(b.atk?.source,q))return;
        if(devices.Remove(b,out var previous))EndVisual(n,previous);
        TrackHostileShot(b,q,1);
        if(!projectiles.TryGetValue(b,out var shot) || shot.Turn!=null || shot.Id<=0)return;
        var held=FindQueenArrow(s,b);
        int arc=b.isHeavy?1384+(int)Math.Round(b.dy*1024):0;
        shot.Turn=new QueenFlight(s,s.Batch.Count,held?.Source??default,arc,HeroArrowSize(b));
        if(held!=null)
        {
            s.Arrows.Remove(held.Source);
            PoseQueenArrow(b);
        }
        s.Batch=s.Batch with {Count=s.Batch.Count+1};
    }

    private bool BindQueenFlight(NetNode n,int id,ShotPoint point,CoopVisual image,QueenOrbit turn,
        double dx,double dy,long now)
    {
        // A stray visual, an old owner or a reused shot id must not create
        // a body. The ordinary shot registry still owns removal and parry.
        var s=queenReturns;
        if(boundShots.TryGetValue(id,out var active))
        {
            if(!projectiles.TryGetValue(active,out var local) || local.Turn==null ||
                active.destroyed || locallyTurned(active))return false;
            s=local.Turn.Session;
        }
        else if(ShotInUse(id) || projectiles.Count>=160 || hostShotMotion.ContainsKey(id))return false;
        if(n.DrivesCombat || s is not {Released:true,Committed:true} || !CurrentQueenFlight(n,s,now) ||
           point.Kind!=1 || point.Owner!=s.Id || s.Boss is not {_level:{map:{} map},repelBulletSkillInf:{} inf} q ||
           !new QueenPoint(point.X,point.Y).Inside(map.wid,map.hei) ||
           turn.Source.Valid && (!s.Seat.Contains(turn.Source.Peer) || s.Visitors==null || s.Visitors!=Visit(q)) ||
           !turn.Motion(dx,dy,point.Dir) ||
           active==null && (Math.Abs(point.X-(q.cx+q.xr)*24)>18*24 ||
               Math.Abs(point.Y-(q.cy+q.yr)*24)>14*24 || now-s.Started>12000) ||
           !s.Ledger.Accept(turn,s.Batch,id,s.Seat.Owner,actorEpoch,s.Seat.Epoch,out bool spawn))return false;
        if(!spawn)return active!=null;
        if(active!=null)return false;
        if(turn.Source.Peer==n.id)
            return BindReturnedQueenArrow(s,id,point,turn,dx,dy,now);
        Bullet? body=null;
        bool bound=false;
        try
        {
            var skin=(string.IsNullOrEmpty(image.Group)?"smallArrow":image.Group).AsHaxeString();
            if(image.Library!=1 || !HasFrame(dc.Assets.Class.gameElements,skin,0))skin="smallArrow".AsHaxeString();
            // The host never supplies AttackData, coefficients or damage.
            // #8727 owns the native enemy team, tail, immunity and gravity.
            var a=AttackUtils.Class.createFromMob(q,inf.power,null);
            body=new Bullet(q,a,Math.Atan2(dy,dx),turn.Heavy?1.35:.9,skin);
            body.init();
            body.setPosPixel(point.X,point.Y);
            body.initOrigin(point.X,point.Y);
            body.isHeavy=turn.Heavy;
            // Constructor #4907 distinguishes a Hero's radius from a
            // mob's. #29928 also resets range and friction before #8727.
            body.radius=24*(turn.HeroRadius?.66:.4);
            body.maxDist=2399976;
            body.frict=1;
            if(!projectiles.ContainsKey(body))TrackHostileShot(body,q,1);
            if(!SameNativeProxy(q.createCounterBullet(body),body) || body.destroyed ||
               !SameNativeProxy(body.parent,q) || !SameNativeProxy(body.atk?.source,q) ||
               !projectiles.TryGetValue(body,out var shot) || shot.Id!=0)return false;
            body.dx=dx;
            body.dy=dy;
            body.bulletDelayF=turn.Remaining;
            PoseQueenArrow(body);
            shot.Id=id;
            shot.Owner=s.Id;
            shot.Turn=new QueenFlight(s,turn.Slot,turn.Source,turn.Arc,turn.HeroRadius);
            boundShots[id]=body;
            bound=true;
            HideShot(id);
#if TOGETHER_QA
            QaQueenCounter(q,body,id,turn,false);
#endif
            return true;
        }
        finally
        {
            if(body!=null && !bound)
            {
                projectiles.Remove(body);
                if(!body.destroyed)body.destroy();
            }
        }
    }
}
