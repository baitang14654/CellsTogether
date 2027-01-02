using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.zdoor;
using dc.en.loot;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly WorldPickups worldPickups=new();
    private sealed record KnownPickup(string Kind,Entity? Native,NativeWorldWitness World,int X,int Y,bool Moving=false);
    // ItemDrop.onActivate (#10050 PC12-13) / canBeActivated (#10049 PC1391-1392), build 35.
    private const int ItemDropPickCooldown=425721856;
    private sealed record PendingAsyncKey(
        NetNode Net,string Scope,string Kind,int X,int Y,int Ticket,
        int[] BeforeStocks,Entity Native,Inventory Bag,long Epoch,HlAction<bool> CallbackAnchor,long Until);
    private readonly Dictionary<WorldPickups.Site,PendingAsyncKey> pendingAsyncKeys=[];
    private readonly Dictionary<WorldPickups.Site,KnownPickup> observedPickups=[];
    private readonly Dictionary<string,int> keySeen=[];
    private readonly Dictionary<(string Scope,string Kind,int X,int Y),(long Next,long Until)> requestedKeys=[];
    private readonly Dictionary<int,(long Next,string Scope,int Offset)> nextPickupReply=[];
    private long keyStockRevision,keyStockPoll,nextKeyCheck,nextPickupIndex;
    private int pickupTicket;
#if TOGETHER_QA
    private bool keyStockReceived=>keySeen.Count>=SharedStocks.Length;
