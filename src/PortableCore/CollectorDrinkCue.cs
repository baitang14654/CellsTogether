namespace DeadCellsMultiplayerMod;

// #7675 admits three protected drinks, then repeatable attempts
// in the last chamber. A dropped SpecialFlask is final.
internal readonly record struct CollectorDrinkCue(int Room,int Before)
{
    internal const string Begin="@collector:drink";
    internal const string Done="@collector:drinkEnd";
    internal const string Lost="@collector:dropFlask";
    private const int Tag=0x5140000;
    internal bool Valid=>Room is >=1 and <=4 && Before is >=1 and <=4095 &&
                         (Room==4)==(Before>=4);
    internal int? Encode(int side=0)=>Valid && side is >=-1 and <=1 && (side==0 || Room==4)?
        Tag | (Room<<14) | (Before<<2) | (side+1):null;

    internal static bool Read(string key,int? data,out CollectorDrinkCue cue,out int side)
    {
        int word=data.GetValueOrDefault();
        cue=new((word>>14)&7,(word>>2)&4095);
        side=(word&3)-1;
        return data.HasValue && cue.Encode(side)==data &&
            (key is Begin or Done && side==0 || key==Lost && side!=0);
    }

    internal bool CanFinish(CollectorDrinkCue other,long start,long end)=>
        Valid && this==other && start>0 && end>start && end-start<=64;
}
