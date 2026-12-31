namespace DeadCellsMultiplayerMod;

// GardenerBoss.nextStep (#9372) can go from 4 back to 3. Use the
// per-actor wire sequence for order, never a monotonic phase test here.
internal readonly record struct GardenerCue(int Phase,double Speed,bool Rush,bool Ceiling,
    int Area,int HoeHits,bool Plant,bool Carn,double Spray,int ForkIndex=0,bool FastHoe=false)
{
    internal const string Mist="@garden:mist",Cancel="@garden:cancel:";
    private const int Tag=0x29000000;
    internal const string Recruit="@garden:recruit";

    internal static int AllyKey(long cast,int stroke,bool pitcher) =>
        cast is >0 and <=10000000 && stroke is >=1 and <=4 ?
            ((int)cast<<3)|((stroke-1)<<1)|(pitcher?1:0) : 0;

    // #9421 uses the gardener's column at the moment of recruitment.
    // Only an acknowledged fork on this floor may create one ally.
    internal static bool AllyCell(int? key,long cast,int stroke,bool pitcher,long seq,
        double elapsed,double x,double y,int floor,int width,out int column)
    {
        column=0;
        if(key is not >0 || key!=AllyKey(cast,stroke,pitcher) || seq<=cast || seq-cast>96 ||
           !double.IsFinite(elapsed) || elapsed is <0 or >300 || !double.IsFinite(x) ||
           !double.IsFinite(y) || floor<1 || width<2 || x<24 || x>=width*24d ||
           Math.Abs(y-(floor+.5)*24)>.01)return false;
        column=(int)(x/24);
        return Math.Abs(x-(column+.5)*24)<=.01;
    }

    internal static bool Known(string? name) =>
        name is "hoe" or "pitchForkAtk" or "sickleAtkA" or "sickleAtkB" or "shovel" or "shovelUp" or
            "vineAtk" or "sporeAtk" or "wateringCan" or "stomp";

    // #4959 PC1069..1077 directly invokes #4962 without entering #1504.
    internal static bool Immediate(string? name) => name is "wateringCan" or "stomp";
    internal static bool Scaled(string? name) => name is "hoe" or "pitchForkAtk" or "vineAtk" or "shovel";

    internal static bool Stamped(int? key) => (key.GetValueOrDefault()&unchecked((int)0xff000000))==Tag;

    internal static bool ValidStamp(long open,long last,long seq,bool prepare,bool instant) =>
        seq is >0 and <=int.MaxValue && seq>last && last>=0 &&
        (prepare ? !instant && open==seq : instant ? open==seq : open>0 && open<=last && seq-open<256);

    internal int Pack(string name,long opened)
    {
        int speed=Speed switch {1=>0,1.3=>1,1.5=>2,1.8=>3,_=>-1};
        if(!Known(name) || opened is <=0 or >int.MaxValue || Phase is <1 or >4 || speed<0 ||
           Area is <0 or >2 || Area==2 && name is not ("sickleAtkA" or "sickleAtkB") ||
           Area!=0 && name is ("vineAtk" or "sporeAtk"))return 0;
        int low=((int)opened&255)<<8;
        if(name=="hoe")
        {
            // #9375 PC344 multiplies only the second swing by 1.5.
            if(HoeHits is <0 or >31 || FastHoe && (HoeHits!=1 || Plant || Carn))return 0;
            low|=HoeHits|(FastHoe?32:0)|(Plant?128:0)|(Carn?64:0);
        }
        if(name=="pitchForkAtk")
        {
            // #9379 supplies 2, 3, 4 or 4 attacks, respectively.
            if(ForkIndex<1 || ForkIndex>Math.Min(4,Phase+1))return 0;
            low|=ForkIndex;
        }
        if(name=="wateringCan")
        {
            if(!double.IsFinite(Spray) || Math.Abs(Spray)>.5)return 0;
            low=(int)Math.Round((Spray+.5)*65535);
        }
        return Tag|((Phase-1)<<22)|(speed<<20)|(Area<<18)|(Rush?1<<17:0)|(Ceiling?1<<16:0)|low;
    }

    internal static bool Decode(string name,int? key,bool rush,long opened,out GardenerCue cue)
    {
        int value=key.GetValueOrDefault();
        double speed=((value>>20)&3) switch {0=>1,1=>1.3,2=>1.5,_=>1.8};
        bool hoe=name=="hoe";
        cue=new(((value>>22)&3)+1,speed,rush,(value&65536)!=0,(value>>18)&3,
            hoe ? value&31 : 0,hoe && (value&128)!=0,hoe && (value&64)!=0,
            name=="wateringCan" ? (value&65535)/65535.0-.5 : 0,
            name=="pitchForkAtk" ? value&255 : 0,hoe && (value&32)!=0);
        return Stamped(key) && cue.Pack(name,opened)==value;
    }
}
