namespace DeadCellsMultiplayerMod;

// v35 DookuBeast.startAction (#8933) initializes these fields before a
// direct OldMobSkill.prepare(null). Its original @oldcc has no skill data.
// Send values from the selected native timeline, never the shuffled deck index.
internal readonly record struct BeastCue(int X,int Y,int Index,bool Reversed)
{
    private const int Mask=8191, Reverse=1<<26, Second=1<<27;
    private static int Tag(string skill) => skill switch
    {
        "headLaser"=>1,
        "onHeroHeadLaser"=>2,
        "targetHeadLaser"=>3,
        "platformStompFromBg"=>4,
        "platformStomp"=>5,
        "grab"=>6,
        _=>0
    };
    internal static bool Required(string skill)=>Tag(skill)>0;
    internal int GrabCell=>X+(Y-X)/2;

    internal static int Pack(string skill,int x,int y)
    {
        int tag=Tag(skill);
        if(tag<2 || x is <0 or >Mask || y is <0 or >Mask || tag!=2 && x>=y)return 0;
        return (tag<<28)|(y<<13)|x;
    }

    // Actual native tables are [0,2,2,0] or [2,0,2,0]. The second
    // charge pops again. Its cursor is 2, and its destination is 3.
    internal static int Sweep(int index,(int Pf,int Pos) a,(int Pf,int Pos) b,
                              (int Pf,int Pos) c,(int Pf,int Pos) d)
    {
        if(index is not (0 or 2) || c.Pf!=2 || d.Pf!=0 || c.Pos==d.Pos ||
           c.Pos is <0 or >Mask || d.Pos is <0 or >Mask ||
           !((a==d && b==c) || (a==c && b==d)))return 0;
        return (1<<28)|(index==2?Second:0)|(a==c?Reverse:0)|(c.Pos<<13)|d.Pos;
    }

    internal static bool TryRead(string skill,int? data,out BeastCue cue)
    {
        cue=default;
        if(data is not >0 || data.Value>>28!=Tag(skill) || !Required(skill))return false;
        int value=data.Value, x=value&Mask, y=(value>>13)&Mask;
        if(skill=="headLaser"? x==y : Pack(skill,x,y)!=value)return false;
        cue=new(x,y,(value&Second)!=0?2:0,(value&Reverse)!=0);
        return true;
    }

    // No prepare event between the original two finishes. Only a newer
    // host sequence and the other half of the same native span may take
    // the short path through the normal 6500 ms area duplicate guard.
    internal bool CanFollow(long seq,long previousSeq,int previousData,bool completed)
    {
        if(seq<=previousSeq || previousSeq<0)return false;
        if(!completed)return true;
        return previousSeq>0 && Index==2 && TryRead("headLaser",previousData,out var first) &&
               first.Index==0 && first.X==X && first.Y==Y;
    }
}
