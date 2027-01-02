using System.Globalization;
namespace DeadCellsMultiplayerMod;

// Pulse has no command data. Host liveness belongs to the transport sender of
// every admitted message, never to the ID printed in the diagnostic payload.
internal static class PresenceWire
{
    public static string Pulse(string area,int peer)=>FormattableString.Invariant($"pulse|{area}|{peer}");
    public static bool Contact(int sender,long now,Dictionary<int,long> seen,HashSet<int> silent)
    {
        if(sender is <1 or >PartyLimits.MaxPlayers)return false;
        seen[sender]=now;
        return silent.Remove(sender);
    }
    public static bool Suspend(int sender,long now,long seen,HashSet<int> silent)=>
        now-seen>=6000 && silent.Add(sender);

    public static string Perk(string area,bool busy)=>$"perk|{area}|{(busy?1:0)}";
    public static bool ReceivePerk(string[] p,bool host,int sender,string area,long now,Dictionary<int,long> busy)
    {
        if(!host || sender is <2 or >PartyLimits.MaxPlayers || p.Length!=3 || p[0]!="perk" || p[1]!=area ||
           p[2] is not ("0" or "1"))return false;
        if(p[2]=="1")busy[sender]=now+2000;
        else busy.Remove(sender);
        return true;
    }

    public static string Scroll(long run,long seat,bool busy)=>
        FormattableString.Invariant($"scrollBusy|{run}|{seat}|{(busy?1:0)}");
    public static bool ReadScroll(string[] p,int sender,long room,long group,out bool busy)
    {
        busy=false;
        if(sender is <2 or >PartyLimits.MaxPlayers || room<=0 || group<=0 || p.Length!=4 || p[0]!="scrollBusy" ||
           !long.TryParse(p[1],out long run) || run!=room || !long.TryParse(p[2],out long seat) ||
           seat!=group || p[3] is not ("0" or "1"))return false;
        busy=p[3]=="1";
        return true;
    }

    // Checkpoint a guest's own elapsed time. It may only return inside that
    // player's authenticated actorLoad, never as a room-wide clock correction.
    public static string Clock(long attempt,double seconds,string? skills=null) =>
        FormattableString.Invariant($"gtime|{attempt}|{seconds:F3}")+(skills==null?"":"|"+skills);

    public static bool ValidTime(double seconds)=>seconds is >=0 and <=315360000;
    public static bool Time(string[] p,bool host,int sender,long attempt,out double seconds)
    {
        seconds=0;
        if(!host || sender is <2 or >PartyLimits.MaxPlayers || attempt<=0 || p is not (["gtime",_,_] or ["gtime",_,_,_]) ||
           p.Length==4 && !ActiveCooldown.Read(p[3],out _) ||
           !long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var epoch) || epoch!=attempt ||
           !double.TryParse(p[2],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out double reading) ||
           !ValidTime(reading))return false;
        seconds=reading;
        return true;
    }
}
