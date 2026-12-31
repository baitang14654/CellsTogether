using dc.ui;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // The pickup and each player's choice are different operations. Saving
    // the receipt and everyone's unspent entitlement in one room write lets
    // a disconnected, busy or slow participant choose at their own pace.
    private WorldPickups.Receipt? picking;
    private int lastOffered;
    private char pickColor;
    private long retryScrollHint;
    private const int PickerTime=18000;

    private static char SelectedColor(TierSelect ui,int index)
    {
        if(ui.tiers is not {} options || index<0 || index>=options.length ||
           options.getDyn(index) is not TierInfo selected)return '-';
        return Kind(selected.ii) switch
        {
            "BrutalityUp"=>'B', "TacticUp"=>'T', "SurvivalUp"=>'S', _=>'-'
        };
    }

    private void SaveScrollForParty(NetNode n,int source,HashSet<int> members,WorldPickups.Receipt r,long press)
    {
        var owners=new HashSet<string>(StringComparer.Ordinal);
        foreach(int peer in members)
        {
            if(ScrollActor(n,peer) is not {} key || !owners.Add(key))
            {
                if(source==1)ReportPickupWait(n,"owner");
                else if(Environment.TickCount64>=retryScrollHint)
                {
                    retryScrollHint=Environment.TickCount64+3200;
                    Logger.Information("[Together][Scroll] Waiting for distinct owners source={Source} peer={Peer} count={Count}",source,peer,members.Count);
                }
                return;
            }
        }
        if(!scrollBank.Record(owners,r,()=>CommitPickup(r.Scope,r.Type,r.X,r.Y,r.Kind,r.Ticket,dynamic:r.Dynamic,dropId:r.DropId)))
        {
            if(Environment.TickCount64>=retryScrollHint)
            {
                retryScrollHint=Environment.TickCount64+4500;
                MultiplayerUI.PushSystemMessage("卷轴未能保存，已保留原物品。",4,1);
            }
            return;
        }
        if(source>1)scrollTakes[source].Confirm(n.CombatPlayerLease(source),press,r);
        nextScrollStatus=0;
        foreach(int peer in members)
            if(peer>1)n.SendTogetherTo(peer,DeferredScrollWire.Announce(actorEpoch,source,r));
        SendSpent(n,r);
        RemovePickup(r);
        if(members.Contains(1))OfferSavedChoice(n,source,r);
        Logger.Information("[Relay] Saved scroll {Kind} #{Ticket}, picker={Source}, owners={Count}",r.Kind,r.Ticket,source,owners.Count);
    }

    private bool MatchesScrollRequest(WorldPickups.Receipt r)
    {
        if(localScrollRequest is not {} ask || ask.Scope!=r.Scope ||
            !ParseSpot(ask.Spot,out var kind,out int x,out int y))return false;
        if(x<0)return x==r.X && y==r.Y;
        if(!requestedDynamicScroll)return !r.Dynamic && x==r.X && y==r.Y;
        if(!r.Dynamic || kind!=r.Kind || !DynamicDrop.InRange(r.X,r.Y,x,y))return false;
        return requestedDrop==0 || requestedDrop==r.DropId;
    }

    private void OfferSavedChoice(NetNode n,int source,WorldPickups.Receipt r)
    {
        if(r.Scope!=CurrentWorldScope || !DeferredScrollBook.Valid(r) || r.Ticket<=lastOffered ||
           worldPickups.Lookup(r)?.Ticket!=r.Ticket)return;
        lastOffered=r.Ticket;
        ShowOpenedShrine(n,source,r);
        if(r.Kind=="AllUp")
        {
            if(!AwaitingScroll)NotifyScrollBusy(n,false);
            return;
        }
        string spot=$"{r.Kind}:{r.X}:{r.Y}";
        bool busy=personalTierDialogs.Count>0 || LocalMenuOpen || typing || wheelRequested || wheel!=null ||
            localScrollRequest!=null || ticket>0 || choice!=null ||
            _localFakeDead || TradeSealed || ChoosingPerk || UsingCollector ||
            IsRemoteKingTransitionActive || following!=0 || IsJoinPlacementPending(n) ||
            me is not {destroyed:false,life:>0,_level.game.curCine:null} ||
            !n.IsHost && !personalRestored ||
            source!=n.id && (MultiplayerSettingsStorage.HoldTeamScrolls || me.inCombat() || me.inDanger());
        if(busy || !scrolls.Open(r.Ticket,spot,r.DropId))
        {
#if TOGETHER_QA
            if(ScShrine && busy && source!=n.id && !MultiplayerSettingsStorage.HoldTeamScrolls)
                ScDeferral(source,r);
#endif
            if(ticket==0 && localScrollRequest==null)NotifyScrollBusy(n,false);
            return;
        }
        picking=r;
        pickColor='-';
        holdTicket=0;
        voted=false;
        liveRoundUntil=Environment.TickCount64+PickerTime;
        nextSend=0;
    }

    private void TickSavedChoice(NetNode n,long now)
    {
        if(picking is not {} r)return;
        if(ticket!=r.Ticket || r.Scope!=CurrentWorldScope || holdTicket==ticket ||
           now>=liveRoundUntil || _localFakeDead || IsRemoteKingTransitionActive ||
           me is not {destroyed:false,life:>0,_level.game.curCine:null} ||
           choice==null && (LocalMenuOpen || typing || UsingCollector || ChoosingPerk || TradeSealed))
        {
            FinishRound(r.Ticket,activeSpot,false);
            nextScrollStatus=0;
            return;
        }
        if(now<nextDialogAt)return;
        if(choice==null)OpenRemote(activeSpot);
        if(voted && choice!=null && choiceSpot==activeSpot && now>=nextSend)
        {
            nextSend=now+620;
            SendScrollClaim(n,r.Ticket,pickColor,true);
        }
    }

    private void AcceptGrant(NetNode n,int number,char color,PersonalTierSnapshot result)
    {
        deferredFloor=PersonalTierSnapshot.MostProgress(deferredFloor,result);
        if(color=='A')
        {
            if(automaticScroll==number)automaticScroll=0;
            grantedAll=result;
            return;
        }
        if(picking is not {} r || ticket!=number || r.Ticket!=number ||
            !voted || choice==null || choiceSpot!=activeSpot || pickColor!=color)return;
        // A restore or an earlier acknowledgement can already include the
        // result. Native validate may run only for the exact +1 transition.
        bool validate=r.Scope==CurrentWorldScope && !_localFakeDead && !IsRemoteKingTransitionActive &&
            me is {destroyed:false,life:>0,_level.game.curCine:null} &&
            ScrollTiers(me.inventory).Increase(color)==result && SelectedColor(choice,choiceIndex)==color;
        if(FinishRound(number,activeSpot,validate) && validate)
            TickRoomPersonal(n,true);
    }

    private void SendScrollClaim(NetNode n,int number,char color,bool live)
    {
        if(me?.inventory is not {} own || ScrollTiers(own) is not {FromInventory:true} current)return;
        if(n.IsHost)GrantHeld(n,1,number,color,current,live);
        else
        {
            TickRoomPersonal(n,true);
            n.SendTogether(DeferredScrollWire.Request(actorEpoch,number,color,current,live));
        }
    }
}
