namespace DeadCellsMultiplayerMod;

// Never let an accepted remote windup follow a lease or a floor change.
internal sealed record KeeperHookFocus(CombatSeat Seat,long Actor,int Peer,long Lease,long At)
{
    internal bool Live(CombatSeat? seat,long actor,int owner,long lease,long now) =>
        Actor>0 && actor==Actor && Lease>0 && lease==Lease && now>=At && now-At<=6200 &&
        Seat==seat && Seat.Epoch>0 && Seat.Owner==owner && Seat.Contains(owner) &&
        Peer!=owner && Seat.Contains(Peer) && Seat.World.IsValid && Seat.World.Map=="TopClockTower";
}

// @30067 clamps upward shots per facing, but the left-facing fallback
// is exactly 3.14. It is distinct from -PI and must stay slightly low.
internal static class KeeperHookCue
{
    internal const string Windup="@oldprep:hook",Launch="@oldexec:hook",
        Slash="@oldprep:bigFront",Strike="@oldexec:bigFront",Cancel="@timeKeeper:cancelHook";
    private const int BeginTag=0x2a000000,LaunchTag=0x2b000000,SlashTag=0x2c000000,StrikeTag=0x2d000000;
    private const int Divisions=16382;

    internal static bool Known(string wire) => wire is Windup or Launch or Slash or Strike;
    internal static bool Later(long origin,long last,long seq) =>
        origin>0 && origin<=last && last<seq && seq<=int.MaxValue && seq-origin<256;

    internal static int Begin(int phase,bool rush,long seq) =>
        phase is >=1 and <=3 && seq is >0 and <=int.MaxValue ?
            BeginTag | (phase<<21) | (rush?1<<20:0) | ((int)seq&0xfffff) : 0;

    internal static bool ReadBegin(int? key,bool rush,long seq,int floorPhase,out int phase)
    {
        phase=(key.GetValueOrDefault()>>21)&3;
        return phase>=floorPhase && key>0 && key==Begin(phase,rush,seq);
    }

    internal static int Flight(int dir,double angle,bool rush,long windup)
    {
        if(windup is <=0 or >int.MaxValue || dir is not (-1 or 1) || !double.IsFinite(angle))return 0;
        int code;
        if(dir<0 && angle==3.14)code=Divisions+1;
        else
        {
            double lo=dir>0 ? -.785 : -Math.PI,hi=dir>0 ? 0 : -2.355;
            if(angle<lo || angle>hi)return 0;
            code=(int)Math.Round((angle-lo)/(hi-lo)*Divisions);
        }
        return LaunchTag|(dir<0 ? 1<<23 : 0)|(rush ? 1<<22 : 0)|(((int)windup&255)<<14)|code;
    }

    internal static bool ReadFlight(int? key,int dir,bool rush,long windup,long seq,out double angle)
    {
        int code=key.GetValueOrDefault()&16383;
        double lo=dir>0 ? -.785 : -Math.PI,hi=dir>0 ? 0 : -2.355;
        angle=code>Divisions ? 3.14 : lo+(hi-lo)*(code/(double)Divisions);
        return key>0 && Later(windup,windup,seq) && key==Flight(dir,angle,rush,windup);
    }

    // @30069 is called only by the actual return of a caught chain.
    // Pair the two sword callbacks with both the flight and this windup.
    internal static int Sword(bool prepare,long flight,long open,long seq) =>
        Later(flight,flight,open) && (prepare ? open==seq : Later(flight,open,seq)) ?
            (prepare ? SlashTag : StrikeTag)|(((int)flight&65535)<<8)|((int)open&255) : 0;
}
