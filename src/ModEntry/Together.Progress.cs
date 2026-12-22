using dc.en;
using HaxeProxy.Runtime;
using dc.en.inter.npc;
using dc.en.loot;
using dc.tool;
using dc.ui;
using ModCore.Utilities;
using System.Globalization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Dictionary<int,long> shopUsers=[];
    private readonly Dictionary<int,int> shopReceiptSeq=[];
    private int shopSerial;
    private long shopInvestSerial,nextShopInvestSend,sharedResourceSaveAt;
    private (string Scope,long Id,string Project)? pendingShopInvest;
    private readonly CellReceipts sharedCellReceipts=new();
    private ForgeLegendary? activeForge;
    private long nextShopReport;
    private string collectorScope="";
    private CollectorPanelNpc? explicitlyRequestedShop;
    private CollectorPanel? authorizedCollectorPanel;
    private bool rejectingCollectorPanel;
    private long explicitlyRequestedUntil;
    [ThreadStatic] private static int collectorInputDepth;
    internal bool UsingCollector=>panel is {destroyed:false};

    private void ClearPanelRound()
    {
        panel=null;
        authorizedCollectorPanel=null;
        explicitlyRequestedShop=null;
        explicitlyRequestedUntil=nextShopReport=0;
        collectorScope="";
        shopUsers.Clear();
        shopReceiptSeq.Clear();
        pendingShopInvest=null;
        sharedCellReceipts.Clear();
        activeForge=null;
        sharedResourceSaveAt=0;
    }

    private bool CollectorLive => _net is {IsAlive:true} && LobbySession._inActualRun;

    private void InstallSharedProgress()
    {
        Hook_Hero.activateFocus+=(orig,hero,held)=>
        {
            if(hero!=me || !CollectorLive) {orig(hero,held);return;}
            collectorInputDepth++;
            try
            {
                if(hero.focused is CollectorPanelNpc collector && !collector.destroyed)
                    OpenLocalCollector(collector,hero);
                else orig(hero,held);
            }
            finally {collectorInputDepth--;}
        };
        Hook_CollectorPanelNpc.onFocus+=(orig,npc)=>
        {
            // Its native focus callback can directly construct the panel (some versions
            // bypass openPanel). In co-op, only the explicit activation below may open it.
            if(!CollectorLive) orig(npc);
        };
        Hook_CollectorPanelNpc.onActivate+=(orig,npc,hero,held)=>
        {
            if(!CollectorLive) {orig(npc,hero,held);return;}
            if(hero!=null && collectorInputDepth>0) OpenLocalCollector(npc,hero);
        };
        Hook_CollectorPanelNpc.openPanel+=(orig,npc)=>
        {
            if(!CollectorLive) {orig(npc);return;}
            if(UsingCollector || _localFakeDead || explicitlyRequestedShop!=npc ||
               Environment.TickCount64>explicitlyRequestedUntil || npc._level!=me?._level) return;
            orig(npc);
        };
        Hook__CollectorPanel.__constructor__+=(orig,ui,npc)=>
        {
            if(!CollectorLive || npc==null) {orig(ui,npc!);return;}
            bool authorized=explicitlyRequestedShop==npc && Environment.TickCount64<=explicitlyRequestedUntil &&
                !_localFakeDead && npc._level==me?._level;
            if(authorized)
            {
                authorizedCollectorPanel=ui;
                explicitlyRequestedShop=null;
                orig(ui,npc);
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
            string id=SelectedProject(ui);
            var item=id.Length>0 && cellPrices.ContainsKey(id)?meta.getItemProgress(id.AsHaxeString()):null;
            if(!n.IsHost)
            {
                if(item==null || item.unlocked || me.cells<=0 || !meta.canInvestOnItem(id.AsHaxeString()) ||
                    pendingShopInvest!=null || IsRemoteKingTransitionActive ||
                    CurrentWorldScope is not {Length:>0} guestScope) return 0;
                shopInvestSerial=Math.Max(shopInvestSerial+1,DateTime.UtcNow.Ticks);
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
        Hook_Hero.pickBlueprint+=(orig,hero,key)=>
        {
            bool ours=hero==me && CollectorLive && LobbySession.IsRoomResourceId(key?.ToString());
            bool added=orig(hero,key!);
            if(!ours || !added || CurrentWorldScope is not {Length:>0} scope || _net is not {} n) return added;
            if(n.IsHost) MarkSharedResourcesChanged();
            else n.SendTogether($"roomBlueprint|{scope}|{key}|{hero.cx}|{hero.cy}");
            return added;
        };
    }

    private void OpenLocalCollector(CollectorPanelNpc npc,Hero hero)
    {
        if(hero!=me || _localFakeDead || npc._level!=hero._level ||
           IsRemoteKingTransitionActive || UsingCollector || !npc.canBeActivated(hero)) return;
        explicitlyRequestedShop=npc;
        explicitlyRequestedUntil=Environment.TickCount64+1700;
#if TOGETHER_QA
        Logger.Debug("[ROOM647][COLLECTOR] accepted explicit native activation role={Role}",_net?.IsHost==true?"host":"guest");
#endif
        npc.openPanel();
    }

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
        n.SendTogether($"collectorInvest|{pending.Scope}|{pending.Id}|{pending.Project}");
    }

    private bool CanRemoteInvest(int peer,bool forge)
    {
        if(me?._level?.entities is not {} entities || me._level.game?.user?.itemMeta==null ||
           !locations.TryGetValue(peer,out var loc) || loc.Map!=Area ||
           Environment.TickCount64-loc.Seen>3000 || loc.Branch!=ComputeCanonicalBranchToken(me._level) ||
           !forge && (!shopUsers.TryGetValue(peer,out long openUntil) || Environment.TickCount64>=openUntil)) return false;
        for(int i=0;i<entities.length;i++)
            if(entities.getDyn(i) is dc.Entity {destroyed:false} npc && (forge?npc is Blacksmith:npc is CollectorPanelNpc) &&
               Math.Abs(npc.cx-loc.X)<=12 && Math.Abs(npc.cy-loc.Y)<=7) return true;
        return false;
    }

    private ItemProgress? InvestRemoteCell(string id)
    {
        if(me?._level?.game?.user?.itemMeta is not {} meta ||
           !cellPrices.TryGetValue(id,out int cost) || cost<=0) return null;
        var key=id.AsHaxeString();
        if(meta.getItemProgress(key) is not {} row || row.unlocked || row.investedCells>=cost ||
           !meta.canInvestOnItem(key)) return null;
        int before=row.investedCells;
        meta.investOnItemProgress(key);
        if(!row.unlocked && row.investedCells>=cost) meta.unlockItem(key);
        if(row.investedCells==before && !row.unlocked) return null;
        return row;
    }

    private void PublishCollectorInvestment(NetNode n,int peer,string id,ItemProgress item,int spent)
    {
        MarkSharedResourcesChanged();
        if(CurrentWorldScope is not {Length:>0} scope) return;
        var receipt=$"collectorReceipt|{scope}|{peer}|{++shopSerial}|{id}|{item.investedCells}|{(item.unlocked?1:0)}|{Math.Clamp(spent,0,10000)}";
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
            if(panel?.metaList?.isBatchProcessingDone!=true || IsRemoteKingTransitionActive) return;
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
            n.SendTogether($"collectorPresence|{scope}|{n.id}|{(open?1:0)}");
        nextShopReport=Environment.TickCount64+600;
    }

    private bool RecordCollectorReceipt(int peer,string[] words)
    {
        if(words.Length!=8 || !int.TryParse(words[3],NumberStyles.None,CultureInfo.InvariantCulture,out int seq) ||
            seq<=shopReceiptSeq.GetValueOrDefault(peer) || words[4].Length is <1 or >100 ||
            !words[4].All(c=>char.IsAsciiLetterOrDigit(c) || c=='_') || !cellPrices.ContainsKey(words[4]) ||
            !int.TryParse(words[5],out int total) || total is <-2 or >10000000 ||
            words[6] is not ("0" or "1") || !int.TryParse(words[7],out int spent) || spent is <0 or >10000) return false;
        shopReceiptSeq[peer]=seq;
        Logger.Information("[Together][Collector] receipt peer={Peer} project={Project} investment={Total} unlocked={Unlock} spent={Spent}",
            peer,words[4],total,words[6]=="1",spent);
        if(peer!=_net?.id && words[6]=="1")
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
        if(p[0] is not ("collectorPresence" or "collectorReceipt" or "collectorInvest" or "collectorResult" or "roomBlueprint")) return false;
        if(p.Length<4)return true;
        if(p[0]=="roomBlueprint")
        {
            if(n.IsHost && sender is >=2 and <=4 && p.Length==5 && cellPrices.ContainsKey(p[2]) &&
               int.TryParse(p[3],out int x) && int.TryParse(p[4],out int y) && TryGetAuthorityPeer(n,sender,out var world,out int px,out int py,false) &&
               FingerprintScope(world)==p[1] && Math.Abs((long)px-x)<=9 && Math.Abs((long)py-y)<=6 &&
               FindAuthoritativeLevel(world,true)?.entities is {} list)
                for(int i=0;i<list.length;i++)
                    if(list.getDyn(i) is dc.en.loot.Blueprint loot && !loot.destroyed && loot.itemId?.ToString()==p[2] &&
                       DynamicDrop.InRange(loot.cx,loot.cy,x,y))
                    {
                        if (me.pickBlueprint(loot.itemId))
                        {
                            loot.destroy();
                            MarkSharedResourcesChanged();
                        }
                        break;
                    }
            return true;
        }
        if(p[0]=="collectorResult")
        {
            if(!n.IsHost && sender==1 && p.Length==5 && int.TryParse(p[2],out int recipient) && recipient==n.id &&
                long.TryParse(p[3],out long serial) && InvestmentResult.Settle(ref pendingShopInvest,p[1],serial,p[4]))
            {
                if(me is {cells:>0})me.substractCells(1,Ref<bool>.Null);
                RefreshCollector();
                personalNextSend=0;
            }
            return true;
        }
        if(p[0]=="collectorInvest")
        {
            if(n.IsHost && sender is >=2 and <=4 && p.Length==4 && long.TryParse(p[2],out long serial))
            {
                ItemProgress? changed=null;
                bool forged=false;
                bool accepted=sharedCellReceipts.Apply(sender,serial,p[3],()=>
                {
                    bool forge=p[3].StartsWith("forge_",StringComparison.Ordinal);
                    if(!CoopWorldScope.Matches(CurrentWorldScope,p[1]) || IsRemoteKingTransitionActive ||
                       !CanRemoteInvest(sender,forge))return false;
                    if(!forge)return (changed=InvestRemoteCell(p[3]))!=null;
                    return forged=int.TryParse(p[3].AsSpan(6),out int tier) && tier is >=1 and <=3 &&
                        me?._level?.game?.user?.itemMeta?.f_investOn(tier)==true;
                });
                if(changed!=null)PublishCollectorInvestment(n,sender,p[3],changed,1);
                if(forged)MarkSharedResourcesChanged();
                n.SendTogetherTo(sender,$"collectorResult|{p[1]}|{sender}|{serial}|{(accepted?1:0)}");
            }
            return true;
        }
        if(!CoopWorldScope.Matches(CurrentWorldScope,p[1]) || IsRemoteKingTransitionActive)return true;
        if(!int.TryParse(p[2],out int peer) || peer is <1 or >4 ||
            (n.IsHost ? sender!=peer || sender==1 || p[0]=="collectorReceipt" : sender!=1)) return true;
        if(p[0]=="collectorPresence" && p.Length==4 && p[3] is "0" or "1")
        {
            if(p[3]=="1") shopUsers[peer]=Environment.TickCount64+3000;
            else shopUsers.Remove(peer);
            if(n.IsHost) n.SendTogether(string.Join('|',p));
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
        string scope=CurrentWorldScope;
        if(collectorScope!=scope)
        {
            collectorScope=scope;
            shopUsers.Clear();
            shopReceiptSeq.Clear();
        }
        long now=Environment.TickCount64;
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
        return pendingShopInvest!=null || UsingCollector || shopUsers.Any(entry=>entry.Value>Environment.TickCount64 && online.Contains(entry.Key));
    }
}
