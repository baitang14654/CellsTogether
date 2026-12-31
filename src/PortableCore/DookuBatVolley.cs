namespace DeadCellsMultiplayerMod;

// v35 Dooku (phase one), #10950 and @29268/@29270. Both peers still
// execute every native random draw. Only the final launch coordinates of
// real, pooled bats are selected from this private stream.
internal sealed class DookuBatVolley
{
    internal const string Finish="@oldcc:batVolley";
    internal const int Pairs=120;
    private const int Mask=(1<<30)-1;
    internal readonly int Seed;
    internal readonly double X,Y,Ox,Oy;
    private readonly Random random;
    private readonly int[] slots=new int[Pairs];
    private int launched;

    // @29270 sets dir=1 before both initOrigin calls. Entity.get_shootY
    // (#752) has two possible heights. Keep that bit in the existing data
    // word so a different local affect cannot change one peer's range.
    internal static int Encode(int entropy,double rise) =>
        entropy is >0 and <=Mask && (Math.Abs(rise-30)<1e-6 || Math.Abs(rise-23)<1e-6)
            ? (entropy<<1) | (rise<26?1:0) : 0;

    internal static DookuBatVolley? Open(int? seed,long seq,double x,double y,int width,int height) =>
        seed is >=2 && seq>0 && x>=24 && y>=30 && x<width*24.0 && y<height*24.0
            ? new(seed.Value,x,y) : null;

    private DookuBatVolley(int seed,double x,double y)
    {
        Seed=seed;
        X=x;
        Y=y;
        Ox=x+10;
        Oy=y-((seed&1)==0?30:23);
        random=new Random(seed>>1);
        for(int i=0;i<Pairs;i++)slots[i]=i;
        // $Lib.shuffleVector (#29269) uses $Std.random (#6316) through m=1.
        for(int i=Pairs-1;i>=0;i--)
        {
            int j=Roll(i+1);
            (slots[i],slots[j])=(slots[j],slots[i]);
        }
    }

    private int Roll(int n)=>(random.Next()&Mask)%n;

    internal readonly record struct Launch(int Pair,int Slot,int Dir,int Jitter)
    {
        internal bool Last=>Pair==Pairs-1 && Dir==-1;
        internal double X(double ox)=>ox+(Dir==1?12:-48)+Jitter;
        internal double Y(double oy,double hei)=>oy-hei*.5+14.4-Slot*.6;
    }

    // The shortest delay is (count-1-sx)*.022 at sx=119. Each callback
    // makes a right and a left bat with the same slot and separate X rolls.
    internal bool TryNext(int dir,double angle,out Launch shot)
    {
        shot=default;
        int pair=launched/2;
        if(pair>=Pairs || dir!=((launched&1)==0?1:-1) ||
           !double.IsFinite(angle) || Math.Abs(angle-(dir==1?0:Math.PI))>1e-6)return false;
        shot=new(pair,slots[Pairs-1-pair],dir,Roll(36));
        launched++;
        return true;
    }
}
