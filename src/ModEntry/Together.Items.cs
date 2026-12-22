using dc.en;
using dc.tool;
using dc.en.inter;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using dc.level;
using dc.en.loot;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private string? transitionItemId;

    // A client can have a different local item catalogue. At mandatory loot creation
    // boundaries only, use a fresh instance of a valid item from this level's pool.
    // Never reuse an equipped object or advance the shared loot RNG for this repair.
    private InventItem? CheckGeneratedItem(InventItem? item,string step)
    {
        if (_net is not {IsAlive:true, IsHost:false} || item != null) return item;
        Logger.Warning("[Together] Missing item before {Step}, fallback available={Available}",
            step,transitionItemId != null);
        if (transitionItemId == null) return item;
        var fresh = InventItem.Class.fromItem(transitionItemId.AsHaxeString(),null);
        return fresh?._itemData != null ? fresh : item;
    }

    private void InstallLootChecks()
    {
        Hook_LootGen.initPools += (orig,gen) =>
        {
            if (_net is not {IsAlive:true, IsHost:false}) { orig(gen); return; }
            transitionItemId = null;
            orig(gen);
            var pool = gen.weaponPool?.all;
            if (pool != null)
                for (int i = 0; i < pool.length; i++)
                    if (pool.getDyn(i) is InventItem candidate && Kind(candidate) is { Length: >0 } id)
                    { transitionItemId = id; break; }
            Logger.Information("[Together] Client loot pools ready, equipment={Count}, active={Active}",
                pool?.length ?? 0,gen.activePool?.all?.length ?? 0);
        };
        Hook_LootGen.generate += (orig,gen) =>
        {
            orig(gen);
            if (_net is {IsAlive:true,IsHost:false})
                Logger.Information("[Together] Client loot generation finished");
        };
        Hook_LootGen.finalizeItem += (orig,gen,item,tier,flag,room,tags) =>
            orig(gen,CheckGeneratedItem(item,"loot finalization")!,tier,flag,room,tags);
        Hook_LootGen.addFreeItemAt += (orig,gen,room,x,y,item,flag) =>
        {
            var checkedItem = CheckGeneratedItem(item,"room placement");
            if (checkedItem != null || _net is not {IsAlive:true, IsHost:false})
                orig(gen,room,x,y,checkedItem!,flag);
        };
    }

    private void InstallItems()
    {
        InstallLootChecks();
        // Every peer owns one vanilla start/loadout and its own dropped entities. No equipment
        // pickup is relayed. For regular gear, vary only ordinary affixes using a private RNG.
        Hook_ItemDrop.initItem += (orig,drop,item) =>
        {
            if (IsRemoteKingTransitionActive) item = CheckGeneratedItem(item,"drop initialization")!;
            var local = orig(drop,item);
            if (local == null || local._itemData == null || local != item
                || IsRemoteKingTransitionActive || !LobbySession._inActualRun || drop._level != me?._level)
                return local!;
            if (_net is { IsHost:false, IsAlive:true, id: > 1 } client && item != null)
            {
                try
                {
                    var miscCount = item.getMiscAffixCount();
                    var totalAffixes = item.affixes?.length ?? 0;
                    var isLegendary = false;
                    try
                    {
                        var kindName = item.kind?.ToString();
                        if (!string.IsNullOrEmpty(kindName) &&
                            kindName.IndexOf("Legend", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            isLegendary = true;
                        }
                        var affixes = item.affixes;
                        if (!isLegendary && affixes != null)
                        {
                            for (int ai = 0; ai < affixes.length; ai++)
                            {
                                string? af = affixes.getDyn(ai)?.ToString();
                                if (!string.IsNullOrEmpty(af) &&
                                    (af.IndexOf("Legend", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     af.IndexOf("IgnoreGlobalShield", StringComparison.OrdinalIgnoreCase) >= 0))
                                {
                                    isLegendary = true;
                                    break;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                    var hasIgnoreGlobalShield = false;
                    try { hasIgnoreGlobalShield = item.hasAffix("IgnoreGlobalShield".AsHaxeString()); } catch { }
                    var itemId = Kind(item);
                    var group = item.getGroup() ?? -1;
                    if (TogetherRules.ShouldRerollClientItemAffixes(
                            drop.isNew,
                            group,
                            item.canBeForged(),
                            miscCount,
                            totalAffixes,
                            item.pairedItem != null || item.altItem != null,
                            isLegendary,
                            hasIgnoreGlobalShield,
                            Area,
                            itemId))
                    {
                        var copy = item.clone(true,null!);
                        if (copy != null && copy.affixes != item.affixes)
                        {
                            var seed = TogetherRules.PersonalSeed(item.permanentId,client.id);
                            var gen = new dc.level.ItemGen(seed,false);
                            copy.clearAffixes();
                            if (gen.tryAddAffixes(copy,miscCount,false,null,null) && copy.getMiscAffixCount() == miscCount)
                                local.affixes = copy.affixes;
                        }
                    }
                }
                catch (Exception ex) { Logger.Debug(ex,"[Together] Keeping native equipment roll"); }
            }
            return local;
        };
        InstallCollector();
        Hook_PreciousItem.pickUp += (orig,e,h) =>
        { if(h!=me || !TryPreciousKeyPickup(e,()=>orig(e,h)))orig(e,h); };
    }
}
