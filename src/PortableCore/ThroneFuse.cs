using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Both #29690 bodies are at the same origin and in flight concurrently.
// Shot ids alone cannot identify the corresponding local slot at birth.
internal readonly record struct ThroneFuse(long Actor,long Seat,int Boss,int Seq,int Slot)
{
    internal string Wire=>FormattableString.Invariant($"K:{Actor}:{Seat}:{Boss}:{Seq}:{Slot}");
    internal static bool Read(string? token,out ThroneFuse value)
    {
        value=default;
        if(token==null || token.Length is <11 or >70 || !token.StartsWith("K:",StringComparison.Ordinal))return false;
        var parts=token.Split(':');
        const NumberStyles ns=NumberStyles.None;
        var inv=CultureInfo.InvariantCulture;
        if(parts.Length!=6 || !long.TryParse(parts[1],ns,inv,out long a) || a<=0 ||
           !long.TryParse(parts[2],ns,inv,out long s) || s<=0 ||
           !int.TryParse(parts[3],ns,inv,out int id) || id<=0 ||
           !int.TryParse(parts[4],ns,inv,out int seq) || seq<=0 ||
           !int.TryParse(parts[5],ns,inv,out int slot) || slot is <1 or >2)return false;
        value=new(a,s,id,seq,slot);
        return value.Wire==token;
    }
}

internal readonly record struct ThroneBlast(ThroneFuse Fuse,int X,int Y)
{
    internal double Px=>X/256.0;
    internal double Py=>Y/256.0;
    internal string Tail=>FormattableString.Invariant($"|{Fuse.Wire}|{X}|{Y}");
    internal static ThroneBlast? From(ThroneFuse fuse,double x,double y)=>
        x is >=-1024 and <=1000000 && y is >=-1024 and <=1000000?
            new(fuse,(int)Math.Round(x*256),(int)Math.Round(y*256)):null;

    internal static bool Read(string[] p,ThroneFuse expected,int width,int height,out ThroneBlast blast)
    {
        blast=default;
        if(p.Length!=6 || p[0]!="gone" || p[3]!=expected.Wire || width<=0 || height<=0 ||
           !int.TryParse(p[4],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out int x) ||
           !int.TryParse(p[5],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out int y) ||
           x< -262144 || y< -262144 || x>256*(width*24.0+1024) || y>256*(height*24.0+1024))return false;
        blast=new(expected,x,y);
        return true;
    }
}
