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
    private string[] transitionWeapons = [];

    private static IEnumerable<string> FallbackWeapons(LootGen source)
    {
        var pool = source.weaponPool?.all;
        if (pool == null) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i=0; i<pool.length; i++)
            if (pool.getDyn(i) is InventItem candidate && Kind(candidate) is { Length: >0 } id && seen.Add(id))
                yield return id;
    }

    // A sublevel can initialize its own pool before the previous level finishes.
    // Use the calling generator when available. Only drop initialization lacks it.
    // Never hand out the pool object or draw another value from the shared loot RNG.
    private InventItem? CheckGeneratedItem(InventItem? item,string step,LootGen? source=null)
    {
        if (_net is not {IsAlive:true, IsHost:false} || item != null) return item;
        Logger.Warning("[Together] Missing item before {Step}, checking the local pool",step);
        foreach (string id in source == null ? transitionWeapons : FallbackWeapons(source))
        {
            try
            {
                var fresh = InventItem.Class.fromItem(id.AsHaxeString(),null);
                if (fresh != null && string.Equals(Kind(fresh),id,StringComparison.Ordinal)) return fresh;
            }
            catch (Exception ex)
            {
                // #552 can reject a catalog entry before creating an item.
                Logger.Warning(ex,"[Together] Cannot build local weapon {Kind} before {Step}",id,step);
            }
        }
        Logger.Warning("[Together] No usable local equipment before {Step}",step);
        return null;
    }

    private void InstallLootChecks()
    {
        Hook_LootGen.initPools += (orig,gen) =>
        {
            if (_net is not {IsAlive:true, IsHost:false}) { orig(gen); return; }
            transitionWeapons = [];
            orig(gen);
            transitionWeapons = FallbackWeapons(gen).ToArray();
            var pool = gen.weaponPool?.all;
            Logger.Information("[Together] Client loot pools ready, equipment={Count}, active={Active}",
                pool?.length ?? 0,gen.activePool?.all?.length ?? 0);
        };
        Hook_LootGen.generate += (orig,gen) =>
        {
            if(s_nativeWorldBuild is {Population:{} saved} build && saved.Matches(gen.maps))
            {
                build.Population=null;
                try { orig(gen); }
                finally { saved.Restore(); }
            }
            else orig(gen);
            if (_net is {IsAlive:true,IsHost:false})
                Logger.Information("[Together] Client loot generation finished");
        };
        Hook_LootGen.finalizeItem += (orig,gen,item,tier,flag,room,tags) =>
            orig(gen,CheckGeneratedItem(item,"loot finalization",gen)!,tier,flag,room,tags);
        Hook_LootGen.addFreeItemAt += (orig,gen,room,x,y,item,flag) =>
        {
            var checkedItem = CheckGeneratedItem(item,"room placement",gen);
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
            // Roll only the exact object the native initializer returned unchanged.
            // A replacement already owns its result, even if an address is reused.
            if (local == null || local._itemData == null || !ReferenceEquals(local,item)
                || IsRemoteKingTransitionActive || !LobbySession._inActualRun || !SameNativeProxy(drop._level,me?._level))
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
                        if (copy != null && !SameNativeProxy(item,copy) && copy.affixes != item.affixes)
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
        { if(me==null || !SameNativeProxy(h,me) || !TryPreciousKeyPickup(e,()=>orig(e,h)))orig(e,h); };
    }
}
