using dc.en;
using dc.en.mob.boss;
using dc.tool.atk;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class QueenVisit(NetNode net,Queen boss,long run,CombatSeat seat,int id,long room)
    {
        internal readonly NetNode Net=net;
        internal readonly Queen Boss=boss;
        internal readonly long Run=run,Room=room;
        internal readonly CombatSeat Seat=seat;
        internal readonly int Id=id;
        internal readonly QueenVisitBook Book=new();
        internal readonly long[] Leases=Enumerable.Range(0,PartyLimits.Slots).Select(p=>
            p>0 && p!=net.id && seat.Contains(p)?net.MobLease(p):0L).ToArray();
        internal long NextSwing;
        internal long NextTable;
        internal int TablePhase;
        internal readonly long[] SeenSwing=new long[PartyLimits.Slots];
        internal readonly Dictionary<QueenPick,QueenOffer> Offers=new();
        internal readonly Dictionary<QueenArrowId,long> Incoming=new();
        internal readonly int[] ArrowSerial=new int[PartyLimits.Slots];
        internal long NextArrow;
        internal readonly int[] VisualSerial=new int[PartyLimits.Slots];
        internal long NextDevice;
    }
    private QueenVisit? queenVisit;
    private int queenVisitSerial;

    private QueenVisit? Visit(Queen q)
    {
        if(_net is not {IsAlive:true,LeadsResidentMotion:false} n || n.LeadsEnemyActions!=n.DrivesCombat ||
           PassageRoom<=0 || q is not {destroyed:false,life:>0,_level:{map:{},destroyed:false,boss:{} active} l} ||
           !SameNativeProxy(active,q) || QueenReplySeat(n,q) is not {} seat || seat.MotionOwner!=0 ||
           !seat.World.SameGrid(CurrentNativeWorld(l)) || !n.DrivesCombat &&
           (n.LocalSeat!=seat || n.MobLease(seat.Owner)<=0 || !CombatSourceOnThisFloor()))return null;
        int id=MobSync.ApiTryGetSyncId(q);
        if(id is <=0 or >10000000 || !SameNativeProxy(q,MobSync.ApiTryGetMobBySyncId(id)))return null;
        if(queenVisit is {} old && (old.Net!=n || old.Id!=id || old.Run!=actorEpoch || old.Seat!=seat ||
           old.Room!=PassageRoom || !SameNativeProxy(q,old.Boss)))queenVisit=null;
        if(queenVisit is {} check)
            for(int peer=1;peer<=PartyLimits.MaxPlayers;peer++)
                if(peer!=n.id && seat.Contains(peer) && check.Leases[peer]!=n.MobLease(peer))
                {queenVisit=null;break;}
        return queenVisit??=new(n,q,actorEpoch,seat,id,PassageRoom);
    }

    private bool VisitorPeer(QueenVisit r,int peer,out dc.Entity actor)
    {
        var n=r.Net;
        actor=null!;
        if(!n.DrivesCombat || n.id!=r.Seat.Owner || peer==n.id || !r.Seat.Contains(peer) ||
           r.Leases[peer]<=0 || r.Leases[peer]!=n.MobLease(peer) ||
           n.IsHost && (!ConfirmedSeatMember(n,r.Seat,peer) || IsKnownPeerWorldDivergent(n,peer)) ||
           MobSync.RemoteDrainActor(peer) is not {destroyed:false,life:>0} remote ||
           IsEntityDownedForCombat(remote) || !SameNativeProxy(remote._level,r.Boss._level))return false;
        actor=remote;
        return true;
    }

    private static bool VisitorClose(Queen q,dc.Entity h,int cells)=>
        Math.Abs((q.cx+q.xr)-(h.cx+h.xr))<=cells && Math.Abs((q.cy+q.yr)-(h.cy+h.yr))<=7;

    internal static bool IsOwnAttackDevice(dc.Entity? source) =>
        source is (Grenade or Active or Pet or dc.en.pet.PetMob) &&
        me is {destroyed:false,_level:{destroyed:false} level} &&
        SameNativeProxy(source.parent,me) && SameNativeProxy(source._level,level);

    internal string? VisitorSource(Queen q,AttackData a,int id,int generation)
    {
        if(_localFakeDead || me is not {destroyed:false,life:>0} || a.source is not {} source ||
           !SameNativeProxy(source._level,q._level) || Visit(q) is not {Net.DrivesCombat:false} r ||
           r.Id!=id || r.Seat.World.Generation!=generation)return null;
        QueenSource kind;
        if(SameNativeProxy(source,me))
            kind=QueenOrigin.Hero(a.hasTag(17),a.carrier!=null,a.hasTag(14),a.hasTag(18),a.hasTag(29));
        else if(!IsOwnAttackDevice(source))return null;
        else kind=source switch
        {
            Active=>QueenSource.Active, Pet or dc.en.pet.PetMob=>QueenSource.Pet,
            Grenade=>QueenSource.Grenade,_=>QueenSource.None
        };
        return kind==QueenSource.None?null:new QueenOrigin(r.Run,r.Seat.Epoch,r.Seat.Owner,kind).Wire;
    }

    internal QueenSource VisitorCredit(Queen q,string? token,int id,int peer,int generation,int serial)
    {
        if(Visit(q) is not {} r || r.Id!=id || generation!=r.Seat.World.Generation ||
           !VisitorPeer(r,peer,out var remote))return default;
        var kind=QueenOrigin.Read(token,r.Run,r.Seat.Epoch,r.Seat.Owner);
        if(kind==QueenSource.None || (kind is QueenSource.Melee or >=QueenSource.Stomp &&
           !VisitorClose(q,remote,11)) || !r.Book.Credit(peer,serial))return default;
        return kind;
    }

    internal void ArmQueenGuard(Queen q,long seq)=>Visit(q)?.Book.Arm(seq,Environment.TickCount64);

    internal bool VisitorContact(Queen q,QueenNotice kind)
    {
        return Visit(q) is {Net.DrivesCombat:false} r && SendQueenNotice(r,kind);
    }

    private bool SendQueenNotice(QueenVisit r,QueenNotice kind)
    {
        var q=r.Boss;
        var n=r.Net;
        if(n.DrivesCombat || me is not {destroyed:false,life:>0} || _localFakeDead ||
           !VisitorClose(q,me,10) || queenVisitSerial>=10000000 ||
           new QueenPoint((q.cx+q.xr)*24,(q.cy+q.yr)*24).Pack() is not int spot)return false;
        int guard=kind==QueenNotice.Block?r.Book.Guard:0;
        if(kind==QueenNotice.Block && !r.Book.Consume(guard,Environment.TickCount64))return false;
        var message=new QueenSignal(r.Run,r.Seat.Epoch,r.Seat.Owner,r.Seat.World.Generation,r.Id,
            n.id,++queenVisitSerial,kind,guard,spot);
        n.SendTogether(message.Wire);
#if TOGETHER_QA
        QaVisit(q,"send",n.id,message.Serial,kind.ToString(),guard);
#endif
        return true;
    }

    private void ReceiveQueenVisitor(NetNode n,int sender,string[] fields)
    {
        if(!n.DrivesCombat || me?._level?.boss is not Queen q || Visit(q) is not {} r || n!=r.Net ||
           !QueenSignal.Read(fields,sender,r.Run,r.Seat,r.Id,out var signal) ||
           !VisitorPeer(r,sender,out var source) || !VisitorClose(q,source,11) ||
           !QueenPoint.Read(signal.Spot,q._level.map.wid,q._level.map.hei,out var at) ||
           Math.Abs(at.X-(q.cx+q.xr)*24)>4*24 || Math.Abs(at.Y-(q.cy+q.yr)*24)>3*24 ||
           !r.Book.Notice(sender,signal.Serial) || q.get_isInCutScreenPhase())return;
        long now=Environment.TickCount64;
        if(signal.Kind==QueenNotice.Swing)r.SeenSwing[sender]=now;
        else if(signal.Kind==QueenNotice.Block)
        {
            if(!q.hasAffect(100) || q.parrySkill is not {chargeF:>0} || !r.Book.Consume(signal.Guard,now) ||
               !MobSync.AcceptVisitorBlock(q,source))return;
        }
        else if(signal.Kind==QueenNotice.Stomp && !MobSync.AcceptVisitorStomp(q))return;
#if TOGETHER_QA
        QaVisit(q,"recv",sender,signal.Serial,signal.Kind.ToString(),signal.Guard);
#endif
    }

    internal bool TakeQueenSwing(Queen q,int peer)
    {
        if(Visit(q) is not {} r || !VisitorPeer(r,peer,out var source) || !VisitorClose(q,source,11) ||
           r.SeenSwing[peer]<=0 || Environment.TickCount64-r.SeenSwing[peer] is <0 or >145)return false;
        r.SeenSwing[peer]=0;
        return true;
    }

    private static bool VisitorSwing(Queen q,Hero h)
    {
        var wm=h.weaponsManager;
        if(!VisitorClose(q,h,10) || q.parrySkill==null || MobSync.QueenActionPhase(q)%2==0 || q.hasAffect(100) ||
           wm==null || !wm.hasChargingWeapon() || wm.findChargingWeapon() is not {item:{} item} w ||
           !item.isGroup(4) || !w.isPlayingAttackAnim())return false;
        // #8747 PC969-970 accepts weapons with no current area.
        int i=w.get_cycle();
        if(w.areas is not {} list || i<0 || i>=list.length ||
           list.getDyn(i) is not dc.tool.Area a)return true;
        double left=a.x,top=a.y;
        if(a.relativeTo is {} relative)
        {
            if(relative.destroyed || !SameNativeProxy(relative._level,q._level))return false;
            left=(relative.cx+relative.xr)*24+relative.dir*a.x;
            top=(relative.cy+relative.yr)*24-relative.hei*.5+a.y;
        }
        return QueenVisitBook.InWeaponArea(left-(q.cx+q.xr)*24,top-(q.cy+q.yr)*24+q.hei*.5,
            a.widPx,a.heiPx,a.isCircle,q.radius,q.hei,q.useRectHitbox);
    }

    private void TickQueenVisitor(NetNode n,long now)
    {
        if(me?._level?.boss is not Queen q || Visit(q) is not {} r)
        {queenVisit=null;SweepQueenArrows(null,now);return;}
        if(!n.DrivesCombat && now>=r.NextTable)
        {
            r.NextTable=now+120;
            r.TablePhase=MobSync.VisitorQueenTable(q,r.TablePhase);
        }
        TickQueenInventory(r,now);
        TickQueenArrows(r,now);
        if(!n.DrivesCombat && !_localFakeDead && me is {destroyed:false,life:>0} &&
           now>=r.NextSwing && VisitorSwing(q,me))
        {
            r.NextSwing=now+65;
            SendQueenNotice(r,QueenNotice.Swing);
        }
    }
#if TOGETHER_QA
    internal void QaVisit(Queen q,string step,int peer,int serial,string action,int guard,int? beforeMelee=null)
    {
        if(!QrLive(q))return;
        QrLog("visitor",new {step,peer,serial,action,guard,beforeMelee,q.attackReceivedMemory.melee,
            q.attackReceivedMemory.ranged,q.attackReceivedMemory.grenade,q.life});
    }
#endif
}
