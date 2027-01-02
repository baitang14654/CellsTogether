namespace DeadCellsMultiplayerMod;

// No movie is launched or paused by the voting channel. A ballot exists
// only while every member of the *same grid* reports the same native cue.
internal sealed class StoryBallot
{
    internal readonly record struct Tally(long Round,int Yes,int Total)
    {
        internal bool Agreed=>Total is >=2 and <=PartyLimits.MaxPlayers && Yes==Total && Round>0;
    }
    private sealed record View(long Seat,long Lease,string Name,long Instance,long Revision,
        long Last,long Accepted,bool Ended=false);
    private readonly View?[] views=new View?[PartyLimits.Slots];
    private long serial;
    internal const int Lifetime=1900;
    internal void Reset()=>Array.Clear(views);

    // Native action callbacks only. No transport, player death or entry
    // whose physics must finish before an arena barrier closes.
    internal static bool Supported(string name)=>name is "MeetScribe" or "MeetBlacksmith" or
        "MeetSmallBS" or "BloodFountainTrigger" or "TentacleDLC3Cine" or "BeholderDeath" or
        "EnterGiantRoom" or "EnterModifiedGiantRoom" or "GiantDeath" or "EnterRoomQueenBoss";

    internal void Observe(CombatSeat group,int player,long lease,string name,long instance,long vote,long now)
    {
        if(!group.Contains(player) || group.Count<2 || lease<=0 || group.Epoch<=0 ||
           instance<1 || !Supported(name))return;
        var old=views[player];
        if(old?.Lease==lease && (old.Seat>group.Epoch ||
           old.Seat==group.Epoch && (old.Instance>instance || old.Instance==instance && (old.Ended || old.Name!=name))))return;
        if(old==null || old.Seat!=group.Epoch || old.Lease!=lease || old.Instance!=instance ||
           now-old.Last>Lifetime)
        {
            views[player]=new(group.Epoch,lease,name,instance,++serial,now,0);
            return;
        }
        var updated=old with {Last=now};
        if(vote>0 && Count(group,now).Round==vote)updated=updated with {Accepted=vote};
        views[player]=updated;
    }

    internal long Instance(int player)=>player is >=1 and <=PartyLimits.MaxPlayers && views[player] is {Ended:false} v ? v.Instance : 0;
    internal void Disconnect(int player,long currentLease)
    {
        if(player is >=1 and <=PartyLimits.MaxPlayers && views[player]?.Lease!=currentLease)views[player]=null;
    }

    internal Tally Count(CombatSeat group,long now)
    {
        if(group.Count<2)return default;
        string? cue=null;
        long round=0;
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
        {
            if(!group.Contains(id))continue;
            if(views[id] is not {Ended:false} v || v.Seat!=group.Epoch || now-v.Last>Lifetime ||
               cue!=null && cue!=v.Name)return default;
            cue=v.Name;
            round=Math.Max(round,v.Revision);
        }
        int votes=0;
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            if(group.Contains(id) && views[id]?.Accepted==round)votes++;
        return new(round,votes,group.Count);
    }

    // A close can be the first delivered report for this viewer. Retain
    // the high-water mark even if an earlier view is all that we have.
    // The sender/lease pair is checked against the live seat by SceneWire.
    internal void End(CombatSeat group,int player,long lease,long instance)
    {
        if(!group.Contains(player) || group.Epoch<=0 || lease<=0 || instance<=0)return;
        var old=views[player];
        if(old?.Lease==lease && (old.Seat>group.Epoch ||
           old.Seat==group.Epoch && old.Instance>instance))return;
        views[player]=new(group.Epoch,lease,"",instance,0,0,0,Ended:true);
    }

    internal void Leave(int player,long lease,long instance)
    {
        if(player is >=1 and <=PartyLimits.MaxPlayers && views[player] is {} entry && entry.Lease==lease &&
           entry.Instance==instance)views[player]=entry with {Ended=true, Accepted=0};
    }
}
