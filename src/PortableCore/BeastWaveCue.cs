namespace DeadCellsMultiplayerMod;

// @29399 schedules low, vertical, vertical, high. The two vertical
// rows are sampled without replacement. The wire carries only an index
// into the local #8911 table, never a spawn coordinate or attack power.
internal sealed class BeastWaveCue(int open)
{
    internal const string Open="@oldcc:batVolley",Pulse="@beast:wave";
    internal const int MaxOpen=int.MaxValue>>4;
    internal bool Marked {get;private set;}
    private long last=open;
    private int wave,vertical=-1;

    internal static int Marker(long parent) =>
        parent is >0 and <=MaxOpen?((int)parent<<4)|15:0;

    internal static int Pack(long parent,int ordinal,int row) =>
        parent is >0 and <=MaxOpen && ordinal is >=1 and <=4 &&
        row>=0 && row<(ordinal is 2 or 3?3:2)
            ? ((int)parent<<4)|((ordinal-1)<<2)|row : 0;

    // The sender publishes its marker immediately after the real charge
    // completion. An old sender is unmarked and retains native playback.
    internal bool Mark(int? raw,long seq,int local)
    {
        if(Marked || local!=0 || seq!=last+1 || raw is not >0 || raw!=Marker(open))return false;
        Marked=true;
        last=seq;
        return true;
    }

    internal int[]? Lanes {get;private set;}

    internal bool Bind(string packet,int? parent,long seq,bool modified)
    {
        if(!Marked || Lanes!=null || wave!=0 || seq<=last || parent!=open ||
           BeastLanes.Read(packet,modified) is not {} lanes)return false;
        last=seq;
        Lanes=lanes;
        return true;
    }

    internal bool Read(int? raw,long seq,out int ordinal,out int row)
    {
        ordinal=1+((raw.GetValueOrDefault()>>2)&3);
        row=raw.GetValueOrDefault()&3;
        if(!Marked || raw is not >0 || ordinal<=wave || seq<=last || seq-last<ordinal-wave ||
           raw!=Pack(open,ordinal,row) || ordinal==3 && row==vertical)return false;
        if(ordinal==2)vertical=row;
        wave=ordinal;
        last=seq;
        return true;
    }
}

// v35 #29399 pc251-282 closes over the same volley arguments four times.
// The row and release time alone vary. #29402 only invokes the release SFX.
// Wait for one real local animation continuation. Each confirmed row then
// runs #8919 once, without a second wait on the follower's slower hit-stop
// clock. Do not compress two 75 x .014 s projectile trains into one.
internal sealed class BeastWaveClock
{
    private readonly double[] marks=new double[4];
    private int offered,taken,mask;
    private double ready;
    private long first;
    private bool sought;
    internal bool Pending=>mask!=0;
    internal void Offer(int ordinal,double clock,long now)
    {
        if(ordinal<=offered || ordinal>4 || !double.IsFinite(clock) || clock<0)return;
        marks[ordinal-1]=clock;
        mask|=1<<(ordinal-1);
        offered=ordinal;
        if(ordinal==1)first=now;
    }

    internal bool Late(long now)=>!sought && (mask&1)!=0 && now-first is >=300 and <=3000;
    internal bool Seek(long now,string? name,bool loop,double time,double length,out double next)
    {
        next=time;
        if(!Late(now) || loop || name is not ("atkBatSwarmRight" or "atkBatSwarmLeft") ||
           !double.IsFinite(time+length) || length is <.1 or >5 || time<0 || time>=length-.05)return false;
        next=length-.05;
        sought=true;
        return true;
    }

    internal int Take(double clock,double fps,double duration)
    {
        if(!Pending || !double.IsFinite(clock+fps+duration) || fps<=0 || duration is <=0 or >6 || clock<ready)
            return 0;
        while(taken<offered)
        {
            int bit=1<<taken;
            if((mask&bit)==0){taken++;continue;}
            double age=clock-marks[taken];
            if(age<0)return 0;
            mask&=~bit;
            taken++;
            if(age>fps*2.5)continue;
            ready=clock+fps*(duration+.1);
            return taken;
        }
        return 0;
    }
}

// #8919 copies a 300-entry permutation, then #29417 reads the first 75
// (modified) or 300 (ordinary) lanes. Encode just those reads, once per
// cast. Index into the remaining pool, moving its last element into the
// hole. Only the first 44 indices can exceed 255. Both lengths are exact
// multiples of three and fit the existing 440 character skill field.
internal static class BeastLanes
{
    internal const string Prefix="@beast:lanes:",Ordinary="@beast:plain";
    internal static string? Write(int[] lanes)
    {
        if(lanes.Length is not (75 or 300))return null;
        Span<int> pool=stackalloc int[300];
        for(int i=0;i<300;i++)pool[i]=i;
        byte[] bytes=new byte[6+lanes.Length];
        for(int i=0;i<lanes.Length;i++)
        {
            int slot=pool[..(300-i)].IndexOf(lanes[i]);
            if(slot<0)return null;
            bytes[6+i]=(byte)(slot&255);
            if(slot>=256)bytes[i/8]|=(byte)(1<<(i%8));
            pool[slot]=pool[299-i];
        }
        return Prefix+Convert.ToBase64String(bytes).Replace('+','-').Replace('/','_');
    }

    internal static int[]? Read(string packet,bool modified)
    {
        int count=modified?75:300;
        if(packet.Length!=Prefix.Length+4*((count+6)/3) ||
           !packet.StartsWith(Prefix,StringComparison.Ordinal))return null;
        string text=packet[Prefix.Length..];
        foreach(char c in text)
            if(!char.IsAsciiLetterOrDigit(c) && c!='-' && c!='_')return null;
        Span<byte> bytes=stackalloc byte[306];
        if(!Convert.TryFromBase64String(text.Replace('-','+').Replace('_','/'),bytes,out int len) ||
           len!=count+6 || (bytes[5]&0xf0)!=0)return null;
        Span<int> pool=stackalloc int[300];
        for(int i=0;i<300;i++)pool[i]=i;
        var result=new int[count];
        for(int i=0;i<count;i++)
        {
            int slot=bytes[6+i];
            if(i<44 && (bytes[i/8]&(1<<(i%8)))!=0)slot+=256;
            if(slot>=300-i)return null;
            result[i]=pool[slot];
            pool[slot]=pool[299-i];
        }
        return result;
    }
}
