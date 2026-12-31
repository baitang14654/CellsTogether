using System.Globalization;
namespace DeadCellsMultiplayerMod;

// Native grenadier throws are defined relative to an immutable origin
// and a target, then switch once to ordinary gravity. Coordinates on
// the wire use sixteenths of a pixel to preserve the original curve.
internal readonly record struct GrenadePath(int X,int Y,int TX,int TY)
{
    internal bool Ground => this==default;
    internal double OriginX=>X/16.0;
    internal double OriginY=>Y/16.0;
    internal double TargetX=>TX/16.0;
    internal double TargetY=>TY/16.0;
    private static bool Range(int v)=>v is >=-800000 and <=16000000;
    private bool ValidArc => Range(X) && Range(Y) && Range(TX) && Range(TY) &&
        (X!=TX || Y!=TY) && Math.Abs(X-TX)<=48000 && Math.Abs(Y-TY)<=48000;
    internal static GrenadePath? From(double x,double y,double tx,double ty)
    {
        var path=new GrenadePath((int)Math.Round(x*16),(int)Math.Round(y*16),
            (int)Math.Round(tx*16),(int)Math.Round(ty*16));
        return path.ValidArc?path:null;
    }
    internal string Wire=>Ground?"g":FormattableString.Invariant($"a,{X},{Y},{TX},{TY}");
    internal static GrenadePath? Read(string wire)
    {
        if(wire=="g")return default(GrenadePath);
        if(wire.Length is <9 or >42 || !wire.StartsWith("a,",StringComparison.Ordinal))return null;
        string[] a=wire.Split(',');
        if(a.Length!=5 || !Parse(a[1],out var x) || !Parse(a[2],out var y) ||
            !Parse(a[3],out var tx) || !Parse(a[4],out var ty))return null;
        var path=new GrenadePath(x,y,tx,ty);
        return path.ValidArc?path:null;
        static bool Parse(string value,out int i)=>
            int.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out i);
    }
}
