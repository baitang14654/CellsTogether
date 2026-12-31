namespace DeadCellsMultiplayerMod;

// #21827 has friction 1 (#4907), with one exception for near-zero dx
// in #949. An interpolated follower can be many cells ahead or behind on
// that same line. Two neighbouring raindrops can be closer than the
// correct one. Use the original launch and the existing orb samples.
internal sealed class BeastShotResolver
{
    internal readonly record struct Flight(ShotPoint First,ShotPoint Last,int Vx,int Vy,
                                           long Seen,long Matched)
    {
        internal int LastVx=>Last.Dir==0?0:Vx;
    }

    private sealed class Candidate(ShotPoint point,int vx,int vy,long now)
    {
        internal Flight Flight=new(point,point,vx,vy,now,0);
        internal long Refresh=now;
        internal bool Used,Changed;
    }

    private readonly Dictionary<int,Candidate> tracks=[];

    internal void Observe(int id,ShotPoint point,int vx,int vy,long now,bool bound)
    {
        if(id<=0 || point is not {Kind:1,Owner:>0} || now<0)return;
        if(!tracks.TryGetValue(id,out var e))
        {
            tracks[id]=new(point,vx,vy,now){Used=bound,Changed=point.Dir==0 && vx!=0};
            return;
        }
        var f=e.Flight;
        if(now<e.Refresh)return;
        // #949 PC1730-1746: a single step may snap |dx| <= .01 to 0.
        // No change of side, reacceleration or vertical change is legal.
        bool snap=f.Last.Dir!=0 && f.LastVx is >=-10 and <=10 && point.Dir==0 && vx==0;
        if(f.First.Owner!=point.Owner || f.Vy!=vy ||
           !snap && (f.Last.Dir!=point.Dir || f.LastVx!=vx))
            e.Changed=true;
        e.Used|=bound;
        // Keep the two actual samples at the moment of the match for QA.
        e.Flight=e.Used?f:f with {Last=point,Seen=now};
        e.Refresh=now;
    }

    internal bool Tracks(int id)=>tracks.ContainsKey(id);

    private static bool OnRay(ShotPoint point,int vx,double ox,double oy,double dx,double dy)
    {
        double x=point.X-ox,y=point.Y-oy;
        if(x*x+y*y>864*864)return false;
        // A stopped shot travels vertically after its initial step. Its
        // total lateral travel fits in 0.24 px plus wire rounding.
        if(point.Dir==0)return vx==0 && Math.Abs(dx)<=.01 && Math.Abs(x)<=.75 && y>=-1;
        double speed2=dx*dx+dy*dy;
        double dot=x*dx+y*dy,cross=x*dy-y*dx;
        // Coordinates on the wire are rounded to an integer pixel. A
        // sub-pixel offset is expected on both axes. Allow one final
        // physics step at the maximum distance.
        return vx==Math.Round(dx*1024) && point.Dir==Math.Sign(dx) && speed2>0 &&
               (dot>=0 || dot*dot<=speed2) && cross*cross<=speed2;
    }

    internal int Bind(int owner,double ox,double oy,double dx,double dy,long now,Predicate<int> unavailable)
    {
        if(owner<=0 || !double.IsFinite(ox) || !double.IsFinite(oy) ||
           !double.IsFinite(dx) || !double.IsFinite(dy) || Math.Abs(dx)>8 || dy<=0 || dy>8)return 0;
        int vy=(int)Math.Round(dy*1024);
        int winner=0;
        foreach(var (id,e) in tracks)
        {
            var f=e.Flight;
            if(e.Used || e.Changed || f.First.Owner!=owner || f.Vy!=vy ||
               now-f.Seen is <0 or >650 || !OnRay(f.First,f.Vx,ox,oy,dx,dy) ||
               !OnRay(f.Last,f.LastVx,ox,oy,dx,dy) || unavailable(id))continue;
            // No nearest-neighbour fallback on ambiguous parallel rays.
            if(winner!=0)return 0;
            winner=id;
        }
        if(winner!=0)
        {
            var e=tracks[winner];
            e.Used=true;
            e.Flight=e.Flight with {Matched=now};
        }
        return winner;
    }

    internal Flight? Bound(int id)=>tracks.TryGetValue(id,out var e) && e.Used?e.Flight:null;
    internal void Clear()=>tracks.Clear();
    internal void Prune(long now)
    {
        foreach(var (id,e) in tracks)
            if(now-e.Refresh>1500)tracks.Remove(id);
    }
}