#endif
    private string pickupLocalScope="";
    private Level? lastPickupIndexLevel;
    private static readonly string[] SharedStocks=PickupWire.StockKinds;
    private static string FingerprintScope(NativeWorldWitness w)=>w.IsValid?
        CoopWorldScope.Encode(w.Map,w.Run,w.Seed,w.Branch,w.Layout):"";

    private void ResetWorldPickups()
    {
        ResetDynamicDrops();
        ResetRuneExchange();
        ResetDeferred();
        floorItems.Clear(); nextItemSurvey=0; Array.Clear(surveyWindow); Array.Clear(surveyCount);
        worldPickups.Restore(null); worldPickups.ClearInFlight(); pendingAsyncKeys.Clear();
        observedPickups.Clear(); keySeen.Clear(); requestedKeys.Clear(); nextPickupReply.Clear();
        scrolls.ResetSession(); localScrollRequest=null;
        keyStockRevision=keyStockPoll=nextKeyCheck=nextPickupIndex=0;
        pickupTicket=0; pickupLocalScope=""; lastPickupIndexLevel=null;
    }

    private void ResetKeys(){requestedKeys.Clear();pendingAsyncKeys.Clear();worldPickups.ClearInFlight();keyStockPoll=0;pickupLocalScope="";}

    private bool StoreWorldPickups(WorldPickups.Save? rollback)
    {
        string path=PersonalRoomPath(), tmp=path+".world."+Environment.ProcessId+".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var payload=EncodeRoom(personalProfiles);
            using(var durable=new System.IO.FileStream(tmp,System.IO.FileMode.Create,System.IO.FileAccess.Write,System.IO.FileShare.None))
            {durable.Write(payload);durable.Flush(flushToDisk:true);}
            System.IO.File.Move(tmp,path,true);
            return true;
        }
        catch(Exception ex)
        {
            try { if(System.IO.File.Exists(tmp))System.IO.File.Delete(tmp); } catch { }
            if(rollback!=null)worldPickups.Restore(rollback);
            Logger.Warning(ex,"[Together][Pickup] Saved state unchanged after write failure");
            return false;
        }
    }

    // Matches en.inter.ItemDrop.onActivate (#10050 PC1-35) preconditions before
    // PC38 removeLargeTip and PC99/120 pickup SFX run.
    private static bool ItemDropCanReachPickItem(ItemDrop drop,Hero hero,bool held)=>
        drop.life>0 && !drop.destroyed && !drop.pickLocked &&
        drop.cd?.fastCheck?.exists(ItemDropPickCooldown)!=true &&
        held==drop.longPressPickup &&
        drop.item is {} item && item.isUsefulFor(hero);

    private static int[] CaptureSharedKeyStocks(Inventory bag)
    {
        var counts=new int[SharedStocks.Length];
        for(int i=0;i<SharedStocks.Length;i++)counts[i]=bag.countItemKind(SharedStocks[i].AsHaxeString());
        return counts;
    }

    private static string WorldKeyKind(Entity e)=>e switch
    { PreciousItem {item:{} i}=>Kind(i), ItemDrop {item:{} i}=>Kind(i), _=>"" };

    private bool AlreadyPickedKey(Entity e) => worldPickups.Count>0 && !e.destroyed &&
        SameNativeProxy(e._level,me?._level) && WorldKeyKind(e) is {} kind && TogetherRules.Keys.Contains(kind) &&
        worldPickups.Get(CurrentWorldScope,"key",e.cx,e.cy,kind)!=null;

    private (int X,int Y) PickupSite(string type,Entity e)=>
        type=="scroll" && e._level?.map?.id?.ToString()=="Challenge"?(-1,-1):(e.cx,e.cy);

    private void ObserveWorldPickups(Level level,NativeWorldWitness world)
    {
        if(level.entities is not {} all || !world.IsValid)return;
        string scope=FingerprintScope(world);
        foreach(var (site,row) in observedPickups.ToArray())
            if(site.Scope==scope && row.Native is ItemDrop)observedPickups.Remove(site);
        for(int i=0;i<all.length && i<4096;i++)
        {
            if(all.getDyn(i) is not Entity {destroyed:false} e || e is not (PreciousItem or ItemDrop or UpgradeShrine))continue;
            var kind=WorldKeyKind(e); string type="key";
            if(!TogetherRules.Keys.Contains(kind))
            {
                if(!TogetherRules.Scroll(kind=Kind(ScrollItem(e))) || IsPersonalScrollEntity(e))continue;
                type="scroll";
            }
            // Keep the seeded shrine at this site available even when a
            // dynamic scroll has landed on it. Challenge has one reward.
            if(type=="scroll" && e is ItemDrop && world.Map!="Challenge")continue;
            var (x,y)=PickupSite(type,e);
            var tag=WorldPickups.At(scope,type,x,y,kind);
            if(observedPickups.Count<4096 || observedPickups.ContainsKey(tag))
                observedPickups[tag]=new(kind,e,world,e.cx,e.cy);
        }
    }

    private KnownPickup? ExactPickup(string scope,string type,int x,int y,NativeWorldWitness world,bool allowArchived,string keyKind="")
    {
        if(FindAuthoritativeLevel(world,true) is {} resident)
        {
            ObserveWorldPickups(resident,world);
            var live=observedPickups.GetValueOrDefault(WorldPickups.At(scope,type,x,y,keyKind));
            return live is {Native:{destroyed:false} e} && SameNativeProxy(e._level,resident) && live.World.SameGrid(world)?live:null;
        }
        var old=observedPickups.GetValueOrDefault(WorldPickups.At(scope,type,x,y,keyKind));
        // An unloaded biome can still contain a teammate. Validate against the
        // host's observed seeded pickup, never the replica's proposed item.
        return allowArchived && old is not null && old.World.SameGrid(world)?old:null;
    }

    private static bool NearPickup(KnownPickup row,int x,int y)=>Math.Abs(row.X-x)<=5 && Math.Abs(row.Y-y)<=4;
    private int NextPickupTicket()
    {
        if(pickupTicket==0)pickupTicket=worldPickups.Capture().Taken.Select(r=>r.Ticket).DefaultIfEmpty(0).Max();
        return ++pickupTicket;
    }

    private bool CommitPickup(string scope,string type,int x,int y,string kind,int ticket,int? keyTotal=null,bool dynamic=false,int dropId=0)
    {
        var before=worldPickups.Capture();
        if(!worldPickups.Commit(new(scope,type,x,y,kind,ticket,dynamic,dropId)))return false;
        if(keyTotal is int total)worldPickups.SetStock(kind,total);
        return StoreWorldPickups(before);
    }

    // A confirmed grant or debit (including another player's) is not evidence
    // that a still-open native prompt for the same key has succeeded.
    private void RebaseKeyAttempts(string kind,int count)
    {
        if(pendingAsyncKeys.Count==0)return;
        int index=Array.IndexOf(SharedStocks,kind);
        if(index<0)return;
        foreach(var pending in pendingAsyncKeys.Values)pending.BeforeStocks[index]=count;
    }

    private void ApplyKeyStock(string kind,int count)
    {
        if(count is <0 or >64 || me?.inventory is not {} bag)return;
        var id=kind.AsHaxeString();int old=bag.countItemKind(id);
#if TOGETHER_QA
        if(old!=count && Qa645Scenario=="inter644" && kind=="CourtyardKey")
            Logger.Information("[QA660][KEY] Stock projection role={Role} bag={Bag} authority={Count} rev={Rev}",qaRole,old,count,keyStockRevision);
#endif
        for(int j=old;j<count;j++)
        {
            var key=InventItem.Class.fromItem(id,null);if(key?._itemData==null)break;bag.add(key);
        }
        for(int j=old;j>count;j--)if(!bag.removeOne(id))break;
        if(old!=count)me.hudUpdateKeyStock();
        keySeen[kind]=bag.countItemKind(id);
        RebaseKeyAttempts(kind,keySeen[kind]);
    }

    private void RemovePickup(WorldPickups.Receipt receipt,bool live=false,(int X,int Y)? keyOrigin=null)
    {
        if(CurrentWorldScope!=receipt.Scope || me?._level?.entities is not {} list)return;
        if(receipt.DropId>0){RetireScroll(receipt,me._level,live);return;}
        RetireReplicaDrop(receipt,keyOrigin);
        for(int i=0;i<list.length && i<4096;i++)
        {
            if(list.getDyn(i) is not Entity {destroyed:false} e)continue;
            if(receipt.Type=="key" ? WorldKeyKind(e)!=receipt.Kind :
               !TogetherRules.Scroll(Kind(ScrollItem(e))) || IsPersonalScrollEntity(e))continue;
            if(PickupSite(receipt.Type,e)==(receipt.X,receipt.Y))
            {
                // scrollEnd can precede pickupSpent. An exact pickup that is
                // already gone must not retire the next nearby drop on replay.
                if(_net?.IsHost==false)matchedReceipts.Add(receipt.Ticket);
                checkScrolls.Add(e);
            }
        }
    }

    private void SendSpent(NetNode n,WorldPickups.Receipt receipt,int peer=0,int picker=0,int requestX=0,int requestY=0)
    {
        string line=PickupWire.Spent(actorEpoch,receipt,picker,requestX,requestY);
        if(peer>0)n.SendTogetherTo(peer,line);else n.SendTogether(line);
    }

    private void SendKeyStock(NetNode n,int peer=0)
    {
        if(actorEpoch<=0 || me?.inventory is not {} bag)return;
        string line=PickupWire.Stock(actorEpoch,keyStockRevision,personalRoomWorld,SharedStocks.Select(
            k=>worldPickups.HasStock(k)?worldPickups.KeyCount(k):bag.countItemKind(k.AsHaxeString())));
        if(peer>0)n.SendTogetherTo(peer,line);else n.SendTogether(line);
#if TOGETHER_QA
        KeepKeyStock(n,line);
#endif
        if(peer==0 && SyncTraversalScope())n.SendTogether(RoomRuneWire.Floor(CurrentWorldScope,sharedTraversal));
    }

    private bool TryPreemptKeyItemDrop(ItemDrop e)
    {
        string kind=WorldKeyKind(e);
        if(_net is not {IsAlive:true,id:>0} n || !LobbySession._inActualRun || !TogetherRules.Keys.Contains(kind) ||
           !SameNativeProxy(e._level,me?._level) || CurrentWorldScope is not {Length:>0} scope)return false;
        if(!SyncPersonalRoom(n) || actorEpoch<=0 || me?.inventory is not {} bag || !MayMergeNativeWorld(n))return true;
        int x=e.cx,y=e.cy;
        if(worldPickups.Get(scope,"key",x,y,kind) is {} old){RemovePickup(old);return true;}
        if(worldPickups.IsInFlight(scope,"key",x,y,kind))return true;
        if(!n.IsHost)
        {
            var tag=(scope,kind,x,y);long now=Environment.TickCount64;
            if(!requestedKeys.ContainsKey(tag) && requestedKeys.Count<12)requestedKeys[tag]=(now,now+6000);
            return true;
        }
        if(Math.Abs(me.cx-x)>5 || Math.Abs(me.cy-y)>4 ||
           bag.countItemKind(kind.AsHaxeString()) is <0 or >=64 ||
           worldPickups.Count+worldPickups.InFlightCount>=WorldPickups.Limit)return true;
        // Host pickup is eligible: allow #10050 PC38-124 (tooltip removal, SFX, Hero.pickItem).
        return false;
    }

    private bool TryKeyItemPickup(ItemDrop e,InventItem item,HlAction<bool>? cb,Hook_Hero.orig_pickItem orig)
    {
        string kind=WorldKeyKind(e);
        if(_net is not {IsAlive:true,id:>0} n || !LobbySession._inActualRun || !TogetherRules.Keys.Contains(kind) ||
           !SameNativeProxy(e._level,me?._level) || CurrentWorldScope is not {Length:>0} scope)return false;
        if(!SyncPersonalRoom(n) || actorEpoch<=0 || me?.inventory is not {} bag || !MayMergeNativeWorld(n))return true;
        int x=e.cx,y=e.cy;
        if(worldPickups.Get(scope,"key",x,y,kind) is {} old){RemovePickup(old);return true;}
        if(!n.IsHost)
        {
            var tag=(scope,kind,x,y);long now=Environment.TickCount64;
            if(!requestedKeys.ContainsKey(tag) && requestedKeys.Count<12)requestedKeys[tag]=(now,now+6000);
            return true;
        }
        if(Math.Abs(me.cx-x)>5 || Math.Abs(me.cy-y)>4)return true;
        var beforeStocks=CaptureSharedKeyStocks(bag);
        int kindIndex=Array.IndexOf(SharedStocks,kind);
        if(kindIndex<0 || beforeStocks[kindIndex] is <0 or >=64)return true;
        int ticket=NextPickupTicket();
        var site=WorldPickups.At(scope,"key",x,y,kind);
        if(!worldPickups.TryBeginInFlight(scope,"key",x,y,kind,ticket))return true;
        long epoch=actorEpoch;
        bool threw=false,callbackInvoked=false,callbackPicked=false,syncPhase=true;
        HlAction<bool>? wrapped=null;
        wrapped=new HlAction<bool>(picked =>
        {
            if(callbackInvoked)return;
            callbackInvoked=true;
            callbackPicked=picked;
            if(!syncPhase)ResolveAsyncKeyPickup(site,wrapped!,picked);
            cb?.Invoke(picked);
        });
        try { orig(me,e,item,wrapped); }
        catch { threw=true; throw; }
        finally
        {
            syncPhase=false;
            var afterStocks=CaptureSharedKeyStocks(bag);
            bool bagMutated=WorldPickups.HasKeyPickupBagMutation(kind,SharedStocks,beforeStocks,afterStocks);
            var outcome=WorldPickups.ClassifyKeySettlement(
                threw,callbackInvoked,callbackPicked,bagMutated,e.destroyed,hasAsyncCallback:true);
            if(outcome==KeySettlementOutcome.Commit)
            {
                worldPickups.CancelInFlight(scope,"key",x,y,kind);
                SettleCommittedHostKey(n,scope,kind,x,y,ticket,beforeStocks,afterStocks,bagMutated,e);
            }
            else if(outcome==KeySettlementOutcome.Retry)
            {
                worldPickups.CancelInFlight(scope,"key",x,y,kind);
            }
            else
            {
                pendingAsyncKeys[site]=new(n,scope,kind,x,y,ticket,beforeStocks,e,bag,epoch,wrapped,Environment.TickCount64+30000);
            }
        }
        return true;
    }

    private bool TryPreciousKeyPickup(Entity e,Action vanilla)
    {
        string kind=WorldKeyKind(e);
        if(_net is not {IsAlive:true,id:>0} n || !LobbySession._inActualRun || !TogetherRules.Keys.Contains(kind) ||
           !SameNativeProxy(e._level,me?._level) || CurrentWorldScope is not {Length:>0} scope)return false;
        if(!SyncPersonalRoom(n) || actorEpoch<=0 || me?.inventory is not {} bag || !MayMergeNativeWorld(n))return true;
        int x=e.cx,y=e.cy;
        if(worldPickups.Get(scope,"key",x,y,kind) is {} old){RemovePickup(old);return true;}
        if(!n.IsHost)
        {
            var tag=(scope,kind,x,y);long now=Environment.TickCount64;
            if(!requestedKeys.ContainsKey(tag) && requestedKeys.Count<12)requestedKeys[tag]=(now,now+6000);
            return true;
        }
        if(Math.Abs(me.cx-x)>5 || Math.Abs(me.cy-y)>4)return true;
        var beforeStocks=CaptureSharedKeyStocks(bag);
        int kindIndex=Array.IndexOf(SharedStocks,kind);
        if(kindIndex<0 || beforeStocks[kindIndex] is <0 or >=64)return true;
        int ticket=NextPickupTicket();
        if(!worldPickups.TryBeginInFlight(scope,"key",x,y,kind,ticket))return true;
        bool threw=false;
        try { vanilla(); }
        catch { threw=true; throw; }
        finally
        {
            var afterStocks=CaptureSharedKeyStocks(bag);
            bool bagMutated=WorldPickups.HasKeyPickupBagMutation(kind,SharedStocks,beforeStocks,afterStocks);
            var outcome=WorldPickups.ClassifyKeySettlement(
                threw,callbackInvoked:false,callbackPicked:false,bagMutated,e.destroyed,hasAsyncCallback:false);
            worldPickups.CancelInFlight(scope,"key",x,y,kind);
            if(outcome==KeySettlementOutcome.Commit)
                SettleCommittedHostKey(n,scope,kind,x,y,ticket,beforeStocks,afterStocks,bagMutated,e);
        }
        return true;
    }

    private bool CurrentKeyAttempt(PendingAsyncKey pending,Inventory bag,string scope,Level? level) =>
        pending.Net==_net && pending.Net.IsAlive && pending.Epoch==actorEpoch &&
        pending.Scope==scope && SameNativeProxy(pending.Bag,bag) && level is {destroyed:false} &&
        SameNativeProxy(pending.Native._level,level);

    private void ResolveAsyncKeyPickup(WorldPickups.Site site,HlAction<bool> callback,bool picked)
    {
        // Reset can reuse both a cell and a ticket. The original native callback
        // uniquely identifies an attempt even after leaving and rejoining a room.
        if(!pendingAsyncKeys.TryGetValue(site,out var pending) || !ReferenceEquals(pending.CallbackAnchor,callback))return;
        pendingAsyncKeys.Remove(site);
        worldPickups.CancelInFlight(pending.Scope,"key",pending.X,pending.Y,pending.Kind);
        if(me?.inventory is not {} bag || !CurrentKeyAttempt(pending,bag,CurrentWorldScope,me._level))return;
        var afterStocks=CaptureSharedKeyStocks(bag);
        bool bagMutated=WorldPickups.HasKeyPickupBagMutation(pending.Kind,SharedStocks,pending.BeforeStocks,afterStocks);
        var outcome=WorldPickups.ClassifyKeySettlement(
            threw:false,callbackInvoked:true,callbackPicked:picked,bagMutated,pending.Native.destroyed,hasAsyncCallback:true);
        if(outcome==KeySettlementOutcome.Commit)
        {
            SettleCommittedHostKey(pending.Net,pending.Scope,pending.Kind,pending.X,pending.Y,pending.Ticket,pending.BeforeStocks,afterStocks,bagMutated,pending.Native);
            nextKeyCheck=0;
        }
    }

    private void SettleCommittedHostKey(
        NetNode n,string scope,string kind,int x,int y,int ticket,
        int[] beforeStocks,int[] afterStocks,bool bagMutated,Entity? native)
    {
        if(!worldPickups.Commit(new(scope,"key",x,y,kind,ticket,native is ItemDrop)))return;
        int kindIndex=Array.IndexOf(SharedStocks,kind);
        int reportedTotal;
        if(bagMutated)
        {
            for(int i=0;i<SharedStocks.Length;i++)
            {
                if(!WorldPickups.IsRelatedKeyStock(kind,SharedStocks[i]))continue;
                if(afterStocks[i]==beforeStocks[i] && i!=kindIndex)continue;
                int actual=Math.Clamp(afterStocks[i],0,64);
                worldPickups.SetStock(SharedStocks[i],actual);
                keySeen[SharedStocks[i]]=actual;
                RebaseKeyAttempts(SharedStocks[i],actual);
            }
            reportedTotal=kindIndex>=0?afterStocks[kindIndex]:0;
        }
        else
        {
            reportedTotal=kindIndex>=0?Math.Min(64,afterStocks[kindIndex]+1):1;
            worldPickups.SetStock(kind,reportedTotal);
            ApplyKeyStock(kind,reportedTotal);
        }
        // Native inventory has already changed. Retry the snapshot without
        // applying the pickup or its feedback a second time.
        if(!StoreWorldPickups(rollback:null) && floorSaveAt==0)floorSaveAt=Environment.TickCount64+1200;
        keyStockRevision++;
        if(native is {destroyed:false} ent && ent._level is {destroyed:false})ent.destroy();
        if(worldPickups.Get(scope,"key",x,y,kind) is {} spent)SendSpent(n,spent);
        SendKeyStock(n);
        Logger.Information("[Together][Pickup] Key committed {Key} at {Scope} {X},{Y} total={Total}",kind,scope,x,y,reportedTotal);
    }

    private void CompleteKeyPickup(NetNode n,string scope,string kind,int x,int y,int total,Entity? native,
        int picker,int requestX,int requestY)
    {
        ApplyKeyStock(kind,total);keyStockRevision++;
        if(native is {destroyed:false} e && e._level is {destroyed:false})e.destroy();
        if(worldPickups.Get(scope,"key",x,y,kind) is {} spent)
            SendSpent(n,spent,0,picker,requestX,requestY);
        SendKeyStock(n);
        Logger.Information("[Together][Pickup] Key committed {Key} at {Scope} {X},{Y} total={Total}",kind,scope,x,y,total);
    }

    private bool ReceiveKey(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("keyGainV2" or "keyUseV2" or "keyStockV2" or "keyAskV2" or "pickupSpent"))return false;
        if(p.Length<3 || !SyncPersonalRoom(n) || !PickupWire.Current(p,actorEpoch))return true;
        if(n.IsHost)
        {
#if TOGETHER_QA
            if(Qa645Scenario=="inter644" && p[0]=="keyUseV2")
                Logger.Information("[QA660][KEY] Host received native spend peer={Peer} key={Key} wireRev={Wire} hostRev={Host} scope={Scope}",
                    sender,p.Length==5?p[3]:"-",p.Length==5?p[4]:"-",keyStockRevision,p[2]);
#endif
            if(!TryGetAuthorityPeer(n,sender,out var peer,out int px,out int py,requireReady:p[0]=="keyGainV2") ||
               !PickupWire.KeyScope(p,sender,actorEpoch,FingerprintScope(peer)))return true;
            string scope=p[2];
#if TOGETHER_QA
            ObserveKeyRequest(sender,p);
#endif
            var reply=nextPickupReply.GetValueOrDefault(sender);
            if(PickupWire.RequestPage(p,Environment.TickCount64,reply.Next))
            {
#if TOGETHER_QA
                ObserveDoorKeyPoll(true);
#endif
                int offset=reply.Scope==scope?reply.Offset:0;
                var page=worldPickups.NextPage(scope,ref offset);
                nextPickupReply[sender]=(Environment.TickCount64+950,scope,offset);
                SendKeyStock(n,sender);
                foreach(var row in page)SendSpent(n,row,sender);
            }
            else if(PickupWire.ReadGain(p,out int x,out int y))
            {
                var request=(sender,n.CombatPlayerLease(sender),scope,p[3],x,y);
                if(scatteredKeyReceipts.TryGetValue(request,out var alias) && Environment.TickCount64<alias.Until &&
                   (alias.Picker==sender || p.Length==7))
                {SendSpent(n,alias.Receipt,sender);SendKeyStock(n,sender);return true;}
                if(worldPickups.Get(scope,"key",x,y,p[3]) is {} spent){SendSpent(n,spent,sender);SendKeyStock(n,sender);return true;}
                if(worldPickups.IsInFlight(scope,"key",x,y,p[3]))return true;
                if(ResolvePickup(scope,"key",p[3],x,y,peer,px,py,p.Length==7 && p[6]=="drop") is {} row && row.Kind==p[3] &&
                   me?.inventory is {} bag && bag.countItemKind(row.Kind.AsHaxeString()) is >=0 and <64)
                {
                    bool scattered=x!=row.X || y!=row.Y;
                    x=row.X;y=row.Y;
                    if(worldPickups.IsInFlight(scope,"key",x,y,row.Kind))return true;
                    int total=bag.countItemKind(row.Kind.AsHaxeString())+1;
                    if(CommitPickup(scope,"key",x,y,row.Kind,NextPickupTicket(),total,row.Moving || row.Native is ItemDrop))
                    {
                        // Another guest may already have pressed the same airborne
                        // key. Their delayed request must not fall through to the
                        // next closest one. Scope this to existing connections.
                        if(scattered && worldPickups.Get(scope,"key",x,y,row.Kind) is {} taken)
                        {
                            long until=Environment.TickCount64+6500;
                            for(int id=2;id<=PartyLimits.MaxPlayers;id++)
                            {
                                long lease=id==sender?request.Item2:n.CombatPlayerLease(id);
                                if(lease>0)scatteredKeyReceipts[(id,lease,scope,row.Kind,request.x,request.y)]=(taken,until,sender);
                            }
                        }
                        CompleteKeyPickup(n,scope,row.Kind,x,y,total,row.Native,sender,request.x,request.y);
                    }
                }
            }
            else if(PickupWire.ReadUse(p,keyStockRevision) && me?.inventory is {} live)
            {
                var all=FindAuthoritativeLevel(peer,true)?.entities;
                bool atDoor=all==null && FindFloorItem("door",p[3],peer,px,py,px,py,false)!=null;
                for(int j=0;all!=null && j<all.length && j<4096;j++)
                    if(all.getDyn(j) is Entity {destroyed:false} e && Math.Abs(e.cx-px)<=5 && Math.Abs(e.cy-py)<=4 &&
                        (e is LockedDoor {keyKind:{} direct} && direct.ToString()==p[3] ||
                         e is LockedDoorButton {door:{keyKind:{} tied}} && tied.ToString()==p[3] ||
                         e is ConditionalZDoor {isOpen:true}))
                    {atDoor=true;break;}
                int count=live.countItemKind(p[3].AsHaxeString());
#if TOGETHER_QA
                if(Qa645Scenario=="inter644" && p[3]=="CourtyardKey")
                    Logger.Information("[QA660][KEY] Host validated reach={AtDoor} peer={X},{Y} bag={Bag}",atDoor,px,py,count);
#endif
                if(atDoor && count>0)
                {
                    var before=worldPickups.Capture();worldPickups.SetStock(p[3],count-1);
                    if(StoreWorldPickups(before)){ApplyKeyStock(p[3],count-1);keyStockRevision++;}
                }
                SendKeyStock(n);
            }
            return true;
        }
        if(sender!=1)return true;
