using dc.en;
using HaxeProxy.Runtime;
using dc.en.inter.npc;
using dc.en.loot;
using dc.tool;
using dc.ui;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly CollectorVisitors shopUsers=new();
    private readonly Dictionary<int,int> shopReceiptSeq=[];
    private int shopSerial;
    private long shopInvestSerial,nextShopInvestSend,sharedResourceSaveAt;
    private (string Scope,long Id,string Project)? pendingShopInvest;
    private readonly CellReceipts sharedCellReceipts=new();
    private ForgeLegendary? activeForge;
    private long nextShopReport;
    private bool refreshPanelRequested;
    private (CollectorPanel Ui,string Project,int Index)? rebuildChoice;
    private CollectorPanelNpc? explicitlyRequestedShop;
    private CollectorPanel? authorizedCollectorPanel;
    private bool rejectingCollectorPanel;
    internal bool UsingCollector=>panel is {destroyed:false};

    private void ClearPanelRound()
    {
        panel=null;
        authorizedCollectorPanel=null;
        explicitlyRequestedShop=null;
        nextShopReport=0;
        refreshPanelRequested=false;
        rebuildChoice=null;
        stationSeat=nextStationReport=0;
        stationReports.Clear();
        seenPlans.Clear();pendingPlans.Clear();submittedPlans.Clear();nextPlanRetry=0;
        investingPanel=null;
        shopUsers.Clear();
        shopReceiptSeq.Clear();
        pendingShopInvest=null;
        sharedCellReceipts.Clear();
        activeForge=null;
        sharedResourceSaveAt=0;
    }

    private bool CollectorLive => _net is {IsAlive:true} && LobbySession._inActualRun;

    private int? nativeInteractFrame;

    private void InstallSharedProgress()
    {
#if TOGETHER_QA
        if(Environment.GetEnvironmentVariable("QA_MAPS")=="coopAidEdge")EdgeHook();
#endif
        // v35's onFocus builds the "Talk" prompt. Let the native NPC run
        // focus, greet, dialogue, cooldown and activation. Scope permission
        // to the local player's call so a later frame cannot reuse it.
        Hook_Hero.activateFocus+=(orig,hero,held)=>
        {
            // #2062 clears focus before onActivate. A prompt can appear
            // and be consumed between two rescue updates. Bind this use
            // of R to the same hxd input frame as #6545 (Key.isPressed).
            if(hero.focused!=null && me!=null && SameNativeProxy(hero,me) &&
               dc.hxd.Key.Class.isPressed(RescueBinding.DefaultKey))
                nativeInteractFrame=dc.hxd.Timer.Class.frameCount;
#if TOGETHER_QA
            if(qaTierDrop!=null && hero.focused is {} focus)QaScrollFocus(hero,focus,"focus");
            if(edgeSeat!=null)EdgeNative(hero,held);
            if(aiSeat!=null)AiFocusCallback(hero,held);
            if(scMode!="")ScActivated(hero,held);
#endif
            if(!CollectorLive || !SameNativeProxy(hero,me) || hero.focused is not CollectorPanelNpc npc)
            {orig(hero,held);return;}
            if(npc.destroyed || npc._level is not {destroyed:false} location || !SameNativeProxy(location,hero._level) || _localFakeDead || UsingCollector ||
               IsRemoteKingTransitionActive || hero._level?.game?.curCine is {destroyed:false} ||
               !npc.canBeActivated(hero))return;
            explicitlyRequestedShop=npc;
            try {orig(hero,held);}
            finally {explicitlyRequestedShop=null;}
        };
        Hook_CollectorPanelNpc.openPanel+=(orig,npc)=>
        {
            if(!CollectorLive) {orig(npc);return;}
            if(UsingCollector || _localFakeDead || !SameNativeProxy(explicitlyRequestedShop,npc) ||
               npc._level==null || !SameNativeProxy(npc._level,me?._level)) return;
            orig(npc);
        };
        Hook__CollectorPanel.__constructor__+=(orig,ui,npc)=>
        {
            if(!CollectorLive || npc==null) {orig(ui,npc!);return;}
            bool authorized=SameNativeProxy(explicitlyRequestedShop,npc) && !UsingCollector &&
                !_localFakeDead && npc._level!=null && SameNativeProxy(npc._level,me?._level);
            if(authorized)
            {
                authorizedCollectorPanel=ui;
                explicitlyRequestedShop=null;
                try {orig(ui,npc);}
                catch
                {
                    if(SameNativeProxy(authorizedCollectorPanel,ui))authorizedCollectorPanel=null;
                    if(SameNativeProxy(panel,ui)){panel=null;ReportPanel(false);}
                    throw;
                }
                return;
            }
            // Reference builds can directly construct the panel from fixedUpdate; the
            // public onFocus/openPanel hook is not the only native path.
            orig(ui,npc);
            RejectUnrequestedCollector(ui);
        };
        Hook_CollectorPanel.tryInvest+=(orig,ui)=>
        {
            if(!CollectorLive || ui.collectorNpc==null || me?._level?.game?.user?.itemMeta is not {} meta ||
               _net is not {} n) return orig(ui);
            if(ui.destroyed || !SameNativeProxy(authorizedCollectorPanel,ui) || _localFakeDead ||
               IsRemoteKingTransitionActive || !SameNativeProxy(ui.collectorNpc._level,me._level))return 0;
            string id=SelectedProject(ui);
            var item=id.Length>0 && cellPrices.ContainsKey(id) && meta.hasRevealedItem(id.AsHaxeString())
                ?meta.getItemProgress(id.AsHaxeString()):null;
            if(!n.IsHost)
            {
                if(item==null || item.unlocked || me.cells<=0 || !meta.canInvestOnItem(id.AsHaxeString()) ||
                    pendingShopInvest!=null || IsRemoteKingTransitionActive ||
                    CurrentWorldScope is not {Length:>0} guestScope) return 0;
                shopInvestSerial=Math.Max(shopInvestSerial+1,DateTime.UtcNow.Ticks);
                investingPanel=ui;
                pendingShopInvest=(guestScope,shopInvestSerial,id);
                nextShopInvestSend=0;
                SendCollectorInvestment(n);
                return 1;
            }
            int before=item?.investedCells??0;
            bool owned=item?.unlocked==true;
            int cells=me.cells;
            int result=orig(ui);
            if(item!=null && (item.investedCells!=before || item.unlocked!=owned || me.cells<cells))
                PublishCollectorInvestment(n,n.id,id,item,cells-me.cells);
            return result;
        };
        Hook_ForgeLegendary.initLegendaryForge+=(orig,ui)=>
        {
            orig(ui);
            if(CollectorLive)activeForge=ui;
        };
        Hook_ForgeLegendary.onTryToInvest+=(orig,ui,tier)=>
        {
            if(!CollectorLive || _net is not {} n)return orig(ui,tier);
            if(n.IsHost)
            {
                bool ok=orig(ui,tier);
                if(ok)MarkSharedResourcesChanged();
                return ok;
            }
            if(me==null || me.cells<=0 || pendingShopInvest!=null || IsRemoteKingTransitionActive ||
               me._level?.game?.user?.itemMeta?.f_canInvestOn(tier)!=true ||
               CurrentWorldScope is not {Length:>0} scope)return false;
            activeForge=ui;
            investingPanel=null;
            shopInvestSerial=Math.Max(shopInvestSerial+1,DateTime.UtcNow.Ticks);
            pendingShopInvest=(scope,shopInvestSerial,$"forge_{tier}");
            nextShopInvestSend=0;
            SendCollectorInvestment(n);
            return true;
        };
        Hook_ForgeLegendary.onDispose+=(orig,ui)=>
        {
            if(SameNativeProxy(ui,activeForge))activeForge=null;
            orig(ui);
        };
        dc.en.loot.Hook_Blueprint.pickUp+=(orig,plan,hero)=>
        {
            if(CollectorLive && SameNativeProxy(hero,me) && _net is {DrivesCombat:true,IsHost:false} n &&
               n.LocalSeat is {Delegated:true} group && group.Owner==n.id &&
               group.World.SameGrid(CurrentNativeWorld(hero._level)))ReportPlan(n,group,plan);
            orig(plan,hero);
        };
        Hook_Hero.pickBlueprint+=(orig,hero,key)=>
        {
            if(!SameNativeProxy(hero,me) || !CollectorLive || _net is not {} n ||
               key?.ToString() is not {} project || !LobbySession.IsRoomResourceId(project) ||
               hero._level is not {destroyed:false} level || CurrentWorldScope is not {Length:>0} scope)
                return orig(hero,key!);

            // The pickup may run other callbacks, including a warp. Keep its original location.
            int x=hero.cx,y=hero.cy;
            bool added=orig(hero,key);
            if(!added || _net!=n || !CollectorLive || !SameNativeProxy(hero,me) ||
               !SameNativeProxy(level,hero._level) || !CoopWorldScope.Matches(CurrentWorldScope,scope))return added;
            if(n.IsHost) MarkSharedResourcesChanged();
            else n.SendTogether(CollectorWire.Plan(scope,project,x,y));
            return added;
        };
    }

