using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly DeferredScrollBook scrollBank=new();
    private readonly long[] nextSpend=new long[PartyLimits.Slots];
    private long nextScrollStatus,lastScrollStatus;
    private int holdTicket,heldNumber,heldCount;
    private string heldKind="";
    private PersonalTierSnapshot? deferredFloor;
    private bool heldPanel;
    private readonly HeldScrollRequest heldRequest=new();
    private int automaticScroll;
    private long nextAutomatic;
    private PersonalTierSnapshot? grantedAll;
    private string? restoredPersonalTier;
    private dc.ui.TierSelect? resumedPersonalDialog;
    private long retryPersonalTierAt;
    private int personalTierFailures;

    // The fourth fragment is removed by vanilla before its choice appears.
    // Keep the owed selection in the guest profile until validation updates
    // the inventory. Restoring it must not add another fragment or map receipt.
    private string? PendingPersonalTier()
    {
        if(restoredPersonalTier!=null)return restoredPersonalTier;
        foreach(var dialog in personalTierDialogs)
        {
            if(dialog.destroyed || dialog.closing)continue;
            var kind=Kind(dialog.ii);
            if(kind=="QuarterUp" || DeferredScrollBook.Eligible(kind) && (SameNativeProxy(dialog,resumedPersonalDialog) || IsPersonalScrollEntity(dialog.sourceEnt)))
                return kind;
        }
        return null;
    }

    private void ResumePersonalPicker(NetNode n)
    {
        if(restoredPersonalTier is not {} kind || Environment.TickCount64<retryPersonalTierAt ||
           LocalMenuOpen || typing || !CanSpendLocal(n))return;
        if(dc.tool.InventItem.Class.fromItem(kind.AsHaxeString(),null) is not {_itemData:not null} item ||
           TryBuildTier(item) is not {} ui)
        {
            DelayPersonalPicker(kind);
            return;
        }
        personalTierDialogs.Add(ui);
        NotifyScrollBusy(n,true);
        resumedPersonalDialog=ui;
        restoredPersonalTier=null;
        MultiplayerUI.PushSystemMessage("上次还有个人卷轴没选完，已恢复选择。",4,1);
    }

    private void DelayPersonalPicker(string kind)
    {
        restoredPersonalTier=kind;
        retryPersonalTierAt=++personalTierFailures<3 ? Environment.TickCount64+2300 : long.MaxValue;
        if(retryPersonalTierAt==long.MaxValue)
            MultiplayerUI.PushSystemMessage("个人卷轴界面未能打开，已保留。请在 Esc 菜单点手动恢复。",6,1);
    }

    private void ResetDeferred()
    {
        scrollBank.Reset();Array.Clear(nextSpend);heldRequest.Clear();
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)scrollTakes[i]=new();
        scrollTakeId=0;
        automaticScroll=0;nextAutomatic=0;grantedAll=null;
        nextScrollStatus=lastScrollStatus=0;
        holdTicket=heldNumber=heldCount=0;heldKind="";
        deferredFloor=null;heldPanel=false;picking=null;lastOffered=0;retryScrollHint=0;
    }

    private string? ScrollActor(NetNode n,int peer)
    {
        if(!n.IsHost || actorEpoch<=0)return null;
        if(peer==1)return LobbySession.GetRoomPersonalKey(personalRoomWorld);
        if(peer is <2 or >PartyLimits.MaxPlayers || !personalPeers.TryGetValue(peer,out var actor) ||
           actor.Lease!=n.CombatPlayerLease(peer) ||
           !personalProfiles.TryGetValue(actor.Key,out var profile) || profile.Tiers is not {IsValid:true})return null;
        return actor.Key;
    }

    private bool CanDeferCurrent()=>picking!=null && picking.Ticket==ticket && !voted &&
        !_localFakeDead && actorEpoch>0 && _net is {IsAlive:true} n && (n.IsHost || personalRestored);

    private bool HoldForLater()
    {
        if(choice==null || !CanDeferCurrent() || holdTicket==ticket)return false;
        holdTicket=ticket;
        nextSend=0;
        return true;
    }

    private bool CanSpendLocal(NetNode n)=>!_localFakeDead && !TradeSealed && !AwaitingScroll &&
        !IsRemoteKingTransitionActive && !ChoosingPerk && !UsingCollector && !IsRecoveryBarrierBlocking(n) &&
        following==0 && me is {destroyed:false,life:>0,_level.game.curCine:null} &&
        (n.IsHost || personalRestored) && MayMergeNativeWorld(n) && !IsJoinPlacementPending(n);

    // Send one short summary per actual room identity. A dropped result is
    // recovered from the saved floor on the next summary or room rejoin.
    private void TickDeferred(NetNode n,long now)
    {
        if(personalNet!=n || actorEpoch<=0)return;
        if(n.IsHost && now>=nextScrollStatus)
        {
            nextScrollStatus=now+1750;
            for(int peer=1;peer<=PartyLimits.MaxPlayers;peer++)
            {
                if(ScrollActor(n,peer) is not {} key)continue;
                var (first,total)=scrollBank.Pending(key);
                var floor=scrollBank.Earned(key);
                if(first==null && floor==null && (peer!=1 || heldCount==0))continue;
                int number=first?.Receipt.Ticket??0;
                string kind=first?.Receipt.Kind??"-";
                bool triple=scrollBank.WasAutomatic(key,floor);
                if(peer==1)UpdateHeld(number,kind,total,floor,triple);
                else n.SendTogetherTo(peer,DeferredScrollWire.Status(actorEpoch,NextPersonalSerial(),number,kind,total,floor,triple));
            }
        }
        if(heldRequest.Active)
        {
            if(!heldRequest.Check(actorEpoch,heldNumber,now,out bool timeout))
            {
                pauseUiRebuildRequested=true;
                if(timeout)MultiplayerUI.PushSystemMessage("暂未收到加点确认，请稍后查看「待领卷轴」。",4,1);
            }
            else if(automaticScroll==0 && CanSpendLocal(n) && heldRequest.Retry(now))
                SendScrollClaim(n,heldRequest.Ticket,heldRequest.Color,false);
        }
        if(restoredPersonalTier!=null)ResumePersonalPicker(n);
        if(automaticScroll>0 && now>=nextAutomatic && CanSpendLocal(n))
        {
            nextAutomatic=now+820;
            SendScrollClaim(n,automaticScroll,'A',false);
        }
        if(deferredFloor==null || !CanSpendLocal(n))return;
        var current=ScrollTiers(me.inventory);
        var desired=PersonalTierSnapshot.MostProgress(current,deferredFloor);
        if(desired==null || !current.IsValid)return;
        if(desired!=current)
        {
            bool all=grantedAll==desired && current.Increase('A')==desired;
            if(all && dc.tool.InventItem.Class.fromItem("AllUp".AsHaxeString(),null) is { _itemData:not null } item)
                me.applyItemPickEffect(me,item);
            if(ScrollTiers(me.inventory)!=desired && !ApplyPersonalTiers(desired))return;
            // Native TierSelect.validate registers these immediately. A
            // delayed claim must also count exactly once for later biomes.
            if(!all && me._level?.game?.data?.tierDistribution is {} tally)
            {
                if(desired.Brutality>current.Brutality)tally.registerPick("BrutalityUp".AsHaxeString(),desired.Brutality-current.Brutality);
                if(desired.Tactics>current.Tactics)tally.registerPick("TacticUp".AsHaxeString(),desired.Tactics-current.Tactics);
                if(desired.Survival>current.Survival)tally.registerPick("SurvivalUp".AsHaxeString(),desired.Survival-current.Survival);
            }
            if(!n.IsHost)TickRoomPersonal(n,true);
            if(!all)MultiplayerUI.PushSystemMessage("已补领卷轴属性。",3.5);
        }
        if(!n.IsHost)personalTierFloor=PersonalTierSnapshot.MostProgress(personalTierFloor,desired);
        grantedAll=null;deferredFloor=null;
    }

    private void UpdateHeld(int number,string kind,int count,PersonalTierSnapshot? floor,bool triple)
    {
        deferredFloor=PersonalTierSnapshot.MostProgress(deferredFloor,floor);
        // The bag may arrive without the grant. Only a verified automatic
        // result may bypass the three separate native distribution counters.
        if(triple && floor==deferredFloor)grantedAll=floor;
        if(kind=="AllUp")
        {
            if(automaticScroll!=number){automaticScroll=number;nextAutomatic=0;}
            return;
        }
        automaticScroll=0;
        if(picking!=null && count>heldCount)return; // keep the visible picker out of the pending count
        if(heldNumber==number && heldCount==count && heldKind==kind)return;
        if(count>heldCount)MultiplayerUI.PushSystemMessage($"卷轴已保留，共 {count} 张。按 Esc 打开「待领卷轴」选择属性。",5.5);
        if(count==0 || heldRequest.Ticket!=heldNumber || count>=heldCount)heldPanel=false;
        heldCount=count;heldNumber=number;heldKind=kind;
        pauseUiRebuildRequested=true;
    }

    private void RequestHeld(NetNode n,char color,int? presented=null)
    {
        if(n!=_net || !n.IsAlive || automaticScroll>0 || !CanSpendLocal(n) ||
           !heldRequest.Begin(actorEpoch,heldNumber,presented??heldNumber,heldKind,color,Environment.TickCount64))return;
        pauseUiRebuildRequested=true;
        SendScrollClaim(n,heldRequest.Ticket,heldRequest.Color,false);
    }

    private void GrantHeld(NetNode n,int sender,int number,char color,PersonalTierSnapshot expected,bool live)
    {
        if(sender is <1 or >PartyLimits.MaxPlayers || ScrollActor(n,sender) is not {} key ||
            !expected.FromInventory || !MayMergeNativeWorld(n) || scrollBank.Find(key,number) is not {} entry ||
            !DeferredScrollBook.CanClaim(entry.Receipt.Kind,color))return;
        long now=Environment.TickCount64;
        if(now<nextSpend[sender])return;
        nextSpend[sender]=now+380;
        if(entry.Result is {} prior)
        {
            if(entry.Choice==color.ToString())ReplyScrollClaim(n,sender,number,color,prior);
            nextScrollStatus=0;
            return;
        }
        if(sender==1)
        {
            if((live?picking!=entry.Receipt:!CanSpendLocal(n)) || ScrollTiers(me.inventory)!=expected)return;
        }
        else if(!TryGetAuthorityPeer(n,sender,out _,out _,out _,false) ||
                !personalProfiles.TryGetValue(key,out var known) || known.Tiers!=expected ||
                hostTrade?.Contains(sender)==true)return;
        var result=scrollBank.Claim(key,number,color,expected,next=>
        {
            if(sender==1)return StoreWorldPickups(null);
            var before=personalProfiles[key];
            personalProfiles[key]=before with {Tiers=next};
            if(StoreWorldPickups(null))return true;
            personalProfiles[key]=before;
            return false;
        },live);
        if(result==null)return;
        nextScrollStatus=0;
        ReplyScrollClaim(n,sender,number,color,result);
        Logger.Information("[Relay] Deferred scroll peer={Id} ticket={Number} choice={Color} total={Total}",
            sender,number,color,result.Brutality+result.Tactics+result.Survival);
    }

    private void ReplyScrollClaim(NetNode n,int peer,int number,char color,PersonalTierSnapshot result)
    {
#if TOGETHER_QA
        if(peer==2 && color=='A' && Environment.GetEnvironmentVariable("QA_MAPS")=="coopSpecialLoss")
        {
            Logger.Information("[ScrollQA] dropped AllUp grant for {Id} ticket {Ticket}",peer,number);
            return;
        }
#endif
        if(peer==1)AcceptGrant(n,number,color,result);
        else n.SendTogetherTo(peer,DeferredScrollWire.Grant(actorEpoch,number,color,result));
    }

    private bool ReceiveDeferred(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("scrollBag" or "scrollSpend" or "scrollOffer" or "scrollGrant" or "scrollPick"))return false;
        if(p.Length<2 || personalNet!=n || actorEpoch<=0 || !long.TryParse(p[1],out long epoch) || epoch!=actorEpoch)return true;
        if(n.IsHost)
        {
#if TOGETHER_QA
            if(p[0]=="scrollSpend" && sender==2 && Environment.GetEnvironmentVariable("QA_MAPS")=="deferdrop" && !QaSeen("lost-spend"))
            {
                QaMark("lost-spend");
                Logger.Information("[ScrollQA] Dropped first spend packet");
                return true;
            }
#endif
            if(DeferredScrollWire.ReadChoice(p,actorEpoch,sender,true) is {} claim)
                GrantHeld(n,sender,claim.Ticket,claim.Color,claim.Tiers,claim.Live);
            return true;
        }
        if(sender!=1)return true;
        if(p[0]=="scrollOffer")
        {
            if(DeferredScrollWire.ReadOffer(p,actorEpoch,sender,CurrentWorldScope,lastOffered) is {} offer &&
                ObserveScrollReceipt(offer.Receipt,true))OfferSavedChoice(n,offer.Owner,offer.Receipt);
        }
        else if(DeferredScrollWire.ReadChoice(p,actorEpoch,sender,false) is {} grant)
            AcceptGrant(n,grant.Ticket,grant.Color,grant.Tiers);
        else if(DeferredScrollWire.ReadStatus(p,actorEpoch,sender,lastScrollStatus) is {} bag)
        {
            lastScrollStatus=bag.Serial;
            UpdateHeld(bag.Number,bag.Kind,bag.Count,bag.Floor,bag.Triple);
        }
        return true;
    }

    private static ScrollForecast CurrentForecast(dc.en.Hero hero)
    {
        var bag=hero.inventory;
        int adaptive=0;
        void Count(dc.tool.InventItem? slot)
        {
            if(slot?.affixes is not {} modifiers)return;
            for(int i=0;i<modifiers.length;i++)
                if(((object?)modifiers.getDyn(i))?.ToString()=="ColorlessUp")adaptive++;
        }
        for(int i=0;i<bag.nbWeapons;i++)Count(bag.getEquippedWeaponOn(i));
        for(int i=0;i<bag.nbActives;i++)Count(bag.getActiveOn(i));
        Count(bag.getTalisman());
        return new(ScrollTiers(bag),new(hero.brutalityTier,hero.tacticTier,hero.survivalTier),adaptive);
    }

    // Same native scaling used by Hero.updateMaxLife. Never change the
    // inventory to preview an option. Omit the estimate if this hero has
    // an override or a mode where the normal calculation doesn't apply.
    private static int? HeldLifePreview(PersonalTierSnapshot? after)
    {
        if(after==null || me is not {destroyed:false,maxLife:>0,inventory:{} bag} hero)return null;
        try
        {
            int b=hero.brutalityTier,t=hero.tacticTier,s=hero.survivalTier;
            double life=hero.get_infos().props.heroLife;
            var scale=dc.Const.Class.scaleHeroLifeToTier;
            if(scale.Invoke(life,bag,b,t,s)!=hero.maxLife)return null;
            int next=scale.Invoke(life,bag,after.Brutality,after.Tactics,after.Survival);
            return next>0?next:null;
        }
        catch(Exception){return null;}
    }

    private void BuildHeldPanel(dc.h2d.Object root,NetNode n,double top)
    {
        if(!heldPanel || heldCount==0 || tradeDrawerOpen || debugPanelExpanded || root.getScene() is not {} scene)return;
        const double w=366;
        var dock=DisplayStamp.Read(scene).View.DockRight(w,150,top);
        var panel=HudLayout.Place(root,dock.X,dock.Y,dock.Scale);
        var bg=new dc.h2d.Graphics(panel);
        var forecast=CurrentForecast(me);
        bool adaptive=forecast.Adaptive>0 && !heldRequest.Active && automaticScroll==0;
        double height=adaptive?150:122;
        FillRect(bg,0,0,w,height,0x111A2A,1);
        DrawGothicPanel(bg,w,height,34,0x81B5C7);
        int presented=heldNumber;
        if(heldRequest.Active || automaticScroll>0)
        {
            string selected=heldRequest.Color switch {'B'=>"暴虐",'T'=>"战术",'S'=>"生存",_=>"全属性"};
            OverlayText(panel,$"待领 {heldCount} 张",13,5,0xF6D78C,.62,334);
            OverlayText(panel,$"正在确认 {selected} +1…",14,51,0xE1E8ED,.60,334);
            return;
        }
        OverlayText(panel,$"待领 {heldCount} 张   ·   选一项",13,5,0xF6D78C,.60,181);
        OverlayText(panel,$"生命上限 {me.maxLife}",280,7,0xB9D8DB,.52,140,true);
        var options=new[]{('B',"暴虐",0x74363A,me.brutalityTier),('T',"战术",0x503E74,me.tacticTier),
            ('S',"生存",0x255344,me.survivalTier)};
        int count=options.Count(v=>DeferredScrollBook.Permitted(heldKind,v.Item1));
        if(count<=0)return;
        if(adaptive)OverlayText(panel,$"无色加成 +{forecast.Adaptive} 随主属性转移",w/2,117,0xE7D6AC,.5,w-20,true);
        double width=(w-20)/count;
        int index=0;
        foreach(var (color,label,fill,tier) in options)
        {
            if(!DeferredScrollBook.Permitted(heldKind,color))continue;
            double left=13+width*index++;
            var after=forecast.After(color);
            int? health=HeldLifePreview(after);
            string title=after==null?$"{label} +1":$"{label} {tier} 升至 {ScrollForecast.Value(after,color)}";
            var choiceButton=AddPauseButton(panel,left,44,width-6,35,title,
                fill,0x455E7A,0xAABACC,0xFFF3D6,count==3?.49:.56,()=>RequestHeld(n,color,presented));
#if TOGETHER_QA
            Qa651UiControl("held-"+color,choiceButton);
#endif
            OverlayText(panel,health is int next?$"上限 {next}":$"{label} +1",
                left+(width-6)*.5,86,0xC8E8E4,.51,width-10,true);
        }
    }
}
