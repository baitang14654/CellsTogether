using System.Globalization;
namespace DeadCellsMultiplayerMod;

// A guest reports a local observation. The simulator must still resolve the
// peer's current grid, its own living mob, and the native effect resistance.
internal readonly record struct MobIntent(int Generation,ulong Layout,int Id,double X,double Y,
    long Sequence=0,int Effect=0,double Seconds=0)
{
    private static bool Real(string s,out double v)=>
        double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out v) && double.IsFinite(v);

    internal static string Control(NativeWorldWitness w,long serial,int id,int effect,double seconds,double x,double y)=>
        FormattableString.Invariant($"mobControl|{w.Generation}|{w.Layout:x16}|{serial}|{id}|{effect}|{seconds:R}|{x:R}|{y:R}");

    internal static string Wake(NativeWorldWitness w,int id,double x,double y)=>
        FormattableString.Invariant($"mobWake|{w.Generation}|{w.Layout:x16}|{id}|{x:R}|{y:R}");

    internal static bool Read(string[] p,bool authority,int sender,bool control,out MobIntent obs)
    {
        obs=default;
        if(!authority || sender is <2 or >PartyLimits.MaxPlayers || p.Length!=(control?9:6) ||
            p[0]!=(control?"mobControl":"mobWake") ||
            !int.TryParse(p[1],out int gen) || gen<=0 ||
            !ulong.TryParse(p[2],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out ulong layout) || layout==0 ||
            !int.TryParse(p[control?4:3],out int id) || id<=0 ||
            !Real(p[^2],out double x) || !Real(p[^1],out double y))return false;
        long seq=0;
        int effect=0;
        double seconds=0;
        if(control && (!long.TryParse(p[3],out seq) || seq<=0 ||
           !int.TryParse(p[5],out effect) || !Real(p[6],out seconds) || !TimedControl.Valid(effect,seconds)))return false;
        obs=new(gen,layout,id,x,y,seq,effect,seconds);
        return true;
    }

    internal bool Matches(NativeWorldWitness w)=>w.IsValid && w.Generation==Generation && w.Layout==Layout;

    internal bool NewControl(long lease,(long Lease,long Sequence) old)=>
        Sequence>0 && lease>0 && (old.Lease!=lease || old.Sequence<Sequence);

    internal bool WakeNear(double refX,double refY,int px,int py,double scale)=>
        double.IsFinite(scale) && scale>0 &&
        Math.Abs(refX-X)<=scale*28 && Math.Abs(refY-Y)<=scale*18 &&
        Math.Abs(refX/scale-px)<=28 && Math.Abs(refY/scale-py)<=18;
}
