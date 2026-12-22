namespace DeadCellsMultiplayerMod;

internal readonly record struct ShotPoint(int Owner,int Kind,int X,int Y,int Dir)
{
    internal string Wire => $"{Owner}|{Kind}|{X}|{Y}|{Dir}";
    internal static bool Read(string[] fields,out ShotPoint point)
    {
        point=default;
        if (fields.Length < 8 || !int.TryParse(fields[3],out int owner) || owner<0 ||
            !int.TryParse(fields[4],out int kind) || kind is not (1 or 2) ||
            !int.TryParse(fields[5],out int x) || x is < -50000 or > 1000000 ||
            !int.TryParse(fields[6],out int y) || y is < -50000 or > 1000000 ||
            !int.TryParse(fields[7],out int dir) || dir is < -1 or > 1) return false;
        point=new(owner,kind,x,y,dir);
        return true;
    }

    // Local native instances have unrelated entity ids. Never match two different
    // known shooters or opposite arrows, even if their trajectories cross.
    internal double Score(ShotPoint other,int radius)
    {
        if (Kind!=other.Kind || Owner>0 && other.Owner>0 && Owner!=other.Owner ||
            Kind==1 && Dir*other.Dir<0) return double.PositiveInfinity;
        if (Owner==0 || other.Owner==0) radius=Math.Min(radius,72);
        double dx=X-other.X,dy=Y-other.Y,d2=dx*dx+dy*dy;
        return d2>radius*radius ? double.PositiveInfinity : d2;
    }
}

internal sealed class ShotLedger
{
    private sealed class Entry(ShotPoint point,long now)
    {
        public ShotPoint Point=point;
        public long Updated=now;
        public bool Finished,Claimed;
    }
    private readonly Dictionary<int,Entry> entries=[];
    public void Observe(int id,ShotPoint point,long now)
    {
        if (!entries.TryGetValue(id,out var entry)) entries[id]=new(point,now);
        else if (!entry.Finished) { entry.Point=point; entry.Updated=now; }
    }
    public void End(int id,long now)
    {
        if(id<=0)return;
        // A terminal packet can arrive before the first visual sample. Remember it
        // even without a launch position so a late sample cannot spawn the shot again.
        if (!entries.TryGetValue(id,out var e)) entries[id]=new(default,now){Finished=true};
        else if(!e.Finished){e.Finished=true;e.Updated=now;}
    }
    public bool Finished(int id) => entries.TryGetValue(id,out var e) && e.Finished;
    public int Nearest(ShotPoint point,long now,Predicate<int> skip,bool includeEnded)
    {
        int best=0;
        double score=double.PositiveInfinity;
        foreach (var (id,e) in entries)
        {
            if (skip(id) || now-e.Updated>650 || !includeEnded && e.Finished) continue;
            double d=e.Point.Score(point,128);
            if (d<score) { score=d; best=id; }
        }
        return best;
    }
    public int Claim(int id,ShotPoint point,long now)
    {
        // An early parry can precede the first host snapshot. Include recent
        // receipts in the match so a duplicate cannot fall through to the next arrow.
        if (id==0) id=Nearest(point,now,_=>false,true);
        if (!entries.TryGetValue(id,out var e) || e.Claimed || now-e.Updated>650 ||
            double.IsInfinity(e.Point.Score(point,240))) return 0;
        e.Claimed=true;
        End(id,now);
        return id;
    }
    public void Prune(long now)
    {
        foreach (var (id,e) in entries)
            if (now-e.Updated>1500) entries.Remove(id);
    }
    public void Clear() => entries.Clear();
}

// The guest may counter before binding a projectile (id=0). A retransmission
// must never be matched against a second projectile passing the same point.
internal sealed class ParryReceipts
{
    private readonly (long Lease,int Highest,ulong Seen)[] peers=new (long,int,ulong)[5];
    public void Clear()=>Array.Clear(peers);
    public bool Accept(int player,long lease,int token)
    {
        if(player is <2 or >4 || lease<=0 || token<=0)return false;
        ref var state=ref peers[player];
        if(state.Lease!=lease)state=(lease,0,0);
        if(token>state.Highest)
        {
            int shift=token-state.Highest;
            state.Seen=shift>=64?0:state.Seen<<shift;
            state.Highest=token;
        }
        int age=state.Highest-token;
        if(age>=64 || (state.Seen&(1UL<<age))!=0)return false;
        state.Seen|=1UL<<age;
        return true;
    }
}
