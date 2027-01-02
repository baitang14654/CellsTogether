using dc.en.mob;
using ModCore.Utilities;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private readonly Dictionary<Shield,(long Until,dc.h2d.Object Marker)> guardWarnings=[];
    internal void ShowWindup(Shield shield,bool winding)
    {
        if (!winding || shield.destroyed || !SameNativeProxy(shield._level,me?._level))
        {
            DropGuard(shield);
            return;
        }
        if (guardWarnings.TryGetValue(shield,out var old))
        {
            guardWarnings[shield]=(Environment.TickCount64+700,old.Marker);
            return;
        }
        if (shield.spr?.parent is not {} parent || guardWarnings.Count>=32) return;
        var mark=dc.Assets.Class.makeText("!".AsHaxeString(),0xffce40,false,parent);
        mark.scaleX=mark.scaleY=1.4;
        guardWarnings[shield]=(Environment.TickCount64+700,mark);
    }

    private void DropGuard(Shield shield)
    {
        if (!guardWarnings.Remove(shield,out var warning)) return;
        try { warning.Marker.remove(); }
        catch (Exception ex) { Logger.Debug(ex,"[Together] Guard marker already detached"); }
    }

    private void TickGuardWarnings(long now)
    {
        foreach (var (shield,warning) in guardWarnings)
        {
            if (now>warning.Until || shield.destroyed || !SameNativeProxy(shield._level,me?._level) ||
                shield.spr==null || shield.spr.destroyed)
            { DropGuard(shield); continue; }
            warning.Marker.x=shield.spr.x-4;
            warning.Marker.y=shield.spr.y-54;
        }
    }
}
