namespace DeadCellsMultiplayerMod;

// The hand is sampled once per #29365. The delayed #8917 launches add
// integral offsets (-12..12), preserving this quarter-pixel quantization.
internal readonly record struct BeastRock(int Origin,int Velocity,bool Big)
{
    internal static int Pack(double x,double y)
    {
        if(!(x is >0 and <8192 && y is >0 and <8192))return 0;
        int a=(int)Math.Round(x*4),b=(int)Math.Round(y*4);
        return a is >0 and <32768 && b is >0 and <32768 ? (a<<15)|b : 0;
    }
    internal static bool Unpack(int code,out double x,out double y)
    {
        x=(code>>15)*.25;
        y=(code&32767)*.25;
        return x is >0 and <8192 && y>0;
    }
    internal static BeastRock? For(double x,double y,double vx,bool big)
    {
        if(!double.IsFinite(vx) || Math.Abs(vx) is <.001 or >8)return null;
        int origin=Pack(x,y);
        return origin==0?null:new BeastRock(origin,(int)Math.Round(vx*1000000),big);
    }
    internal string Wire=>FormattableString.Invariant($"R:{Origin}:{Velocity}:{(Big?1:0)}");
    internal static bool Parse(string s,out BeastRock rock)
    {
        rock=default;
        if(s.Length>32 || !s.StartsWith("R:",StringComparison.Ordinal))return false;
        var parts=s.Split(':');
        if(parts.Length!=4 || !int.TryParse(parts[1],out int origin) || !Unpack(origin,out _,out _) ||
           !int.TryParse(parts[2],out int velocity) || Math.Abs((long)velocity) is <1000 or >8000000 ||
           parts[3] is not ("0" or "1"))return false;
        rock=new(origin,velocity,parts[3]=="1");
        return rock.Wire==s;
    }
}

internal sealed class BeastRocks
{
    private sealed class Body(int owner,BeastRock rock)
    {
        internal int Owner=owner;
        internal BeastRock Rock=rock;
        internal long Seen;
        internal bool Claimed;
    }
    private readonly Dictionary<int,Body> bodies=new();
    internal void Clear()=>bodies.Clear();
    internal bool Tracks(int id)=>bodies.ContainsKey(id);
    internal bool Observe(int id,int owner,BeastRock rock,long now)
    {
        if(id<=0 || owner<=0)return false;
        if(!bodies.TryGetValue(id,out var body))
        {
            if(bodies.Count>=256)return false;
            bodies.Add(id,body=new(owner,rock));
        }
        if(body.Owner!=owner || body.Rock!=rock || now<body.Seen)return false;
        body.Seen=now;
        return true;
    }
    internal void Prune(long now)
    {
        foreach(var (id,body) in bodies)
            if(now-body.Seen>2400)bodies.Remove(id);
    }
    internal int Bind(int owner,BeastRock rock,long now,Func<int,bool> unavailable)
    {
        int selected=0;
        foreach(var (id,body) in bodies)
        {
            if(body.Owner!=owner || body.Rock!=rock || body.Claimed || now-body.Seen is <0 or >1800 ||
               unavailable(id))continue;
            // A rare coincident pair must not exchange identities.
            if(selected!=0)return 0;
            selected=id;
        }
        if(selected>0)bodies[selected].Claimed=true;
        return selected;
    }
}
