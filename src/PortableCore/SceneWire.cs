namespace DeadCellsMultiplayerMod;

// Admission for the native skip poll. Watch instance numbers belong to a
// single viewer. A round binds a complete, matching set of those instances.
internal static class SceneWire
{
    // Only the game thread touches the viewer. A report may have spent
    // part of its 1900 ms lifetime waiting in the CT1 inbox.
    internal static long ReceivedAt(long until,long now)=>until>0?until-StoryBallot.Lifetime:now;

    public static string View(long run,long seat,long instance,string cue,long vote)=>
        FormattableString.Invariant($"watch|{run}|{seat}|{instance}|{cue}|{vote}");
    public static string End(long run,long seat,long instance)=>
        FormattableString.Invariant($"watchEnd|{run}|{seat}|{instance}");
    public static string Score(long run,long seat,long instance,StoryBallot.Tally count)=>
        FormattableString.Invariant($"watchCount|{run}|{seat}|{instance}|{count.Round}|{count.Yes}|{count.Total}");

    private static bool Current(string[] p,long run,CombatSeat group)=>
        run>0 && group.Epoch>0 && p.Length>=3 &&
        long.TryParse(p[1],out long actor) && actor==run &&
        long.TryParse(p[2],out long seat) && seat==group.Epoch;

    public static bool Report(StoryBallot poll,string[] p,long run,CombatSeat group,
        int peer,long lease,long observed,long now)
    {
        if(peer is <2 or >PartyLimits.MaxPlayers || lease<=0 || lease!=observed || !group.Contains(peer) ||
            p.Length is not (4 or 6) || !Current(p,run,group) ||
            !long.TryParse(p[3],out long instance) || instance<=0)return false;
        if(p[0]=="watchEnd" && p.Length==4)
        {
            poll.End(group,peer,lease,instance);
            return true;
        }
        if(p[0]!="watch" || p.Length!=6 || !StoryBallot.Supported(p[4]) ||
           !long.TryParse(p[5],out long vote) || vote<0)return false;
        poll.Observe(group,peer,lease,p[4],instance,vote,now);
        return true;
    }

    public static bool ReadScore(string[] p,long run,CombatSeat group,int sender,
        out long instance,out StoryBallot.Tally count)
    {
        instance=0;count=default;
        if(sender!=1 || p.Length!=7 || p[0]!="watchCount" || !Current(p,run,group) ||
           !long.TryParse(p[3],out instance) || instance<=0 ||
           !long.TryParse(p[4],out long round) || round<=0 ||
           !int.TryParse(p[6],out int total) || total!=group.Count ||
           !int.TryParse(p[5],out int yes) || yes<0 || yes>total)return false;
        count=new(round,yes,total);
        return true;
    }

    public static bool Advances(StoryBallot.Tally prior,StoryBallot.Tally next)=>
        next.Round>0 && next.Total is >=2 and <=PartyLimits.MaxPlayers && next.Yes>=0 && next.Yes<=next.Total &&
        (next.Round>prior.Round || next.Round==prior.Round && next.Yes>=prior.Yes && next.Total==prior.Total);

    public static string Arena(long run,long seat,string action,string cue)=>
        FormattableString.Invariant($"arenaState|{run}|{seat}|{action}|{cue}");

    public static bool Allows(string[] p,bool host,int sender,long run,CombatSeat group,string area,
        Func<string,bool> outro)
    {
        if(p.Length!=5 || p[0]!="arenaState" || !Current(p,run,group) ||
           !group.Contains(group.Owner) || group.Delegated && (group.Contains(1) && !group.HostedArena || group.World.Map!=area) ||
           (host ? sender is <2 or >PartyLimits.MaxPlayers || !group.Contains(sender) : sender!=1))return false;
        bool fromOwner=!host || group.Delegated && sender==group.Owner;
        return p[3] switch
        {
            "shield"=>p[4]=="Throne" && area=="Throne",
            "outro"=>fromOwner && outro(p[4]),
            "defeat"=>fromOwner && group.World.Map==area && DefeatCue.TryRead(p[4],out _),
            "last"=>fromOwner && p[4]=="Collector" && area=="Observatory",
            _=>false
        };
    }
}

// GameCinematic identity, native input and UI stay on the game thread.
// A valid count belongs to this local scene, not just the current map.
internal struct SceneViewer(long actor,long seat,long instance)
{
    internal readonly long Actor=actor,Seat=seat,Instance=instance;
    internal StoryBallot.Tally Count {get;private set;}
    internal long Vote {get;private set;}
    internal long Until {get;private set;}

    internal readonly bool Active(long run,long now)=>
        Actor==run && run>0 && Seat>0 && Instance>0 && Count.Round>0 && now<Until;

    internal bool Receive(long epoch,long serial,StoryBallot.Tally next,long now)
    {
        if(Instance<=0 || serial!=Instance || Seat!=epoch || !SceneWire.Advances(Count,next))return false;
        Count=next;
        Until=now+StoryBallot.Lifetime;
        return true;
    }

    internal bool Agree(long run,long now)
    {
        if(!Active(run,now) || Vote==Count.Round)return false;
        Vote=Count.Round;
        return true;
    }

    internal readonly bool MayFinish(long run,long now)=>
        Active(run,now) && Count.Agreed && Vote==Count.Round;
}
