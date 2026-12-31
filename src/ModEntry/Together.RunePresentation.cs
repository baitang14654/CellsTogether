using dc;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly RunePresentation runeScenes=new();
    private Entity? runeAnchor;
    private dc.cine.MajorItemFound? runeMovie;

    private void InstallRunePresentation()
    {
        dc.en.Hook_Hero.applyItemPickEffect+=(orig,hero,source,item)=>
        {
            // #14697 pays a second time. Only skip our presentation anchor,
            // never another pickup made by this hero during the cutscene.
            if(runeAnchor!=null && SameNativeProxy(source,runeAnchor) && SameNativeProxy(hero,me))return;
            orig(hero,source,item);
        };
    }

    private void TickRunePresentation(NetNode n,Level level)
    {
        if(runeMovie!=null)
        {
            if(!runeMovie.destroyed && SameNativeProxy(level,runeAnchor?._level))return;
            if(runeAnchor is {destroyed:false,_level:{destroyed:false}} old)old.destroy();
            runeMovie=null;
            runeAnchor=null;
        }
        if(n.IsHost || _localFakeDead || LocalMenuOpen || IsRemoteKingTransitionActive ||
           level.game is not {curCine:null} game || !SameNativeProxy(game.curLevel,level) ||
           me is not {destroyed:false,life:>0} hero || !SameNativeProxy(game.hero,hero) ||
           hero.controlsLocked(Ref<bool>.Null) || !runeScenes.Take(actorEpoch,out var offer))return;
        try
        {
            var item=InventItem.Class.fromItem(offer.Key.AsHaxeString(),null);
            if(item?._itemData==null){ShowRuneAcquired(offer.Key);return;}
            // #14649 hides and destroys its source and walks towards it.
            // A neutral local entity cannot be surveyed, stolen or picked up.
            var anchor=new Entity(level,hero.cx,hero.cy);
            runeAnchor=anchor;
            anchor.init();
            runeMovie=new dc.cine.MajorItemFound(hero,anchor,item,(hero.cx+hero.xr)*24,(hero.cy+hero.yr)*24-12,null!);
            Logger.Information("[Together][Runes] MajorItemFound peer={Peer} key={Key} token={Token}",n.id,offer.Key,offer.Token);
        }
        catch(Exception e)
        {
            if(runeAnchor is {destroyed:false} anchor)anchor.destroy();
            runeAnchor=null;
            Logger.Warning(e,"[Together][Runes] Could not present {Rune}",offer.Key);
            ShowRuneAcquired(offer.Key);
        }
    }
}
