namespace DeadCellsMultiplayerMod;

// #7305 chooses a Hero only after AttackUtils.hit returns success. A
// spatial probe must never go through that call. The assigned seat can
// confirm its actual contact AND its later return, never damage or a cell.
internal enum KeeperNote { Caught,Returned,Lost }
internal sealed class KeeperHookReturn(long actor,CombatSeat seat,int boss,int victim,long open,long flight,
    long lease,bool authority,long started)
{
    internal int Victim=>victim;
    internal int Boss=>boss;
    internal bool Authority=>authority;
    private bool caught,returned,closed;
    internal bool Pending=>caught && !returned && !closed;
    internal bool Ready=>returned && !closed;
#if TOGETHER_QA
    internal bool WaitObserved;
#endif
    internal bool WaitForSnap(bool back,bool canRetract,bool empty,long now) =>
        authority && Pending && back && !canRetract && empty && now>=started && now-started<2400;

    internal bool Current(long run,CombatSeat? group,int local,long generation,bool drives,long now) =>
        !closed && now>=started && now-started<2400 && authority==drives && actor>0 && run==actor &&
        lease>0 && generation==lease && KeeperHookCue.Later(open,open,flight) && boss>0 &&
        group==seat && seat.Epoch>0 && seat.World.IsValid && seat.World.Map=="TopClockTower" &&
        seat.Contains(victim) && seat.Contains(seat.Owner) && victim!=seat.Owner &&
        local==(authority ? seat.Owner : victim);

    internal string Packet(KeeperNote note) => FormattableString.Invariant(
        $"keeperContact|{actor}|{seat.Epoch}|{boss}|{victim}|{open}|{flight}|{(int)note}");

    private bool Advance(KeeperNote note,long now)
    {
        if(closed || returned || now<started || now-started>=2400)return false;
        switch(note)
        {
            case KeeperNote.Caught when !caught: caught=true;return true;
            case KeeperNote.Returned when caught: returned=true;return true;
            case KeeperNote.Lost: closed=true;return true;
            default:return false;
        }
    }

    internal bool Local(KeeperNote note,long now) => !authority && Advance(note,now);

    internal bool Receive(int sender,string[] fields,long now,out KeeperNote note)
    {
        note=default;
        if(!authority || sender!=victim || fields.Length!=8)return false;
        note=fields[7] switch {"0"=>KeeperNote.Caught,"1"=>KeeperNote.Returned,"2"=>KeeperNote.Lost,
            _=>(KeeperNote)(-1)};
        return (int)note>=0 && string.Join('|',fields)==Packet(note) && Advance(note,now);
    }

    internal void Close()=>closed=true;

    // The target may move up to a few cells between position reports.
    // Sample only the actor from this seat and the owner's actual ray.
    internal static bool InFlightPath(double sx,double sy,double angle,double length,double x,double y)
    {
        if(!double.IsFinite(sx) || !double.IsFinite(sy) || !double.IsFinite(angle) ||
           !double.IsFinite(x) || !double.IsFinite(y) || length is <=0 or >30*24 || !double.IsFinite(length))
            return false;
        double c=Math.Cos(angle),s=Math.Sin(angle),dx=x-sx,dy=y-sy;
        double along=c*dx+s*dy;
        return along>=-36 && along<=length+72 && Math.Abs(dx*s-dy*c)<=60;
    }
}
