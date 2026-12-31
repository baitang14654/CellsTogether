namespace DeadCellsMultiplayerMod;

// #29539 casts Hero.cx to a Float. #9482 chooses the sign using the
// mushroom's fractional position, independently of the boss's facing.
internal static class GardenThrowCue
{
    internal const string Wire="@garden:throw",Skill="shovelUp";
    private const int Tag=0x2e000000;

    internal static int Pack(int phase,bool rush,long open,double originX,double cell)
    {
        if(phase is <1 or >4 || open is <=0 or >int.MaxValue ||
           !double.IsFinite(originX) || originX is <0 or >=4096*24 ||
           !double.IsFinite(cell) || cell is <0 or >=4096 || cell!=Math.Truncate(cell))return 0;
        return Tag|((phase-1)<<22)|(rush?1<<21:0)|(((int)open&255)<<13)|
            (cell*24<originX ? 1<<12 : 0)|(int)cell;
    }

    internal static bool Read(int? key,int phase,bool rush,long open,long last,long seq,
        double age,double originX,int mapWidth,out int cell)
    {
        cell=key.GetValueOrDefault()&4095;
        return key>0 && open>0 && last>=open && last<seq && seq<=int.MaxValue && seq-open<256 &&
            age is >=0 and <=300 && cell<mapWidth && originX<mapWidth*24d &&
            key==Pack(phase,rush,open,originX,cell);
    }

    // #9385 passes a cell to #9500. #963 -> #859 draws each xr
    // independently in [.3,.7), a spread of 9.6 px. Match only a
    // stationary middle plant in the exact original column and floor.
    private static bool PlantX(double x) =>
        double.IsFinite(x) && x is >=24 and <4096*24 && x%24 is >=7.1 and <=16.9;

    internal static bool AtOrigin(double x,double y,double mx,double my) =>
        PlantX(x) && PlantX(mx) && (int)(x/24)==(int)(mx/24) &&
        double.IsFinite(y) && double.IsFinite(my) && Math.Abs(y-my)<=1.5;
}
