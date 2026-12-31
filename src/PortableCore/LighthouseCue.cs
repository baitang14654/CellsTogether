namespace DeadCellsMultiplayerMod;

// Reuses the nullable skill data slot. These v35 prepare/execute sites pass
// null to OldMobSkill. A cue must be consumed before entering native code.
internal static class LighthouseCue
{
    internal static bool IsBladeChain(string id) => id is "atkA" or "atkB" or "atkC";

    // #7203 reports dashAtk for the whole wall pose. Only a sequenced melee
    // commit needs #1028's real first live charge, including a hidden windup.
    internal static string? ChargeBehindWall(string? reported,bool onWallPhase,double dashCharge,
        IEnumerable<(string? Name,double Charge)> slots)
    {
        if(!onWallPhase || reported!="dashAtk" || dashCharge>0 || !double.IsFinite(dashCharge))return reported;
        bool dashFound=false;
        foreach(var (name,charge) in slots)
        {
            if(string.IsNullOrEmpty(name) || !double.IsFinite(charge))return reported;
            if(charge>0)return name;
            dashFound|=name==reported;
        }
        return dashFound?null:reported;
    }

    private const int Tag=1<<30;
    internal const int Player=0, Barrel=1, Plate=2;

    internal static int Target(int kind,int cx,int cy) =>
        kind is >=Player and <=Plate && cx is >=0 and <16384 && cy is >=0 and <16384
            ? Tag|(kind<<28)|(cx<<14)|cy : 0;

    internal static bool ReadTarget(int? data,int width,int height,out int kind,out int cx,out int cy)
    {
        int key=data.GetValueOrDefault();
        kind=(key>>28)&3;
        cx=(key>>14)&16383;
        cy=key&16383;
        return key>=Tag && kind<=Plate && cx<width && cy<height;
    }

    // Only the Brutal plain blink uses bits 12..13 of Y, keeping
    // the full X and both vanilla route flags. v35 Lighthouse <4096 rows.
    private const int FaceMask=3<<12;
    internal static int MountedWarp(int cell,int face) =>
        cell<Tag || (cell&FaceMask)!=0 || face is not (1 or -1)
            ? 0 : cell|((face<0?2:1)<<12);

    internal static bool SplitWarp(int? wire,out int cell,out int face)
    {
        int raw=wire.GetValueOrDefault();
        int code=(raw&FaceMask)>>12;
        cell=raw&~FaceMask;
        face=code==2?-1:code;
        return raw>=Tag && code!=3;
    }

    internal static bool JumpLanding(int jump,int warp,double x,double y)
    {
        if(jump>>28!=4 || !ReadTarget(jump,16384,16384,out _,out int cx,out int cy))return false;
        if(warp==0)return Math.Abs(x-(cx+.5)*24)<.01 && Math.Abs(y-(cy+.95)*24)<.01;
        // The original short warp can repoint an in-flight #7142.
        return warp>=Tag && ReadTarget(warp&~(3<<28),16384,16384,out _,out cx,out cy) &&
               Math.Abs(x-cx*24)<.01 && Math.Abs(y-cy*24)<.01;
    }

    // #859 gives each warp a small horizontal jitter. X/Y in the
    // committed packet are the authoritative subcell, never a new pick.
    internal static bool WarpArrival(int? packed,int width,int height,double x,double y,
        out int cx,out int cy,out double fraction)
    {
        int cell=packed.GetValueOrDefault()&~(3<<28);
        bool ok=ReadTarget(cell,width,height,out _,out cx,out cy);
        fraction=x/24.0-cx;
        return ok && fraction is >=.29999 and <=.70001 &&
               Math.Abs(y-(cy+1)*24.0)<=.01;
    }

    // @27276 traces a 1440 px rail along the angle *frozen* at the end of
    // @27275. Quantize the angle, not either player's current position.
    internal static int Angle(double radians) =>
        double.IsFinite(radians) && radians>=-Math.PI && radians<=Math.PI
            ? Tag|(int)Math.Round((radians+Math.PI)*100000000) : 0;

    internal static bool ReadAngle(int? data,out double radians)
    {
        int key=data.GetValueOrDefault();
        int value=key&(Tag-1);
        radians=value/100000000d-Math.PI;
        return key>=Tag && value<=(int)Math.Round(2*Math.PI*100000000);
    }

    // The delayed aerial volley reads an absolute aim point, not a moving
    // target. The tower is much taller than it is wide.
    internal static int Air(double x,double y,bool down,bool forced,bool airborne)
    {
        if(!double.IsFinite(x) || !double.IsFinite(y) || x<0 || y<0 ||
           Math.Round(x)>8191 || Math.Round(y)>16383)return 0;
        return Tag|(down?1<<29:0)|(forced?1<<28:0)|(airborne?1<<27:0)|
            ((int)Math.Round(x)<<14)|(int)Math.Round(y);
    }

    internal static bool ReadAir(int? data,int width,int height,out int x,out int y,
        out bool down,out bool forced,out bool airborne)
    {
        int key=data.GetValueOrDefault();
        x=(key>>14)&8191;
        y=key&16383;
        down=(key&(1<<29))!=0;
        forced=(key&(1<<28))!=0;
        airborne=(key&(1<<27))!=0;
        return key>=Tag && x<width*24L && y<height*24L;
    }

    internal static int Ball(int index)=>index is >=0 and <=2 ? Tag|index : 0;
    internal static bool ReadBall(int? data,out int index)
    {
        int key=data.GetValueOrDefault();
        index=key&3;
        return key>=Tag && index<=2 && key==Ball(index);
    }

    // #7193 already resolved the wall's offset, midpoint and facing on
    // the host. The guest must not rerun that choice against its hero.
    internal static int Wall(string? side,int x,int y) =>
        side switch { "left"=>Target(0,x,y),"right"=>Target(1,x,y),_=>0 };

    internal static bool Impact(int key,int width,int height,double x,double y,out string side,out int dir)
    {
        bool valid=ReadWall(key,width,height,out side,out int wx,out int wy);
        int offset=side=="right"?1:0;
        dir=offset==1?-1:1;
        return valid && Math.Abs(x-(wx+offset)*24d)<.01 && y>=0 && y<height*24d &&
               Math.Abs(y-Math.Round(y/24)*24)<.01 && Math.Abs(y-wy*24d)<=8*24;
    }

    internal static bool ReadWall(int? data,int width,int height,out string side,out int x,out int y)
    {
        bool valid=ReadTarget(data,width,height,out int kind,out x,out y);
        side=kind==0?"left":"right";
        // #7210 adds one more cell when climbing the right wall.
        return valid && kind<=1 && x+kind<width;
    }
}
