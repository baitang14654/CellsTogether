namespace DeadCellsMultiplayerMod;

// Native OldMobSkill.id is "impale" for six distinct callback sets. Keep the
// signed attack word nonzero. A negative word is a #20535 pre-shuffle seed.
// Only the audited skill and charge stage may consume one of these tags.
internal static class EarlyArenaCue
{
    internal const int Aim=0x21000000,Rush=0x22000000,Position=0x23000000,
        Spit=0x24000000,Sweep=0x25000000;
    private const int Mask=0xffff;
    internal const string Arm="@tick:arm", Drop="@tick:drop";

    // #29832 samples the live body for each delayed grenade. Keep the
    // original charging skill and accept only its next projectile slot.
    internal static int SpitDrop(long release,int n,int slot,int left,int right,int width,
        double x,int face,int ground,out int landing)
    {
        landing=0;
        if(release is <1 or >0x1fffffff || n is not (3 or 4) || slot<0 || slot>=n ||
           !SpitOrigin(left,right,face,x,width) || ground is <1 or >512 ||
           ground!=right-left+1)return 0;
        int half=(ground+1)/2;
        landing=(int)(x/24)+face*(half+half/n*slot);
        if(landing<0 || landing>=width)return 0;
        return (int)(release<<2)|slot;
    }

    // The upper bits identify the exact live release, never just a phase.
    // #20513 can displace a slot during harvest. Bound the displacement by
    // one arena span and validate the actual slot, not a nearest-cell guess.
    internal static int ArmKey(long release,int count,int slot,int left,int right,double x)
    {
        if(release is <1 or >0x1fffff || count is <1 or >514 || slot<0 || slot>=count ||
           left<1 || right<=left || right>65535 || right-left>512 || !double.IsFinite(x) ||
           x<0 || Math.Abs(x-(left+slot-.5)*24.0)>(right-left+1)*24.0)return 0;
        return (int)(release<<10)|slot;
    }

    // #20513 keeps harvesting at sub-cell precision and #29832
    // reads the real integer cx. A 4px leftward displacement from 46
    // is still the left ledge, but its first target is 57, not 58.
    internal static bool SpitOrigin(int left,int right,int face,double x,int mapWidth)
    {
        if(face is not (-1 or 1) || left<1 || right<=left || right>=mapWidth ||
           !double.IsFinite(x) || x<24 || x>=mapWidth*24.0)return false;
        int edge=face==1?left:right;
        return x>=(edge-1)*24.0 && x<(edge+2)*24.0;
    }

    internal static int Project(int cx,double dx,int ahead,int left,int width)
    {
        if(!double.IsFinite(dx) || ahead is <0 or >64 || cx is <0 or >Mask ||
           left<0 || width<3 || (long)left+width>Mask)return 0;
        return Math.Clamp(cx+Math.Sign(dx)*ahead,left+1,left+width-1);
    }

    internal static int Pack(int kind,int phase,int value)
    {
        bool valid=kind switch
        {
            Aim or Position=>phase==1 && value is >0 and <=Mask,
            Rush=>phase is 1 or 3 or 5 && value is >=0 and <4,
            Spit=>phase is 3 or 5 && value==0,
            Sweep=>phase is >=0 and <=3 && value is >0 and <=Mask,
            _=>false
        };
        return valid ? kind | phase<<16 | value : 0;
    }

    internal static int ShuffleKey(double seed) =>
        seed is >=0 and <int.MaxValue && seed==Math.Truncate(seed) ? -1-(int)seed : 0;

    internal static bool Read(string wire,int? key,int hostPhase,out int kind,out int phase,out int value)
    {
        int raw=key.GetValueOrDefault();
        kind=raw&unchecked((int)0xff000000);
        phase=(raw>>16)&255;
        value=raw&Mask;
        bool impale=wire is "@oldprep:impale" or "@oldcc:impale";
        if(impale && raw<0 && raw!=int.MinValue)
        {
            kind=-1;
            phase=hostPhase>=3 ? 4 : 2;
            value=-(raw+1);
            return true;
        }
        if(raw<=0 || Pack(kind,phase,value)!=raw)return false;
        return kind switch
        {
            Aim or Rush=>impale,
            Position=>wire=="@oldcc:change position",
            Spit=>wire=="@oldcc:spit",
            Sweep=>wire=="@oldcc:sweep",
            _=>false
        };
    }

    // #20500 creates left and right margin arms in addition to battleground.
    // #3256 is removal from an ordered list, not a swap shuffle. Never write
    // back to libs.Rand. #29806, #29808, #29810 and #29812 share the array.
    internal static double[]? FuryDelays(int seed,int ground,int arms)
    {
        if(seed<0 || seed==int.MaxValue || ground is <1 or >512 || arms!=ground+2)return null;
        var pool=new List<double>(arms);
        for(int i=0;i<arms;i++)pool.Add(i*5.0/(ground/2.0+1.0));
        var delays=new double[arms];
        for(int i=0;i<arms;i++)
        {
            seed=(int)((long)seed*16807%2147483647);
            int pick=(seed&1073741823)%pool.Count;
            delays[i]=pool[pick];
            pool.RemoveAt(pick);
        }
        return delays;
    }

    internal static bool SweepEdge(int cx,int left,int width) =>
        left>=0 && width>=4 && (long)left+width<=Mask &&
        (cx==left+1 || cx==left+width-2);
}
