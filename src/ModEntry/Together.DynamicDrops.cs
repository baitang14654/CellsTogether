using dc;
using dc.en.inter;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // A paused Level never advances the native delayed-loot timer. Advance only
    // that queue while a verified teammate is exploring it, never the level AI.
    private long nextDropSample;
    private int dropSerial;
    private sealed record DropBinding(string Scope,string Kind,int X,int Y,Entity Entity);
    private readonly Dictionary<int,DropBinding> replicaDrops=[];
    private readonly Dictionary<(string Scope,nint Ptr,int Uid),int> hostDropIds=[];
    private readonly Dictionary<int,long> missingDrops=[];
    private readonly Dictionary<(int Peer,long Lease,string Scope,string Kind,int X,int Y),
        (WorldPickups.Receipt Receipt,long Until)> scatteredKeyReceipts=[];
    private readonly HashSet<int> retiredDrops=[];
    private readonly HashSet<int> matchedReceipts=[];

    private void ResetDynamicDrops()
    {
        hostDropIds.Clear();scatteredKeyReceipts.Clear();dropSerial=0;nextDropSample=0;
        replicaDrops.Clear();missingDrops.Clear();retiredDrops.Clear();matchedReceipts.Clear();
    }

    private static bool SharedDropKind(string kind)=>TogetherRules.Scroll(kind) || TogetherRules.Keys.Contains(kind);

    private void TickDynamicDrops(NetNode n,Level here,string scope,long now)
    {
        if(!n.IsHost)return;
        bool sample=now>=nextDropSample;
        if(sample)nextDropSample=now+650;
        HashSet<string>? advanced=null;
        for(int peer=2;peer<=4;peer++)
        {
            if(!TryGetAuthorityPeer(n,peer,out var world,out _,out _,false))continue;
            var area=FingerprintScope(world);
            var level=scope==area?here:FindAuthoritativeLevel(world,true);
            if(level?.entities is not {} list)continue;
            bool parked=!SameNativeProxy(level,here);
            if(parked && level.newLoots is {length:>0} && (advanced??=[]).Add(area))level.updatedDelayedLoots();
            if(!sample)continue;
            for(int i=0;i<list.length && i<4096;i++)
            {
                if(list.getDyn(i) is not Entity {destroyed:false} e || !JoinReturnPoint.ValidCell(e.cx,e.cy))continue;
                bool blueprint=e is dc.en.loot.Blueprint;
                string kind;
                if(e is ItemDrop drop && !IsPersonalScrollEntity(drop) && SharedDropKind(kind=Kind(drop.item)))
                {
                    if(area.StartsWith("Challenge@",StringComparison.Ordinal) && TogetherRules.Scroll(kind))continue;
                    if(worldPickups.Get(area,TogetherRules.Scroll(kind)?"scroll":"key",e.cx,e.cy,kind)!=null)continue;
                }
                else if(e is dc.en.loot.Blueprint bp && bp.itemId?.ToString() is {} id && cellPrices.ContainsKey(id))kind=id;
                else continue;
                if(parked)
                {
                    e.cancelVelocities();
                    int ground=level.map.getGroundY(e.cx,e.cy);
                    if(ground>=e.cy && ground<level.map.hei && ground-e.cy<=12 && ground!=e.cy)
                        e.setPosCase(e.cx,ground,null,null);
                }
                else if(Math.Abs(e.dy)>.04 || Math.Abs(e.dx)>.04)continue;
                var key=(area,((HaxeProxyBase)e).HashlinkPointer,e.__uid);
                if(!hostDropIds.TryGetValue(key,out int token))
                {
                    if(hostDropIds.Count>=4096)continue;
                    hostDropIds[key]=token=++dropSerial;
                }
                n.SendTogetherTo(peer,$"dropAt|{actorEpoch}|{area}|{token}|{(blueprint?"bp":"item")}|{kind}|{e.cx}|{e.cy}");
            }
        }
    }

    private Entity? NearbyDrop(Level level,string kind,int x,int y,bool blueprint,bool unbound)
    {
        Entity? nearest=null;
        long best=long.MaxValue;
        var list=level.entities;
        for(int i=0;list!=null && i<list.length && i<4096;i++)
        {
            if(list.getDyn(i) is not Entity {destroyed:false} e || !DynamicDrop.InRange(e.cx,e.cy,x,y))continue;
            if(blueprint ? e is not dc.en.loot.Blueprint b || b.itemId?.ToString()!=kind :
                e is not ItemDrop d || Kind(d.item)!=kind || IsPersonalScrollEntity(d))continue;
            if(unbound && replicaDrops.Values.Any(r=>SameNativeProxy(r.Entity,e)))continue;
            long distance=(e.cx-x)*(e.cx-x)+(e.cy-y)*(e.cy-y);
            if(distance>=best)continue;
            best=distance;nearest=e;
        }
        return nearest;
    }

    private bool ReceiveDynamicDrop(NetNode n,int sender,string[] p)
    {
        if(p[0]!="dropAt")return false;
        if(n.IsHost || sender!=1 || p.Length!=8 || !long.TryParse(p[1],out long epoch) || epoch<=0 || epoch!=actorEpoch ||
           p[2]!=CurrentWorldScope || !int.TryParse(p[3],out int token) || token is <1 or >4096 || retiredDrops.Contains(token) ||
           p[4] is not ("bp" or "item") || !int.TryParse(p[6],out int x) || !int.TryParse(p[7],out int y) ||
           me?._level is not {destroyed:false,map:{} map} level || x<=0 || y<=0 || x>=map.wid || y>=map.hei)return true;
        string kind=p[5];
        bool bp=p[4]=="bp";
        if(bp ? !cellPrices.ContainsKey(kind) || me.hasBlueprint(kind.AsHaxeString()) :
            !SharedDropKind(kind) || worldPickups.Get(p[2],TogetherRules.Keys.Contains(kind)?"key":"scroll",x,y,kind)!=null)return true;
        Entity? e=null;
        if(replicaDrops.TryGetValue(token,out var bound))
        {
            if(bound.Scope!=p[2] || bound.Kind!=kind)return true;
            if(!bound.Entity.destroyed && SameNativeProxy(bound.Entity._level,level))e=bound.Entity;
            else replicaDrops.Remove(token);
        }
        e??=NearbyDrop(level,kind,x,y,bp,true);
        if(e==null)
        {
            // Allow the local death callback and chest bounce to finish first.
            if(missingDrops.TryAdd(token,Environment.TickCount64) || Environment.TickCount64-missingDrops[token]<950)return true;
            if(bp)e=new dc.en.loot.Blueprint(level,x,y,kind.AsHaxeString());
            else
            {
                var item=InventItem.Class.fromItem(kind.AsHaxeString(),null);
                if(item?._itemData==null)return true;
                e=new ItemDrop(level,x,y,item,true,Ref<bool>.Null);
            }
            e.init();
        }
        missingDrops.Remove(token);
        if(!bp || bound==null)
        {
            e.cancelVelocities();
            if(e.cx!=x || e.cy!=y)e.setPosCase(x,y,null,null);
        }
        replicaDrops[token]=new(p[2],kind,x,y,e);
        return true;
    }

    // Keep the ordinary 5x4 player reach gate on the reported pickup. Only
    // native dynamic loot of the same kind can bridge independent scatter.
    private KnownPickup? ResolvePickup(string scope,string type,string kind,int x,int y,NativeWorldWitness world,int px,int py,bool dynamic)
    {
        var exact=ExactPickup(scope,type,x,y,world,type=="key",kind);
        if(exact!=null)return NearPickup(exact,px,py)?exact:null;
        if(!dynamic || !JoinReturnPoint.ValidCell(x,y) || !DynamicDrop.WithinReach(px,py,x,y) ||
           FindAuthoritativeLevel(world,true) is not {} level ||
           NearbyDrop(level,kind,x,y,false,false) is not {} item ||
           worldPickups.Get(scope,type,item.cx,item.cy,kind)!=null)return null;
        return new(kind,item,world,item.cx,item.cy);
    }

    private void RetireReplicaDrop(WorldPickups.Receipt receipt)
    {
        if(_net?.IsHost!=false || matchedReceipts.Contains(receipt.Ticket) || me?._level is not {} level)return;
        foreach(var (token,b) in replicaDrops)
        {
            if(b.Scope!=receipt.Scope || b.Kind!=receipt.Kind || b.X!=receipt.X || b.Y!=receipt.Y)continue;
            replicaDrops.Remove(token);retiredDrops.Add(token);
            matchedReceipts.Add(receipt.Ticket);
            if(!b.Entity.destroyed && SameNativeProxy(b.Entity._level,level))
            {
                b.Entity.cancelVelocities();
                if(b.Entity.cx!=b.X || b.Entity.cy!=b.Y)b.Entity.setPosCase(b.X,b.Y,null,null);
                checkScrolls.Add(b.Entity);
            }
            return;
        }
        if(!receipt.Dynamic || NearbyDrop(level,receipt.Kind,receipt.X,receipt.Y,false,true) is not {} e)return;
        matchedReceipts.Add(receipt.Ticket);
        e.cancelVelocities();
        e.setPosCase(receipt.X,receipt.Y,null,null);
        checkScrolls.Add(e);
    }
}
