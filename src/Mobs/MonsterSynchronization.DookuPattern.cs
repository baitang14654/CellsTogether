using dc.en.mob.boss;
using dc.hl.types;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #10970 chooses a deck entry before OldMobSkill.prepareOnOwnerTarget.
    // A replica deliberately does not run that random choice. @29256 and
    // @29261 only enqueue shots for occupied columns, and the delayed
    // @29257/@29262 read the same live ArrayObj again at launch.
    private static byte[]? DookuCells(ArrayObj? grid,int w,int h)
    {
        if(grid==null || !DookuPattern.Dimensions(w,h,grid.length))return null;
        var cells=new byte[w*h];
        for(int i=0;i<cells.Length;i++)
        {
            var value=grid.getDyn(i);
            if(value is bool bit)cells[i]=bit?(byte)1:(byte)0;
            else if(value is int n and (0 or 1))cells[i]=(byte)n;
            else
            {
#if TOGETHER_QA
                Log.Warning("[DookuPatternQA] unreadable cell at {Index} type={Type}",i,value?.GetType().FullName);
#endif
                return null;
            }
        }
        return cells;
    }

    private static int ReadDookuPattern(Dooku boss,bool magma)
    {
        int w=magma?boss.magmaBallWid:boss.shootGridWid;
        int h=magma?boss.magmaBallHei:boss.shootGridHei;
        var cells=DookuCells(magma?boss.magmaBall:boss.shootGrid,w,h);
        return cells==null?0:DookuPattern.Tag(magma,w,h,cells);
    }

    private static bool BindDookuPattern(Dooku boss,bool magma,int key)
    {
        if(!DookuPattern.Fits(magma,key) ||
           (magma?boss.magmaBallPatterns:boss.shootGridPatterns) is not {size:>0 and <=128,a:{} entries} deck ||
           deck.max<deck.size)return false;
        dc.en.mob.boss.Pattern? match=null;
        byte[]? matched=null;
        for(int i=0;i<deck.size;i++)
        {
            if(entries.getDyn(i) is not dc.en.mob.boss.Pattern pattern ||
               DookuCells(pattern.grid,pattern.wid,pattern.hei) is not {} cells ||
               DookuPattern.Tag(magma,pattern.wid,pattern.hei,cells)!=key)continue;
            if(match!=null && (match.wid!=pattern.wid || match.hei!=pattern.hei ||
               !cells.AsSpan().SequenceEqual(matched)))return false;
            match=pattern;
            matched=cells;
        }
        if(match==null)return false;
        if(magma)
        {
            boss.magmaBall=match.grid;
            boss.magmaBallWid=match.wid;
            boss.magmaBallHei=match.hei;
        }
        else
        {
            boss.shootGrid=match.grid;
            boss.shootGridWid=match.wid;
            boss.shootGridHei=match.hei;
        }
        return true;
    }

#if TOGETHER_QA
    internal static string QaDookuCells(Dooku boss,bool magma)
    {
        int w=magma?boss.magmaBallWid:boss.shootGridWid;
        int h=magma?boss.magmaBallHei:boss.shootGridHei;
        var cells=DookuCells(magma?boss.magmaBall:boss.shootGrid,w,h);
        return cells==null?"missing":$"{w}x{h}/"+string.Concat(cells);
    }
#endif
}
