using dc;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly RuneExchange<Entity> groundRunes=new();
    private readonly Dictionary<string,(RuneOffer Offer,long Seen)> visibleRunes=[];
    private readonly Dictionary<string,(int X,int Y,long Until,long Next)> runeTouches=[];
    private readonly List<Entity> runeMirrors=[];
    private readonly Dictionary<string,long> retiredRunes=[];
    private readonly Dictionary<(int Peer,string Key),RuneHandoff> runeHandoffs=[];
    private readonly HashSet<string> placedRunes=[];
    private long nextRuneScan,visibleRuneSeat;
    private Level? runeLevel;
    private bool IsRuneMirror(Entity e)=>runeMirrors.Any(m=>SameNativeProxy(m,e));

    private void ResetRuneExchange()
    {
        personalGates.Clear();
        defeatedGates.Clear();
        groundRunes.Reset();
        runeScenes.Reset();
        runeHandoffs.Clear();
        roomDetailScope="";
        ResetVisibleRunes();
    }

    private void ResetVisibleRunes()
    {
        foreach(var e in runeMirrors)
            if(!e.destroyed && e._level is {destroyed:false})e.destroy();
        runeMirrors.Clear();
        visibleRunes.Clear();
        retiredRunes.Clear();
        placedRunes.Clear();
        runeTouches.Clear();
        runeScenes.ClearFloor();
        visibleRuneSeat=nextRuneScan=0;
        runeLevel=null;
    }

    private void PrepareRuneLevel(Level level,CombatSeat? group)
    {
        if(roomDetailScope!=CurrentWorldScope)ResetRoomDetails(CurrentWorldScope);
        if(!SameNativeProxy(runeLevel,level))
        {
            ResetVisibleRunes();
            runeLevel=level;
        }
        if(group==null || visibleRuneSeat==group.Epoch)return;
        // A membership change rotates all tickets. A click just before a seat
        // arrives can still bind to a new ticket on the same level, in reach.
        visibleRunes.Clear();
        retiredRunes.Clear();
        placedRunes.Clear();
        visibleRuneSeat=group.Epoch;
        nextRuneScan=0;
    }

    private bool RequestSharedRune(Entity entity)
    {
        if(_net is not {IsAlive:true,IsHost:false} n || !LobbySession._inActualRun ||
           me?._level is not {destroyed:false} level || !SameNativeProxy(level,entity._level))return false;
        string key=NativeRuneGroundKey(entity);
        if(!TogetherRules.SharedRune(key))return false;
        if(IsRemoteKingTransitionActive || _localFakeDead || IsRecoveryBarrierBlocking(n) ||
           (guestRoomRuneMask&TogetherRules.RoomRuneBit(key))!=0)return true;
        PrepareRuneLevel(level,n.LocalSeat);
        long now=Environment.TickCount64;
        if(!runeTouches.TryGetValue(key,out var touch) || now>=touch.Until)
        {
            runeTouches[key]=(entity.cx,entity.cy,now+4800,0);
            nextItemSurvey=nextRuneScan=0;
            TrySendRuneTouch(n,key,now);
        }
        return true;
    }

    private void TrySendRuneTouch(NetNode n,string key,long now)
    {
        if(!runeTouches.TryGetValue(key,out var touch) || now<touch.Next)return;
        if(now>=touch.Until || me is not {destroyed:false,life:>0} hero || _localFakeDead ||
           !DynamicDrop.WithinReach(hero.cx,hero.cy,touch.X,touch.Y))
        {runeTouches.Remove(key);return;}
        if(!visibleRunes.TryGetValue(key,out var row) || row.Offer.Run!=actorEpoch || now-row.Seen>3200 ||
           n.LocalSeat is not {} seat || seat.Epoch!=row.Offer.Seat || !seat.Contains(n.id) ||
           !seat.World.SameGrid(CurrentNativeWorld(hero._level)) ||
           !DynamicDrop.WithinReach(hero.cx,hero.cy,row.Offer.X,row.Offer.Y) ||
           !TryGetCurrentVisibilityContext(out var map,out var branch))return;
        runeTouches[key]=(touch.X,touch.Y,touch.Until,now+420);
        SendCurrentTravelLocation(n,map,branch);
        runeScenes.Submit(row.Offer);
        n.SendTogether(row.Offer.Take());
    }

    private void SendToRuneFloor(NetNode n,CombatSeat group,string message)
    {
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if(group.Contains(id) && ConfirmedSeatMember(n,group,id))n.SendTogetherTo(id,message);
    }

    private void RecordRune(NetNode n,CombatSeat seat,int source,long lease,Entity? entity,
        string key,int kind,int x,int y,long now)
    {
        if(groundRunes.Observe(actorEpoch,seat,source,lease,entity,key,kind,x,y,hostRoomRuneMask,now) is {} row)
        {
            nextRuneScan=System.Math.Min(nextRuneScan,now+550);
            for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                if(seat.Contains(peer) && ConfirmedSeatMember(n,seat,peer))
                    runeHandoffs[(peer,key)]=new(row.Offer,seat,peer,n.CombatPlayerLease(peer),now);
            SendToRuneFloor(n,seat,row.Offer.Encode());
        }
    }

    private static Dictionary<string,List<Entity>>? ScanRunes(Level level)
    {
        if(level.entities is not {} list)return null;
        Dictionary<string,List<Entity>>? result=null;
        for(int i=0;i<list.length;i++)
        {
            if(list.getDyn(i) is not Entity {destroyed:false} e || e is not (ItemDrop or PreciousItem))continue;
            string key=NativeRuneGroundKey(e);
            if(!TogetherRules.SharedRune(key))continue;
            result??=[];
            if(!result.TryGetValue(key,out var items))result[key]=items=[];
            items.Add(e);
        }
        return result;
    }

    // A local elite death and the remote snapshot can arrive in either order.
    // Reconcile even a previously bound ticket, including both native loot types.
    private Entity? MergeRuneCopies(List<Entity> items,bool consumed,int kind,int x,int y)
    {
        Entity? best=null;
        long distance=long.MaxValue;
        if(!consumed)foreach(var e in items)
        {
            long d=System.Math.Abs((long)e.cx-x)+System.Math.Abs((long)e.cy-y);
            if(best!=null && !RuneExchange<Entity>.Prefer(IsRuneMirror(e),IsRuneMirror(best),
                RuneDropKind(e),RuneDropKind(best),kind,d,distance))continue;
            best=e;
            distance=d;
        }
        foreach(var e in items)
            if(!e.destroyed && (best==null || !SameNativeProxy(e,best)))e.destroy();
        return best;
    }

    private void TickGroundRunes(NetNode n,Level level,long now)
    {
        if(actorEpoch<=0 || personalNet!=n)return;
        if(now<nextRuneScan && runeTouches.Count==0 &&
           (n.IsHost || SameNativeProxy(runeLevel,level) && n.LocalSeat?.Epoch==visibleRuneSeat))return;
        if(!SyncTraversalScope())return;
        if(!n.IsHost)
        {
            PrepareRuneLevel(level,n.LocalSeat);
            if(runeTouches.Count!=0)foreach(var key in runeTouches.Keys.ToArray())TrySendRuneTouch(n,key,now);
        }
        if(now<nextRuneScan)return;
        nextRuneScan=now+550;
        if(!n.IsHost)
        {
            ReconcileGuestRunes(n,level,now);
            if(visibleRunes.Count==0 && runeTouches.Count==0 && runeMirrors.Count==0)nextRuneScan=now+3900;
            return;
        }
        if(runeHandoffs.Count>0)TransferGroundRunes(n,now);
        if(!groundRunes.All.Any() && runeHandoffs.Count==0)nextRuneScan=now+2400;

        // Scan once per distinct physical level, even with several visitors.
        long first=0,second=0;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
        {
            if(assignments[peer] is not {MapOwner:1} group || group.Epoch==first || group.Epoch==second ||
               !ConfirmedSeatMember(n,group,peer) || FindAuthoritativeLevel(group.World,true) is not {} floor)continue;
            if(first==0)first=group.Epoch;else second=group.Epoch;
            if(ScanRunes(floor) is not {} runes)continue;
            foreach(var (key,items) in runes)
            {
                bool owned=(hostRoomRuneMask&TogetherRules.RoomRuneBit(key))!=0;
                if(MergeRuneCopies(items,owned,0,items[0].cx,items[0].cy) is {} e)
                    RecordRune(n,group,1,0,e,key,RuneDropKind(e),e.cx,e.cy,now);
            }
        }
        foreach(var row in groundRunes.All.ToArray())
        {
            var ticket=row.Offer;
            if((hostRoomRuneMask&TogetherRules.RoomRuneBit(ticket.Key))==0 &&
               (row.Group.MapDelegated ? now-row.Seen<=3200 && ConfirmedSeatMember(n,row.Group,row.Group.MapOwner)
                 && n.CombatPlayerLease(row.Group.MapOwner)==row.Lease : row.Seen==now))continue;
            groundRunes.Forget(row);
            SendToRuneFloor(n,row.Group,ticket.Close());
        }
    }

    private void ReconcileGuestRunes(NetNode n,Level level,long now)
    {
        if(n.LocalSeat is not {} seat || !seat.World.SameGrid(CurrentNativeWorld(level)) ||
           !seat.Contains(n.id))return;
        foreach(var (key,row) in visibleRunes.ToArray())
            if(now-row.Seen>3800 || (guestRoomRuneMask&TogetherRules.RoomRuneBit(key))!=0)
            {
                visibleRunes.Remove(key);
                runeTouches.Remove(key);
            }
        var native=ScanRunes(level);
        if(native!=null)foreach(var (key,items) in native)
        {
            bool owned=(guestRoomRuneMask&TogetherRules.RoomRuneBit(key))!=0;
            bool known=visibleRunes.TryGetValue(key,out var row);
            var t=row.Offer;
            bool revoked=!known && seat.MapOwner!=n.id && retiredRunes.ContainsKey(key);
            if(MergeRuneCopies(items,owned || revoked,t.Kind,t.X,t.Y) is not {} best)continue;
            if(!known || seat.MapOwner==n.id)
            {
                if(IsRuneMirror(best))best.destroy();
                continue;
            }
            if(System.Math.Abs((long)best.cx-t.X)>2 || System.Math.Abs((long)best.cy-t.Y)>2)
                best.setPosCase(t.X,t.Y,null,null);
        }
        runeMirrors.RemoveAll(m=>m.destroyed);
        if(seat.MapOwner==n.id)return; // the surveyor never manufactures its own evidence
        foreach(var (key,row) in visibleRunes)
        {
            if(native?.ContainsKey(key)==true)continue;
            if(PlaceRune(level,row.Offer) is {} mirror)runeMirrors.Add(mirror);
        }
    }

    private static bool RuneInside(Level level,RuneOffer t) =>
        level is {destroyed:false,map:{} map} && JoinReturnPoint.ValidCell(t.X,t.Y) &&
        t.X<map.wid && t.Y<map.hei;

    private static Entity? PlaceRune(Level level,RuneOffer t)
    {
        if(level.entities==null || !RuneInside(level,t))return null;
        var item=InventItem.Class.fromItem(t.Key.AsHaxeString(),null);
        if(item?._itemData==null)return null;
        if(t.Kind==1)
        {
            var loot=new PreciousItem(level,t.X,t.Y,item);
            loot.init();
            return loot;
        }
        var drop=new ItemDrop(level,t.X,t.Y,item,true,Ref<bool>.Null);
        drop.init();
        return drop;
    }

    private bool RestoreRuneObject(Level level,RuneOffer t)
    {
        if(!RuneInside(level,t))return false;
        if(ScanRunes(level)?.GetValueOrDefault(t.Key) is {} found &&
           MergeRuneCopies(found,false,t.Kind,t.X,t.Y) is {} keep)
        {
            // Only the server's explicit takeover can promote a former mirror.
            runeMirrors.RemoveAll(e=>SameNativeProxy(e,keep));
            return true;
        }
        return PlaceRune(level,t)!=null;
    }

    private void TransferGroundRunes(NetNode n,long now)
    {
        foreach(var ((peer,key),proof) in runeHandoffs.ToArray())
        {
            var lease=n.CombatPlayerLease(peer);
            if(proof.Lease!=lease || now-proof.Seen>RuneHandoff.Window ||
               actorEpoch!=proof.Drop.Run || (hostRoomRuneMask&TogetherRules.RoomRuneBit(key))!=0)
            {runeHandoffs.Remove((peer,key));continue;}
            if(assignments[peer] is not {} group ||
               proof.Transfer(actorEpoch,group,peer,lease,hostRoomRuneMask,now) is not {} transfer ||
               !ConfirmedSeatMember(n,group,peer) || IsKnownPeerWorldDivergent(n,peer))continue;
            if(group.MapDelegated)
            {
                if(ConfirmedSeatMember(n,group,group.MapOwner) && FindAuthoritativeLevel(group.World,true)==null)
                    n.SendTogetherTo(group.MapOwner,transfer.Encode(handoff:true));
            }
            else if(FindAuthoritativeLevel(group.World,true) is {viewport:not null,fx:not null,lDisp:not null} floor &&
                    floor.game?.user?.itemMeta?.hasPermanentItem(key.AsHaxeString())==false &&
                    RestoreRuneObject(floor,transfer))
                runeHandoffs.Remove((peer,key));
        }
    }

    private void ReceiveGroundRune(NetNode n,int sender,string[] p)
    {
        if(actorEpoch<=0 || personalNet!=n || !SyncTraversalScope() ||
           me?._level is not {destroyed:false} here || here.game?.user?.itemMeta is not {} meta)return;
        long now=Environment.TickCount64;
        if(n.IsHost)
        {
            if(p[0]!="runeTake" || sender is <2 or >PartyLimits.MaxPlayers || assignments[sender] is not {} group ||
               !ConfirmedSeatMember(n,group,sender) || IsKnownPeerWorldDivergent(n,sender) ||
               !TryGetAuthorityPeer(n,sender,out var w,out int x,out int y) ||
               group.MapDelegated && !ConfirmedSeatMember(n,group,group.MapOwner))return;
            long lease=group.MapDelegated?n.CombatPlayerLease(group.MapOwner):0;
            if(groundRunes.Request(p,actorEpoch,group,lease,sender,w,x,y,now) is not {} entry)return;
            var floor=FindAuthoritativeLevel(w,true);
            var t=entry.Offer;
            if(entry.Native is {} drop ? floor==null || drop.destroyed || !SameNativeProxy(floor,drop._level) ||
               NativeRuneGroundKey(drop)!=t.Key || !DynamicDrop.WithinReach(x,y,drop.cx,drop.cy) :
               !group.MapDelegated || floor!=null)return;
            // Do not call the host hero's pickup/cinematic in a remote level.
            var key=t.Key.AsHaxeString();
            bool existed=meta.hasPermanentItem(key);
            if(!existed && (!meta.addPermanentItem(key) || !meta.hasPermanentItem(key)))return;
            groundRunes.Forget(entry);
            if(entry.Native is {destroyed:false} physical)physical.destroy();
            SendToRuneFloor(n,group,t.Close(sender));
            nextRoomRunePulse=0;
            TickAuthoritativeRunes(n);
            if(!existed)ShowRuneAcquired(t.Key);
            Logger.Information("[Together][Runes] consumed player={Id} key={Rune} floor={Grid} owner={Owner} token={Token}",
                sender,t.Key,w.Summary(),group.MapOwner,t.Token);
            return;
        }
        if(sender!=1 || n.LocalSeat is not {} seat || !seat.Contains(n.id) ||
           !seat.World.SameGrid(CurrentNativeWorld(here)))return;
        PrepareRuneLevel(here,seat);
        if(p[0]=="runePlace")
        {
            if(seat.MapDelegated && n.DrivesMap && seat.MapOwner==n.id && now-lastSeatAt<=3200 &&
               MayMergeNativeWorld(n) && !IsRemoteKingTransitionActive &&
               RuneOffer.Parse(p,actorEpoch,seat,out var transfer,handoff:true) &&
               !placedRunes.Contains(transfer.Key) && !retiredRunes.ContainsKey(transfer.Key) &&
               !visibleRunes.ContainsKey(transfer.Key) &&
               (guestRoomRuneMask&TogetherRules.RoomRuneBit(transfer.Key))==0 &&
               RestoreRuneObject(here,transfer))
            {
                placedRunes.Add(transfer.Key);
                nextItemSurvey=nextRuneScan=0;
            }
            return;
        }
        if(RuneOffer.Parse(p,actorEpoch,seat,out var offer))
        {
            if(!RuneInside(here,offer) || (guestRoomRuneMask&TogetherRules.RoomRuneBit(offer.Key))!=0 ||
               retiredRunes.GetValueOrDefault(offer.Key)>=offer.Token ||
               visibleRunes.TryGetValue(offer.Key,out var old) && old.Offer.Token>offer.Token)return;
            if(old.Offer.Token!=offer.Token)
            {
                // A pending click can bind its first offer. A replacement
                // within this seat belongs to a different physical drop.
                if(old.Offer.Token>0)runeTouches.Remove(offer.Key);
                nextRuneScan=0;
            }
            visibleRunes[offer.Key]=(offer,now);
            TrySendRuneTouch(n,offer.Key,now);
            return;
        }
        if(!RuneOffer.ReadClose(p,actorEpoch,seat,out var id,out long token,out int picker) ||
           retiredRunes.GetValueOrDefault(id)>=token ||
           visibleRunes.TryGetValue(id,out var live) && live.Offer.Token>token)return;
        retiredRunes[id]=token;
        visibleRunes.Remove(id);
        nextRuneScan=0;
        runeTouches.Remove(id);
        runeScenes.Confirm(actorEpoch,seat.Epoch,n.id,picker,id,token);
        if(picker!=0)
        {
            int flag=TogetherRules.RoomRuneBit(id);
            guestRoomRuneMask|=flag;
            sharedTraversal|=flag&15;
        }
    }
}
