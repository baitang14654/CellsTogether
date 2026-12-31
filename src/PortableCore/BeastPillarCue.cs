namespace DeadCellsMultiplayerMod;

internal sealed class BeastPillarCue(int open)
{
    internal const string Pulse="@beast:pillar";
    internal const int Limit=32767;
    private long last=open;
    private int used,prior,ends;
    private double waitedAt;
    private long pulseAt;
    private int sought=-1;
    private bool detached;
    internal bool Waiting {get;private set;}

    // #29396 advances Load, #8912 advances each Loop. The Spine
    // callback and committed column can arrive in either order. Allow
    // only one animation end per accepted pulse. A lost connection
    // must not hold a native animation indefinitely.
    internal bool HoldEnd(bool load,double frame)
    {
        if(detached || ends>=7 || load!=(ends==0))return false;
        if(Waiting)return true;
        if(used>ends){ends++;return false;}
        Waiting=true;
        waitedAt=frame;
        return true;
    }

    internal bool ReleaseEnd(double frame,out bool load)
    {
        load=ends==0;
        if(!Waiting)return false;
        if(used<=ends)
        {
            if(frame-waitedAt<120)return false;
            detached=true;
        }
        Waiting=false;
        return true;
    }

    internal static int Pack(int parent,int index,int number,int floor) =>
        parent is >0 and <=Limit && index is >=1 and <=7 && number is >=1 and <=2047 && floor is >=-1 and <=2
            ? (parent<<16)|(index<<13)|(number<<2)|(floor+1) : 0;

    // #8916 copies hero.cy, including the short fall below the last row
    // before v35 repopulates the player. FirePillar (#18656) is an
    // always-updated, non-colliding effect, not a lookup into map.tiles.
    internal static bool ValidCell(double x,double y,int width,int height) =>
        width>0 && height>0 && double.IsFinite(x) && double.IsFinite(y) &&
        x>=0 && x<width*24.0 && y>=0 && y<(height+35.0)*24 && x%24==0 && y%24==0;

    // Hit stop or a local fall can put Spine several seconds behind the
    // confirmed columns. Seek only a matching, non-looping track, at most
    // once per confirmed end. Leave completion and the next track to Spine.
    internal bool Late(long now)=>!Waiting && !detached && ends<used && sought!=ends &&
        pulseAt>0 && now-pulseAt>=350;
    internal bool CatchUp(long now,string? name,bool loops,double time,double length,out double next)
    {
        next=time;
        if(!Late(now) || loops || name!=(ends==0?"atkKindleFireLoad":"atkKindleFireLoop") ||
           !double.IsFinite(length+time) || length is <.1 or >5 || time<0 || time>=length-.05)return false;
        next=length-.05;
        sought=ends;
        return true;
    }

    internal bool Take(int word,long seq,bool enhanced,out int number,long now=0)
    {
        number=(word>>2)&2047;
        int index=(word>>13)&7;
        int slot=(word&3)-1;
        // After a verified first column both counters are anchored. A lost
        // intermediate effect must not invalidate the rest of the cast. Never
        // infer a missing column's position, never accept a late duplicate.
        int distance=index-used;
        if(seq<=last || word<=0 || distance<=0 || seq-last<distance ||
           (used==0?index!=1:number!=prior+distance) || word!=Pack(open,index,number,slot) ||
           enhanced && number%3==0 && slot!=-1)return false;
        if(used<=ends)pulseAt=now;
        used=index;
        last=seq;
        prior=number;
        return true;
    }
}
