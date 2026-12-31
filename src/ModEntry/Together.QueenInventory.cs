using dc.en;
using dc.en.mob.boss;
using dc.en.pet;
using dc.hl.types;
using ModCore.Utilities;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // No local gameplay body is constructed from the wire. Only the
    // originating player retains a native reference, uid and actual item.
    internal sealed class QueenOffer(Queen boss,QueenPick key,dc.Entity? obj,dc.tool.InventItem? item)
    {
        internal readonly Queen Boss=boss;
        internal readonly QueenPick Key=key;
        internal readonly dc.Entity? Device=obj;
        internal readonly dc.tool.InventItem? Item=item;
        internal readonly int Uid=obj?.__uid??0;
        internal readonly int ItemId=item?.permanentId??0;
        internal readonly dc.tool.InventItem? Equipped=obj is Pet or PetMob && item!=null
            ?me?.inventory?.getByPermanentId(item.permanentId):null;
        internal long At;
        internal QueenPoint Center;
        internal bool Touch;
        internal int Marker,Guard,Confirmed;
    }
    private int queenObjectSerial;

    private static QueenPoint QueenCenter(dc.Entity e)=>
        new((e.cx+e.xr)*24,(e.cy+e.yr)*24-e.hei*.5);

    private static QueenObject QueenType(dc.Entity e)=>e switch
    {
        Grenade {isMinorGrenade:false}=>QueenObject.Grenade,Active {life:>0}=>QueenObject.Turret,
        Owl {life:>0}=>QueenObject.Owl,Pet {life:>0}=>QueenObject.Pet,
        PetMob {life:>0}=>QueenObject.PetMob,_=>default
    };

    private static dc.tool.InventItem? QueenItem(dc.Entity e)=>e switch
    {
        Active t=>t.item,Pet p=>p.item,PetMob p=>p.item,dc.en.gr.GrenadeSkill g=>g.item,_=>null
    };

    // #4603 equips a PetBuff with the same permanentId immediately after
    // #23118 hands the *base* item to the pet. #13371 swaps it back on
    // depop. Keep both exact objects until the authoritative release.
    private static bool QueenPetPair(dc.tool.InventItem? original,dc.tool.InventItem? worn)
    {
        if(original==null || worn==null || original.permanentId!=worn.permanentId)return false;
        if(SameNativeProxy(original,worn))return true;
        return original.hasTag("Pet".AsHaxeString()) && worn.hasTag("PetBuff".AsHaxeString()) &&
            original._itemData?.commonProps?.item is {} other && other.ToString()==worn.getItemKind()?.ToString();
    }

    private bool OwnsQueenDevice(QueenVisit r,QueenOffer offer)
    {
        if(r.Net.DrivesCombat || r.Net.id!=offer.Key.Peer || _localFakeDead ||
           me is not {destroyed:false,life:>0} || offer.Device is not {destroyed:false,initDone:true} e ||
           !SameNativeProxy(me,e.parent) || e.__uid!=offer.Uid || !SameNativeProxy(e._level,r.Boss._level) ||
           !SameNativeProxy(r.Boss,offer.Boss) || QueenType(e)!=offer.Key.Kind ||
           !devices.TryGetValue(e,out var v) || v.ReflectedKind!=0 || v.Id!=offer.Key.Visual ||
           !SameNativeProxy(offer.Item,QueenItem(e)) || (offer.Item?.permanentId??0)!=offer.ItemId)return false;
        return offer.Key.Skill!="killPet" || me.inventory!=null && QueenPetPair(offer.Item,offer.Equipped) &&
            SameNativeProxy(offer.Equipped,me.inventory.getByPermanentId(offer.ItemId));
    }

    private bool RemoteQueenVisual(QueenOffer offer,QueenPoint at,long now)
    {
        if(!displays.TryGetValue((offer.Key.Peer,offer.Key.Visual),out var v) ||
           v.Scope!=CurrentWorldScope || v.ReflectedKind!=0 || now-v.Updated is <0 or >560 ||
           v.State.Id!=offer.Key.Visual || string.IsNullOrEmpty(v.State.Group))return false;
        return Math.Abs(v.State.X-at.X)<=96 && Math.Abs(v.State.Y-at.Y)<=96;
    }

    private void TickQueenInventory(QueenVisit r,long now)
    {
        if(now<r.NextDevice)return;
        r.NextDevice=now+35;
        foreach(var (key,offer) in r.Offers.ToArray())
            if(now-offer.At>850 || offer.Device!=null && !OwnsQueenDevice(r,offer))
                r.Offers.Remove(key);
        var q=r.Boss;
        if(r.Net.DrivesCombat || _localFakeDead || MobSync.QueenActionPhase(q)%2==0 ||
           q._level.entitiesByClass is not {} table)return;
        // Both classes are scanned by Queen.choseDefensiveMove #8748.
        void Pets(int index)
        {
            if(table.get(index) is not ArrayObj entries)return;
            for(int i=0;i<entries.length && i<32;i++)
                if(entries.getDyn(i) is dc.Entity {destroyed:false,life:>0} e &&
                   e is Pet or PetMob && SameNativeProxy(e.parent,me))TrackThrown(e);
        }
        Pets(48197);Pets(35936);
        int emitted=0;
        foreach(var (obj,view) in devices)
        {
            if(emitted>=12 || queenObjectSerial>=10000000)break;
            if(obj.destroyed || !SameNativeProxy(me,obj.parent) || view.ReflectedKind!=0 ||
               QueenType(obj)==default || !SameNativeProxy(obj._level,q._level))continue;
            var key=new QueenPick(r.Net.id,view.Id,QueenType(obj));
            if(!key.Valid)continue;
            bool known=r.Offers.TryGetValue(key,out var row);
            row??=new(q,key,obj,QueenItem(obj));
            if(!OwnsQueenDevice(r,row))continue;
            bool held=row.Guard>0;
            if(!held && known && now-row.At<(obj is Grenade?40:120))continue;
            var center=QueenCenter(obj);
            int direction=0;
            bool touch=false;
            if(obj is Grenade g)
            {
                if(!double.IsFinite(g.dx))continue;
                direction=Math.Sign(g.dx);
                touch=q.disableGrenadeSkill?.getTouchingAreaFor(g)!=null;
                if(!held && (!touch || direction!=(center.X>QueenCenter(q).X?-1:1)))continue;
            }
            if(obj is Active t)touch=q.destroyTurretAttack?.getTouchingAreaFor(t)!=null;
            int variant=obj is Owl?(QueenCenter(me).X<center.X?2:1):0;
            if(!center.Inside(q._level.map.wid,q._level.map.hei) ||
               center.PackIndexed(variant) is not int encoded || QueenCenter(q).Pack() is not int spot ||
               Math.Abs(QueenCenter(q).X-center.X)>48*24 || Math.Abs(QueenCenter(q).Y-center.Y)>24*24)continue;
            // Send the real visual first, including a recently thrown grenade.
            PublishVisual(r.Net,view,obj,now);
            if(view.Scope!=CurrentWorldScope || view.Last==null)continue;
            row.Touch=touch;
            row.At=now;
            row.Marker=encoded;
            row.Center=center;
            r.Offers[key]=row;
            var msg=new QueenProp(r.Run,r.Seat.Epoch,r.Seat.Owner,r.Seat.World.Generation,r.Id,
                ++queenObjectSerial,key,encoded,direction,touch,row.Guard,spot);
            r.Net.SendTogether(msg.Wire);
            emitted++;
#if TOGETHER_QA
            if(!known)QaQueenPick(row,"offer");
#endif
        }
    }

    private void ReceiveQueenObject(NetNode n,int sender,string[] p)
    {
        if(!n.DrivesCombat || me?._level?.boss is not Queen q || Visit(q) is not {} r || n!=r.Net ||
           !VisitorPeer(r,sender,out _) || !QueenProp.Read(p,r.Run,r.Seat,r.Id,sender,out var packet) ||
           packet.Serial<=r.VisualSerial[sender] || q.get_isInCutScreenPhase())return;
        var map=q._level.map;
        if(!QueenPoint.ReadIndexed(packet.Packed,map.wid,map.hei,out var point,out _) ||
           !QueenPoint.Read(packet.Anchor,map.wid,map.hei,out var anchor) ||
           Math.Abs(QueenCenter(q).X-anchor.X)>5*24 || Math.Abs(QueenCenter(q).Y-anchor.Y)>4*24 ||
           Math.Abs(anchor.X-point.X)>48*24 || Math.Abs(anchor.Y-point.Y)>24*24 ||
           packet.Guard==0 && packet.Pick.Kind==QueenObject.Grenade &&
           (packet.Heading!=(point.X>anchor.X?-1:1) || Math.Abs(point.X-anchor.X)>12*24 ||
            Math.Abs(point.Y-anchor.Y)>6*24))return;
        var key=packet.Pick;
        bool known=r.Offers.TryGetValue(key,out var row);
        if(!known && (r.Offers.Count>=48 || packet.Guard>0))return;
        row??=new(q,key,null,null);
        long now=Environment.TickCount64;
        if(!RemoteQueenVisual(row,point,now) || packet.Guard!=0 && packet.Guard!=row.Guard ||
           row.Confirmed>0 && row.Confirmed!=packet.Guard || row.Guard!=0 &&
           (Math.Abs(row.Center.X-point.X)>14*24 || Math.Abs(row.Center.Y-point.Y)>8*24))return;
        r.VisualSerial[sender]=packet.Serial;
        row.Center=point;
        row.At=now;
        row.Marker=packet.Packed;
        row.Touch=packet.Touching;
        row.Confirmed=packet.Guard;
        r.Offers[key]=row;
#if TOGETHER_QA
        if(!known)QaQueenPick(row,"seen");
#endif
    }

    internal bool CurrentQueenOffer(QueenOffer row,bool committed=false)
    {
        if(Visit(row.Boss) is not {} r || !r.Offers.TryGetValue(row.Key,out var old) || old!=row)return false;
        long now=Environment.TickCount64;
        if(now-row.At is <0 or >580)return false;
        if(!r.Net.DrivesCombat)return OwnsQueenDevice(r,row);
        return (!committed || row.Guard>0 && row.Guard==row.Confirmed) &&
            VisitorPeer(r,row.Key.Peer,out _) && RemoteQueenVisual(row,row.Center,now);
    }

    internal QueenOffer? ChooseQueenObject(Queen q,string skill)
    {
        if(Visit(q) is not {Net.DrivesCombat:true} r || q.nemesisTarget is not {destroyed:false,life:>0} hero)
            return null;
        long now=Environment.TickCount64;
        foreach(var row in r.Offers.Values.OrderBy(v=>v.Key.Kind==QueenObject.PetMob?1:0))
        {
            if(row.Key.Skill!=skill || row.Guard>0 || now-row.At>(skill=="disableGrenade"?165:355) ||
               !CurrentQueenOffer(row))continue;
            if(skill=="destroyTurret")
            {
                var info=q.getOldSkillInfos(q.destroyTurretAttack.id);
                if(info?.props?.distance is not double distance ||
                   !QueenProp.Turret(QueenCenter(q),QueenCenter(hero),row.Center,distance))continue;
            }
            return row;
        }
        return null;
    }

    internal QueenOffer? BindQueenObject(Queen q,QueenPick pick,QueenPoint point,int sequence)
    {
        if(Visit(q) is not {Net.DrivesCombat:false} r || r.Net.id!=pick.Peer ||
           !r.Offers.TryGetValue(pick,out var row) || !CurrentQueenOffer(row) || row.Guard!=0 ||
           sequence is <=0 or >10000000 || Math.Abs(row.Center.X-point.X)>5*24 ||
           Math.Abs(row.Center.Y-point.Y)>4*24)return null;
        row.Guard=sequence;
        r.NextDevice=0;
#if TOGETHER_QA
        QaQueenPick(row,"bound");
#endif
        return row;
    }

    internal void EndQueenOffer(QueenOffer row)
    {
        if(queenVisit is {} r && r.Offers.TryGetValue(row.Key,out var current) && current==row)
            r.Offers.Remove(row.Key);
    }

#if TOGETHER_QA
    internal void QaQueenPick(QueenOffer row,string stage)
    {
        if(!QrLive(row.Boss))return;
        QrLog("pick",new {stage,owner=row.Key.Peer,visual=row.Key.Visual,skill=row.Key.Skill,uid=row.Uid,
            guard=row.Guard,ack=row.Confirmed,x=row.Center.X,y=row.Center.Y,touch=row.Touch});
    }
#endif
}
