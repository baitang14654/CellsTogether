using dc.tool;
using dc.ui.pause;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Security.Cryptography;
using System.Text.Json;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record HostTradeJournal(string Before,PersonalRun Plan,FlaskStock? PriorStock=null)
    { public int BeforeLength=>Before?.Length??0; }

    private sealed record TradeOffer(int Player,long Lease,string Key,PersonalRun Before,PersonalGear? Gear);
    private sealed class PartyTrade(string id,int a,int b,TradeOffer first,long invitedLease,long deadline,TradeMode mode)
    {
        internal readonly string Id=id;
        internal readonly int A=a,B=b;
        internal readonly long Until=deadline;
        internal readonly TradeOffer First=first;
        internal readonly TradeMode Mode=mode;
        internal TradeOffer? Second;
        internal TradeExchange? Plans;
        internal TradeConsent? Sealed;
        internal string Digest="";
        internal bool Contains(int player)=>player==A || player==B;
        // A numeric seat can be reused before the invitation is answered.
        internal bool StillHere(NetNode n,int player) =>
            player==1 || n.CombatPlayerLease(player)==(player==A ? First.Lease : invitedLease);
        internal bool BothPresent(NetNode n)=>StillHere(n,A) && StillHere(n,B);
    }

    private PartyTrade? hostTrade;
    private HostTradeJournal? hostTradeRecovery;
    private PersonalRun? incomingTradeRecovery;
    private readonly PersonalAssembly tradeDownload=new(),tradeViews=new();
    private readonly Dictionary<int,long> nextTradeWire=[];
    private TradeView? tradeUi;
    // Keep the approved direction and mode until the inventory receipt
    // arrives. The drawing code can receive the next invite in the interim.
    private TradeView? sealedTrade;
    private PersonalRun? sealedEquipment;
    private string? tradeSealId=>sealedTrade?.Id;
    private string? localTradeMark,tradeSelected;
    private long tradeLocalSealUntil,lastTradeWireSerial,nextTradeRecovery,lastTradeViewSerial,nextTradeAsk;
    private bool tradeDrawerOpen,tradeApplying;
    private int tradeTarget,tradeAffixPage;
    private bool TradeSealed=>!tradeApplying &&
        (incomingTradeRecovery!=null || Environment.TickCount64<tradeLocalSealUntil);

    private void ReleaseTradeSeal()
    {
        sealedTrade=null;
        sealedEquipment=null;
        tradeLocalSealUntil=0;
    }

    private void ResetTradeRoom()
    {
        hostTrade=null;hostTradeRecovery=null;incomingTradeRecovery=null;tradeUi=null;tradeDrawerOpen=false;
        tradeTarget=tradeAffixPage=0; localTradeMark=tradeSelected=null;ReleaseTradeSeal();
        lastTradeWireSerial=nextTradeRecovery=lastTradeViewSerial=nextTradeAsk=0;
        tradeDownload.Reset();tradeViews.Reset();nextTradeWire.Clear();
    }

    private static string OfferSnapshot(PersonalRun run,TradeMode mode)=>mode==TradeMode.Flask?
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {run.Gear,run.Flask}))):
        GearHash(run.Gear);

    private static string GearHash(PersonalGear[] gear)=>Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(gear)));
    private static string GearToken(PersonalGear row)=>GearHash([row])[..24];
    private static bool TradeHash(string? s,int size)=>PersonalChannel.Hex(s,size);
    private static int GearFamily(PersonalGear gear)
    {
        var native=CreateProfileGear(gear);
        if(native?._itemData==null || native.pairedItem!=null || native.altItem!=null || IsDualHand(native) ||
           TogetherRules.Keys.Contains(gear.Id) || TogetherRules.SharedRune(gear.Id))return -1;
        if(native.getWeaponData()!=null)return gear.Backpack?2:1;
        return native.getGroup() is int group && group>=0 ? group+10 : -1;
    }

    private bool CanTradeLocal(NetNode n)=>n.IsAlive && LobbySession._inActualRun && !IsRemoteKingTransitionActive &&
        !_localFakeDead && !AwaitingScroll && !ChoosingPerk && !UsingCollector && !IsRecoveryBarrierBlocking(n) &&
        !IsJoinPlacementPending(n) && following==0 && me is {destroyed:false,life:>0} &&
        me._level?.game is {curCine:null} g && SameNativeProxy(g.curLevel,me._level) && actorEpoch>0 &&
        (n.IsHost || personalRestored) && TradeBagCanRoundTrip();

    private bool TradeBagCanRoundTrip()
    {
        if(me?.inventory is not {} bag || bag.items is not {} items)return false;
        for(int i=0;i<items.length && i<128;i++)
            if(items.getDyn(i) is InventItem it && (bag.isEquiped(it) || SameNativeProxy(bag.getBackpackWeapon(),it)) &&
               (it.pairedItem!=null || it.altItem!=null || IsDualHand(it)))return false;
        return true;
    }

    private bool CanOfferLocalGear(PersonalGear gear)
    {
        if(me?.inventory?.items is not {} all)return false;
        for(int i=0;i<all.length && i<128;i++)
            if(all.getDyn(i) is InventItem item && Kind(item)==gear.Id && item.posID==gear.Slot &&
               item.getRawItemLevel()==gear.Level && SameNativeProxy(me.inventory.getBackpackWeapon(),item)==gear.Backpack)
                return item.pairedItem==null && item.altItem==null && GearFamily(gear)>=0;
        return false;
    }

    private bool TryTradePair(NetNode n,int a,int b)
    {
        if(!n.IsHost || a is <1 or >PartyLimits.MaxPlayers || b is <1 or >PartyLimits.MaxPlayers || a==b || me==null ||
           !SyncPersonalRoom(n) || actorEpoch<=0 || !MayMergeNativeWorld(n))return false;
        int peer=a==1?b:a;
        if(assignments[peer] is not {} group || !group.Contains(a) || !group.Contains(b))return false;
        bool Ready(int player,out int x,out int y)
        {
            x=me.cx; y=me.cy;
            if(player==1)return CanTradeLocal(n) && CurrentNativeWorld(me._level).SameGrid(group.World);
            return ConfirmedSeatMember(n,group,player) && RecentCard(player,Environment.TickCount64) is {Down:0} card &&
                card.Run==group.World.Run && TryGetAuthorityPeer(n,player,out var location,out x,out y,false) &&
                location.SameGrid(group.World);
        }
        return Ready(a,out int ax,out int ay) && Ready(b,out int bx,out int by) &&
            Math.Abs((long)ax-bx)<=8 && Math.Abs((long)ay-by)<=5;
    }

    // A null token means an empty return hand (gift or a single charge).
    private TradeOffer? GetTradeOffer(NetNode n,int player,string? token)
    {
        if(token!=null && !TradeHash(token,24))return null;
        PersonalRun? run; string? key; long lease;
        if(player==1)
        {
            if(!TradeBagCanRoundTrip())return null;
            key=LobbySession.GetRoomPersonalKey(personalRoomWorld);lease=1;run=CapturePersonalRun();
        }
        else
        {
            if(!personalPeers.TryGetValue(player,out var peer) || peer.Lease!=n.CombatPlayerLease(player))return null;
            lease=peer.Lease;key=peer.Key;run=personalProfiles.GetValueOrDefault(key);
        }
        if(key==null || lease<=0 || !ValidPersonalRun(run))return null;
        if(token==null)return new(player,lease,key,run!,null);
        var gear=run!.Gear.FirstOrDefault(g=>GearToken(g)==token);
        if(gear==null || GearFamily(gear)<0 || player==1 && !CanOfferLocalGear(gear))return null;
        return new(player,lease,key,run,gear);
    }

    private void SendTradeProfile(NetNode n,int id,PersonalRun profile,bool force=false)
    {
        long now=Environment.TickCount64;
        if(!force && now<nextTradeWire.GetValueOrDefault(id))return;
        nextTradeWire[id]=now+520;
        SendPersonalParts(n,id,"actorTrade",NextPersonalSerial(),PersonalProfile.Encode(profile));
    }

    private void PutTradeView(TradeView view)
    {
        if(view.Phase is "cancel" or "done" && tradeUi?.Id!=view.Id)return;
        if(sealedTrade is {} sealedView && view.Id!=sealedView.Id)
        {
            if(view.Phase=="invite" && _net is {IsAlive:true} n)TradeRequest(n,"cancel",view.Id);
            return;
        }
        // After a committed profile has arrived, cancellation would discard
        // its consent while leaving the player locked during a native retry.
        if(view.Phase=="cancel" && incomingTradeRecovery?.TradeMark==view.Id)return;
        tradeUi=view;
        tradeAffixPage=0;
        if(view.Phase is "invite" or "confirm")
        {
            tradeDrawerOpen=true;debugPanelExpanded=false;
            string note=view.Mode switch {TradeMode.Gift=>"装备赠送",TradeMode.Flask=>"血瓶转赠",_=>"装备交换"};
            MultiplayerUI.PushSystemMessage(view.Phase=="invite"?$"收到{note}邀请。按 Esc 查看。":"请核对双方内容，再确认。",4.0);
        }
        if(view.Phase=="cancel")ReleaseTradeSeal();
        if(view.Phase is "cancel" or "done")tradeSelected=null;
        pauseUiRebuildRequested=true;
    }

    private void PublishTradeView(NetNode n,int player,TradeView view)
    {
        if(player==1)PutTradeView(view);
        else SendPersonalParts(n,player,"tradeFeed",NextPersonalSerial(),
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(view)));
    }

    private void AnnounceOffer(NetNode n,PartyTrade live)
    {
        var a=live.First;
        var mode=live.Mode;
        int delta=mode==TradeMode.Flask?1:0;
        if(live.Second is not {} b || live.Plans is not {} plan)
        {
            PublishTradeView(n,live.A,new(live.Id,live.B,"waiting",mode,Own:a.Gear,Stock:a.Before.Flask,Delta:-delta));
            PublishTradeView(n,live.B,new(live.Id,live.A,"invite",mode,Other:a.Gear,Delta:delta));
            return;
        }
        PublishTradeView(n,live.A,new(live.Id,live.B,"confirm",mode,live.Digest,a.Gear,plan.ToLeft,
            OfferSnapshot(a.Before,mode),a.Before.Flask,-delta));
        PublishTradeView(n,live.B,new(live.Id,live.A,"confirm",mode,live.Digest,b.Gear,plan.ToRight,
            OfferSnapshot(b.Before,mode),b.Before.Flask,delta));
    }

    private void EndTrade(NetNode n,PartyTrade live,bool committed)
    {
        hostTrade=null;
        string phase=committed?"done":"cancel";
        if(live.StillHere(n,live.A))
            PublishTradeView(n,live.A,new(live.Id,live.B,phase,live.Mode,Own:live.First.Gear,
                Delta:live.Mode==TradeMode.Flask?-1:0));
        if(live.StillHere(n,live.B))
            PublishTradeView(n,live.B,new(live.Id,live.A,phase,live.Mode,Other:live.First.Gear,
                Delta:live.Mode==TradeMode.Flask?1:0));
    }

    private TradeOffer? CurrentOffer(NetNode n,TradeOffer offered,TradeMode mode)
    {
        var current=GetTradeOffer(n,offered.Player,offered.Gear==null?null:GearToken(offered.Gear));
        if(current==null || current.Lease!=offered.Lease || current.Key!=offered.Key ||
           current.Before.TradeMark!=offered.Before.TradeMark || !SamePersonalGear(current.Before,offered.Before) ||
           mode==TradeMode.Flask && current.Before.Flask!=offered.Before.Flask)return null;
        return current;
    }

    private static PersonalRun KeepProgress(PersonalRun plan,PersonalRun actual,bool flask)=>plan with
    {
        Gold=actual.Gold,Cells=actual.Cells,Fragments=actual.Fragments,PendingTier=actual.PendingTier,
        Tiers=actual.Tiers,ReturnPoint=actual.ReturnPoint,Talisman=actual.Talisman,
        Flask=flask?plan.Flask:actual.Flask
    };

    private void CommitTrade(NetNode n,PartyTrade trade)
    {
        if(trade.Second is not {} second || trade.Sealed is not {BothConfirmed:true} consent ||
           trade.Plans is not {} plans || !TryTradePair(n,trade.A,trade.B) ||
           !consent.Matches(Environment.TickCount64,trade.First.Player==1?1:n.CombatPlayerLease(trade.First.Player),
                second.Player==1?1:n.CombatPlayerLease(second.Player)) ||
           CurrentOffer(n,trade.First,trade.Mode) is not {} a ||
           CurrentOffer(n,second,trade.Mode) is not {} b)
        {EndTrade(n,trade,false);return;}

        // A room journal can recover only from the exact before image or
        // the exact applied plan. The last autosave may precede a pickup,
        // an unsaved hand change or a sip. Commit that image first. Only
        // host-involving exchanges need an MSave checkpoint.
        if(trade.A==1 || trade.B==1)
        {
            if(hostTradeRecovery!=null || !WriteTradeImage(n) || hostTrade!=trade ||
               !TryTradePair(n,trade.A,trade.B) ||
               !consent.Matches(Environment.TickCount64,trade.First.Player==1?1:n.CombatPlayerLease(trade.First.Player),
                    second.Player==1?1:n.CombatPlayerLease(second.Player)) ||
               CurrentOffer(n,trade.First,trade.Mode) is not {} liveA ||
               CurrentOffer(n,second,trade.Mode) is not {} liveB)
            {
                if(hostTrade==trade)EndTrade(n,trade,false);
                return;
            }
            a=liveA;
            b=liveB;
        }
        bool flask=trade.Mode==TradeMode.Flask;
        var left=KeepProgress(plans.Left,a.Before,flask);
        var right=KeepProgress(plans.Right,b.Before,flask);
        var own=trade.A==1?left:trade.B==1?right:null;
        Inventory? staged=null;
        if(!ValidPersonalRun(left) || !ValidPersonalRun(right) || own!=null &&
           (hostTradeRecovery!=null || !flask && (!TryStagePersonalRun(own,false,out _,out staged) || staged==null)))
        {EndTrade(n,trade,false);return;}

        var old=personalProfiles;
        var oldJournal=hostTradeRecovery;
        personalProfiles=RoomIdentity.AfterTrade(old,(a.Player,a.Key,left),(b.Player,b.Key,right));
        if(own!=null)
        {
            var before=(trade.A==1?a:b).Before;
            hostTradeRecovery=new(GearHash(before.Gear),own,flask?before.Flask:null);
        }
        if(!StoreWorldPickups(worldPickups.Capture()))
        {
            personalProfiles=old;hostTradeRecovery=oldJournal;
            EndTrade(n,trade,false);return;
        }
        // Both post-images became durable together. The mark rejects an
        // older, in-flight inventory snapshot even after a reconnect.
        EndTrade(n,trade,true);
        if(own!=null)
        {
            try
            {
                tradeApplying=true;
                if(flask?ApplyTradeStock(own):CommitStagedPersonalRun(own,staged!))
                {
                    TradeApplied(trade.Mode,trade.A==1);
                    TryFlushNativeTrade();
                }
            }
            catch(Exception ex){Logger.Warning(ex,"[Together][Trade] Retrying journaled transfer");}
            finally {tradeApplying=false;}
        }
        if(trade.A!=1 && trade.StillHere(n,trade.A))SendTradeProfile(n,trade.A,left,true);
        if(trade.B!=1 && trade.StillHere(n,trade.B))SendTradeProfile(n,trade.B,right,true);
        Logger.Information("[Together][Trade] Committed {Kind} id={Id} a={A} b={B}",trade.Mode,trade.Id,trade.A,trade.B);
    }

    private bool ApplyTradeStock(PersonalRun plan)
    {
        if(plan.Flask is not {Valid:true} stock || ReadStock()?.Max!=stock.Max || !ApplyStock(stock))return false;
        localTradeMark=plan.TradeMark;
        return true;
    }

    private void TradeApplied(TradeMode mode,bool sent)
    {
        ReleaseTradeSeal();
        incomingTradeRecovery=null;
        tradeSelected=null;
        pauseUiRebuildRequested=true;
        if(sent && mode!=TradeMode.Swap)gifts=Math.Min(9999,gifts+1);
        string note=mode switch
        {
            TradeMode.Gift=>sent?"装备已送出。":"已收到装备。",
            TradeMode.Flask=>sent?"已送出一口血瓶。":"已收到一口血瓶。",
            _=>"交换完成。"
        };
        MultiplayerUI.PushSystemMessage(note,4.0);
    }

    private void HandleTradeRequest(NetNode n,int sender,string action,string[] args)
    {
        long now=Environment.TickCount64;
        if(!n.IsHost || !SyncPersonalRoom(n) || actorEpoch<=0)return;
        if(action=="retry" && args.Length==1 && TradeHash(args[0],32) && sender!=1 &&
           personalPeers.TryGetValue(sender,out var known) && known.Lease==n.CombatPlayerLease(sender) &&
           personalProfiles.TryGetValue(known.Key,out var ready))
        {
            if(args[0]==ready.TradeMark)SendTradeProfile(n,sender,ready);
            else if(hostTrade?.Id!=args[0] && now>=nextTradeWire.GetValueOrDefault(sender))
            {
                // A lost cancellation must not leave the guest retrying forever.
                nextTradeWire[sender]=now+520;
                PublishTradeView(n,sender,new(args[0],1,"cancel",TradeMode.Swap));
            }
            return;
        }
        if(action is "start" or "give" or "flask" && args.Length==2 && hostTrade==null &&
           int.TryParse(args[0],out int peer) && TryTradePair(n,sender,peer))
        {
            var mode=action switch {"give"=>TradeMode.Gift,"flask"=>TradeMode.Flask,_=>TradeMode.Swap};
            if(GetTradeOffer(n,sender,mode==TradeMode.Flask?null:args[1]) is not {} first ||
               mode==TradeMode.Flask && first.Before.Flask is not {Valid:true,Count:>0})return;
            long invited=peer==1?1:n.CombatPlayerLease(peer);
            if(invited<=0)return;
            hostTrade=new(Guid.NewGuid().ToString("N"),sender,peer,first,invited,now+45000,mode);
            AnnounceOffer(n,hostTrade);return;
        }
        if(hostTrade is not {} live || args.Length<1 || live.Id!=args[0] || !live.Contains(sender))return;
        if(action=="cancel" || now>=live.Until || !live.BothPresent(n)){EndTrade(n,live,false);return;}
        if(action=="join" && args.Length==2 && sender==live.B && live.Second==null)
        {
            if(!TryTradePair(n,live.A,live.B) ||
               GetTradeOffer(n,sender,live.Mode==TradeMode.Swap?args[1]:null) is not {} second ||
               live.First.Key==second.Key || CurrentOffer(n,live.First,live.Mode)==null ||
               TradeExchange.Plan(live.Mode,live.Id,live.First.Before,second.Before,
                   live.First.Gear,second.Gear,GearFamily) is not {} plans)
            {EndTrade(n,live,false);return;}
            live.Second=second;
            live.Plans=plans;
            live.Digest=NativeWorldRecipe.Digest(live.Id+"|"+live.Mode+"|"+
                OfferSnapshot(plans.Left,live.Mode)+"|"+OfferSnapshot(plans.Right,live.Mode))[..24];
            live.Sealed=new(live.A,live.First.Lease,live.B,second.Lease,live.Until);
            AnnounceOffer(n,live);return;
        }
        if(action=="accept" && args.Length==3 && live.Second is {} offer && live.Sealed is {} sealedPlan &&
           live.Digest==args[1] && TradeHash(args[2],64))
        {
            var senderOffer=sender==live.A?live.First:offer;
            if(OfferSnapshot(senderOffer.Before,live.Mode)!=args[2] || CurrentOffer(n,senderOffer,live.Mode)==null)
            {EndTrade(n,live,false);return;}
            if(sealedPlan.Approve(sender,sender==1?1:n.CombatPlayerLease(sender),now) && sealedPlan.BothConfirmed)
                CommitTrade(n,live);
        }
    }

    private bool ReceiveTrade(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("tradeReq" or "tradeFeed"))return false;
        if(p.Length<4 || !SyncPersonalRoom(n) || actorEpoch<=0)return true;
        var channel=PersonalMessages(n);
        if(n.IsHost)
        {
            if(channel.Request(p,sender))
                HandleTradeRequest(n,sender,p[2],p[3..]);
            return true;
        }
        if(p[0]!="tradeFeed" || !channel.Read(p,sender,out var part) || part.Serial<=lastTradeViewSerial ||
           !part.Append(tradeViews,out var encoded))return true;
        try
        {
            if(JsonSerializer.Deserialize<TradeView>(Convert.FromBase64String(encoded)) is not {} view ||
               !view.ValidFor(n.id))return true;
            lastTradeViewSerial=part.Serial;
            PutTradeView(view);
        }
        catch(Exception ex) when(ex is FormatException or JsonException)
        {Logger.Debug(ex,"[Together][Trade] Ignored invalid offer");}
        return true;
    }

    private void TradeRequest(NetNode n,string action,params string[] args)
    {
        if(n.IsHost)HandleTradeRequest(n,1,action,args);
        else n.SendTogether($"tradeReq|{actorEpoch}|{action}|"+string.Join('|',args));
    }

    private void CloseTradePanel()
    {
        tradeDrawerOpen=false;tradeSelected=null;
        if(tradeUi is {Phase:"invite" or "confirm" or "waiting"} view && _net is {IsAlive:true} n &&
            tradeSealId!=view.Id)TradeRequest(n,"cancel",view.Id);
    }

    private void TryFlushNativeTrade()
    {
        if(hostTradeRecovery is not {} keep || _net is not {IsHost:true} n ||
           !WriteTradeImage(n) || !ReferenceEquals(keep,hostTradeRecovery))return;
        hostTradeRecovery=null;
        if(!StoreWorldPickups(worldPickups.Capture()))hostTradeRecovery=keep;
    }

    private void TickTrade(NetNode n)
    {
        long now=Environment.TickCount64;
        if(!SyncPersonalRoom(n) || IsRemoteKingTransitionActive)return;
        if(n.IsHost && hostTrade is {} pending &&
            (now>=pending.Until || !pending.BothPresent(n) || !TryTradePair(n,pending.A,pending.B)))EndTrade(n,pending,false);
        // Keep the actor still, never stop Level.update while a different
        // player is fighting. Boot keeps handling cancellation and receipts.
        if(TradeSealed && me is {destroyed:false} hero && !_localFakeDead)hero.lockControlsS(.12);
        if(!n.IsHost && incomingTradeRecovery==null && tradeSealId is {} seal && now>=nextTradeAsk)
        {
            nextTradeAsk=now+1500;
            TradeRequest(n,"retry",seal);
        }
        if(!CanTradeLocal(n) || now<nextTradeRecovery)return;
        nextTradeRecovery=now+500;
        if(n.IsHost && hostTradeRecovery is {} journal && CapturePersonalRun() is {} live)
        {
            try
            {
                tradeApplying=true;
                if(journal.PriorStock is {} prior)
                {
                    if(live.Flask==journal.Plan.Flask || live.Flask==prior && ApplyTradeStock(journal.Plan))
                        TryFlushNativeTrade();
                }
                else if(TradeExchange.MatchesAppliedGear(live,journal.Plan))TryFlushNativeTrade();
                else if(GearHash(live.Gear)==journal.Before)
                {
#if TOGETHER_QA
                    if(QaGiftCheckpoint && gjStaged && gjRound==0)
                        GjMark("prior",1,new {slot=personalRoomSlot,attempt=personalNativeAttempt,id=journal.Plan.TradeMark,
                            bag=GjBag(live),same=journal.Before==gjBefore});
#endif
                    if(RestorePersonalRun(KeepProgress(journal.Plan,live,false)))TryFlushNativeTrade();
                }
                if(hostTradeRecovery==null && tradeSealId==journal.Plan.TradeMark)
                ReleaseTradeSeal();
            }
            catch(Exception e){Logger.Debug(e,"[Together][Trade] Host recovery remains journaled");}
            finally {tradeApplying=false;}
        }
        else if(!n.IsHost && incomingTradeRecovery is {} received && sealedTrade is {} accepted &&
                accepted.Id==received.TradeMark && CapturePersonalRun() is {} local)
        {
            try
            {
                tradeApplying=true;
                var mode=accepted.Mode;
                bool sent=mode==TradeMode.Flask?accepted.Delta<0:accepted.Own!=null;
                if(mode==TradeMode.Flask ? ApplyTradeStock(received) : RestorePersonalRun(KeepProgress(received,local,false)))
                {
                    TradeApplied(mode,sent);
                    pendingPersonalSave=null;lastPersonalSent="";TickRoomPersonal(n,force:true);
                }
            }
            catch(Exception e){Logger.Warning(e,"[Together][Trade] Committed equipment remains recoverable after reconnect");}
            finally{tradeApplying=false;}
        }
    }

    private bool MatchesApprovedTrade(PersonalRun incoming)
    {
        if (incomingTradeRecovery!=null || sealedTrade is not {Phase:"confirm"} form ||
            !PersonalProfile.AwaitingTrade(incoming,localTradeMark,form.Id)) return false;
        if (form.Mode==TradeMode.Flask)
            return form.Stock is {Valid:true} stock && form.Delta is -1 or 1 &&
                incoming.Flask==stock with {Count=stock.Count+form.Delta};
        // Match the whole approved loadout by slot, including unchanged
        // items. Incoming order need not equal the local inventory order.
        return sealedEquipment!=null && TradeExchange.MatchesAppliedGear(incoming,sealedEquipment);
    }

    private bool CanReceiveTrade(TradeView view,PersonalRun before,out PersonalRun? equipment)
    {
        equipment=null;
        if(OfferSnapshot(before,view.Mode)!=view.Before)return false;
        if(view.Mode==TradeMode.Flask)
            return before.Flask is {Valid:true} f && f==view.Stock && Math.Abs(view.Delta)==1 &&
                f.Count+view.Delta>=0 && f.Count+view.Delta<=f.Max;
        if(view.Mode==TradeMode.Swap && (view.Own==null || view.Other==null) ||
           view.Mode==TradeMode.Gift && (view.Own==null)==(view.Other==null))return false;
        var proposed=before.Gear.ToList();
        if(view.Own is {} give)
        {
            int index=proposed.FindIndex(g=>GearToken(g)==GearToken(give));
            if(index<0 || !CanOfferLocalGear(give))return false;
            proposed.RemoveAt(index);
        }
        if(view.Other is {} receive)
        {
            if(GearFamily(receive)<0 || proposed.Any(g=>g.Slot==receive.Slot &&
                g.Backpack==receive.Backpack && (GearFamily(g)>=10)==(GearFamily(receive)>=10)))return false;
            proposed.Add(receive);
        }
        // Verify both real native inventories before either is committed.
        equipment=before with {Gear=proposed.ToArray()};
        return TryStagePersonalRun(equipment,false,out _,out _);
    }

    private void ConfirmTrade(NetNode n,TradeView view)
    {
        if(sealedTrade!=null || TradeSealed || tradeUi!=view || view.Phase!="confirm" || !CanTradeLocal(n))return;
        if(CapturePersonalRun() is not {} before || !CanReceiveTrade(view,before,out var equipment))
        {
            MultiplayerUI.PushSystemMessage("装备栏或血瓶数量已变化，已停止本次交易。",4.0);
            TradeRequest(n,"cancel",view.Id);return;
        }
        sealedTrade=view;
        sealedEquipment=equipment;
        tradeLocalSealUntil=Environment.TickCount64+47000;
        nextTradeAsk=Environment.TickCount64+1700;
        TradeRequest(n,"accept",view.Id,view.Hash,OfferSnapshot(before,view.Mode));
        pauseUiRebuildRequested=true;
    }

    private bool ProposeTrade(NetNode n,int peer,TradeMode mode,string? token)
    {
        if(sealedTrade!=null || TradeSealed || !CanTradeLocal(n) || peer is <1 or >PartyLimits.MaxPlayers || peer==n.id ||
           mode!=TradeMode.Flask && token==null || mode==TradeMode.Flask && ReadStock() is not {Count:>0})
        {MultiplayerUI.PushSystemMessage(mode==TradeMode.Flask?"请选择队友，并确认还有血瓶。":"请选择队友和要给出的装备。",3.5);return false;}
        if(!locations.TryGetValue(peer,out var at) || at.Map!=Area || at.Branch!=CurrentNativeWorld(me?._level).Branch ||
           me==null || Math.Abs((long)at.X-me.cx)>8 || Math.Abs((long)at.Y-me.cy)>5 || IsRemotePlayerDowned(peer))
        {MultiplayerUI.PushSystemMessage("请靠近同一区域的队友后再交易。",3.5);return false;}
        if(!n.IsHost)TickRoomPersonal(n,force:true);
        string verb=mode switch {TradeMode.Gift=>"give",TradeMode.Flask=>"flask",_=>"start"};
        TradeRequest(n,verb,peer.ToString(),token??"-");
        return true;
    }

    private void RespondToTrade(NetNode n,TradeView invite,string? token)
    {
        if(sealedTrade!=null || TradeSealed || !CanTradeLocal(n) || tradeUi!=invite || invite.Phase!="invite")return;
        if(invite.Mode==TradeMode.Swap && token==null)
        {MultiplayerUI.PushSystemMessage("请选择同类装备。",3.5);return;}
        if(invite.Mode==TradeMode.Flask && (ReadStock() is not {Valid:true} stock || stock.Count>=stock.Max))
        {MultiplayerUI.PushSystemMessage("血瓶已满，无法接收。",3.5);return;}
        if(!n.IsHost)TickRoomPersonal(n,force:true);
        TradeRequest(n,"join",invite.Id,token??"-");
    }

    private static string TradeText(string? raw,string fallback)
    {
        if(string.IsNullOrWhiteSpace(raw))return fallback;
        var result=new System.Text.StringBuilder();
        bool tag=false;
        foreach(char c in raw)
        {
            if(c=='<'){tag=true;continue;}
            if(c=='>'){tag=false;continue;}
            if(!tag && !char.IsControl(c))result.Append(c);
        }
        return result.Length>0?result.ToString():fallback;
    }

    private static string EquipmentName(PersonalGear gear)
    {
        try
        {
            var item=CreateProfileGear(gear);
            if(item?._itemData!=null)return TradeText(item.getOnlyName(Ref<bool>.Null)?.ToString(),gear.Id);
        }
        catch { }
        return gear.Id;
    }

    private static string AffixDescription(PersonalGear gear,int index)
    {
        var id=gear.Affixes[index];
        if(id=="StartItem")return "初始装备";
        if(id=="QualityUp")return "品质提升";
        if(id=="Legendary")return "传奇";
        if(id=="Colorless")return "无色";
        try
        {
            var item=CreateProfileGear(gear);
            if(item?._itemData!=null)
            {
                item.setItemLevel(gear.Level);
                item.addAffix(id.AsHaxeString(),Ref<bool>.Null);
                if(item.hasAffix(id.AsHaxeString()))
                    return TradeText(item.getAffixDesc(id.AsHaxeString())?.ToString(),id);
            }
        }
        catch { }
        return id;
    }

    private void BuildTradeUi(dc.h2d.Object root,dc.h2d.Object main,NetNode n,DefaultPause ui,double x,double width,double top)
    {
        var tradeToggle=AddPauseButton(main,x,56,width,24,tradeDrawerOpen?"收起交易":"交换 · 赠送",0x25354B,0x426081,0x738DA9,0xE6F4FF,.54,
            ()=>{tradeDrawerOpen=!tradeDrawerOpen;heldPanel=debugPanelExpanded=false;pauseUiRebuildRequested=true;});
#if TOGETHER_QA
        Qa651UiControl("trade-toggle",tradeToggle);
#endif
        if(!tradeDrawerOpen || root.getScene() is not {} scene)return;
        const int w=402;
        var dock=DisplayStamp.Read(scene).View.DockRight(w,287,top);
        var panel=HudLayout.Place(root,dock.X,dock.Y,dock.Scale);
        var gear=CapturePersonalRun()?.Gear.Where(CanOfferLocalGear).Take(6).ToArray()??[];
        var view=tradeUi;
        bool invite=view?.Phase=="invite";
        bool compact=invite && view!.Mode!=TradeMode.Swap || view?.Phase=="waiting";
        double high=view?.Phase=="confirm"?209:compact?144:245;
        var plate=new dc.h2d.Graphics(panel);
        FillRect(plate,0,0,w,high,0x0E192B,1);
        DrawGothicPanel(plate,w,high,32,accentColor:0x77AEC4);
        void Line(string value,double row,int color=0xE4F0FD,double size=.57,double pad=12,double span=w-24)
        {
            var t=dc.Assets.Class.makeText(value.AsHaxeString(),color,false,panel);
            HudLayout.CenterLine(t,pad,row,span,20,size*34,0,false);
        }
        void Button(double bx,double by,double bw,string label,Action click,bool chosen=false)=>
            AddPauseButton(panel,bx,by,bw,24,label,chosen?0x544732:0x243651,0x3C5E82,
                chosen?0xE5BF78:0x7496B2,chosen?0xFFE2A4:0xE9F4FF,.53,click);
        string Name(PersonalGear? g)=>g==null?"无":$"{EquipmentName(g)}  Lv.{g.Level}{g.UpgradeSuffix()}"+(g.Backpack?" · 背包":"");
        void ShowAffix(PersonalGear? g,double row)
        {
            if(g==null)return;
            int count=g.Affixes.Length;
            if(count==0){Line("无词条",row,0xA4BACB,.49,24,360);return;}
            int page=tradeAffixPage%count;
            Line($"词条 {page+1}/{count}   "+AffixDescription(g,page),row,0xA5D4DD,.52,24,365);
        }
        string Mode(TradeMode mode)=>mode switch {TradeMode.Gift=>"赠送装备",TradeMode.Flask=>"赠送血瓶",_=>"交换装备"};
        if(view is {Phase:"confirm"})
        {
            Line($"与玩家 {view.Partner} 确认 · {Mode(view.Mode)}",5,0xF5D276,.6,12,262);
            if(view.Mode==TradeMode.Flask && view.Stock is {} f)
            {
                Line(view.Delta<0?"给队友一口血瓶":"收到一口血瓶",56,0xFFE1AD,.67);
                Line($"我的药量    {f.Count} / {f.Max}    变为    {f.Count+view.Delta} / {f.Max}",97);
            }
            else
            {
                Line("给出    "+Name(view.Own),40,0xFFDBAB); ShowAffix(view.Own,66);
                Line("收到    "+Name(view.Other),94,0xA4F0C1);ShowAffix(view.Other,120);
                if((view.Own?.Affixes.Length??0)>1 || (view.Other?.Affixes.Length??0)>1)
                    Button(281,4,108,"下一条词条",()=>{tradeAffixPage++;pauseUiRebuildRequested=true;});
            }
            Button(12,168,182,tradeSealId==view.Id?"等待对方确认":"核对并确认",()=>ConfirmTrade(n,view),true);
            Button(207,168,182,"取消交易",()=>TradeRequest(n,"cancel",view.Id));
            return;
        }
        Line(invite?$"玩家 {view!.Partner} · {Mode(view.Mode)}":"队友交易 · 同区域近距离",5,0xF5D276,.60);
        if(view is {Phase:"waiting"})
        {
            Line($"等待玩家 {view.Partner} 回复 · "+(view.Mode==TradeMode.Flask?"一口血瓶":Name(view.Own)),46);
            Button(12,92,378,"撤回邀请",()=>TradeRequest(n,"cancel",view.Id));return;
        }
        if(invite)
        {
            var request=view!;
            Line(request.Mode==TradeMode.Flask?"队友想赠送一口血瓶":"对方给出    "+Name(request.Other),38,0xA4F0C1);
            ShowAffix(request.Other,65);
            if(request.Mode!=TradeMode.Swap)
            {
                Button(12,99,182,"查看并核对",()=>RespondToTrade(n,request,null),true);
                Button(207,99,182,"拒绝",()=>TradeRequest(n,"cancel",request.Id));return;
            }
        }
        else
        {
            string guidance=view?.Phase switch
            {
                "done"=>TradeSealed?"提交成功，正在接收。":"已完成。可以继续选择。",
                "cancel"=>"已取消。请检查距离、装备类型和空位。",
                _=>TradeBagCanRoundTrip()?"先选队友，再选装备或赠送一口血瓶。":"成对或变体装备暂不支持交易。"
            };
            Line(guidance,36,0xBCD1E3,.52);
            double step=Math.Min(128,(w-18.0)/Math.Max(1,menuPlayers.Count));
            for(int j=0;j<menuPlayers.Count;j++)
            {
                int who=menuPlayers[j];
                Button(12+j*step,63,step-6,step<96?$"P{who}":$"玩家 {who}",
                    ()=>{tradeTarget=who;pauseUiRebuildRequested=true;},tradeTarget==who);
            }
        }
        for(int i=0;i<gear.Length;i++)
        {
            var g=gear[i];string token=GearToken(g);
            Button(12+i%2*195,94+i/2*28,182,Name(g),
                ()=>{tradeSelected=token;tradeAffixPage=0;pauseUiRebuildRequested=true;},token==tradeSelected);
        }
        var selected=gear.FirstOrDefault(g=>GearToken(g)==tradeSelected);
        if(selected!=null)ShowAffix(selected,177);
        else if(gear.Length==0)Line("暂无可交换装备",100,0xA5B7CF);
        string? choice=selected==null?null:tradeSelected;
        if(invite)
        {
            Button(12,207,182,"提交同类装备",()=>RespondToTrade(n,view!,choice),true);
            Button(207,207,182,"拒绝",()=>TradeRequest(n,"cancel",view!.Id));
        }
        else
        {
            Button(12,207,120,"交换装备",()=>ProposeTrade(n,tradeTarget,TradeMode.Swap,choice));
            Button(140,207,120,"赠送装备",()=>ProposeTrade(n,tradeTarget,TradeMode.Gift,choice));
            Button(268,207,120,"送一口血瓶",()=>ProposeTrade(n,tradeTarget,TradeMode.Flask,null));
        }
    }
}
