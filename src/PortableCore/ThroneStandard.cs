using System.Globalization;

namespace DeadCellsMultiplayerMod;

// v35 @29697 pc125..225. Three independent offsets in normal mode,
// two on the modified Shocker branch. Encode the actual post-truncation
// columns, including the half cell in an odd arena. No random state,
// tier, damage, floor, fuse or callback crosses the network.
internal readonly record struct ThroneStandard(bool Shocker,int A,int B,int C)
{
    internal const string Cast="@oldcc:castMegaBomb";
    private const int Tag=0x34000000;
    internal int Count=>Shocker?2:3;
    internal int Code=>Tag|(Shocker?1<<24:0)|A|(B<<8)|(C<<16);
    internal int Column(int slot)=>slot switch{0=>A,1=>B,2 when !Shocker=>C,_=>-1};

    internal bool Fits(int width)
    {
        if(width is <12 or >255 || Shocker && C!=0)return false;
        for(int i=0;i<Count;i++)
        {
            int x=Column(i),center=5+(width-11)*i/(Count-1);
            if(x<0 || x>=width || Math.Abs(x-center)>5)return false;
        }
        return true;
    }
    internal static bool Read(int? data,bool modified,int width,out ThroneStandard cue)
    {
        cue=default;
        if(data is not int d || (d&unchecked((int)0xfe000000))!=Tag)return false;
        var value=new ThroneStandard((d&(1<<24))!=0,d&255,(d>>8)&255,(d>>16)&255);
        if(value.Shocker!=modified || !value.Fits(width))return false;
        cue=value;
        return true;
    }
}

// The local instance is bound by CombatWire to the exact native world.
// A seat change retires the registration. Old casts remain distinct
// even when their fuses and slots overlap.
internal readonly record struct ThroneFlagStamp(long Run,long Seat,int Generation,int Boss,int Cast,int Slot)
{
    internal const int Broken=-1,Exploded=-2;
    // 0 carries a landing (+) or release (-), in quarter pixels.
    // Both terminal messages carry the final height independently.
    // A visitor can only claim damage, never move a flag.
    internal string Encode(bool hit,int revision,int value,int height=0)
    {
        string line=FormattableString.Invariant(
            $"{(hit?"bannerHit":"banner")}|{Run}|{Seat}|{Generation}|{Boss}|{Cast}|{Slot}|{revision}|{value}");
        return value>0?line:line+"|"+height.ToString(CultureInfo.InvariantCulture);
    }

    internal bool Read(string[] p,CombatSeat group,long run,int local,int sender,bool drives,
                       out int revision,out int value,out int height)
    {
        revision=value=height=0;
        if(p.Length is not (9 or 10) || p.Any(v=>v.Length is 0 or >20) ||
           !group.World.IsValid || Seat<=0 || group.Epoch!=Seat || Generation!=group.World.Generation ||
           !group.Contains(local) || !group.Contains(group.Owner) || group.Count<2 ||
           Run!=run || Run<=0 || Boss<=0 || Cast<=0 || Slot is <0 or >2 ||
           drives!=(local==group.Owner) || (drives?
             p[0]!="bannerHit" || sender==local || !group.Contains(sender):
             p[0]!="banner" || sender!=1))return false;
        if(!long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out long actor) || actor!=Run ||
           !long.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out long epoch) || epoch!=Seat ||
           !UInt(p[3],out int gen) || gen!=Generation || !UInt(p[4],out int id) || id!=Boss ||
           !UInt(p[5],out int seq) || seq!=Cast || !UInt(p[6],out int index) || index!=Slot ||
           !UInt(p[7],out revision) || revision<=0 ||
           !int.TryParse(p[8],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out value))return false;
        if(value>0)return p.Length==9;
        return !drives && p.Length==10 && value is (0 or Broken or Exploded) &&
            int.TryParse(p[9],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out height) &&
            height is not 0 and >=-4800000 and <=4800000 && (height>0 || value==0);
    }

    internal static bool WithinDrop(int height,int spawn,int rows)
    {
        long y=Math.Abs((long)height);
        return y is >0 and <=4800000 && y<=rows*96L && y>=spawn-96L && y<=spawn+96*32L;
    }
    private static bool UInt(string s,out int v)=>int.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out v);
}

internal sealed class ThroneFlagLedger
{
    private readonly int[] received=new int[PartyLimits.Slots];
    private readonly int[] high=new int[PartyLimits.Slots];
    private int remote;
    internal int Result {get;private set;}

    // A member reports the running sum of lost HP from its actual attacks
    // on this particular object. Retries and reordered packets are harmless.
    internal int Claim(int sender,int rev,int reported,int maximum,int life)
    {
        if(Result<0 || life<1 || life>maximum || sender is <1 or >PartyLimits.MaxPlayers || rev<=high[sender] ||
           reported<=received[sender] || reported>maximum)return 0;
        int delta=reported-received[sender];
        received[sender]=reported;
        high[sender]=rev;
        return Math.Min(life,delta);
    }

    internal bool Position(int rev)
    {
        if(Result<0 || rev<=remote)return false;
        remote=rev;
        return true;
    }

    internal bool Follow(int rev,int value,int maximum)
    {
        if(Result<0 || rev<=remote || maximum<=0 || value>maximum ||
           value<=0 && value is not (ThroneFlagStamp.Broken or ThroneFlagStamp.Exploded) ||
           Result>0 && value>Result)return false;
        remote=rev;
        Result=value;
        return true;
    }
}
