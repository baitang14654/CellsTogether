namespace DeadCellsMultiplayerMod;

// @29690 emits a tracked integer cell, then a second grenade 3+random()
// cells toward the caster and Std.random(3) cells above the first one.
// The two fuse durations are distinct and always read from local CDB.
internal readonly record struct ThroneGrenades(int X,int Y,int Sign,int Rise,int Fraction)
{
    private const int Tag=1<<30;
    internal double NextX=>X+Sign*(3+Fraction/4096.0);
    internal double NextY=>Y-Rise;

    internal static int? Pack(double ax,double ay,double bx,double by)
    {
        if(!double.IsFinite(ax) || !double.IsFinite(ay) || !double.IsFinite(bx) || !double.IsFinite(by) ||
           ax is <0 or >255 || ay is <0 or >127 || ax!=(int)ax || ay!=(int)ay ||
           by<0 || by!=(int)by || ay-by is <0 or >2 || Math.Abs(bx-ax) is <3 or >=4)return null;
        int part=Math.Min(4095,(int)Math.Round((Math.Abs(bx-ax)-3)*4096));
        return Tag|((int)ax<<22)|((int)ay<<15)|((bx>ax?1:0)<<14)|((int)(ay-by)<<12)|part;
    }

    internal static bool Read(int? data,int width,int height,int cx,int cy,out ThroneGrenades pair)
    {
        pair=default;
        if(data is not int bits || (bits&Tag)==0 || bits<0 || width<=0 || height<=0 ||
           cx<0 || cy<0 || cx>=width || cy>=height)return false;
        pair=new((bits>>22)&255,(bits>>15)&127,((bits>>14)&1)==1?1:-1,(bits>>12)&3,bits&4095);
        return pair.Rise<=2 && pair.X<width && pair.Y<height && pair.NextX>=0 && pair.NextX<width &&
            pair.NextY>=0 && Math.Abs(pair.X-cx)<=48 && Math.Abs(pair.Y-cy)<=18 &&
            (pair.X<cx?1:-1)==pair.Sign;
    }

    internal static bool Follows(long start,long finish,double frames)=>
        start>0 && finish>start && finish<=int.MaxValue && finish-start<=16 && frames is >=0 and <=240;
}
