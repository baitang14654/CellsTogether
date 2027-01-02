using dc;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.zdoor;
using dc.en.loot;
using dc.pr;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // The owner supplies short-lived facts about nearby native items, never
    // inventory counts, a reward choice or a grant. The room host still owns
    // the receipt, existing key stock, participant list and one-use tickets.
    private sealed record FloorItem(CombatSeat Seat,long Lease,long Seen,string Kind,bool Moving);
    private readonly Dictionary<WorldPickups.Site,FloorItem> floorItems=[];
    private long nextItemSurvey;
    private readonly long[] surveyWindow=new long[PartyLimits.Slots];
    private readonly int[] surveyCount=new int[PartyLimits.Slots];

    private void SurveyFloor(NetNode n, Level here,long now)
    {
        if(n.IsHost || now<nextItemSurvey || !n.DrivesMap ||
            n.LocalSeat is not {MapDelegated:true} seat ||
            !seat.World.SameGrid(CurrentNativeWorld(here)) || here.entities is not {} all)return;
        nextItemSurvey=now+790;
        int announced=0;
        int seenRunes=0;
        for(int i=0;i<all.length && i<6000;i++)
        {
            if(all.getDyn(i) is not Entity {destroyed:false} e ||
                e is not (ItemDrop or UpgradeShrine or PreciousItem or LockedDoor or LockedDoorButton) ||
                !JoinReturnPoint.ValidCell(e.cx,e.cy))continue;
            bool nearby=me!=null && InSurveyRange(me.cx,me.cy,e.cx,e.cy);
            for(int player=2;!nearby && player<=PartyLimits.MaxPlayers;player++)
                if(player!=n.id && seat.Contains(player) && locations.TryGetValue(player,out var loc) &&
                    loc.Map==seat.World.Map && loc.Branch==seat.World.Branch && now-loc.Seen<3300 &&
                    InSurveyRange(loc.X,loc.Y,e.cx,e.cy))nearby=true;
            if(!nearby)continue;
            var door=e switch { LockedDoor d=>d,LockedDoorButton b=>b.door,_=>null };
            string type=door!=null?"door":"key";
            string kind=door?.keyKind?.ToString()??WorldKeyKind(e);
            if(door==null && TogetherRules.RoomRuneBit(kind) is >0 and var flag)
            {
                // Do not starve a one-off rune behind a pile of 24 other items.
                if(((seenRunes|guestRoomRuneMask)&flag)!=0 || IsRuneMirror(e))continue;
                seenRunes|=flag;
                type="rune";
            }
            else if(announced>=24)continue;
            else if(!TogetherRules.Keys.Contains(kind))
            {
                if(door!=null || !TogetherRules.Scroll(kind=Kind(ScrollItem(e))) || IsPersonalScrollEntity(e))continue;
                type="scroll";
            }
            if(type=="scroll" && AlreadyCollected(e) ||
               type=="key" && worldPickups.Get(CurrentWorldScope,type,e.cx,e.cy,kind)!=null)continue;
            n.SendTogether(FloorItemWire.Survey(actorEpoch,seat.Epoch,type,kind,e.cx,e.cy,e is ItemDrop));
            if(type!="rune")announced++;
        }
    }

    private static bool InSurveyRange(int px,int py,int x,int y)=>
        FloorItemWire.Near(px,py,x,y);

    private void ReceiveFloorItem(NetNode n,int sender,string[] p)
    {
        if(!n.IsHost || sender is <2 or >PartyLimits.MaxPlayers || assignments[sender] is not {} seat ||
           !FloorItemWire.FromOwner(p,sender,actorEpoch,seat,n.CombatPlayerLease(sender),observedTravelLeases[sender],out var report) ||
           !TryGetAuthorityPeer(n,sender,out var w,out _,out _,false) || !seat.World.SameGrid(w))return;
        var (type,kind,x,y,moving)=report;
        long now=Environment.TickCount64;
        if(now-surveyWindow[sender]>=1000)
        {
            surveyWindow[sender]=now;
            surveyCount[sender]=0;
            foreach(var item in floorItems.ToArray())
                if(now-item.Value.Seen>4000 || assignments[item.Value.Seat.MapOwner]!=item.Value.Seat)
                    floorItems.Remove(item.Key);
        }
        if(++surveyCount[sender]>56)return;
        bool near=false;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
            if(seat.Contains(peer) && TryGetAuthorityPeer(n,peer,out var grid,out int px,out int py,false) &&
                grid.SameGrid(w) && InSurveyRange(px,py,x,y)){near=true;break;}
        if(!near)return;
        if(type=="rune")
        {
            if(!IsKnownPeerWorldDivergent(n,sender) && FindAuthoritativeLevel(w,true)==null &&
               ConfirmedSeatMember(n,seat,sender))
                RecordRune(n,seat,sender,observedTravelLeases[sender],null,kind,moving?2:1,x,y,now);
            return;
        }
        var site=new WorldPickups.Site(FingerprintScope(w),type,x,y,kind);
        if(floorItems.Count<384 || floorItems.ContainsKey(site))
            floorItems[site]=new(seat,observedTravelLeases[sender],now,kind,moving);
    }

    private KnownPickup? FindFloorItem(string type,string kind,NativeWorldWitness world,int x,int y,
        int px,int py,bool dynamic)
    {
        bool rift=SidePassage.RiftScroll(world.Map,type,dynamic,x,y);
        if(_net is not {IsHost:true} n || floorItems.Count==0 ||
           !rift && (!DynamicDrop.WithinReach(px,py,x,y) || !JoinReturnPoint.ValidCell(x,y)) ||
           FindAuthoritativeLevel(world,true)!=null)return null;
        string scope=FingerprintScope(world);
        long now=Environment.TickCount64;
        KnownPickup? best=null;
        long nearest=long.MaxValue;
        foreach(var (site,entry) in floorItems)
        {
            int owner=entry.Seat.MapOwner;
            if(site.Type!=type || site.Scope!=scope || kind!=entry.Kind ||
                !entry.Seat.World.SameGrid(world) || entry.Seat!=assignments[owner] ||
                n.CombatPlayerLease(owner)!=entry.Lease || now-entry.Seen>3200 ||
                !DynamicDrop.WithinReach(px,py,site.X,site.Y))continue;
            if(rift)
            {
                if(entry.Moving && worldPickups.Scroll(scope,-1,-1)==null)
                    return new(kind,null,world,site.X,site.Y,true);
                continue;
            }
            long dist=System.Math.Abs((long)site.X-x)+System.Math.Abs((long)site.Y-y);
            if(dist>=nearest || dist>0 && type!="door" && (!dynamic || !entry.Moving ||
                !DynamicDrop.InRange(site.X,site.Y,x,y)))continue;
            if(type=="scroll" && worldPickups.InScope(scope).Any(r=>r.Type=="scroll" && r.X==site.X && r.Y==site.Y) ||
               type=="key" && worldPickups.Get(scope,type,site.X,site.Y,kind)!=null)continue;
            best=new(kind,null,world,site.X,site.Y,entry.Moving);
            nearest=dist;
        }
        return best;
    }
}
