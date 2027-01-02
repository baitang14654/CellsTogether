using System.Numerics;

namespace DeadCellsMultiplayerMod;

// A map membership is evidence that someone *can* join. Only a local native
// entrance followed by a live, controllable hero grants a fighting place.
// All times here are on the host's monotonic clock. No client clock crosses CT1.
internal sealed class ArenaRoster
{
    internal const int DownMs=3000, SilenceMs=5000, ProtectionMs=2000;
    private sealed class Member(long lease,long now)
    {
        internal readonly long Lease=lease;
        internal long Seen=now, DownAt=-1, PaidThrough, ShieldUntil;
        internal bool Ready,EverReady,Menu,Attacked;
    }

    private readonly Member?[] members=new Member?[PartyLimits.Slots];
    private int first;
    private bool started;
    internal int Driver {get;private set;}
    internal bool Complete {get;private set;}
    internal int Entered {get;private set;}
    internal int Active {get;private set;}
    internal int Paying {get;private set;}
    internal int Protected {get;private set;}
    internal int Down {get;private set;}
    internal int Count => BitOperations.PopCount((uint)Paying);
    internal bool Held => started && !Complete && Active==0;
    internal bool Has(int id,long lease)=>id is >=1 and <=PartyLimits.MaxPlayers && lease>0 && members[id]?.Lease==lease;
    internal bool CanAct(int id)=>id is >=1 and <=PartyLimits.MaxPlayers && (Active&(1<<id))!=0;
    internal bool Enter(int id,long lease,long now)
    {
        if(Complete || id is <1 or >PartyLimits.MaxPlayers || lease<=0)return false;
        if(!Has(id,lease))
        {
            members[id]=new(lease,now);
            if(first==0)first=id;
        }
        return true;
    }

    internal bool Ready(int id,long lease,long now)
    {
        if(Complete || !Has(id,lease) || members[id] is not { DownAt:<0 } m || now<m.Seen)return false;
        if(!m.Ready)
        {
            // Joining after another player, not a fresh spawn on each repeated packet.
            if(!m.EverReady && !m.Attacked && (started || first!=id))m.ShieldUntil=now+ProtectionMs;
            m.PaidThrough=0;
            m.EverReady=m.Ready=started=true;
        }
        m.Seen=now;
        return true;
    }

    internal bool Observe(int id,long lease,long at,bool down,bool menu)
    {
        if(Complete || !Has(id,lease) || members[id] is not {} m || at<m.Seen)return false;
        m.Seen=at;
        m.Menu=menu;
        if(down)
        {
            if(m.DownAt<0)
            {
                m.DownAt=at;
                if(m.Ready)m.PaidThrough=at+DownMs;
            }
            m.Ready=false;
            m.ShieldUntil=0;
        }
        else if(m.DownAt>=0)m.DownAt=-1; // An Up alone cannot complete placement.
        return true;
    }
    internal void Attack(int id,long lease)
    {
        if(Has(id,lease) && members[id] is {} m){m.ShieldUntil=0;m.Attacked=true;}
    }
    internal void Leave(int id,long lease)
    {
        if(!Has(id,lease))return;
        members[id]=null;
        if(first==id && !started)first=0;
    }

    internal void Tick(long now)
    {
        int entered=0,active=0,paying=0,guards=0,downed=0,menus=0;
        for(int i=1;i<=PartyLimits.MaxPlayers;i++)
        {
            if(members[i] is not {} m)continue;
            if(now-m.Seen>SilenceMs){Leave(i,m.Lease);continue;}
            int bit=1<<i;
            entered|=bit;
            if(m.Menu)menus|=bit;
            if(m.DownAt>=0)downed|=bit;
            if(m.Ready)
            {
                active|=bit;
                if(now<m.ShieldUntil)guards|=bit;
            }
            if(m.Ready || now<m.PaidThrough)paying|=bit;
        }
        if(Complete)active=paying=guards=0;
        // Keep the last physical bar frozen while all are down. A newly
        // arrived rescuer resumes at one, even during someone else's grace.
        if(started && active==0)
        {
            paying=0;
            foreach(var m in members)if(m!=null)m.PaidThrough=0;
        }
        (Entered,Active,Paying,Protected,Down)=(entered,active,paying,guards,downed);
        if(Complete)return;
        // A seated driver keeps the encounter on a host arrival. If it cannot
        // progress, prefer an active player before an entrant in the intro.
        int eligible=active & ~menus;
        if(eligible==0)eligible=active;
        if(eligible==0)eligible=entered & ~downed;
        if(eligible==0)eligible=entered;
        if(Driver>0 && (eligible&(1<<Driver))!=0)return;
        Driver=first>0 && (eligible&(1<<first))!=0 ? first :
            eligible==0 ? 0 : BitOperations.TrailingZeroCount((uint)eligible);
    }
    internal void Finish()
    {
        Complete=true;
        Active=Paying=Protected=0;
    }
}
