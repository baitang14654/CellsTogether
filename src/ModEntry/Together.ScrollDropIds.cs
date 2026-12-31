using dc;
using dc.en.inter;
using dc.pr;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // A permanent ID belongs to the room host. A replica's InventItem may
    // have been constructed much earlier, or may not exist yet. Never send
    // that replica-local number to the authority.
    private int requestedDrop;
    // Preserve the pressed object even when the first scatter request went out
    // unnumbered. Retrying that same press must keep its original wire identity.
    private ((nint Ptr,int Uid) Item,bool Wait)? requestedHandle;
    private static (nint,int) ScrollRef(Entity item)=>(((HaxeProxyBase)item).HashlinkPointer,item.__uid);
    private bool StackNeedsBinding(ItemDrop item)
    {
        if(worldPickups.InScope(CurrentWorldScope).Any(r=>
            r.Type=="scroll" && r.X==item.cx && r.Y==item.cy))return true;
        var list=item._level?.entities;
        for(int i=0;list!=null && i<list.length && i<4096;i++)
            if(list.getDyn(i) is ItemDrop {destroyed:false} other && !SameNativeProxy(other,item) &&
               other.cx==item.cx && other.cy==item.cy && Kind(item.item)==Kind(other.item) &&
               !IsPersonalScrollEntity(other))return true;
        return false;
    }

    private bool AwaitScrollBinding(string scope)
    {
        if(requestedHandle is not {Wait:true} wanted)return false;
        foreach(var b in replicaDrops.Values)
            if(b.Scope==scope && b.DropId>0 && !b.Entity.destroyed && ScrollRef(b.Entity)==wanted.Item)
            {
                requestedHandle=null;
                requestedDrop=b.DropId;
                return false;
            }
        return true;
    }
    private readonly HashSet<(string Scope,nint Ptr,int Uid)> retiredScrolls=[];

    private static int NativeScrollId(ItemDrop d)=>d.item?.permanentId is >=0 and <int.MaxValue
        ? d.item.permanentId+1:0;

    private int BoundScrollId(NetNode n,ItemDrop item)
    {
        if(n.IsHost)return NativeScrollId(item);
        foreach(var b in replicaDrops.Values)
            if(b.DropId>0 && b.Scope==CurrentWorldScope && SameNativeProxy(b.Entity,item))
                return b.DropId;
        return 0;
    }

    private static (string,nint,int) ScrollHandle(string scope,Entity e)=>
        (scope,((HaxeProxyBase)e).HashlinkPointer,e.__uid);

    private bool SpentItemScroll(string scope,ItemDrop item)
    {
        if(_net?.IsHost!=true && retiredScrolls.Contains(ScrollHandle(scope,item)))return true;
        if(_net?.IsHost==true && NativeScrollId(item) is >0 and var id &&
           worldPickups.Scroll(scope,item.cx,item.cy,id)!=null)return true;
        return worldPickups.Scroll(scope,item.cx,item.cy) is {Dynamic:true};
    }

    // A proposal names only an already known, live native item. Both the
    // proposed and current positions must be in reach. Never let a stale
    // token turn into another grant via the scatter search.
    private KnownPickup? FindScrollDrop(NativeWorldWitness world,string scope,string kind,int x,int y,
        int px,int py,int dropId)
    {
        if(!JoinReturnPoint.ValidCell(x,y) || !DynamicDrop.WithinReach(px,py,x,y))return null;
        if(FindAuthoritativeLevel(world,true)?.entities is not {} all)
            return dropId>0?null:FindFloorItem("scroll",kind,world,x,y,px,py,true);
        long best=long.MaxValue;
        ItemDrop? chosen=null;
        for(int i=0;i<all.length && i<4096;i++)
        {
            if(all.getDyn(i) is not ItemDrop {destroyed:false} d || IsPersonalScrollEntity(d) ||
               Kind(d.item)!=kind || dropId>0 && NativeScrollId(d)!=dropId ||
               !DynamicDrop.InRange(d.cx,d.cy,x,y) || !DynamicDrop.WithinReach(px,py,d.cx,d.cy) ||
               SpentItemScroll(scope,d))continue;
            long distance=(d.cx-x)*(d.cx-x)+(d.cy-y)*(d.cy-y);
            if(distance>=best)continue;
            chosen=d;best=distance;
        }
        return chosen==null?null:new(kind,chosen,world,chosen.cx,chosen.cy,true);
    }

    private void RetireScroll(WorldPickups.Receipt r,Level level,bool live)
    {
        if(_net?.IsHost==true)
        {
            var all=level.entities;
            for(int i=0;all!=null && i<all.length && i<4096;i++)
                if(all.getDyn(i) is ItemDrop {destroyed:false} d && !IsPersonalScrollEntity(d) &&
                   NativeScrollId(d)==r.DropId && Kind(d.item)==r.Kind)
                {checkScrolls.Add(d);return;}
            return;
        }
        if(matchedReceipts.Contains(r.Ticket))return;
        Entity? target=null;
        foreach(var (token,b) in replicaDrops)
        {
            if(b.Scope!=r.Scope || b.DropId!=r.DropId || b.Kind!=r.Kind)continue;
            replicaDrops.Remove(token);retiredDrops.Add(token);
            if(!b.Entity.destroyed && SameNativeProxy(b.Entity._level,level))target=b.Entity;
            matchedReceipts.Add(r.Ticket);
            break;
        }
        // A player can press before the first dropAt (650 ms). Match once,
        // and only to an unbound item. Never eat an adjacent confirmed one.
        if(live && !matchedReceipts.Contains(r.Ticket))
            target=NearbyDrop(level,r.Kind,r.X,r.Y,false,true);
        if(target==null)return;
        matchedReceipts.Add(r.Ticket);
        retiredScrolls.Add(ScrollHandle(r.Scope,target));
        checkScrolls.Add(target);
    }
}
