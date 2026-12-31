namespace DeadCellsMultiplayerMod;

// #20267 clamps a rightward charge to [-.6,.6] and a leftward
// charge to 3.14 + [-.6,.6]. #28096 may select a different side
// when the target has crossed the Harpy after the line preview.
internal readonly record struct HarpyFlightCue(int Open,double Angle,int Side)
{
    internal const string Start="@oldprep:charge",Aim="@harpy:aim",End="@oldcc:charge";
    internal const int LastOpen=16383;
    internal int Facing => Angle>2?-1:1;

    internal static int Prepare(long seq)=>seq is >0 and <=LastOpen ? 0x20000000|(int)seq : 0;

    internal static int Pack(long open,double angle,int side)
    {
        if(open is <=0 or >LastOpen || !double.IsFinite(angle) || side is not (-1 or 1))return 0;
        bool left=angle>2;
        double offset=angle-(left?3.14:0);
        if(Math.Abs(offset)>.6000001)return 0;
        int sample=(int)Math.Round(offset*10000)+6000;
        return 0x40000000|((int)open<<16)|(left?32768:0)|(side<0?16384:0)|sample;
    }

    internal static bool Read(int? data,int open,long last,long seq,out HarpyFlightCue flight)
    {
        flight=default;
        if(data is not >0 || open is <=0 or >LastOpen || last<open || seq<=last ||
           (data.Value>>16)!=(16384|open))return false;
        int sample=data.Value&16383;
        if(sample>12000)return false;
        flight=new(open,((data.Value&32768)!=0?3.14:0)+(sample-6000)*.0001,
                   (data.Value&16384)!=0?-1:1);
        return true;
    }
}
