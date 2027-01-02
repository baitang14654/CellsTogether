using dc;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static bool SameScrollSite(string a,string b)=>
        ParseSpot(a,out _,out int ax,out int ay) && ParseSpot(b,out _,out int bx,out int by) && ax==bx && ay==by;

    private bool TakenScroll(string scope,string spot)=>ParseSpot(spot,out _,out int x,out int y) &&
        worldPickups.Scroll(scope,x,y)!=null;

    private bool requestedDynamicScroll;
    private long nextTakeAttempt,scrollTakeId;
    private readonly ScrollTakeWindow[] scrollTakes=Enumerable.Range(0,PartyLimits.Slots).Select(_=>new ScrollTakeWindow()).ToArray();
    private bool TryStartLocalScroll(Entity source)
    {
        var kind=Kind(ScrollItem(source));
        if(_net is not {IsAlive:true,id:>0} n || !LobbySession._inActualRun ||
           !TogetherRules.Scroll(kind) || IsPersonalScrollEntity(source) || !SameNativeProxy(source._level,me?._level))return false;
        if(IsRemoteKingTransitionActive || _localFakeDead || localScrollRequest!=null ||
           TradeSealed || ChoosingPerk || UsingCollector || following!=0)return true;
        if(!MayMergeNativeWorld(n) || IsJoinPlacementPending(n))
        {
            ReportPickupWait(n,"world");
            return true;
        }
        if(AlreadyCollected(source))return true;
        int dropId=source is dc.en.inter.ItemDrop item && Area!="Challenge"?BoundScrollId(n,item):0;
        // An unbound first scroll may use the scatter path. A second object
        // at the same tile waits for its own authoritative mapping instead.
        bool track=!n.IsHost && dropId==0 && Area!="Challenge" && n.LocalSeat is {Delegated:false};
        QueueLocalScroll(n,ScrollLedger.RewardKey(Area,kind,source.cx,source.cy),source is dc.en.inter.ItemDrop,dropId);
        if(track && localScrollRequest!=null && source is dc.en.inter.ItemDrop candidate)
            requestedHandle=(ScrollRef(candidate),StackNeedsBinding(candidate));
        return true;
    }

    private void ReportPickupWait(NetNode n,string reason)
    {
        long now=Environment.TickCount64;
        if(now<retryScrollHint)return;
        retryScrollHint=now+3300;
        Logger.Information("[Together][Scroll] Hold interaction peer={Peer} reason={Reason} area={Area}",n.id,reason,Area);
        MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage("正在同步房间，卷轴仍在原地。请稍后再拾取。",4,1);
    }

    private void QueueLocalScroll(NetNode n,string spot,bool dynamic=false,int dropId=0)
    {
        if(!SyncPersonalRoom(n) || actorEpoch<=0 || CurrentWorldScope is not {Length:>0} scope)
        {ReportPickupWait(n,"profile");return;}
        if((!dynamic || Area=="Challenge") && TakenScroll(scope,spot))return;
        if(n.IsHost)
        {
            if(me is {} h)StartAuthoritativeScroll(n,1,scope,spot,CurrentNativeWorld(h._level),h.cx,h.cy,dynamic,dropId:dropId);
        }
        else if(localScrollRequest==null || !SameScrollSite(localScrollRequest.Value.Spot,spot))
        {
            requestedDynamicScroll=dynamic;requestedDrop=dropId;requestedHandle=null;
            scrollTakeId=NextPersonalSerial();
            localScrollRequest=(scope,spot,Environment.TickCount64+7500);nextTakeAttempt=0;
            NotifyScrollBusy(n,true);
        }
    }

    private void StartAuthoritativeScroll(NetNode n,int source,string scope,string spot,NativeWorldWitness world,int px,int py,bool dynamic=false,long press=0,int dropId=0)
    {
        if(!n.IsHost || !world.IsValid || scope!=FingerprintScope(world) ||
           !ParseSpot(spot,out var kind,out int x,out int y) || !TogetherRules.Scroll(kind) ||
           dropId<0 || dropId>0 && (!dynamic || x<0 || world.Map=="Challenge"))return;
        if(source>1 && !scrollTakes[source].Begin(n.CombatPlayerLease(source),press,scope,spot,dynamic,out var replay,dropId))
        {
            if(replay!=null)
            {
#if TOGETHER_QA
                if(Environment.GetEnvironmentVariable("QA_MAPS")=="coopScatter")
                    Logger.Information("[ScatterQA] repeat p={Id} press={Press} spot={Spot} ticket={Ticket} source={Serial} at={At}",
                        source,press,spot,replay.Ticket,replay.DropId,Environment.TickCount64);
#endif
                SendSpent(n,replay,source);
            }
            return;
        }
        bool nativeDrop=dynamic && x>=0 && world.Map!="Challenge";
        // A pre-binding, retransmitted request must never consume the next
        // stacked drop. Only a positive live host ID opens a spent tile again.
        var prior=nativeDrop && dropId==0
            ? worldPickups.InScope(scope).FirstOrDefault(r=>r.Type=="scroll" && r.X==x && r.Y==y)
            : worldPickups.Scroll(scope,x,y,dropId);
        if(prior is {} spent)
        {
            if(source>1)
            {
                scrollTakes[source].Confirm(n.CombatPlayerLease(source),press,spent);
                SendSpent(n,spent,source);
            }
            return;
        }
        var native=nativeDrop?FindScrollDrop(world,scope,kind,x,y,px,py,dropId):
            ResolvePickup(scope,"scroll",kind,x,y,world,px,py,dynamic);
        if(native==null || !TogetherRules.Scroll(native.Kind) ||
           !dynamic && (native.Native is dc.en.inter.ItemDrop || native.Moving))return;
        if(nativeDrop && native.Native is dc.en.inter.ItemDrop d)dropId=NativeScrollId(d);
        if(x>=0){x=native.X;y=native.Y;}
        var members=new HashSet<int>();
        if(CurrentWorldScope==scope)members.Add(1);
        // A downed hero or someone in a menu is still part of the fight.
        // Save their point for later. They cannot initiate or spend while down.
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            if(n.CombatPlayerLease(id)==0)continue;
            if(assignments[id] is {} group && group.World.SameGrid(world))
            {
                if(!ConfirmedSeatMember(n,group,id))return;
                members.Add(id);
            }
            else if(TryGetAuthorityPeer(n,id,out var w,out _,out _,false) && w.SameGrid(world))
                members.Add(id);
        }
        if(!members.Contains(source))return;
        int number=NextPickupTicket();
        bool moving=(native.Moving || native.Native is dc.en.inter.ItemDrop) && x>=0;
        var receipt=new WorldPickups.Receipt(scope,"scroll",x,y,native.Kind,number,moving,dropId);
        if(DeferredScrollBook.Valid(receipt))SaveScrollForParty(n,source,members,receipt,press);
    }

    private bool ObserveScrollReceipt(WorldPickups.Receipt receipt,bool offer=false)
    {
        bool fresh=worldPickups.Lookup(receipt)==null;
        if(!worldPickups.Observe(receipt))return false;
        bool ours=MatchesScrollRequest(receipt);
        // An offer is live even if the ledger update arrived first. RetireScroll
        // deduplicates by ticket and only considers unused objects for a new match.
        RemovePickup(receipt,offer || fresh && ours && requestedHandle is not {Wait:true});
        // A scatter request may be in flight before any host ID exists. Match the
        // object actually removed, not another stack entry or a nearby teammate's.
        if(ours && receipt.DropId>0 && requestedHandle is {} target)
            ours=retiredScrolls.Contains((receipt.Scope,target.Item.Ptr,target.Item.Uid));
        if(ours)
        {
            localScrollRequest=null;requestedHandle=null;
            if(!offer && !AwaitingScroll)NotifyScrollBusy(_net,false);
        }
        return true;
    }

    private bool ReceiveAuthoritativeScroll(NetNode n,int sender,string[] p)
    {
        if(p[0]!="scrollTake")return false;
        if(!n.IsHost || sender is <2 or >PartyLimits.MaxPlayers || p.Length is not (5 or 6 or 7) || !SyncPersonalRoom(n) ||
           !PickupWire.Current(p,actorEpoch) ||
           !TryGetAuthorityPeer(n,sender,out var world,out int px,out int py,false) ||
           !PickupWire.ReadTake(p,FingerprintScope(world),out long press,out int dropId))return true;
        StartAuthoritativeScroll(n,sender,p[2],p[3],world,px,py,p.Length>=6,press,dropId);
        return true;
    }

    private void CancelLocalScroll()
    {
        var previous=choice;choice=null;choiceSpot="";voted=false;localScrollRequest=null;
        holdTicket=0;picking=null;liveRoundUntil=0;scrolls.CancelActive();
        if(previous!=null)DiscardTier(previous,owned:true);
        NotifyScrollBusy(_net,false);
    }

    private void CheckTierWindow(NetNode n,long now)
    {
        var ui=choice??resumedPersonalDialog;
        if(ui==null)return;
        if(!ui.destroyed)
        {
            // Never infer a failed UI from a slow user or a paused game.
            // Check actual native content after the opening animation.
            if(now<nextTierCheck || ui.closing || tierPauseGame==null || IsRemoteKingTransitionActive)return;
            nextTierCheck=now+750;
            if(ui.root?.parent!=null && ui.controller!=null && ui.tiers is {length:>0})return;
        }
        if(SameNativeProxy(ui,choice) && picking is {} receipt)
        {
            FinishRound(receipt.Ticket,activeSpot,false);
            nextScrollStatus=0;
        }
        else if(SameNativeProxy(ui,resumedPersonalDialog))
        {
            string kind=Kind(ui.ii);
            if(!ui.closing && (kind=="QuarterUp" || DeferredScrollBook.Eligible(kind)))DelayPersonalPicker(kind);
            personalTierDialogs.Remove(ui);
            resumedPersonalDialog=null;
            DiscardTier(ui,owned:true);
            if(!AwaitingScroll)NotifyScrollBusy(n,false);
        }
    }

    private void TickChoice(NetNode n)
    {
        long now=Environment.TickCount64;
        CheckTierWindow(n,now);
        if(picking!=null)TickSavedChoice(n,now);
        else if(ticket>0 && liveRoundUntil>0 && now>=liveRoundUntil)CancelLocalScroll();
        if(localScrollRequest is {} expired && now>=expired.Until)
        {
            localScrollRequest=null;
            if(ticket==0)
            {
                CancelLocalScroll();
                MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage("卷轴尚未确认。若仍在原地，请重新拾取。",4.5);
            }
        }
        if(n.IsHost || actorEpoch<=0 || now<nextTakeAttempt || localScrollRequest==null)return;
        if(localScrollRequest is {} req && req.Scope==CurrentWorldScope && !AwaitScrollBinding(req.Scope))
        {
            string wire=PickupWire.Take(actorEpoch,req.Scope,req.Spot,scrollTakeId,requestedDynamicScroll,requestedDrop);
#if TOGETHER_QA
            if(Environment.GetEnvironmentVariable("QA_MAPS")=="coopScatter")firstDropWire??=wire;
#endif
            n.SendTogether(wire);
        }
        nextTakeAttempt=now+460;
    }
}
