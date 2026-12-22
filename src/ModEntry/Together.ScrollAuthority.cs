using dc;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record HostScrollRound(string Scope,string Spot,int Number,HashSet<int> Members,HashSet<int> Voted,
        ChoiceRound Ballot,NativeWorldWitness World,long Until)
    {
        internal long Next;
        internal bool Dynamic;
        internal readonly long[] Leases=new long[5];
    }

    private static bool SameScrollSite(string a,string b)=>
        ParseSpot(a,out _,out int ax,out int ay) && ParseSpot(b,out _,out int bx,out int by) && ax==bx && ay==by;

    private bool TakenScroll(string scope,string spot)=>ParseSpot(spot,out _,out int x,out int y) &&
        worldPickups.Get(scope,"scroll",x,y)!=null;

    private bool requestedDynamicScroll;
    private bool TryStartLocalScroll(Entity source)
    {
        var kind=Kind(ScrollItem(source));
        if(_net is not {IsAlive:true,id:>0} n || !LobbySession._inActualRun ||
           !TogetherRules.Scroll(kind) || IsPersonalScrollEntity(source) || source._level!=me?._level)return false;
        if(!MayMergeNativeWorld(n) || IsRemoteKingTransitionActive || _localFakeDead)return true;
        QueueLocalScroll(n,ScrollLedger.RewardKey(Area,kind,source.cx,source.cy),source is dc.en.inter.ItemDrop);
        return true;
    }

    private void QueueLocalScroll(NetNode n,string spot,bool dynamic=false)
    {
        if(!SyncPersonalRoom(n) || actorEpoch<=0 || CurrentWorldScope is not {Length:>0} scope || TakenScroll(scope,spot))return;
        if(n.IsHost)
        {
            if(me is {} h) StartAuthoritativeScroll(n,1,scope,spot,CurrentNativeWorld(h._level),h.cx,h.cy);
        }
        else if(localScrollRequest==null || !SameScrollSite(localScrollRequest.Value.Spot,spot))
        {
            requestedDynamicScroll=dynamic;
            localScrollRequest=(scope,spot,Environment.TickCount64+7500);nextSend=0;
            NotifyScrollBusy(n,true);
        }
    }

    private void StartAuthoritativeScroll(NetNode n,int source,string scope,string spot,NativeWorldWitness world,int px,int py,bool dynamic=false)
    {
        if(!n.IsHost || !world.IsValid || scope!=FingerprintScope(world) ||
           !ParseSpot(spot,out var kind,out int x,out int y) || !TogetherRules.Scroll(kind))return;
        if(worldPickups.Get(scope,"scroll",x,y) is {} spent){if(source>1)SendSpent(n,spent,source);return;}
        if(authorityScrolls.ContainsKey(scope) || authorityScrolls.Count>=4)return;
        if(ResolvePickup(scope,"scroll",kind,x,y,world,px,py,dynamic) is not {} native ||
           !TogetherRules.Scroll(native.Kind))return;
        if(x>=0){x=native.X;y=native.Y;}
        var members=new HashSet<int>();
        if(!_localFakeDead && CurrentWorldScope==scope)members.Add(1);
        for(int id=2;id<=4;id++)
            if(TryGetAuthorityPeer(n,id,out var w,out _,out _,false) && w.SameGrid(world))members.Add(id);
        if(!members.Contains(source))return;
        int number=NextPickupTicket();
        authorityScrolls[scope]=new(scope,$"{native.Kind}:{x}:{y}",number,members,[],new(number,members),world,Environment.TickCount64+26000){Dynamic=native.Native is dc.en.inter.ItemDrop && x>=0};
        foreach(int id in members)authorityScrolls[scope].Leases[id]=n.CombatPlayerLease(id);
        Logger.Information("[Together][Pickup] Scroll authoritative open scope={Scope} kind={Kind} ticket={Ticket}",scope,native.Kind,number);
    }

    private bool ObserveScrollReceipt(WorldPickups.Receipt receipt)
    {
        if(!worldPickups.Observe(receipt))return false;
        RemovePickup(receipt);
        if(localScrollRequest is {} request && request.Scope==receipt.Scope &&
           SameScrollSite(request.Spot,$"{receipt.Kind}:{receipt.X}:{receipt.Y}"))localScrollRequest=null;
        return true;
    }

    private bool ReceiveAuthoritativeScroll(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("scrollAskV2" or "scrollVoteV2" or "scrollOpenV2" or "scrollEndV2" or "scrollCancelV2"))return false;
        if((p.Length is <4 or >5) || !SyncPersonalRoom(n) || actorEpoch<=0 ||
           !long.TryParse(p[1],out long epoch) || epoch!=actorEpoch)return true;
        var scope=p[2];
        if(n.IsHost)
        {
            if(!TryGetAuthorityPeer(n,sender,out var world,out int px,out int py,false) || FingerprintScope(world)!=scope)return true;
            if(p[0]=="scrollAskV2" && p.Length is 4 or 5)
            {StartAuthoritativeScroll(n,sender,scope,p[3],world,px,py,p.Length==5 && p[4]=="drop");return true;}
            if(p[0]=="scrollVoteV2" && p.Length==5 && int.TryParse(p[3],out int num) &&
                authorityScrolls.GetValueOrDefault(scope) is {} live && live.Spot==p[4] &&
                live.Leases[sender]==n.CombatPlayerLease(sender) && live.World.SameGrid(world) && live.Ballot.Vote(sender,num))live.Voted.Add(sender);
            return true;
        }
        if(sender!=1 || p.Length!=5 || scope!=CurrentWorldScope || !int.TryParse(p[3],out int number) || number<=0 ||
           !ParseSpot(p[4],out string kind,out int x,out int y) || !TogetherRules.Scroll(kind))return true;
        if(p[0]=="scrollOpenV2" && !TakenScroll(scope,p[4]) && scrolls.Open(number,p[4]))
        {
            liveRoundUntil=Environment.TickCount64+3500;
            if(localScrollRequest is {} pending && (SameScrollSite(pending.Spot,p[4]) || requestedDynamicScroll && ParseSpot(pending.Spot,out var k,out int sx,out int sy) && k==kind && DynamicDrop.InRange(x,y,sx,sy)))localScrollRequest=null;
        }
        else if(p[0]=="scrollEndV2")
        {
            if(ObserveScrollReceipt(new(scope,"scroll",x,y,kind,number)) && FinishRound(number,p[4],true))
                TickRoomPersonal(n,force:true);
        }
        else if(p[0]=="scrollCancelV2" && ticket==number)CancelLocalScroll();
        return true;
    }

    private void CancelLocalScroll()
    {
        var previous=choice;choice=null;choiceSpot="";voted=false;localScrollRequest=null;
        liveRoundUntil=0;scrolls.CancelActive();remoteScrollBusy.Clear();
        if(previous!=null)DiscardTier(previous);
        NotifyScrollBusy(_net,false);
    }

    private bool StillInScroll(NetNode n,HostScrollRound live,int id)=>id==1?
        !_localFakeDead && CurrentWorldScope==live.Scope:
        live.Leases[id]==n.CombatPlayerLease(id) && TryGetAuthorityPeer(n,id,out var w,out _,out _,false) && w.SameGrid(live.World);

    private void TickHostScrolls(NetNode n,long now)
    {
        foreach(var (scope,live) in authorityScrolls.ToArray())
        {
            live.Members.RemoveWhere(id=>!StillInScroll(n,live,id));
            live.Ballot.Prune(live.Members);
            if(!live.Members.Contains(1) && ticket==live.Number)CancelLocalScroll();
            if(live.Members.Contains(1))
            {
                if(scrolls.Open(live.Number,live.Spot))liveRoundUntil=now+3500;
                if(voted && choiceSpot==live.Spot && live.Ballot.Vote(1,live.Number))live.Voted.Add(1);
            }
            bool finish=live.Ballot.Complete && now<live.Until;
            if(finish || now>=live.Until || live.Members.Count==0)
            {
                authorityScrolls.Remove(scope);
                bool committed=finish && ParseSpot(live.Spot,out var kind,out int x,out int y) &&
                    CommitPickup(scope,"scroll",x,y,kind,live.Number,dynamic:live.Dynamic);
                foreach(int id in live.Members)
                {
                    bool grant=committed && live.Voted.Contains(id);
                    if(id>1)n.SendTogetherTo(id,$"{(grant?"scrollEndV2":"scrollCancelV2")}|{actorEpoch}|{scope}|{live.Number}|{live.Spot}");
                    else if(grant)FinishRound(live.Number,live.Spot,true);
                    else if(ticket==live.Number)CancelLocalScroll();
                }
                if(committed && ParseSpot(live.Spot,out _,out int cx,out int cy) &&
                   worldPickups.Get(scope,"scroll",cx,cy) is {} receipt)
                {
                    if(ExactPickup(scope,"scroll",cx,cy,live.World,false) is {Native:{destroyed:false} e})
                        checkScrolls.Add(e);
                    SendSpent(n,receipt);RemovePickup(receipt);
                    Logger.Information("[Together][Pickup] Scroll committed scope={Scope} kind={Kind} ticket={Ticket}",scope,receipt.Kind,receipt.Ticket);
                }
            }
            else if(now>=live.Next)
            {
                live.Next=now+600;
                foreach(int id in live.Members)
                    if(id>1)n.SendTogetherTo(id,$"scrollOpenV2|{actorEpoch}|{scope}|{live.Number}|{live.Spot}");
            }
        }
    }

    private void TickChoice(NetNode n)
    {
        long now=Environment.TickCount64;
        if(n.IsHost && actorEpoch>0)TickHostScrolls(n,now);
        if(ticket>0 && liveRoundUntil>0 && now>=liveRoundUntil)CancelLocalScroll();
        if(localScrollRequest is {} expired && now>=expired.Until)
        {
            localScrollRequest=null;
            if(ticket==0)CancelLocalScroll();
        }
        if(now<nextDialogAt)return;
        if(ticket>0 && (choice==null || choiceSpot!=activeSpot))OpenRemote(activeSpot);
        else if(ticket==0 && choice==null && pendingChoices.Count>0)
        {
            var paused=pendingChoices[0];OpenRemote(paused.Spot);QueueLocalScroll(n,paused.Spot);
        }
        if(n.IsHost || actorEpoch<=0 || now<nextSend)return;
        if(ticket>0 && voted && choiceSpot==activeSpot)
            n.SendTogether($"scrollVoteV2|{actorEpoch}|{CurrentWorldScope}|{ticket}|{choiceSpot}");
        else if(localScrollRequest is {} req && req.Scope==CurrentWorldScope)
            n.SendTogether($"scrollAskV2|{actorEpoch}|{req.Scope}|{req.Spot}"+(requestedDynamicScroll?"|drop":""));
        nextSend=now+460;
    }
}
