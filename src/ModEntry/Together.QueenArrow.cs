using dc.en;
using dc.en.mob.boss;
using dc.hl.types;
using dc.tool.atk;
using ModCore.Utilities;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class QueenHeldArrow(QueenArrowId source,Bullet b,dc.Entity actor,long now)
    {
        internal readonly QueenArrowId Source=source;
        internal readonly Bullet Body=b;
        internal readonly dc.Entity Actor=actor;
        internal readonly int Uid=b.__uid;
        internal long At=now;
        internal QueenPoint Point;
        internal bool Current(Queen q)=>Body is {destroyed:false} && Body.__uid==Uid &&
            SameNativeProxy(Body._level,q._level) && SameNativeProxy(Body.parent,Actor);
    }

    private sealed record QueenWaitingArrow(Bullet Body,int Uid,QueenArrowId Id,long At);
    private int queenArrowSerial;
    private static bool HeroArrowSize(Bullet b)=>Math.Abs(b.radius-24*.66)<.001;

    // #1761 skips sprite updates during #29935's stagger. A newly bound
    // body must already be at the capture point on that first frame.
    private static void PoseQueenArrow(Bullet b)
    {
        if(b.spr is not {destroyed:false} art)return;
        b.updateLastSprPos();
        art.x=b.lastSprX;
        art.y=b.lastSprY;
        b.setSpriteTransform();
    }

    // PC375..432 of #29928 writes these together. #8727 removes this
    // exact cooldown before handing the original bullet to the Queen.
    private static bool QueenCaught(Bullet b)=>b is {destroyed:false,hasEntityTouchChecks:false,
        maxDist:2399976,frict:1} && b.cd?.fastCheck?.exists(1402994688)==true;

    private static QueenHeldArrow? FindQueenArrow(QueenReturnSession s,Bullet b)=>
        s.Arrows.Values.FirstOrDefault(x=>x.Uid==b.__uid && SameNativeProxy(b,x.Body));

    internal bool QueenArrowsActive(Queen q)=>queenReturns is {Native:false,Released:false,Visitors:{} visitors} s &&
        SameNativeProxy(s.Boss,q) && visitors==Visit(q) && CurrentQueenFlight(s.Net,s,Environment.TickCount64);

    private bool QueenArrowPicture(QueenArrowId key,long now,out CoopVisual visual)
    {
        visual=default;
        if(!key.Valid || !displays.TryGetValue((key.Peer,key.Visual),out var view) ||
           view.Scope!=CurrentWorldScope || view.ReflectedKind!=0 || now-view.Updated is <0 or >540 ||
           view.State.Id!=key.Visual || string.IsNullOrEmpty(view.State.Group))return false;
        visual=view.State;
        return true;
    }

    internal bool IncomingQueenArrow(Queen q,int peer)
    {
        if(Visit(q) is not {} r || !VisitorPeer(r,peer,out _))return false;
        long now=Environment.TickCount64;
        return r.Incoming.Any(a=>a.Key.Peer==peer && now-a.Value is >=0 and <=180 &&
            QueenArrowPicture(a.Key,now,out _));
    }

    private static bool OwnQueenArrow(Queen q,Bullet b,bool incoming)
    {
        if(b is not {destroyed:false,initDone:true,life:>0,atk:{},parent:{destroyed:false} owner} ||
           !SameNativeProxy(b._level,q._level) || !SameNativeProxy(owner._level,q._level) ||
           !owner.isOpponent(q) || q.isIgnoredBullet(b))return false;
        if(SameNativeProxy(owner,me))return !incoming || !b.atk.hasTag(12);
        // #8746 requires the Hero. #29928 can additionally intercept
        // a turret or pet's projectile while already charging.
        return !incoming && owner is Active or Pet or dc.en.pet.PetMob && SameNativeProxy(owner.parent,me);
    }

    private void TickQueenArrows(QueenVisit r,long now)
    {
        if(now<r.NextArrow)return;
        r.NextArrow=now+25;
        SweepQueenArrows(r,now);
        foreach(var (id,at) in r.Incoming.ToArray())
            if(now-at>240)r.Incoming.Remove(id);
        var q=r.Boss;
        if(r.Net.DrivesCombat || _localFakeDead || me is not {destroyed:false,life:>0} ||
           MobSync.QueenActionPhase(q)%2==0 || q.repelBulletSkill is not {} skill || q._level.entitiesByClass==null ||
           new QueenPoint((q.cx+q.xr)*24,(q.cy+q.yr)*24).Pack() is not int anchor)return;
        QueenReturnSession? current=null;
        ArrayObj? list;
        if(queenReturns is {Native:false,Released:false} s && s.Visitors==r && skill.chargeF>0 &&
           SameNativeProxy(q,s.Boss) && CurrentQueenFlight(r.Net,s,now))
        {
            current=s;
            list=q._level.entitiesByClass.get(1428) as ArrayObj;
        }
        else
        {
            if(!skill.isReady())return;
            // Read #8746 as the potential target. Restore the actual
            // local selection even if a modded projectile rejects a read.
            var previous=q.nemesisTarget;
            try{q.nemesisTarget=me;list=q.getIncomingEnemyBullets();}
            finally{q.nemesisTarget=previous;}
        }
        if(list==null)return;
        bool incoming=current==null;
        for(int i=0,emitted=0;i<list.length && i<192 && emitted<32 && queenArrowSerial<10000000;i++)
        {
            if(list.getDyn(i) is not Bullet b || incoming==QueenCaught(b) || !OwnQueenArrow(q,b,incoming) ||
               projectiles.ContainsKey(b))continue;
            var point=new QueenPoint((b.cx+b.xr)*24,(b.cy+b.yr)*24);
            if(point.Pack() is not int spot || !point.Inside(q._level.map.wid,q._level.map.hei) ||
               Math.Abs(point.X-(q.cx+q.xr)*24)>48*24 || Math.Abs(point.Y-(q.cy+q.yr)*24)>24*24)continue;
            TrackThrown(b);
            if(!devices.TryGetValue(b,out var view) || view.ReflectedKind!=0)continue;
            var key=new QueenArrowId(r.Net.id,view.Id);
            if(!key.Valid || incoming && r.Incoming.TryGetValue(key,out var last) && now-last<65)continue;
            QueenHeldArrow? held=null;
            if(current!=null && current.Arrows.TryGetValue(key,out held) &&
               (!held.Current(q) || !SameNativeProxy(b,held.Body) || now-held.At<50))continue;
            PublishVisual(r.Net,view,b,now);
            if(view.Scope!=CurrentWorldScope || view.Last==null)continue;
            if(current==null)r.Incoming[key]=now;
            else
            {
                if(held==null)
                {
                    if(current.Arrows.Count>=QueenBatch.Limit)continue;
                    current.Arrows[key]=held=new(key,b,b.parent,now);
#if TOGETHER_QA
                    QaQueenArrow(q,"capture",current,key,b);
#endif
                }
                held.At=now;
                held.Point=point;
            }
            var msg=new QueenArrow(r.Run,r.Seat.Epoch,r.Seat.Owner,r.Seat.World.Generation,r.Id,
                ++queenArrowSerial,key,current?.Batch.Token??0,incoming?b.dir:0,b.isHeavy,spot,anchor,HeroArrowSize(b));
            r.Net.SendTogether(msg.Wire);
            emitted++;
        }
    }

    private void ReceiveQueenArrow(NetNode n,int sender,string[] p)
    {
        if(!n.DrivesCombat || me?._level?.boss is not Queen q || Visit(q) is not {} r || n!=r.Net ||
           !QueenArrow.Read(p,r.Run,r.Seat,r.Id,sender,out var note) || note.Serial<=r.ArrowSerial[sender] ||
           !VisitorPeer(r,sender,out var actor) || q.get_isInCutScreenPhase() || q.get_isInTutorialPhase() ||
           q.repelBulletSkill is not {} skill || !actor.isOpponent(q) ||
           !note.Geometry(q._level.map.wid,q._level.map.hei,new((q.cx+q.xr)*24,(q.cy+q.yr)*24),out var point))return;
        long now=Environment.TickCount64;
        var key=note.Source;
        if(!QueenArrowPicture(key,now,out var image) ||
           Math.Abs(image.X-point.X)>88 || Math.Abs(image.Y-point.Y)>88 ||
           r.Offers.Keys.Any(v=>v.Peer==sender && v.Visual==key.Visual))return;
        r.ArrowSerial[sender]=note.Serial;
        if(note.Token==0)
        {
            if(skill.isReady() && (r.Incoming.Count<96 || r.Incoming.ContainsKey(key)))
                r.Incoming[key]=now;
            return;
        }
        if(queenReturns is not {Native:true,Released:false} s || s.Visitors!=r || !SameNativeProxy(q,s.Boss) ||
           !CurrentQueenFlight(n,s,now) || s.Batch.Token!=note.Token || skill.chargeF<=0)return;
        if(s.Arrows.TryGetValue(key,out var held))
        {
            if(!held.Current(q) || !SameNativeProxy(actor,held.Actor) || held.Body.isHeavy!=note.Heavy ||
               HeroArrowSize(held.Body)!=note.HeroRadius ||
               Math.Abs(point.X-held.Point.X)>10*24 || Math.Abs(point.Y-held.Point.Y)>8*24)return;
            held.At=now;
            held.Point=point;
            return;
        }
        if(skill.attackAnimDone || s.Introduced.Count>=QueenBatch.Limit || !s.Introduced.Add(key))return;
        // Mirror only an already-held arrow. This unarmed body cannot
        // collide, fly, consume ammo or publish a hostile shot. Its sole
        // way into the live shot ledger is the Queen's real #29928 and
        // #29935 -> #8727, after a fresh native area test here as well.
        Bullet? shell=null;
        bool retained=false;
        try
        {
            var skin=image.Group.AsHaxeString();
            if(image.Library!=1 || !HasFrame(dc.Assets.Class.gameElements,skin,0))skin="smallArrow".AsHaxeString();
            var harmless=AttackUtils.Class.createFromHero(me,0,null);
            shell=new Bullet(actor,harmless,0,0,skin);
            shell.hasEntityTouchChecks=false;
            shell.bulletDelayF=9999;
            shell.init();
            registeredShots.Remove(shell);
            if(!SameNativeProxy(shell.parent,actor) || !SameNativeProxy(shell._level,q._level) ||
               projectiles.ContainsKey(shell) || devices.ContainsKey(shell))return;
            shell.setPosPixel(point.X,point.Y);
            shell.initOrigin(point.X,point.Y);
            shell.dir=point.X>(q.cx+q.xr)*24?-1:1;
            shell.dx=shell.dy=0;
            shell.hasGravity=false;
            shell.isHeavy=note.Heavy;
            shell.radius=24*(note.HeroRadius?.66:.4);
            shell.hasEntityTouchChecks=false;
            shell.bulletDelayF=9999;
            if(shell.spr is {} art)art.visible=false;
            if(skill.getTouchingAreaFor(shell)==null)return;
            s.Arrows.Add(key,new(key,shell,actor,now){Point=point});
            retained=true;
#if TOGETHER_QA
            QaQueenArrow(q,"mirror",s,key,shell);
#endif
        }
        finally
        {
            if(!retained && shell!=null)
            {
                projectiles.Remove(shell);
                if(!shell.destroyed)shell.destroy();
            }
        }
    }

    private void SweepQueenArrows(QueenVisit? r,long now,bool finishing=false)
    {
        if(queenReturns is not {} s)return;
        bool live=r!=null && s.Visitors==r && CurrentQueenFlight(r.Net,s,now) && SameNativeProxy(r.Boss,s.Boss) &&
            (s.Released || MobSync.QueenActionPhase(r.Boss)==s.Phase && s.Phase%2!=0);
        foreach(var (key,held) in s.Arrows.ToArray())
        {
            if(!s.Native && live && !s.Released && held.Current(s.Boss))continue;
            if(s.Native && live && !s.Released && held.Current(s.Boss) && now-held.At is >=0 and <=460 &&
               Visit(s.Boss)==r && VisitorPeer(r!,key.Peer,out var actor) && SameNativeProxy(held.Actor,actor) &&
               // A slow frame or hit stop can delay the first #29928
               // by more than 230 ms. Keep a freshly confirmed shell
               // only through the native scan window. #29935 still
               // requires the actual cooldown, owner, picture and seat.
               QueenArrowPicture(key,now,out _) && (QueenCaught(held.Body) ||
                   !finishing && s.Boss.repelBulletSkill is {chargeF:>0,attackAnimDone:false}))
                continue;
#if TOGETHER_QA
            if(s.Native && SameNativeProxy(r?.Boss,s.Boss) && !s.Boss.destroyed)
                ObserveQueenArrows(s.Boss,s,"expired",now);
#endif
            s.Arrows.Remove(key);
            // The guest's captured inventory is released by #29936
            // on interrupt. Only the simulator owns these mirror bodies.
            if(s.Native && held.Current(s.Boss))held.Body.destroy();
        }
        foreach(var wait in s.Waiting.ToArray())
        {
            if(live && wait.Id.Valid && now-wait.At is >=0 and <=620)continue;
            s.Waiting.Remove(wait);
            var b=wait.Body;
            if(b.destroyed || b.__uid!=wait.Uid || !SameNativeProxy(b.parent,s.Boss) ||
               !SameNativeProxy(b._level,s.Boss._level) || locallyTurned(b))continue;
            RetireQueenArrow(b,live);
        }
    }

    private static void RetireQueenArrow(Bullet b,bool live)
    {
        // On an unconfirmed turn #8727 has already changed the team.
        // #29936 would have returned the ammo to the original archer.
        if(live && me is {destroyed:false,inventory:{} bag} && SameNativeProxy(me._level,b._level) &&
           b.itemAmmoRef is {} ammo && SameNativeProxy(ammo,bag.getByPermanentId(ammo.permanentId)) &&
           b.hasAmmoToRetrieve())
        {
            b.set_team(me._team);
            b.createAmmoDrop()?.fallFromEntity(null);
        }
        b.destroy();
    }

    internal void ConfirmQueenArrows(Queen q)
    {
        if(queenReturns is {Native:true,Released:false} s && SameNativeProxy(q,s.Boss))
        {
#if TOGETHER_QA
            ObserveQueenArrows(q,s,"finish",Environment.TickCount64);
#endif
            SweepQueenArrows(Visit(q),Environment.TickCount64,true);
        }
    }

    // The together queue can be pumped just before MOBEVENT on the
    // same frame. A 38 ms retransmission is already two cells away.
    // Retain only the first validated sample for a live armed batch.
    // It neither consumes a slot nor creates a body before #29935.
    private bool HoldEarlyQueenOrbit(NetNode n,int sender,int id,ShotPoint point,QueenOrbit turn,string[] p,long now)
    {
        if(queenReturns is not {Native:false,Released:false} s || s.Batch.Token!=turn.Token ||
           boundShots.ContainsKey(id))return false;
        if(sender!=s.Seat.Owner || n.DrivesCombat || point.Owner!=s.Id || point.Kind!=1 ||
           !CurrentQueenFlight(n,s,now) || !turn.BelongsTo(s.Batch,id,sender,s.Run,s.Seat.Epoch) ||
           turn.Source.Valid && !s.Seat.Contains(turn.Source.Peer) || s.Early.Count>=QueenBatch.Limit ||
           p.Length is not (21 or 24) || p.Any(x=>x.Length>140) ||
           !CoopVisual.Read(p[5..^3],out var frame) || frame.Id!=id ||
           !int.TryParse(p[^3],out int vx) || !int.TryParse(p[^2],out int vy) ||
           !turn.Motion(vx/1024d,vy/1024d,point.Dir))return true;
        s.Early.TryAdd(id,(now,p));
        return true;
    }

    internal void CommitQueenOrbits(Queen q)
    {
        long now=Environment.TickCount64;
        if(queenReturns is not {Native:false,Released:true,Receiving:false,Committed:false} s ||
           !SameNativeProxy(q,s.Boss) || !CurrentQueenFlight(s.Net,s,now))return;
        s.Committed=true;
        foreach(var sample in s.Early.Values)
            if(now-sample.At is >=0 and <=220)
                ReceiveShot(s.Net,s.Seat.Owner,sample.Fields);
        s.Early.Clear();
    }

    internal void ReadyQueenArrow(Queen q,Bullet b)
    {
        if(queenReturns is not {Native:true,Released:false} s || !SameNativeProxy(q,s.Boss) ||
           FindQueenArrow(s,b) is not {} held || !held.Current(q))return;
        if(b.spr is {} sprite)sprite.visible=true;
        b.setPosPixel(held.Point.X,held.Point.Y);
        b.initOrigin(held.Point.X,held.Point.Y);
        if(displays.Remove((held.Source.Peer,held.Source.Visual),out var art))art.Remove();
#if TOGETHER_QA
        QaQueenArrow(q,"release",s,held.Source,b);
#endif
    }

    internal void ReplayQueenReturn(Queen q,Action execute)
    {
        if(queenReturns is not {Native:false,Released:true} s || !SameNativeProxy(q,s.Boss))return;
        s.Receiving=true;
        try{execute();}
        finally
        {
            s.Receiving=false;
            // #29935 assigns its ordinal delay after #8727 returns. The
            // body stays suspended only until the first matching orb.
            foreach(var wait in s.Waiting)
                if(wait.Body is {destroyed:false} b && b.__uid==wait.Uid && SameNativeProxy(q,b.parent))
                    b.bulletDelayF=9999;
        }
    }

    internal void HoldQueenReturn(Queen q,Bullet b)
    {
        if(queenReturns is not {Native:false,Released:true,Receiving:true} s || !SameNativeProxy(q,s.Boss) ||
           !SameNativeProxy(b.parent,q) || !SameNativeProxy(b.atk?.source,q) ||
           !SameNativeProxy(b._level,q._level) || b.destroyed)return;
        var key=FindQueenArrow(s,b)?.Source??default;
        b.hasEntityTouchChecks=false;
        b.bulletDelayF=9999;
        registeredShots.Remove(b);
        if(devices.Remove(b,out var v))EndVisual(s.Net,v);
        if(s.Waiting.Count>=QueenBatch.Limit){RetireQueenArrow(b,true);return;}
        s.Waiting.Add(new(b,b.__uid,key,Environment.TickCount64));
#if TOGETHER_QA
        QaQueenArrow(q,"wait",s,key,b);
#endif
    }

    private bool BindReturnedQueenArrow(QueenReturnSession s,int id,ShotPoint point,QueenOrbit turn,
        double dx,double dy,long now)
    {
        if(s.Native || turn.Source.Peer!=s.Net.id ||
           s.Waiting.FirstOrDefault(x=>x.Id==turn.Source) is not {} wait || now-wait.At is <0 or >620 ||
           wait.Body is not {destroyed:false,hasEntityTouchChecks:false} b || b.__uid!=wait.Uid ||
           b.isHeavy!=turn.Heavy || HeroArrowSize(b)!=turn.HeroRadius ||
           !SameNativeProxy(b.parent,s.Boss) || !SameNativeProxy(b.atk?.source,s.Boss) ||
           !SameNativeProxy(b._level,s.Boss._level) || locallyTurned(b) || projectiles.ContainsKey(b) ||
           !CurrentQueenFlight(s.Net,s,now))return false;
        TrackHostileShot(b,s.Boss,1);
        if(!projectiles.TryGetValue(b,out var shot) || shot.Id!=0)return false;
        b.setPosPixel(point.X,point.Y);
        b.initOrigin(point.X,point.Y);
        if(b is dc.en.bu.Card card)card.setShootAngle(Math.Atan2(turn.LaunchY(dy),dx));
        b.dx=dx;
        b.dy=dy;
        b.bulletDelayF=turn.Remaining;
        b.hasEntityTouchChecks=true;
        PoseQueenArrow(b);
        shot.Id=id;
        shot.Owner=s.Id;
        shot.Turn=new QueenFlight(s,turn.Slot,turn.Source,turn.Arc,turn.HeroRadius);
        boundShots[id]=b;
        s.Waiting.Remove(wait);
        HideShot(id);
#if TOGETHER_QA
        QaQueenArrow(s.Boss,"bound",s,turn.Source,b);
        QaQueenCounter(s.Boss,b,id,turn,false);
#endif
        return true;
    }

#if TOGETHER_QA
    private void QaQueenArrow(Queen q,string stage,QueenReturnSession s,QueenArrowId id,Bullet b)
    {
        if(!qrDevices || !QrLive(q))return;
        QrLog("intercept",new {stage,uid=b.__uid,peer=id.Peer,visual=id.Visual,token=s.Batch.Token,
            captured=QueenCaught(b),b.hasEntityTouchChecks,b.isHeavy,x=QrX(b),y=(b.cy+b.yr)*24});
    }
#endif
}
