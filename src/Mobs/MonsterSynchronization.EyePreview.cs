using dc.en.mob.boss;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // @29067 PCs 44..179. Resolve against the Hero actually visible to
    // the host's native decision, including its height and sub-cell offset.
    // Ties keep the first availableSquare, as in the v35 strict comparison.
    private static int? EyePreview(Beholder b)
    {
        if(b._level.game.hero is not {} hero ||
           b.availableSquares is not {length:>0 and <=4096} cells)return null;
        double angle=Math.Atan2(GetWorldY(hero)-hero.hei*.5-(GetWorldY(b)-b.hei*.5),
            GetWorldX(hero)-GetWorldX(b));
        int tx=(int)(b.cx+Math.Cos(angle)*50),ty=(int)(b.cy+Math.Sin(angle)*50);
        double best=double.PositiveInfinity;
        dc.tool.CPoint? dest=null;
        for(int i=0;i<cells.length;i++)
        {
            if(cells.getDyn(i) is not dc.tool.CPoint p)continue;
            double dx=p.cx-tx,dy=p.cy-ty;
            double d=dx*dx+dy*dy;
            if(d<best){best=d;dest=p;}
        }
        if(dest==null || !CoopCombatScopeRules.TryPackNativeDash((dest.cx+.5)*24,(dest.cy+.5)*24,
               out int key))return null;
        return key;
    }

    private static bool PlaceEyePreview(Beholder b,int? key,long seq,double x,double y,int target,bool area)
    {
        var map=b._level.map;
        if(seq<=0 || area || target is <1 or >PartyLimits.MaxPlayers || !IsClient(LobbySession.NetRef) ||
           b.bHidden || b.isDying || IsMobCulledLocally(b) || !EyeOrigin(b,x,y) ||
           !CoopCombatScopeRules.TryUnpackNativeDash(key,map.wid*24,map.hei*24,out _,out _))return false;
        PlaceReplicaFeet(b,x,y);
        return true;
    }

    private static void ReplayEyePreview(Beholder b,OldSkill skill,int? key)
    {
        var map=b._level.map;
        if(!ModEntry.SameNativeProxy(b.dashAtk,skill) ||
           !CoopCombatScopeRules.TryUnpackNativeDash(key,map.wid*24,map.hei*24,out double x,out double y) ||
           b.availableSquares is not {length:>0 and <=4096} cells)return;
        for(int i=0;i<cells.length;i++)
        {
            if(cells.getDyn(i) is not dc.tool.CPoint p || (p.cx+.5)*24!=x || (p.cy+.5)*24!=y)continue;
            // The original prepare still creates both captured Float arrays.
            // Restrict only this actor's synchronous candidate set. Restore
            // it before @29068 renders the red line and @29069 dashes.
            if(cells.slice(i,i+1) is not dc.hl.types.ArrayObj {length:1} chosen)return;
            try
            {
                b.availableSquares=chosen;
                skill.resetCoolDown();
                skill.prepare(null);
            }
            finally{b.availableSquares=cells;}
            return;
        }
    }
}