#if TOGETHER_QA
        ObserveKeyStock(p);
#endif
        if(PickupWire.ReadStock(p,sender,actorEpoch,personalRoomWorld,keyStockRevision,out long revision,out var parsed))
        {
            keyStockRevision=revision;
            for(int i=0;i<parsed.Length;i++)ApplyKeyStock(SharedStocks[i],parsed[i]);
#if TOGETHER_QA
            ObserveDoorKeyPoll(false);
#endif
        }
        else if(p[0]=="pickupSpent" && PickupWire.ReadSpent(p,CurrentWorldScope) is {} receipt)
        {
            int x=receipt.X,y=receipt.Y;
            if(receipt.Type=="key" && TogetherRules.Keys.Contains(receipt.Kind))
            {
                bool fresh=worldPickups.Get(receipt.Scope,"key",x,y,receipt.Kind)==null;
                if(!worldPickups.Observe(receipt))return true;
                (int X,int Y)? origin=null;
                if(p.Length==12 && int.TryParse(p[9],out int picker) && picker is >=2 and <=PartyLimits.MaxPlayers &&
                    int.TryParse(p[10],out int originalX) && int.TryParse(p[11],out int originalY) &&
                    JoinReturnPoint.ValidCell(originalX,originalY) && DynamicDrop.InRange(originalX,originalY,x,y))
                {
                    if(fresh && (originalX!=x || originalY!=y))origin=(originalX,originalY);
                    if(fresh &&
                       requestedKeys.Remove((receipt.Scope,receipt.Kind,originalX,originalY),out var request) &&
                       picker==n.id && Environment.TickCount64<request.Until)
                        PlayConfirmedKey(originalX,originalY);
                }
                requestedKeys.Remove((receipt.Scope,receipt.Kind,x,y));
                RemovePickup(receipt,keyOrigin:origin);
            }
            else if(receipt.Type=="scroll" && TogetherRules.Scroll(receipt.Kind))ObserveScrollReceipt(receipt);
        }
        return true;
    }

    internal void PublishNativeDoorKeySpend(Hero hero,string kind,int before)
    {
        if(_net is not {IsAlive:true,IsHost:false,id:>0} n || !SameNativeProxy(hero,me) || !LobbySession._inActualRun ||
           !TogetherRules.Keys.Contains(kind) || !SyncPersonalRoom(n) || actorEpoch<=0 ||
           CurrentWorldScope is not {Length:>0} scope || !MayMergeNativeWorld(n) ||
           !keySeen.TryGetValue(kind,out int recorded) || recorded!=before)return;
        PublishGuestKeySpend(n,scope,kind,before-1);
    }

    private void PublishGuestKeySpend(NetNode n,string scope,string kind,int after)
    {
        if(!TryGetCurrentVisibilityContext(out var map,out var branch))return;
        // Use the existing authenticated travel witness, not client coordinates in a
        // key request. Both messages use the same ordered Together peer stream.
        SendCurrentTravelLocation(n,map,branch);
        keySeen[kind]=after;
        string line=PickupWire.Use(actorEpoch,scope,kind,keyStockRevision);
        n.SendTogether(line);
#if TOGETHER_QA
        RepeatKeyDebit(n,line);
#endif
    }

    private void TickKeys(NetNode n)
    {
        if(!SyncPersonalRoom(n) || actorEpoch<=0 || me?.inventory is not {} bag ||
           me._level is not {destroyed:false} level || CurrentWorldScope is not {Length:>0} scope)return;
        long now=Environment.TickCount64;
        SurveyFloor(n,level,now);
        TickDynamicDrops(n,level,scope,now);
        if(pickupLocalScope!=scope)
        {
            foreach(var pair in replicaDrops.ToArray())
                if(pair.Value.Scope!=scope || pair.Value.Entity.destroyed ||
                   !SameNativeProxy(pair.Value.Entity._level,level))replicaDrops.Remove(pair.Key);
            missingDrops.Clear();
            pickupLocalScope=scope;keyStockPoll=0;
            foreach(var row in worldPickups.InScope(scope))RemovePickup(row);
        }
        if(n.IsHost && pendingAsyncKeys.Count>0)
        {
            var afterStocks=CaptureSharedKeyStocks(bag);
            foreach(var (site,pending) in pendingAsyncKeys.ToArray())
            {
                bool active=CurrentKeyAttempt(pending,bag,scope,level);
                bool bagMutated=active && WorldPickups.HasKeyPickupBagMutation(pending.Kind,SharedStocks,pending.BeforeStocks,afterStocks);
                if(active && !bagMutated && now<pending.Until && !pending.Native.destroyed)continue;
                pendingAsyncKeys.Remove(site);
                worldPickups.CancelInFlight(pending.Scope,"key",pending.X,pending.Y,pending.Kind);
                if(active && (bagMutated || pending.Native.destroyed))
                    SettleCommittedHostKey(n,pending.Scope,pending.Kind,pending.X,pending.Y,pending.Ticket,pending.BeforeStocks,afterStocks,bagMutated,pending.Native);
            }
        }
        if(n.IsHost && (!SameNativeProxy(lastPickupIndexLevel,level) || now>=nextPickupIndex))
        {
            lastPickupIndexLevel=level;nextPickupIndex=now+950;ObserveWorldPickups(level,CurrentNativeWorld(level));
            foreach(var (key,row) in observedPickups.ToArray())
            {
                if(row.Native is not {} e)continue;
                if(key.Scope==scope && e.destroyed)observedPickups.Remove(key);
                else if(e.destroyed || e._level?.destroyed!=false)observedPickups[key]=row with {Native=null};
            }
        }
        if(!n.IsHost && now>=keyStockPoll){keyStockPoll=now+3500;n.SendTogether(PickupWire.Ask(actorEpoch,scope));}
        foreach(var (key,req) in requestedKeys.ToArray())
        {
            if(now>=req.Until || key.Scope!=scope || Math.Abs(key.X-me.cx)>5 || Math.Abs(key.Y-me.cy)>4)
            {requestedKeys.Remove(key);continue;}
            if(now<req.Next)continue;
            bool dropped=NearbyDrop(level,key.Kind,key.X,key.Y,false,false) is {} e && e.cx==key.X && e.cy==key.Y;
            requestedKeys[key]=(now+480,req.Until);
            n.SendTogether(PickupWire.Gain(actorEpoch,scope,key.Kind,key.X,key.Y,dropped));
        }
        if(now<nextKeyCheck)return;
        nextKeyCheck=now+300;
        if(n.IsHost && keySeen.Count==0)
        {
            foreach(var kind in SharedStocks)
                if(worldPickups.HasStock(kind))ApplyKeyStock(kind,worldPickups.KeyCount(kind));
                else keySeen[kind]=bag.countItemKind(kind.AsHaxeString());
        }
        foreach(var kind in SharedStocks)
        {
            if(!keySeen.TryGetValue(kind,out int before))continue;
            int count=bag.countItemKind(kind.AsHaxeString());if(before==count)continue;
            if(n.IsHost && count is >=0 and <=64)
            {
                var snapshot=worldPickups.Capture();worldPickups.SetStock(kind,count);
                if(StoreWorldPickups(snapshot)){keySeen[kind]=count;RebaseKeyAttempts(kind,count);keyStockRevision++;SendKeyStock(n);}
            }
            else if(!n.IsHost && count<before)
            {
#if TOGETHER_QA
                if(Qa645Scenario=="inter644" && kind=="CourtyardKey")
                    Logger.Information("[QA660][KEY] Guest observed bag debit {From}->{To} rev={Rev} scope={Scope}",before,count,keyStockRevision,scope);
#endif
                PublishGuestKeySpend(n,scope,kind,count);
            }
        }
    }
}
