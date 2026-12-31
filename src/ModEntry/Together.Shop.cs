using dc.en;
using dc.en.inter;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // A reconstructed shop can legitimately roll a different price,
    // tier or set of affixes. Leave those offers under native control.
    internal ChestSite? PurchasedOffer(ShopBooth booth,Hero? buyer)
    {
        if(_net is not {IsAlive:true} n || personalNet!=n || actorEpoch<=0 ||
            !LobbySession._inActualRun || IsRemoteKingTransitionActive || IsRecoveryBarrierBlocking(n) ||
            buyer==null || !SameNativeProxy(buyer,me))return null;
        try
        {
            if(booth is not {destroyed:false,mimicManager:null,price:>0,item:{} item} ||
                booth.GetType()!=typeof(ShopBooth) || !SameNativeProxy(booth._level,me?._level) ||
                item.isHealingOrFlask() || Kind(item) is not {} kind ||
                !LobbySession.IsRoomResourceId(kind) || SharedDropKind(kind) || TogetherRules.SharedRune(kind) ||
                TogetherRules.IsKingsLance(kind) || item.getWeaponData()==null &&
                !(item.getGroup() is >=0 and <=6 && item.canBeForged()))return null;
            var affixes=item.affixes;
            if(affixes is {length:>16})return null;
            var offer=FormattableString.Invariant($"{booth.price},{item.getRawItemLevel()},{kind}");
            for(int j=0;affixes!=null && j<affixes.length;j++)
            {
                var name=((object?)affixes.getDyn(j))?.ToString();
                if(!LobbySession.IsRoomResourceId(name) || name=="ShopRerolled")return null;
                offer+=","+name;
            }
            var site=new ChestSite(CurrentNativeWorld(booth._level),booth.cx,booth.cy,offer);
            return site.Grid.Run==personalRoomSeed && site.Valid?site:null;
        }
        catch(Exception e){Logger.Debug(e,"[Relay] Skipped unsupported shop item");return null;}
    }

    // A weapon acquires its inventory slot and may change properties
    // during pickItem. Match the offer as it was on the shelf. A full bag
    // also allows a delayed confirmation, or cancelling without buying.
    private sealed record InspectedOffer(ShopBooth Booth,dc.tool.InventItem Item,ChestSite Site,long Session,int Gold,int Price,bool Charged=false);
    private InspectedOffer? inspectedOffer;

    internal void ObserveShopPurchase(ShopBooth booth,Hero buyer)
    {
        inspectedOffer=null;
        if(PurchasedOffer(booth,buyer) is not {} site || booth._level?.game?.data is not {} data ||
            data.money<booth.price || booth.item is not {} item)return;
        inspectedOffer=new(booth,item,site,actorEpoch,data.money,booth.price);
#if TOGETHER_QA
        Logger.Information("[RelayQA] Inspected {Stock}, gold={Gold}",site.Stock,data.money);
#endif
    }
    // #18851 can open ReplaceItem for several seconds. Gold earned
    // in that window belongs to the player. #18852 PC7 is the actual
    // charge, so compare the unchanged offer across that call only.
    internal void BeginShopPayment(ShopBooth booth,Hero buyer)
    {
        if(inspectedOffer is not {} p || !SameNativeProxy(p.Booth,booth))return;
        // #18933 pc212 destroys the pickup source *before* invoking
        // #24601 (pc225) and buy. Identity, seat, grid and price still
        // have to match. A discarded booth alone proves no purchase.
        // #18853 can replace a weapon at the same price. #18933 may change
        // its affixes, so keep the native item identity and the original shelf data.
        if(!SameNativeProxy(buyer,me) || p.Session!=actorEpoch || !SameNativeProxy(p.Item,booth.item) ||
            booth.mimicManager!=null || booth.price!=p.Price || booth._level?.game?.data is not {} data ||
            !SameNativeProxy(booth._level,me?._level) || data.money<p.Price)
        {inspectedOffer=null;return;}
        inspectedOffer=p with {Gold=data.money,Charged=true};
    }

    internal void CheckShopPurchase(ShopBooth? completed=null)
    {
        if(inspectedOffer is not {} p || completed!=null && !SameNativeProxy(p.Booth,completed))return;
        var booth=p.Booth;
        if(_net is not {IsAlive:true} n || personalNet!=n || actorEpoch!=p.Session ||
            me?._level is not {destroyed:false,game.data:{} data} level ||
            !SameNativeProxy(booth._level,level) || booth.mimicManager!=null ||
            booth.price!=p.Price || !p.Site.Grid.SameGrid(CurrentNativeWorld(level)))
        {inspectedOffer=null;return;}
        if(!booth.destroyed || booth.item!=null)
        {
            if(completed==null && !LocalMenuOpen)inspectedOffer=null;
            return;
        }
        inspectedOffer=null;
#if TOGETHER_QA
        Logger.Information("[RelayQA] Shelf emptied {Stock} gold={Gold} seat={Seat}",p.Site.Stock,data.money,n.LocalSeat?.Epoch);
#endif
        if(!p.Charged || data.money!=p.Gold-p.Price)return;
        RecordGearReceipt(p.Site);
        SharePurchaseSound(n);
    }

    internal bool RestorePurchasedOffer(ShopBooth booth)
    {
        if(_net is not {} n || PurchasedOffer(booth,me) is not {} site ||
            (ChestView(n,site)&ChestState.OpenedHere)==0)return false;
        // No pickItem, buy, addScore, currency or reward side effects.
        // Native dispose removes the icon when the entity is removed.
        // A receipt can arrive while the player is inspecting this item.
        // Like Hero.activateFocus, run onBlur while item data is still live.
        if(inspectedOffer is {} queued && SameNativeProxy(booth,queued.Booth))inspectedOffer=null;
        if(me?.focused is {} focus && SameNativeProxy(focus,booth))me.clearFocus();
        if(booth.largeTip!=null)booth.removeLargeTip(Ref<bool>.Null);
        booth.item=null;
        booth.destroy();
        return true;
    }
}
