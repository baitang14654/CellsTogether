using System.Globalization;

namespace DeadCellsMultiplayerMod;

// v35 #10742 has a hard maximum of four. One complete roster fits in
// a CT1 record; a stale, reordered or incomplete roster is never merged.
// Positions are 1/32 pixels. Velocity is in 1/4096 tiles per native tick.
internal readonly record struct SicklePoint(int Token,int Target,int X,int Y,int Vx,int Vy,int Tx,int Ty,int Flags)
{
    internal bool Moving=>(Flags&1)!=0;
    internal bool Ready=>(Flags&2)!=0;
    internal const int MaxToken=1_000_000;
    internal static bool Coord(int v)=>v is >=-64_000_000 and <=64_000_000;
    internal bool Valid(CombatSeat seat) =>
        Token is >0 and <=MaxToken && (Target==0 || seat.Contains(Target)) &&
        Coord(X) && Coord(Y) && Coord(Tx) && Coord(Ty) &&
        Vx is >=-8192 and <=8192 && Vy is >=-8192 and <=8192 &&
        Flags is >=0 and <=3 && (Moving || Tx==0 && Ty==0);

    internal string Encode() => FormattableString.Invariant($"{Token},{Target},{X},{Y},{Vx},{Vy},{Tx},{Ty},{Flags}");

    internal static bool Read(string data,CombatSeat seat,out SicklePoint point)
    {
        point=default;
        string[] cols=data.Split(',');
        if(cols.Length!=9)return false;
        Span<int> values=stackalloc int[9];
        for(int i=0;i<values.Length;i++)
            if(!int.TryParse(cols[i],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out values[i]))return false;
        point=new(values[0],values[1],values[2],values[3],values[4],values[5],values[6],values[7],values[8]);
        return point.Valid(seat);
    }
}

internal readonly record struct SickleStamp(long Run,long Seat,int Generation,int Boss,int Seq)
{
    internal string Encode() => FormattableString.Invariant($"{Run}|{Seat}|{Generation}|{Boss}|{Seq}");

    internal static bool ValidRoute(string[] p,long run,CombatSeat seat,int local,int sender,bool drives,
        int boss,out SickleStamp stamp)
    {
        stamp=default;
        if(p.Length is <7 or >11 || p.Sum(v=>v.Length)+p.Length-1>508 ||
           !seat.World.IsValid || seat.Epoch<=0 || !seat.Contains(local) || !seat.Contains(seat.Owner) ||
           (local==seat.Owner)!=drives || seat.Count<2 || run<=0 || boss<=0 ||
           !long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out long actor) || actor!=run ||
           !long.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out long epoch) || epoch!=seat.Epoch ||
           !Positive(p[3],out int generation) || generation!=seat.World.Generation ||
           !Positive(p[4],out int id) || id!=boss || !Positive(p[5],out int seq) || seq>1_000_000_000)return false;
        // The transport authenticates a delegated owner as sender 1. A
        // contestant can only report its own native break, never a frame.
        if(drives ? p[0]!="sickleBreak" || sender==local || !seat.Contains(sender) :
                    p[0]!="sickles" || sender!=1)return false;
        stamp=new(actor,epoch,generation,id,seq);
        return true;
    }

    internal static bool Positive(string text,out int value)=>
        int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out value) && value>0;

    internal string Break(int token,int x,int y) =>
        FormattableString.Invariant($"sickleBreak|{Encode()}|{token}|{x}|{y}");

    internal bool ReadBreak(string[] p,int last,out int token,out int x,out int y)
    {
        token=x=y=0;
        return p.Length==9 && p[0]=="sickleBreak" && Seq<=last && last-Seq<=16 &&
            Positive(p[6],out token) && token<=SicklePoint.MaxToken &&
            int.TryParse(p[7],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out x) && SicklePoint.Coord(x) &&
            int.TryParse(p[8],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out y) && SicklePoint.Coord(y);
    }
}

internal sealed record SickleFrame(SickleStamp Stamp,SicklePoint[] Live,int[] Broken)
{
    internal string Encode() =>
        "sickles|"+Stamp.Encode()+"|"+(Broken.Length==0?"-":string.Join(",",Broken))+
        string.Concat(Live.Select(v=>"|"+v.Encode()));

    internal static SickleFrame? Read(string[] p,CombatSeat seat,SickleStamp stamp,
        int last,int highest,SickleFrame? previous)
    {
        if(p.Length is <7 or >11 || p[0]!="sickles" || stamp.Seq<=last)return null;
        string[] parts=p[6]=="-"?[]:p[6].Split(',');
        if(parts.Length>4)return null;
        var broken=new int[parts.Length];
        var tokens=new HashSet<int>();
        for(int i=0;i<parts.Length;i++)
            if(!SickleStamp.Positive(parts[i],out broken[i]) || broken[i]>SicklePoint.MaxToken ||
               !tokens.Add(broken[i]))return null;
        var live=new SicklePoint[p.Length-7];
        for(int i=0;i<live.Length;i++)
        {
            if(!SicklePoint.Read(p[i+7],seat,out var point) || !tokens.Add(point.Token))return null;
            if(point.Token<=highest && previous?.Live.Any(v=>v.Token==point.Token)!=true)return null;
            live[i]=point;
        }
        return new(stamp,live,broken);
    }
}
