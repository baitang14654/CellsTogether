namespace DeadCellsMultiplayerMod;

// A throw refers to one existing ThrowableMushroom. X/Y of the launch are
// the actual target cell from #28486, never the current local player's cell.
internal static class PitcherCue
{
    internal const string Call="@hd:call",Hold="@hd:hold",Fly="@hd:fly",Stop="@hd:stop",Land="@hd:land";
    internal static bool Known(string name)=>name is Call or Hold or Fly or Stop or Land;
    // #15062 PC170 only kills mushrooms raised by the boss. Spawn
    // fallback may instantiate an ordinary one at the identical cell.
    internal static int BodyWord(string wire,int id,bool boss) =>
        id is <0 or int.MaxValue ? 0 : wire==Land && boss ? -(id+1) : id+1;

    internal static bool Body(string wire,int? word,out int id,out bool boss)
    {
        id=-1;boss=false;
        if(word is not int value || value is 0 or int.MinValue || !Known(wire) ||
           value<0 && wire!=Land)return false;
        id=Math.Abs(value)-1;
        boss=value<0;
        return true;
    }

    internal static bool Vanilla(string name)=>name is "grabHardy" or "throwHardy";
    internal static bool Cell(double x,double y,int w,int h,out int cx,out int cy)
    {
        cx=cy=0;
        if(!double.IsFinite(x) || !double.IsFinite(y) || x<0 || y<0 || x>=w*24d || y>=h*24d)return false;
        cx=(int)(x/24);cy=(int)(y/24);
        return Math.Abs(x-(cx+.5)*24)<.01 && Math.Abs(y-(cy+.5)*24)<.01;
    }

    internal static bool MayStart(long opened,int expected,int actual,long seq,long age)=>
        expected>=0 && expected==actual && opened>0 && seq>opened && seq-opened<=12 && age is >=0 and <6500;
}
