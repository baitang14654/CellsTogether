namespace DeadCellsMultiplayerMod;

// #9414, #9416 and #9418 play these groups directly. They are not four
// OldMobSkills. Buried and exposed are independent during an emergence.
internal enum GardenDig { State, Bury, Appear, Disappear, End, Stones, Rise }

internal readonly record struct GardenDigCue(int Phase,bool Rush,bool Buried,bool Hittable,
    GardenDig Event,double Speed)
{
    internal const string Wire="@garden:dig";
    private const int Tag=0x53000000;
    internal string? Animation=>Event switch
    {
        GardenDig.Bury=>"shovelBurry",GardenDig.Appear=>"shovelAppear",
        GardenDig.Disappear=>"shovelDisappear",GardenDig.End=>"shovelEndAppear",_=>null
    };
    internal double Playback=>Event==GardenDig.Bury ? 1.5*Speed : Speed;
    internal bool Dust=>Event is GardenDig.Stones or GardenDig.Rise;
    internal int Pack(long seq)
    {
        int speed=Speed switch {1=>0,1.3=>1,1.5=>2,1.8=>3,_=>-1};
        if(seq is <=0 or >int.MaxValue || Phase is <1 or >4 || speed<0 ||
           Event is <GardenDig.State or >GardenDig.Rise)return 0;
        return Tag|((Phase-1)<<22)|(Rush?1<<21:0)|(Buried?1<<20:0)|(Hittable?1<<19:0)|
            ((int)Event<<16)|(speed<<14)|((int)seq&16383);
    }
    internal static bool Read(int? payload,bool rush,long seq,long last,out GardenDigCue cue)
    {
        int k=payload.GetValueOrDefault();
        cue=new(((k>>22)&3)+1,rush,(k&1<<20)!=0,(k&1<<19)!=0,(GardenDig)((k>>16)&7),
            ((k>>14)&3) switch {0=>1,1=>1.3,2=>1.5,_=>1.8});
        return k>0 && last>=0 && seq>last && cue.Pack(seq)==k;
    }
}
