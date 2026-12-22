using dc.hl.types;
using dc.tool;
using dc.ui;
using HaxeProxy.Runtime;
using Hashlink.Virtuals;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.AdvancedCoop;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private CollectorPanel? panel;
    private readonly Dictionary<string,int> cellPrices = new(StringComparer.Ordinal);

    private void InstallCollector()
    {
        InstallSharedProgress();
        InstallStory();
        InstallResume();
        // Each UI belongs to the interacting player. Its rows and transaction results
        // come from the selected host room without opening another player's window.
        Hook_CollectorPanel.update += (orig,ui) =>
        {
            if(CollectorLive && ui.collectorNpc!=null && authorizedCollectorPanel!=ui)
            {
                RejectUnrequestedCollector(ui);
                return;
            }
            if (panel==null) PanelOpened(ui);
            orig(ui);
        };
        Hook_CollectorPanel.onDispose += (orig,ui) =>
        {
            if(authorizedCollectorPanel==ui) authorizedCollectorPanel=null;
            if (panel==ui || panel is {destroyed:true}) { panel = null; ReportPanel(false); }
            orig(ui);
        };
    }

    private void TickCollector(NetNode n)
    {
        if (!IsRemoteKingTransitionActive) TickSharedProgress(n);
    }

    private void ResetCollector()
    {
        RestoreStory();
        panel = null;
        transitionItemId = null;
        ClearPanelRound();
    }

    internal void CheckCollectorCatalog(ItemMetaManager? meta)
    {
        RestoreNativeUserAfterGuest();
        ProbeTitle();
        try
        {
            LoadProjectPrices();
            Logger.Information("[Together] Catalog ready, items={Count}, cell projects={Projects}",
                cellPrices.Count,cellPrices.Values.Count(v => v>0));
            var rows = meta?.itemProgress;
            if (Environment.GetEnvironmentVariable("CELLS_TOGETHER_CATALOG_TEST") == "1")
            {
                // Unattached test rows exercise the game's generated proxies without opening a save.
                var sample = ArrayUtils.CreateDyn();
                foreach (var id in cellPrices.Where(p=>p.Value>1).Take(3).Select(p=>p.Key))
                    sample.array.pushDyn(new ItemProgress(id.AsHaxeString()) { investedCells=1, unlocked=false });
                rows = (ArrayObj)sample.array;
                Logger.Information("[Together] Testing isolated collector rows");
            }
            int available = 0;
            if (rows != null)
                for (var i=0;i<rows.length;i++)
                    if (rows.getDyn(i) is ItemProgress entry && entry.itemId != null &&
                        cellPrices.ContainsKey(entry.itemId.ToString())) available++;
            var lib = dc.Assets.Class.gameElements ?? dc.Assets.Class.fx;
            var groups = lib?.groups?.keys();
            bool readable = false;
            if (lib != null && groups != null)
                while (!readable && groups.hasNext()) readable = HasFrame(lib,groups.next(),0);
            Logger.Information("[Together] Readable progress rows={Available}/{Total}, sprite frames={Frames}",
                available,rows?.length ?? 0,readable);
        }
        catch (Exception ex) { Logger.Warning(ex,"[Together] Catalog check failed"); }
    }

    private void LoadProjectPrices()
    {
        if (cellPrices.Count != 0) return;
        var prices = new Dictionary<string,int>(StringComparer.Ordinal);
        var items = dc.Data.Class.item;
        if (items?.byId == null) return;
        var keys = items.byId.keys();
        string? sourceType = null;
        while (keys.hasNext())
        {
            var key = keys.next();
            var obj = items.byId.get(key);
            sourceType ??= obj?.GetType().FullName;
            int cost = obj switch
            {
                Hashlink.Proxy.Objects.IHashlinkFieldObject fields => Convert.ToInt32(fields.GetFieldValue("cellCost")),
                HaxeProxyBase proxy => proxy.ToVirtual<virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_>().cellCost,
                _ => -1
            };
            if (obj != null) prices[key.ToString()] = cost;
        }
        Logger.Information("[Together] Item data source={Type}",sourceType);
        foreach (var price in prices) cellPrices[price.Key] = price.Value;
    }

}