#if TOGETHER_QA
    private void OpenLocalCollector(CollectorPanelNpc npc,Hero hero)
    {
        hero.setFocus(npc);
        hero.activateFocus(false);
    }
#endif

    private void RejectUnrequestedCollector(CollectorPanel ui)
    {
        if(rejectingCollectorPanel || ui.destroyed) return;
        rejectingCollectorPanel=true;
        try
        {
            ui.close();
            if(!ui.destroyed) ui.destroy();
#if TOGETHER_QA
            Logger.Debug("[ROOM647][COLLECTOR] blocked unsolicited native panel");
#endif
        }
        finally {rejectingCollectorPanel=false;}
    }

    private void SendCollectorInvestment(NetNode n)
    {
        if(pendingShopInvest is not {} pending || Environment.TickCount64<nextShopInvestSend) return;
        nextShopInvestSend=Environment.TickCount64+550;
        n.SendTogether(CollectorWire.Invest(pending.Scope,pending.Id,pending.Project));
    }

    private ItemProgress? InvestRemoteCell(string id)
    {
        if(me?._level?.game?.user?.itemMeta is not {} meta ||
           !cellPrices.TryGetValue(id,out int cost) || cost<=0) return null;
        var key=id.AsHaxeString();
        if(!meta.hasRevealedItem(key) || meta.getItemProgress(key) is not {} row || row.unlocked || row.investedCells>=cost ||
           !meta.canInvestOnItem(key)) return null;
        int before=row.investedCells;
        meta.investOnItemProgress(key);
        if(!row.unlocked && row.investedCells>=cost) meta.unlockItem(key);
        if(row.investedCells==before && !row.unlocked) return null;
        if(row.unlocked)meta.revealAllBaseItems();
        return row;
    }

    private void PublishCollectorInvestment(NetNode n,int peer,string id,ItemProgress item,int spent,string? source=null)
    {
        MarkSharedResourcesChanged();
        string scope=source??CurrentWorldScope;
        if(scope.Length==0)return;
        var receipt=CollectorWire.Receipt(scope,peer,++shopSerial,id,item.investedCells,item.unlocked,spent);
        RecordCollectorReceipt(peer,receipt.Split('|'));
        n.SendTogether(receipt);
        RefreshCollector();
    }

    private void RefreshCollector()
    {
        try
        {
            if(activeForge is {destroyed:false} forge && me!=null)
            {
                bool animate=false;
                forge.count?.setValue(me.cells,ref animate);
                forge.updateChoice();
            }
            if(panel is not {destroyed:false,metaList:{} list} || IsRemoteKingTransitionActive)return;
            refreshPanelRequested=!list.isBatchProcessingDone;
            if(refreshPanelRequested)return;
            // #14846 copies a sorted, filtered snapshot once. A new blueprint or a
            // locally revealed ItemProgress replaced by the host needs a new list.
            // Keep the live panel (and any outstanding payment) attached.
            if(list.parentFlow!=null && me?._level?.game?.user?.itemMeta?.itemProgress is {} catalog &&
               list.metaItems is {} snapshot)
            {
                var known=new Dictionary<string,ItemProgress>(StringComparer.Ordinal);
                for(int i=0;i<snapshot.length;i++)
                    if(snapshot.getDyn(i) is ItemProgress row && row.itemId?.ToString() is {} key)known[key]=row;
                for(int i=0;i<catalog.length;i++)
                {
                    if(catalog.getDyn(i) is not ItemProgress live || live.itemId?.ToString() is not {} key ||
                       known.TryGetValue(key,out var old) && SameNativeProxy(old,live) || !panel.baseFilter(live))continue;
                    var fresh=new dc.ui._CollectorPanel.MetaList(list.parentFlow,list.baseFilter,list.userFilter,
                        panel.getEmptyStr(),panel.collectorNpc);
                    fresh.onBatchDone=list.onBatchDone;
                    fresh.onAllBatchesDone=list.onAllBatchesDone;
                    rebuildChoice=(panel,SelectedProject(panel),list.selIndex);
                    panel.metaList=fresh;
                    list.remove();
                    refreshPanelRequested=true;
                    return;
                }
            }
            // #14807 only redraws existing bars. Re-evaluate #14800 dependency
            // predicates first and move the cursor only when its row disappears.
            if(list.entries is {length:>0} rows)
            {
                int cursor=list.selIndex;
                if(rebuildChoice is {} restore && SameNativeProxy(restore.Ui,panel))
                {
                    cursor=restore.Index;
                    for(int i=0;i<rows.length;i++)
                        if(rows.getDyn(i) is ListEntry row && row.data?.itemId?.ToString()==restore.Project)
                        {cursor=i;break;}
                }
                rebuildChoice=null;
                list.filterEntries(panel.filterEntries,null!);
                int best=-1;
                for(int i=0;i<rows.length;i++)
                    if(rows.getDyn(i) is ListEntry {visible:true} &&
                       (best<0 || Math.Abs(i-cursor)<Math.Abs(best-cursor)))best=i;
                if(best>=0 && best!=list.selIndex)
                {
                    bool instant=true,scroll=true;
                    list.select(best,ref instant,ref scroll,null!);
                }
            }
            panel.updateEntries();
            panel.updateItemDesc();
            panel.cellCount?.update();
        }
        catch(Exception e) { Logger.Debug(e,"[Together] Collector panel closing"); }
    }

    private void MarkSharedResourcesChanged(bool flush=true)
    {
        if(me?._level?.game?.user is not {} user || user.mainGameData is not {gameSeed:>0} run ||
           _net is not {IsAlive:true,IsHost:true}) return;
        if(LobbySession.CaptureRoomResources(user,run.gameSeed,me,force:flush)) LobbySession.SendCachedGeneratePayload();
        // Ordinary mob-cell showers follow vanilla checkpoint/quit persistence.
        // An unlock, blueprint or permanent rune still requests a save immediately.
        if(flush && sharedResourceSaveAt==0) sharedResourceSaveAt=Environment.TickCount64+350;
    }

    private static string SelectedProject(CollectorPanel ui)
    {
        var list=ui.metaList;
        if (list==null || list.selIndex<0) return "";
        int i=list.selIndex;
        if (list.entries!=null && i<list.entries.length && list.entries.getDyn(i) is ListEntry entry &&
            entry.data?.itemId!=null) return entry.data.itemId.ToString();
        return list.metaItems!=null && i<list.metaItems.length && list.metaItems.getDyn(i) is ItemProgress row
            ? row.itemId?.ToString()??"" : "";
    }

    private void PanelOpened(CollectorPanel ui)
    {
        if (panel!=null || _net is not {IsAlive:true} n || ui.collectorNpc==null || !LobbySession._inActualRun) return;
        panel=ui;
        Logger.Information("[Together] Collector open role={Role} area={Area} cells={Cells}",n.IsHost?"host":"guest",Area,me.cells);
        ReportPanel(true);
    }

    private void ReportPanel(bool open)
    {
        if (_net is {IsAlive:true} n && CurrentWorldScope is {Length:>0} scope)
            n.SendTogether(CollectorWire.Presence(scope,n.id,open));
        nextShopReport=Environment.TickCount64+600;
    }

    private bool RecordCollectorReceipt(int peer,string[] words)
    {
        if(!CollectorWire.Record(words,peer,cellPrices,shopReceiptSeq,out int total,out int spent))return false;
        Logger.Information("[Together][Collector] receipt peer={Peer} project={Project} investment={Total} unlocked={Unlock} spent={Spent}",
            peer,words[4],total,words[6]=="1",spent);
        if(peer!=_net?.id && words[6]=="1" && ModCore.Modules.GetText.Instance!=null)
            MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(LobbySession.FormatLocalized(
                "Player {0} unlocked {1} for the room at the Collector.",peer,ProjectDisplayName(words[4])));
        return true;
    }

    private static string ProjectDisplayName(string id)
    {
        try
        {
            var data=dc.Data.Class.item.byId.get(id.AsHaxeString());
            if(data is Hashlink.Proxy.Objects.IHashlinkFieldObject f && f.GetFieldValue("name") is {} label)
                return label.ToString()??id;
        }
        catch { }
        return id;
    }

    private bool ReceiveSharedProgress(NetNode n,int sender,string[] p)
    {
        if (PersonalSaveBoundary.IsLegacyProgressAction(p[0]) || p[0] is "visit" or "shop" or "shopping") return true;
        if(p[0]=="planSeen"){ObservePlan(n,sender,p);return true;}
        if(p[0]=="station"){ReceiveStation(n,sender,p);return true;}
        if(p[0] is not ("collectorPresence" or "collectorReceipt" or "collectorInvest" or "collectorResult" or "roomBlueprint")) return false;
        if(p.Length<4)return true;
        if(p[0]=="roomBlueprint")
        {
            ClaimPlan(n,sender,p);
            return true;
        }
        if(p[0]=="collectorResult")
        {
            SettleInvestment(n,sender,p);
            return true;
        }
        if(p[0]=="collectorInvest")
        {
            if(CollectorWire.Request(p,n.IsHost,sender,out long serial))
            {
                ItemProgress? changed=null;
                bool forged=false;
                long lease=n.CombatPlayerLease(sender);
                var decision=sharedCellReceipts.Decide(sender,lease,p[1],serial,p[3],()=>
                {
                    bool forge=p[3].StartsWith("forge_",StringComparison.Ordinal);
                    if(IsRemoteKingTransitionActive || !CanRemoteInvest(n,sender,lease,p[1],forge))return default;
                    if(!forge)
                    {
                        changed=InvestRemoteCell(p[3]);
                        return new(changed!=null,changed?.unlocked==true);
                    }
                    forged=int.TryParse(p[3].AsSpan(6),out int tier) && tier is >=1 and <=3 &&
                        me?._level?.game?.user?.itemMeta?.f_canInvestOn(tier)==true &&
                        me._level.game.user.itemMeta.f_investOn(tier);
                    return new(forged);
                });
                if(lease>0 && n.CombatPlayerLease(sender)==lease)
                    n.SendTogetherTo(sender,CollectorWire.Result(p[1],sender,serial,decision.Accepted,decision.Unlock?p[3]:null));
                if(changed!=null)PublishCollectorInvestment(n,sender,p[3],changed,1,p[1]);
                if(forged){MarkSharedResourcesChanged();RefreshCollector();}
            }
            return true;
        }
        string expected=CurrentWorldScope;
        if(n.IsHost)
        {
            if(!TryGetAuthorityPeer(n,sender,out var visitor,out _,out _,false))return true;
            expected=FingerprintScope(visitor);
        }
        if(IsRemoteKingTransitionActive ||
           !CollectorWire.PanelPeer(p,n.IsHost,sender,expected,out int peer))return true;
        if(p[0]=="collectorPresence")
        {
            if(n.IsHost && p[3]=="1" && IsKnownPeerWorldDivergent(n,sender))return true;
            bool open=p[3]=="1";
            long lease=n.CombatPlayerLease(sender),now=Environment.TickCount64;
            if(n.IsHost && open && !shopUsers.Open(peer,lease,now,p[1]))submittedPlans.RemoveWhere(s=>s.Peer==peer);
            if(shopUsers.Observe(peer,lease,open,now,p[1]) && n.IsHost)
            {
                DeliverSharedPlans(n,peer,p[1],open);
                n.SendTogether(string.Join('|',p));
            }
        }
        else if(p[0]=="collectorReceipt") RecordCollectorReceipt(peer,p);
        return true;
    }

    private bool RoomResourceNearPeer(int peer,int x,int y) =>
        x is >=0 and <=50000 && y is >=0 and <=50000 &&
        locations.TryGetValue(peer,out var loc) && loc.Map==Area && me?._level!=null &&
        loc.Branch==ComputeCanonicalBranchToken(me._level) && Environment.TickCount64-loc.Seen<=2000 &&
        Math.Abs(loc.X-x)<=9 && Math.Abs(loc.Y-y)<=6;

    private void TickSharedProgress(NetNode n)
    {
        long now=Environment.TickCount64;
        ReportStations(n,now);
        if(n.IsHost)RetryPlans(n,now);
        if(refreshPanelRequested && panel?.metaList?.isBatchProcessingDone==true)RefreshCollector();
        if (panel is {destroyed:true}) { panel=null; ReportPanel(false); }
        if (UsingCollector && now>=nextShopReport) ReportPanel(true);
        if(!n.IsHost) SendCollectorInvestment(n);
        else
        {
            if(sharedResourceSaveAt!=0 && now>=sharedResourceSaveAt && downedRoomMove==null &&
                me?._level?.game is {curCine:null,user:{} user})
            {
                sharedResourceSaveAt=0;
                dc.tool.Save.Class.save(user,false);
            }
        }
    }

    internal bool WaitingForPanels(NetNode n)
    {
        RefreshOnline(n);
        if(pendingShopInvest!=null || UsingCollector)return true;
        long now=Environment.TickCount64;
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            if(online.Contains(id) && shopUsers.Open(id,n.CombatPlayerLease(n.IsHost?id:1),now,CurrentWorldScope))return true;
        return false;
    }
}
