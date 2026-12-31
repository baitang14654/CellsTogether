namespace DeadCellsMultiplayerMod;

// Values occupy only the existing signed attack data word. The skill string,
// level identity, live boss id and ordered boss sequence remain mandatory.
internal static class EarlyBossCue
{
    internal const string Rain = "@timeKeeper:sword";
    internal const string Seed = "@gardener:seed";
    internal const string Dash = "@oldexec:dash";
    internal const string Smoke = "@oldexec:smokeBomb";

    private const int RainTag=0x1b000000, SmokeTag=0x1c000000, DashTag=0x1d000000;
    private const int CellMask=0xfff;

    // #7449 and #7453 write different counters before OldSkill.prepare.
    // front is a zero-based stroke, shuriken is a countdown including this
    // throw. #7464 gives phase bases of 1/2/3 and 1/3/5, respectively.
    internal static int Chain(string skill,int current,int count,bool nested)
    {
        int tag=skill switch
        {
            "front" when count is >=1 and <=3 && current>=0 && current<count &&
                nested==(current>0) => 0x1e000000,
            "shuriken" when count is 1 or 3 or 5 && current>0 &&
                current<=count+(nested?1:2) && (nested || current>=count) => 0x1f000000,
            _=>0
        };
        return tag==0 ? 0 : tag | (nested ? 256 : 0) | count<<4 | current;
    }

    internal static bool ReadChain(string skill,int? key,out int current,out int count,out bool nested)
    {
        int raw=key.GetValueOrDefault();
        current=raw&15;
        count=(raw>>4)&15;
        nested=(raw&256)!=0;
        return raw>0 && Chain(skill,current,count,nested)==raw;
    }

    internal static bool InRainZone(int cx,int roomX,int offset,int width)
    {
        long column=(long)cx-roomX-offset;
        return cx>0 && width>1 && column>0 && column<width;
    }

    // Allow a half second of horizontal movement at 12 cells/s while
    // retaining the vertical bound of the arena and suspension column.
    internal static bool NearRainTarget(int cx,int walkY,int playerX,int playerY) =>
        cx>0 && walkY>10 && playerX>0 && playerY>0 &&
        Math.Abs((long)cx-playerX)<=6 && Math.Abs((long)walkY-playerY)<=12;

    internal static int Cell(string skill,int x,int y)
    {
        int tag=skill switch {Rain=>RainTag, Smoke=>SmokeTag, _=>0};
        return tag!=0 && x is >0 and <=CellMask && y is >0 and <=CellMask ? tag | x<<12 | y : 0;
    }

    internal static bool ReadCell(string skill,int? payload,int width,int height,out int x,out int y)
    {
        int bits=payload.GetValueOrDefault();
        x=(bits>>12)&CellMask;
        y=bits&CellMask;
        return bits>0 && x<width && y<height && bits==Cell(skill,x,y);
    }

    // #30080 uses integral distances, starting at 99 and stepping down.
    // #30083 scales the stock 2.5 speed by (distance / 14) in this order.
    internal static double DashSpeed(int distance)=>2.5*(distance/14.0);
    internal static int Jump(double dx,double dy,double speed,bool through)
    {
        if(through || dy!=0 || !double.IsFinite(dx) || !double.IsFinite(speed) ||
           Math.Abs(dx)>99 || dx!=Math.Truncate(dx))return 0;
        int distance=Math.Abs((int)dx);
        if(Math.Abs(speed-DashSpeed(distance))>1e-6)return 0;
        return DashTag | (dx<0 ? 128 : 0) | distance;
    }

    internal static bool ReadJump(int? payload,int dir,out int dx,out double speed)
    {
        int raw=payload.GetValueOrDefault();
        int distance=raw&127;
        dx=(raw&128)!=0 ? -distance : distance;
        speed=DashSpeed(distance);
        return raw>0 && dir is -1 or 1 && (dx==0 || Math.Sign(dx)==dir) &&
               raw==Jump(dx,0,speed,false);
    }

    // #9444 records the actual post-bump speed. #9412 samples both margins
    // inclusively. The v35 launch is -speed*(.9 + Math.random()*.4).
    // Store 12 bits of target and 18 fractional bits of impulse magnitude
    // with a 0.5 offset to cover [0.5,1.5) at < 0.000002 cells per frame.
    private const int SeedTag=1<<30, Steps=1<<18;
    internal static int Launch(int target,double impulse)
    {
        if(target is <=0 or >CellMask || !double.IsFinite(impulse) ||
           impulse is < -1.3 or > -.9)return 0;
        int speed=(int)Math.Round((-impulse-.5)*Steps);
        return SeedTag | target<<18 | speed;
    }

    internal static bool ReadLaunch(int? payload,double x,double y,int width,int height,int left,int right,
        out int cx,out int cy,out int target,out double impulse)
    {
        int raw=payload.GetValueOrDefault();
        cx=cy=0;
        target=(raw>>18)&CellMask;
        impulse=-Math.Clamp(.5+(raw&(Steps-1))/(double)Steps,.9,1.3);
        if(raw<=0 || Launch(target,impulse)!=raw || !double.IsFinite(x) || !double.IsFinite(y) ||
           left<0 || right>=width || left+6>right || target<left+3 || target>right-3 ||
           x<24 || x>=width*24.0 || y<96 || y>=height*24.0 ||
           x%24 is <7.19999 or >16.80001 || y%24!=12)return false;
        // #9413 uses the caster's cell. The launch preserves the real
        // #859 X fraction in [.3,.7] and the caster's original Y cell.
        cx=(int)(x/24);
        cy=(int)(y/24)-3;
        return cx>=left && cx<=right;
    }
}
