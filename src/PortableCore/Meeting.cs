namespace DeadCellsMultiplayerMod;

// The wire contains a native entrance identity and attendance, never a hero
// position. Each receiver still has to find its own live copy of that gate.
internal readonly record struct Meeting(long Run,long Seat,string Event,int X,int Y)
{
    internal const int FreshMs=1850;
    internal bool Matches(CombatSeat seat,long run) =>
        run>0 && Run==run && Seat>0 && Seat==seat.Epoch && seat.Count>=2 &&
        seat.Contains(1) && seat.Owner==1 && seat.World.IsValid && seat.World.Branch==0 &&
        Event is {Length:>4 and <48} && Event.StartsWith("room",StringComparison.Ordinal) &&
        Event.All(char.IsAsciiLetterOrDigit) && JoinReturnPoint.ValidCell(X,Y);
    internal string Encode(string step,int waiting,int roster)=>FormattableString.Invariant(
        $"meet|{Run}|{Seat}|{Event}|{X}|{Y}|{step}|{waiting}|{roster}");

    internal static Meeting? Parse(string[] p,CombatSeat seat,long run,int from,int local)
    {
        if(p.Length!=9 || p[0]!="meet" || !long.TryParse(p[1],out long id) ||
            !long.TryParse(p[2],out long epoch) || !int.TryParse(p[4],out int x) || !int.TryParse(p[5],out int y) ||
            !int.TryParse(p[7],out int ready) || !int.TryParse(p[8],out int all) ||
            from==local || !seat.Contains(from) || !seat.Contains(local) ||
            (local==1 ? p[6] is not ("here" or "away") || ready!=(1<<from) || all!=seat.Mask :
             from!=1 || p[6] is not ("wait" or "open" or "clear") || (p[6]=="clear"?ready!=0:ready<=0) || (ready&~all)!=0 ||
             (all&~seat.Mask)!=0 || (all&2)==0 || (all&(1<<local))==0 || p[6]=="open" && ready!=all))return null;
        var target=new Meeting(id,epoch,p[3],x,y);
        return target.Matches(seat,run)?target:null;
    }

    // Exact native bounds from HiddenTrigger.fixedUpdate. Use a tolerance
    // only for validating a peer's older, integer location, never ourselves.
    internal static bool Inside(double px,double py,double left,double top,double width,double height,int slack=0) =>
        double.IsFinite(px) && double.IsFinite(py) && double.IsFinite(left) && double.IsFinite(top) &&
        width is >0 and <=12000 && height is >0 and <=12000 && slack is >=0 and <=96 &&
        px>=left-slack && px<left+width+slack && py>=top-slack && py<=top+height+slack;

    // FindArenaArrival uses setPosCase with the feet at y+1. A safe
    // floor underneath a trigger may be entirely outside it (#6893).
    internal static bool LandsInside(int x,int y,double heroHeight,double left,double top,double width,double height) =>
        x>=0 && y>=0 && double.IsFinite(heroHeight) && heroHeight>0 && width>0 && height>0 &&
        Inside((x+.5)*24,(y+1.0)*24-heroHeight*.5,left,top,width,height);

    internal static bool MayJoin(bool pressed,long now,long seen,bool safe,bool blocked,bool occupied) =>
        pressed && seen>0 && now>=seen && now-seen<FreshMs && safe && !blocked && !occupied;

    internal static bool AllowShortcut(string map,string kind) => (map,kind) is
        ("Bridge","roomBehemoth") or ("BeholderPit","roomBeholder") or
        ("TopClockTower","roomBerserk") or ("GardenerStage","roomGardenerBoss") or
        ("DeathArena","roomDeath") or ("Throne","roomKingsHand") or ("Throne","roomKingsHandAsKing");
}

internal sealed class Attendance
{
    private readonly long[] leases=new long[PartyLimits.Slots], reported=new long[PartyLimits.Slots];
    internal void Arrive(int id,long lease,long now)
    {
        if(id is <1 or >PartyLimits.MaxPlayers || lease<=0 || now<reported[id])return;
        leases[id]=lease;
        reported[id]=now;
    }
    internal void Leave(int id,long lease,long now)
    {
        if(id is <1 or >PartyLimits.MaxPlayers || lease<=0 || leases[id]!=lease || now<reported[id])return;
        leases[id]=0;reported[id]=now;
    }
    internal bool Present(int id,long lease,long now)=>id is >=1 and <=PartyLimits.MaxPlayers && lease>0 && leases[id]==lease &&
        now>=reported[id] && now-reported[id]<Meeting.FreshMs;
}
