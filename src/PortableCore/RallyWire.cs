namespace DeadCellsMultiplayerMod;

internal static class RallyWire
{
    public static string Request(QuickSignal signal,string? route)=>
        $"rallyAsk|{(int)signal}"+(route==null?"":"|"+route);
    public static string Announce(int player,string map,int branch,QuickSignal signal,string? route)=>
        FormattableString.Invariant($"rally|{player}|{map}|{branch}|{(int)signal}")+(route==null?"":"|"+route);

    // Do not inherit a former occupant's throttling window on seat reuse.
    public static bool ReadRequest(string[] p,int sender,long lease,long now,(long Lease,long Until)[] windows,
        out QuickSignal signal)
    {
        signal=default;
        return sender is >=2 and <=PartyLimits.MaxPlayers && lease>0 && p.Length is 2 or 3 && p[0]=="rallyAsk" &&
            SignalNames.Read(p[1],out signal) &&
            (lease!=windows[sender].Lease || now>=windows[sender].Until);
    }

    public static bool ReadAnnouncement(string[] p,int sender,out QuickSignal signal,out int id,out int branch)
    {
        signal=default;id=branch=0;
        return sender==1 && p.Length is 5 or 6 && p[0]=="rally" && SignalNames.Read(p[4],out signal) &&
            int.TryParse(p[1],out id) && id is >=1 and <=PartyLimits.MaxPlayers &&
            NativeWorldRecipe.Name(p[2],64) && int.TryParse(p[3],out branch) && branch>=0;
    }

    public static string? Route(string[] p,QuickSignal signal,Func<string,bool> known)=>
        p.Length==6 && signal==QuickSignal.Gather && known(p[5])?p[5]:null;
}

internal enum QuickSignal { Gather=1, Danger, Rescue, Wait, Equipment, Scroll }

internal static class SignalNames
{
    // Display-only pings from a verified fallen teammate never change the
    // travel bit. Missing, expired or wrong-attempt status is not a pass.
    internal static bool MayRelay(bool ready,TeamStatus? recent,int peer,int run) =>
        ready || peer is >=2 and <=PartyLimits.MaxPlayers && run>0 &&
        recent is {Down:>0} card && card.Player==peer && card.Run==run && card.Activity.HasFlag(PlayerActivity.Downed);

    internal static bool NeedsRescue(this QuickSignal signal,bool down) =>
        signal==QuickSignal.Rescue && down;

    internal static string WheelLabel(this QuickSignal signal,bool down,bool hasRoute) =>
        signal.NeedsRescue(down)?"请求救援":
        signal==QuickSignal.Gather && !down && hasRoute?"建议路线":signal.Label();

    internal static bool Read(string s,out QuickSignal value)
    {
        value=default;
        if(s.Length!=1 || s[0] is <'1' or >'6')return false;
        value=(QuickSignal)(s[0]-'0');
        return true;
    }

    internal static string Label(this QuickSignal signal) => signal switch
    {
        QuickSignal.Danger => "危险",
        QuickSignal.Rescue => "救援",
        QuickSignal.Wait => "等我",
        QuickSignal.Equipment => "装备",
        QuickSignal.Scroll => "卷轴",
        _ => "集合"
    };
}
