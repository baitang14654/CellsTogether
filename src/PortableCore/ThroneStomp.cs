using System.Globalization;

namespace DeadCellsMultiplayerMod;

// CT1 fxBoss 14. Core carries native foot pixels. Both kinds of real strike
// use the original (fractional centre cell, integer ground cell). No power,
// cooldown, victim, hit result, bump or player position crosses the wire.
internal readonly record struct ThroneStomp(int Seq,int Kind,double X,double Y)
{
    internal const int Core=0,Global=1,Combo=2;
    private const int MaxSeq=1_000_000_000;

    internal bool Fits(int width,int height,int bx,int by)
    {
        if(Seq is <=0 or >MaxSeq || Kind is <Core or >Combo || !double.IsFinite(X) || !double.IsFinite(Y) ||
           width<=0 || height<=0 || bx<0 || bx>=width || by<0 || by>=height)return false;
        double x=Kind==Core?X/24:X,y=Kind==Core?Y/24:Y;
        // #10511 dispatches both sides until both are finished. The side
        // already exhausted is still called with the native -1 sentinel.
        if(!(Kind==Combo && x == -1) && (x<0 || x>=width || Math.Abs(x-bx)>128))return false;
        return y>=0 && y<height && Math.Abs(y-by)<=64 && (Kind==Core || y==Math.Truncate(y)) &&
            (Kind!=Global || x%2==.5);
    }

    internal string Encode(string scope,CombatSeat seat,long actor,int id) =>
        FormattableString.Invariant($"fxBoss|{scope}|{seat.World.Generation}|{id}|14|{actor}|{seat.Epoch}|{Seq}|{X:R}|{Y:R}|{Kind}");

    internal static bool Read(string[] p,string scope,CombatSeat seat,long actor,int id,int sender,int local,
        out ThroneStomp point)
    {
        point=default;
        const NumberStyles digits=NumberStyles.None;
        var fmt=CultureInfo.InvariantCulture;
        // NetNode.Combat maps an authenticated delegated owner to sender 1.
        if(p.Length!=11 || sender!=1 || local==seat.Owner || !seat.Contains(local) || !seat.Contains(seat.Owner) ||
           !seat.World.IsValid || seat.Epoch<=0 || actor<=0 || id<=0 || p[0]!="fxBoss" || p[4]!="14" ||
           !CoopWorldScope.Matches(scope,p[1]) || p.Sum(s=>s.Length)+10>508 ||
           !int.TryParse(p[2],digits,fmt,out int generation) || generation!=seat.World.Generation ||
           !int.TryParse(p[3],digits,fmt,out int boss) || boss!=id ||
           !long.TryParse(p[5],digits,fmt,out long run) || run!=actor ||
           !long.TryParse(p[6],digits,fmt,out long epoch) || epoch!=seat.Epoch ||
           !int.TryParse(p[7],digits,fmt,out int seq) || seq is <=0 or >MaxSeq ||
           !double.TryParse(p[8],NumberStyles.Float,fmt,out double x) || !double.IsFinite(x) ||
           !double.TryParse(p[9],NumberStyles.Float,fmt,out double y) || !double.IsFinite(y) ||
           !int.TryParse(p[10],digits,fmt,out int kind) || kind is <Core or >Combo)return false;
        point=new(seq,kind,x,y);
        return true;
    }
}

// Fixed-size replay protection. No Haxe object or delayed work is retained.
// A native tick can cross two fronts and several overlapping global waves.
// Bound whole bursts, never deduplicate by position, cell or frame time.
internal sealed class ThroneStompWindow
{
    private (long Actor,long Epoch,int Gen,int Id) key;
    private int last;
    private long clock;
    private int tokens;

    internal bool Take(long actor,CombatSeat seat,int boss,int seq,long now)
    {
        var current=(actor,seat.Epoch,seat.World.Generation,boss);
        if(key!=current)
        {
            key=current;
            last=0;
            tokens=96_000;
            clock=now;
        }
        if(seq<=last)return false;
        last=seq;
        if(now>clock)
        {
            tokens=Math.Min(96_000,tokens+(int)Math.Min(500,now-clock)*192);
            clock=now;
        }
        if(tokens<1000)return false;
        tokens-=1000;
        return true;
    }
}
