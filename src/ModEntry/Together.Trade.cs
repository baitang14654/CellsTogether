using dc.tool;
using dc.ui.pause;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record HostTradeJournal(string Before,PersonalRun Plan)
    { public int BeforeLength=>Before?.Length??0; }
    private sealed record TradeView(string Id,int Partner,string Hash,string Own,int OwnLevel,string Other,int OtherLevel,string Phase);
    private sealed record TradeOffer(int Player,long Lease,string Key,PersonalRun Before,PersonalGear Gear);
    private sealed class PartyTrade(string id,int a,int b,TradeOffer first,long deadline)
    {
        internal readonly string Id=id;
        internal readonly int A=a,B=b;
        internal readonly long Until=deadline;
        internal readonly TradeOffer First=first;
        internal TradeOffer? Second;
        internal TradeConsent? Sealed;
        internal string Digest="";
        internal bool Contains(int player)=>player==A || player==B;
    }

    private PartyTrade? hostTrade;
    private HostTradeJournal? hostTradeRecovery;
    private PersonalRun? incomingTradeRecovery;
    private readonly PersonalAssembly tradeDownload=new();
    private readonly Dictionary<int,long> nextTradeWire=[];
    private TradeView? tradeUi;
    private string? localTradeMark,tradeSealId,tradeSelected;
    private long tradeLocalSealUntil,lastTradeWireSerial,nextTradeRecovery;
    private bool tradeDrawerOpen,tradeApplying;
    private int tradeTarget;
    private bool TradeFreezesWorld=>!tradeApplying &&
        (incomingTradeRecovery!=null || Environment.TickCount64<tradeLocalSealUntil);

    private void ResetTradeRoom()
    {
        hostTrade=null;hostTradeRecovery=null;incomingTradeRecovery=null;tradeUi=null;tradeDrawerOpen=false;
        tradeTarget=0; localTradeMark=tradeSealId=tradeSelected=null;
        lastTradeWireSerial=tradeLocalSealUntil=nextTradeRecovery=0;
        tradeDownload.Reset();nextTradeWire.Clear();
    }

    private static string GearHash(PersonalGear[] gear)=>Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(gear)));
    private static string GearToken(PersonalGear row)=>GearHash([row])[..24];
    private static bool TradeHash(string? s,int size)=>s is not null && s.Length==size && s.All(char.IsAsciiHexDigit);
    private static int GearFamily(PersonalGear gear)
    {
        var native=InventItem.Class.fromItem(gear.Id.AsHaxeString(),null);
        if(native?._itemData==null || native.pairedItem!=null || native.altItem!=null ||
           TogetherRules.Keys.Contains(gear.Id) || TogetherRules.SharedRune(gear.Id))return -1;
        if(native.getWeaponData()!=null)return gear.Backpack?2:1;
        return native.getGroup() is int group && group>=0 ? group+10 : -1;
    }

    private bool CanTradeLocal(NetNode n)=>n.IsAlive && LobbySession._inActualRun && !IsRemoteKingTransitionActive &&
        !_localFakeDead && !AwaitingScroll && !ChoosingPerk && !UsingCollector && !IsRecoveryBarrierBlocking(n) &&
        !IsJoinPlacementPending(n) && following==0 && me is {destroyed:false,life:>0} &&
        me._level?.game is {curCine:null} g && g.curLevel==me._level && actorEpoch>0 &&
        (n.IsHost || personalRestored) && TradeBagCanRoundTrip();

    private bool TradeBagCanRoundTrip()
    {
        if(me?.inventory is not {} bag || bag.items is not {} items)return false;
        for(int i=0;i<items.length && i<128;i++)
            if(items.getDyn(i) is InventItem it && (bag.isEquiped(it) || SameNativeProxy(bag.getBackpackWeapon(),it)) &&
               (it.pairedItem!=null || it.altItem!=null))return false;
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
        if(a is <1 or >4 || b is <1 or >4 || a==b || _localFakeDead || me is null ||
           !SyncPersonalRoom(n) || actorEpoch<=0 || !MayMergeNativeWorld(n))return false;
        var own=CurrentNativeWorld(me._level);
        NativeWorldWitness aw=own,bw=own;int ax=me.cx,ay=me.cy,bx=ax,by=ay;
        if(a!=1 && !TryGetAuthorityPeer(n,a,out aw,out ax,out ay,false))return false;
        if(b!=1 && !TryGetAuthorityPeer(n,b,out bw,out bx,out by,false))return false;
        return aw.IsValid && aw.SameGrid(bw) && FindAuthoritativeLevel(aw,true)!=null &&
            Math.Abs(ax-bx)<=8 && Math.Abs(ay-by)<=5;
    }

    private TradeOffer? GetTradeOffer(NetNode n,int player,string token)
    {
        if(!TradeHash(token,24))return null;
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
        var gear=run!.Gear.FirstOrDefault(g=>GearToken(g)==token);
        if(gear==null || GearFamily(gear)<0 || player==1 && !CanOfferLocalGear(gear))return null;
        return new(player,lease,key,run,gear);
    }

    private void SendTradeProfile(NetNode n,int id,PersonalRun profile)
    {
        long now=Environment.TickCount64;
        if(now<nextTradeWire.GetValueOrDefault(id))return;
        nextTradeWire[id]=now+520;
        SendPersonalParts(n,id,"actorTrade",NextPersonalSerial(),PersonalWire(profile));
    }

    private void PutTradeView(TradeView view)
    {
        tradeUi=view;
        if(view.Phase is "invite" or "confirm")
        {
            tradeDrawerOpen=true; debugPanelExpanded=false;
            MultiplayerUI.PushSystemMessage(view.Phase=="invite"?"收到装备交换邀请。按 Esc 查看。":"核对双方装备后再确认。",4.0);
        }
        if(view.Phase=="cancel")
        {
            tradeLocalSealUntil=0;tradeSealId=null;
        }
        pauseUiRebuildRequested=true;
    }

    private void PublishTradeView(NetNode n,int player,TradeView view)
    {
        if(player==1)PutTradeView(view);
        else n.SendTogetherTo(player,$"tradeFeed|{actorEpoch}|{view.Id}|{view.Partner}|{view.Hash}|{view.Own}|{view.OwnLevel}|{view.Other}|{view.OtherLevel}|{view.Phase}");
    }

    private void AnnounceOffer(NetNode n,PartyTrade live)
    {
        var a=live.First.Gear;
        if(live.Second is not {} accepted)
        {
            PublishTradeView(n,live.A,new(live.Id,live.B,"-",a.Id,a.Level,"-",0,"waiting"));
            PublishTradeView(n,live.B,new(live.Id,live.A,"-","-",0,a.Id,a.Level,"invite"));
            return;
        }
        var b=accepted.Gear;
        PublishTradeView(n,live.A,new(live.Id,live.B,live.Digest,a.Id,a.Level,b.Id,b.Level,"confirm"));
        PublishTradeView(n,live.B,new(live.Id,live.A,live.Digest,b.Id,b.Level,a.Id,a.Level,"confirm"));
    }

    private void EndTrade(NetNode n,PartyTrade live,bool committed)
    {
        hostTrade=null;
        string phase=committed?"done":"cancel";
        PublishTradeView(n,live.A,new(live.Id,live.B,"-","-",0,"-",0,phase));
        PublishTradeView(n,live.B,new(live.Id,live.A,"-","-",0,"-",0,phase));
    }

    private static PersonalRun ExchangePlan(TradeOffer own,PersonalGear received,string mark)=>own.Before with
    {
        TradeMark=mark,
        Gear=own.Before.Gear.Select(g=>GearToken(g)==GearToken(own.Gear)?
            received with {Slot=own.Gear.Slot,Backpack=own.Gear.Backpack}:g).ToArray()
    };

    private bool StillOwnsTrade(NetNode n,TradeOffer offered)=>GetTradeOffer(n,offered.Player,GearToken(offered.Gear)) is {} current &&
        current.Lease==offered.Lease && current.Key==offered.Key && SamePersonalGear(current.Before,offered.Before);

    private void CommitTrade(NetNode n,PartyTrade trade)
    {
        if(trade.Second is not {} second || trade.Sealed is not {BothConfirmed:true} consent ||
           !TryTradePair(n,trade.A,trade.B) ||
           !consent.Matches(Environment.TickCount64,trade.First.Player==1?1:n.CombatPlayerLease(trade.First.Player),
              second.Player==1?1:n.CombatPlayerLease(second.Player)) ||
           !StillOwnsTrade(n,trade.First) || !StillOwnsTrade(n,second))
        {EndTrade(n,trade,false);return;}

        var left=ExchangePlan(trade.First,second.Gear,trade.Id);
        var right=ExchangePlan(second,trade.First.Gear,trade.Id);
        var own=trade.A==1?left:trade.B==1?right:null;
        Inventory? staged=null;
        if(own!=null && (!TryStagePersonalRun(own,false,out _,out staged) || staged==null ||
            CapturePersonalRun() is not {} current))
        {EndTrade(n,trade,false);return;}
        if(own!=null && CapturePersonalRun() is {} actual)
            own=own with {Gold=actual.Gold,Cells=actual.Cells,Tiers=actual.Tiers,ReturnPoint=actual.ReturnPoint};
        if(own!=null && hostTradeRecovery!=null){EndTrade(n,trade,false);return;}

        var old=personalProfiles;
        var oldJournal=hostTradeRecovery;
        personalProfiles=new(old,StringComparer.Ordinal);
        personalProfiles[trade.First.Key]=trade.A==1?own!:left;
        personalProfiles[second.Key]=trade.B==1?own!:right;
        if(own!=null)hostTradeRecovery=new(GearHash((trade.A==1?trade.First:second).Before.Gear),own);
        if(!StoreWorldPickups(worldPickups.Capture()))
        {
            personalProfiles=old;hostTradeRecovery=oldJournal;
            EndTrade(n,trade,false);return;
        }
        // Both actor post-images are committed in a single atomic replacement.
        // Disconnecting before this point changes neither inventory. After it, the
        // durable trade mark rejects delayed pre-trade backpack packets.
        EndTrade(n,trade,true);
        if(own!=null && staged!=null)
        {
            try
            {
                tradeApplying=true;
                if(CommitStagedPersonalRun(own,staged))
                {
                    tradeSealId=null;tradeLocalSealUntil=0;
                    TryFlushNativeTrade();
                }
            }
            catch(Exception ex){Logger.Warning(ex,"[Together][Trade] Local bag recovery will retry the committed exchange");}
            finally {tradeApplying=false;}
        }
        if(trade.A!=1)SendTradeProfile(n,trade.A,left);
        if(trade.B!=1)SendTradeProfile(n,trade.B,right);
        Logger.Information("[Together][Trade] Both actors committed id={Id} a={A} b={B}",trade.Id,trade.A,trade.B);
    }

    private void HandleTradeRequest(NetNode n,int sender,string action,string[] args)
    {
        long now=Environment.TickCount64;
        if(!n.IsHost || !SyncPersonalRoom(n) || actorEpoch<=0)return;
        if(action=="start" && args.Length==2 && hostTrade==null && int.TryParse(args[0],out int peer) &&
           TryTradePair(n,sender,peer) && GetTradeOffer(n,sender,args[1]) is {} first)
        {
            hostTrade=new(Guid.NewGuid().ToString("N"),sender,peer,first,now+28000);
            AnnounceOffer(n,hostTrade);return;
        }
        if(hostTrade is not {} live || args.Length<1 || live.Id!=args[0] || !live.Contains(sender))return;
        if(action=="cancel"){EndTrade(n,live,false);return;}
        if(action=="join" && args.Length==2 && sender==live.B && live.Second==null &&
           TryTradePair(n,live.A,live.B) && GetTradeOffer(n,sender,args[1]) is {} second &&
           live.First.Key!=second.Key && GearFamily(live.First.Gear)==GearFamily(second.Gear))
        {
            live.Second=second;
            live.Digest=NativeWorldRecipe.Digest(live.Id+"|"+GearToken(live.First.Gear)+"|"+GearToken(second.Gear))[..24];
            live.Sealed=new(live.A,live.First.Lease,live.B,second.Lease,live.Until);
            AnnounceOffer(n,live);return;
        }
        if(action=="accept" && args.Length==3 && live.Second is {} offer && live.Sealed is {} sealedPlan &&
           live.Digest==args[1] && TradeHash(args[2],64))
        {
            var senderOffer=sender==live.A?live.First:offer;
            if(GearHash(senderOffer.Before.Gear)!=args[2] || !StillOwnsTrade(n,senderOffer))return;
            if(sealedPlan.Approve(sender,sender==1?1:n.CombatPlayerLease(sender),now) && sealedPlan.BothConfirmed)
                CommitTrade(n,live);
        }
    }

    private bool ReceiveTrade(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("tradeReq" or "tradeFeed"))return false;
        if(p.Length<4 || !SyncPersonalRoom(n) || actorEpoch<=0 || !long.TryParse(p[1],out long epoch) || epoch!=actorEpoch)return true;
        if(n.IsHost)
        {
            if(p[0]=="tradeReq" && sender is >=2 and <=4 && p.Length<=6)
                HandleTradeRequest(n,sender,p[2],p[3..]);
        }
        else if(sender==1 && p[0]=="tradeFeed" && p.Length==10 && TradeHash(p[2],32) &&
            int.TryParse(p[3],out int peer) && peer is >=1 and <=4 && peer!=n.id &&
            (p[4]=="-" || TradeHash(p[4],24)) && (p[5]=="-" || LobbySession.IsRoomResourceId(p[5])) &&
            (p[7]=="-" || LobbySession.IsRoomResourceId(p[7])) && int.TryParse(p[6],out int your) && int.TryParse(p[8],out int their) &&
            p[9] is "invite" or "waiting" or "confirm" or "cancel" or "done")
        {
            // A result is scoped to the current invitation and cannot unseal an
            // unrelated action. The commit profile can arrive after the UI receipt.
            if((p[9] is "cancel" or "done") && tradeUi?.Id!=p[2])return true;
            PutTradeView(new(p[2],peer,p[4],p[5],your,p[7],their,p[9]));
        }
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
        if(hostTradeRecovery==null || dc.Main.Class.ME is not {} main || !main.writeSave())return;
        var keep=hostTradeRecovery;hostTradeRecovery=null;
        if(!StoreWorldPickups(worldPickups.Capture()))hostTradeRecovery=keep;
    }

    private void TickTrade(NetNode n)
    {
        long now=Environment.TickCount64;
        if(!SyncPersonalRoom(n) || IsRemoteKingTransitionActive)return;
        if(n.IsHost && hostTrade is {} pending &&
            (now>=pending.Until || !TryTradePair(n,pending.A,pending.B)))EndTrade(n,pending,false);
        if(!CanTradeLocal(n) || now<nextTradeRecovery)return;
        nextTradeRecovery=now+920;
        if(n.IsHost && hostTradeRecovery is {} journal && CapturePersonalRun() is {} live)
        {
            try
            {
                tradeApplying=true;
                if(SamePersonalGear(live,journal.Plan))TryFlushNativeTrade();
                else if(GearHash(live.Gear)==journal.Before)
                {
                    if(RestorePersonalRun(journal.Plan with {Gold=live.Gold,Cells=live.Cells,Tiers=live.Tiers}))TryFlushNativeTrade();
                }
            }
            catch(Exception e){Logger.Debug(e,"[Together][Trade] Host recovery remains journaled");}
            finally {tradeApplying=false;}
        }
        else if(!n.IsHost && incomingTradeRecovery is {} received && CapturePersonalRun() is {} local)
        {
            try
            {
                tradeApplying=true;
                if(RestorePersonalRun(received with {Gold=local.Gold,Cells=local.Cells,Tiers=local.Tiers}))
                {
                    incomingTradeRecovery=null;tradeSealId=null;tradeLocalSealUntil=0;
                    pendingPersonalSave=null;lastPersonalSent="";TickRoomPersonal(n,force:true);
                    MultiplayerUI.PushSystemMessage("交换完成。",4.0);
                }
            }
            catch(Exception e){Logger.Warning(e,"[Together][Trade] Committed equipment remains recoverable after reconnect");}
            finally{tradeApplying=false;}
        }
    }

    private void BuildTradeUi(dc.h2d.Object root,dc.h2d.Object main,NetNode n,DefaultPause ui,double width,double height,double x,double y)
    {
        AddInteractivePillButton(main,9,height-49,width-18,19,"交换装备 · 双方确认",0x25354B,0x426081,0x738DA9,0xE6F4FF,.54,
            ()=>{tradeDrawerOpen=!tradeDrawerOpen;debugPanelExpanded=false;pauseUiRebuildRequested=true;});
        if(!tradeDrawerOpen || root.getScene() is not {} scene)return;
        var panel=new dc.h2d.Object(root);
        var pt=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null){x=Math.Max(10,scene.width-14-348),y=76};
        root.globalToLocal(pt);panel.x=pt.x;panel.y=pt.y;
        var gear=CapturePersonalRun()?.Gear.Where(CanOfferLocalGear).Take(6).ToArray()??[];
        double high=tradeUi is {Phase:"confirm"}?156:Math.Max(170,151+(gear.Length+1)/2*27);
        DrawGothicPanel(new dc.h2d.Graphics(panel),348,high,31,accentColor:0x77AEC4);
        void Line(string value,double row)
        {
            var t=dc.Assets.Class.makeText(value.AsHaxeString(),0xE4F0FD,false,panel);
            t.x=12;t.y=row;t.customScale=.60;t.onResize();
        }
        void Button(double bx,double by,double bw,string label,Action click)=>
            AddInteractivePillButton(panel,bx,by,bw,22,label,0x243651,0x3C5E82,0x7496B2,0xE9F4FF,.53,click);
        Line("装备交换 · 同区域近距离",7);
        if(tradeUi is {Phase:"confirm"} confirm)
        {
            Line("给出："+confirm.Own+"  Lv."+confirm.OwnLevel,42);
            Line("收到："+confirm.Other+"  Lv."+confirm.OtherLevel,67);
            Button(12,103,152,tradeSealId==confirm.Id?"等待对方确认":"确认交换",()=>
            {
                if(tradeSealId==confirm.Id || !CanTradeLocal(n) || CapturePersonalRun() is not {} meNow ||
                   !meNow.Gear.Any(g=>g.Id==confirm.Own && g.Level==confirm.OwnLevel && CanOfferLocalGear(g)))return;
                tradeSealId=confirm.Id;tradeLocalSealUntil=Environment.TickCount64+30000;
                TradeRequest(n,"accept",confirm.Id,confirm.Hash,GearHash(meNow.Gear));pauseUiRebuildRequested=true;
            });
            Button(176,103,159,"取消",()=>TradeRequest(n,"cancel",confirm.Id));
            return;
        }
        if(tradeUi is {Phase:"waiting"} wait)
        {Line("等待对方挑选同类装备。",42);Button(12,80,150,"撤回",()=>TradeRequest(n,"cancel",wait.Id));return;}
        bool invited=tradeUi is {Phase:"invite"};
        if(invited)
            Line($"玩家 {tradeUi!.Partner} 提议：{tradeUi.Other} Lv.{tradeUi.OtherLevel}",42);
        else
        {
            if(tradeUi?.Phase=="done")Line("双方已提交。",42);
            else if(tradeUi?.Phase=="cancel")Line("已取消，未交换装备。",42);
            else Line(TradeBagCanRoundTrip()?"先选队友，再选要给出的同类装备。":"当前有成对或变体装备，暂不支持交换。",42);
            int j=0;
            foreach(int raw in locations.Keys.Where(id=>id!=n.id && id is >=1 and <=4).Take(3))
            {
                int who=raw;
                Button(12+j++*108,65,99,tradeTarget==who?$"已选玩家 {who}":$"玩家 {who}",
                    ()=>{tradeTarget=who;pauseUiRebuildRequested=true;});
            }
        }
        for(int i=0;i<gear.Length;i++)
        {
            var g=gear[i];string token=GearToken(g);
            Button(12+i%2*162,91+i/2*27,155,(token==tradeSelected?"✓ ":"")+g.Id+" Lv."+g.Level,
                ()=>{tradeSelected=token;pauseUiRebuildRequested=true;});
        }
        double at=118+Math.Max(0,(gear.Length-1)/2)*27;
        Button(12,at,152,invited?"提交交换物":"发邀请",()=>
        {
            if(!CanTradeLocal(n) || tradeSelected is not {} token || !gear.Any(g=>GearToken(g)==token))return;
            if(!n.IsHost)TickRoomPersonal(n,force:true);
            if(invited && tradeUi is {Phase:"invite"} offer)TradeRequest(n,"join",offer.Id,token);
            else if(tradeTarget>0 && tradeTarget!=n.id)TradeRequest(n,"start",tradeTarget.ToString(),token);
        });
        if(invited)Button(176,at,140,"拒绝",()=>TradeRequest(n,"cancel",tradeUi!.Id));
    }
}
