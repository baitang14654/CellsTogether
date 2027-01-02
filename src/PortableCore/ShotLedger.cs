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
    // Interleave senders within the existing wire range. Source checks
    // and sequence wrap must use the same stride, including on P8.
    private const int MaxSequence=10_000_000/PartyLimits.MaxPlayers;
    internal static bool BelongsTo(int id,int player) =>
        id is >0 and <=10_000_000 && (id-1)%PartyLimits.MaxPlayers+1==player;

    internal static int NextId(int player,ref int sequence)
    {
        if(player is <1 or >PartyLimits.MaxPlayers)throw new ArgumentOutOfRangeException(nameof(player));
        if(sequence is <0 or >=MaxSequence)sequence=0;
        return PartyLimits.MaxPlayers*(sequence++)+player;
    }

    private sealed class Entry(ShotPoint point,long now)
    {
        public ShotPoint Point=point;
        public readonly long First=now;
        public long Updated=now;
        public bool Finished,Claimed,Paired;
    }
    private readonly Dictionary<int,Entry> entries=[];
    // Travel can give an existing shot a new owner id, but only after the
    // seat clears this ledger. Unknown owners may be filled in as mobs bind.
    internal bool Consistent(int id,ShotPoint point) =>
        !entries.TryGetValue(id,out var row) || row.Point.Kind==0 ||
        row.Point.Kind==point.Kind && (row.Point.Owner==0 || point.Owner==0 || row.Point.Owner==point.Owner);

    public void Observe(int id,ShotPoint point,long now,bool paired=false)
    {
        if (!entries.TryGetValue(id,out var entry)) entries[id]=entry=new(point,now);
        else if (!entry.Finished)
        {
            entry.Point=point.Owner==0 ? point with { Owner=entry.Point.Owner } : point;
            entry.Updated=now;
        }
        // A retained shot may predate the new seat's first local receipt.
        if(paired)entry.Paired=true;
    }
    public void End(int id,long now)
    {
        if(id<=0)return;
        // A terminal packet can arrive before the first visual sample. Remember it
        // even without a launch position so a late sample cannot spawn the shot again.
        if (!entries.TryGetValue(id,out var e)) entries[id]=new(default,now){Finished=true};
        else if(!e.Finished){e.Finished=true;e.Updated=now;}
    }
    internal bool InLaunchWindow(int id,long now) =>
        entries.TryGetValue(id,out var e) && !e.Finished && now-e.First is >=0 and <120;
    public bool Finished(int id) => entries.TryGetValue(id,out var e) && e.Finished;
    // Pairing and the owner's parry decision are independent. A missile
    // consumed by the local Hero can still fly on the owner. Removing its
    // local object must not make a later column inherit that trajectory.
    internal int BindReplica(ShotPoint point,long now,Predicate<int> skip,bool includeEnded)
    {
        int id=Find(point,now,skip,includeEnded,true);
        if(id>0)entries[id].Paired=true;
        return id;
    }

    public int Nearest(ShotPoint point,long now,Predicate<int> skip,bool includeEnded) =>
        Find(point,now,skip,includeEnded,false);

    private int Find(ShotPoint point,long now,Predicate<int> skip,bool includeEnded,bool replica)
    {
        int best=0;
        double score=double.PositiveInfinity;
        foreach (var (id,e) in entries)
        {
            if (replica && e.Paired || skip(id) || now-e.Updated>650 || !includeEnded && e.Finished) continue;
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
    private readonly (long Lease,int Highest,ulong Seen)[] peers=new (long,int,ulong)[PartyLimits.Slots];
    public void Clear()=>Array.Clear(peers);
    public bool Accept(int player,long lease,int token)
    {
        if(player is <2 or >PartyLimits.MaxPlayers || lease<=0 || token<=0)return false;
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
