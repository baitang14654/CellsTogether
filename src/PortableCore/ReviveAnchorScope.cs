using System.Diagnostics;

namespace DeadCellsMultiplayerMod;

// Captured at the existing sampling cadence and again at downing. A reload
// can keep the map name and even its entire generated layout.
internal readonly record struct ReviveAnchorScope(nint Pointer,int Uid,NativeWorldWitness World,int Width,int Height)
{
    internal bool Valid=>Pointer!=0 && World.IsValid && Width>=3 && Height>=5;

    internal bool Matches(ReviveAnchorScope other)=>Valid && Pointer==other.Pointer && Uid==other.Uid &&
        Width==other.Width && Height==other.Height && World.SameGrid(other.World);

    // Coordinates denote feet. yr can equal 1, exactly the next cell boundary.
    internal static bool Inside(double x,double y,int width,int height)=>
        double.IsFinite(x) && double.IsFinite(y) && x>=24 && y>=48 &&
        x<(width-1)*24.0 && y<=(height-2)*24.0;

    // The hero stands in row cy with yr=1. A low vertical velocity alone
    // also occurs at a jump apex, while hooked or on a lift.
    internal static bool TryFloorCell(double px,double py,int width,int height,out int x,out int y)
    {
        x=y=0;
        if(!Inside(px,py,width,height))return false;
        x=(int)(px/24.0);
        y=(int)Math.Round(py/24.0)-1;
        return Math.Abs(py-(y+1)*24.0)<=2 && TeammateTravelPolicy.InInterior(x,y,width,height);
    }

    // #3183 tests bit 0 at cy+1. #8051 and #23336 erase the
    // 0x121 combination as soon as their elevator leaves that row.
    internal static bool PermanentGround(int flags)=>(flags&1)!=0 && (flags&0x121)!=0x121;

    internal bool Accepts(ReviveAnchorScope current,double x,double y)=>
        Matches(current) && Inside(x,y,Width,Height);
}

// Compare the live Level instance, never merely the generated map name.
internal readonly record struct DownedDeparture(nint Pointer,int Uid,string Map)
{
    internal bool HasArrived(nint pointer,int uid,string map)=>
        pointer!=0 && !string.IsNullOrEmpty(map) &&
        (Pointer!=0 ? pointer!=Pointer || uid!=Uid : !string.Equals(Map,map,StringComparison.Ordinal));
}

internal readonly record struct SafeReviveAnchorSample(double X,double Y,long Ticks,ReviveAnchorScope Scope)
{
    internal bool Usable(ReviveAnchorScope current,long now,out double age)
    {
        age=(now-Ticks)/(double)Stopwatch.Frequency;
        return Ticks>0 && age is >=0.0 and <=12.0 && Scope.Accepts(current,X,Y);
    }

    // A separated sample can predate a teleport or a run to a teammate.
    // Prefer this floor only after a continuous, fresh history on the same
    // foot tile. A lone sample near a lethal contact is not enough.
    internal static bool HeldFloor(ReadOnlySpan<SafeReviveAnchorSample> ring,int write,int count,
        ReviveAnchorScope current,long now,double x,double y)
    {
        if(!current.Valid || !ReviveAnchorScope.TryFloorCell(x,y,current.Width,current.Height,out int cx,out int cy))
            return false;
        double newer=0;
        for(int i=1;i<=count;i++)
        {
            var sample=ring[(write-i+ring.Length)%ring.Length];
            if(!sample.Usable(current,now,out var age) || age<newer || age-newer>0.4 ||
               !ReviveAnchorScope.TryFloorCell(sample.X,sample.Y,current.Width,current.Height,out int sx,out int sy) ||
               sx!=cx || sy!=cy)return false;
            if(age>=1.25)return true;
            newer=age;
        }
        return false;
    }

    // Walk newest to oldest. Keep the original preference for a point predating
    // hazard contact, even for kill paths without an onDamage notification.
    internal static bool TryRecover(ReadOnlySpan<SafeReviveAnchorSample> ring,int write,int count,
        ReviveAnchorScope current,long now,double deathX,double deathY,out double x,out double y,
        Func<double,double,bool>? canStand=null)
    {
        x=y=0;
        bool located=double.IsFinite(deathX) && double.IsFinite(deathY);
        // Visit in preference order so a stationary player normally needs
        // a single current-world collision + hazard check, not 96 scans.
        for(int pass=0;pass<2;pass++)
        for(int i=0;i<count;i++)
        {
            int offset=pass==0 ? i+1 : count-i;
            var sample=ring[(write-offset+ring.Length)%ring.Length];
            if(!sample.Usable(current,now,out var age))continue;
            double dx=sample.X-deathX,dy=sample.Y-deathY;
            bool separated=age>=1.25 && (!located || dx*dx+dy*dy>=144.0*144.0);
            if(separated!=(pass==0) || canStand!=null && !canStand(sample.X,sample.Y))continue;
            x=sample.X;
            y=sample.Y;
            return true;
        }
        return false;
    }
}
