using System.Globalization;

namespace DeadCellsMultiplayerMod;

// The payment response belongs to one pending investment. The panel
// receipt is a separate notification and carries no authority to debit.
internal static class CollectorWire
{
    internal static string Invest(string scope,long serial,string project)=>
        FormattableString.Invariant($"collectorInvest|{scope}|{serial}|{project}");
    internal static bool Request(string[] p,bool host,int sender,out long serial)
    {
        serial=0;
        return host && sender is >=2 and <=PartyLimits.MaxPlayers && p.Length==4 && p[0]=="collectorInvest" &&
            p[1].Length>0 && long.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out serial) &&
            serial>0; // CellReceipts rejects unknown syntax with a negative response.
    }

    internal static string Result(string scope,int peer,long serial,bool accepted,string? completed=null)=>
        FormattableString.Invariant($"collectorResult|{scope}|{peer}|{serial}|{(accepted?1:0)}") +
            (accepted && completed!=null ? "|"+completed : "");
    internal static bool Settle(string[] p,bool host,int sender,int local,
        ref (string Scope,long Id,string Project)? pending)=>
        !host && sender==1 && local is >=2 and <=PartyLimits.MaxPlayers && p.Length>=5 && p[0]=="collectorResult" &&
        (p.Length==5 || p.Length==6 && p[4]=="1" && pending is {} item && item.Project==p[5] &&
            !p[5].StartsWith("forge_",StringComparison.Ordinal)) &&
        int.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out var peer) && peer==local &&
        long.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out var id) && id>0 &&
        InvestmentResult.Settle(ref pending,p[1],id,p[4]);

    internal static string Receipt(string scope,int peer,int serial,string project,int invested,bool unlocked,int spent)=>
        FormattableString.Invariant(
            $"collectorReceipt|{scope}|{peer}|{serial}|{project}|{invested}|{(unlocked?1:0)}|{System.Math.Clamp(spent,0,10000)}");
    internal static string Presence(string scope,int peer,bool open)=>
        FormattableString.Invariant($"collectorPresence|{scope}|{peer}|{(open?1:0)}");

    // A member controls their own panel only. The host relays panel state
    // and is the sole writer of investment totals.
    internal static bool PanelPeer(string[] p,bool host,int sender,string scope,out int peer)
    {
        peer=0;
        if(p.Length<4 || !CoopWorldScope.Matches(scope,p[1]) ||
           !int.TryParse(p[2],out var id) || id is <1 or >PartyLimits.MaxPlayers ||
           (host ? sender!=id || sender==1 || p[0]!="collectorPresence" : sender!=1))return false;
        if(p[0]=="collectorPresence" ? p.Length!=4 || p[3] is not ("0" or "1") : p[0]!="collectorReceipt")
            return false;
        peer=id;
        return true;
    }

    internal static bool Record(string[] words,int peer,IReadOnlyDictionary<string,int> catalog,
        Dictionary<int,int> seen,out int total,out int spent)
    {
        total=spent=0;
        if(words.Length!=8 || words[0]!="collectorReceipt" || peer is <1 or >PartyLimits.MaxPlayers ||
           !int.TryParse(words[2],out var player) || player!=peer ||
           !int.TryParse(words[3],NumberStyles.None,CultureInfo.InvariantCulture,out int seq) ||
           seq<=seen.GetValueOrDefault(peer) || words[4].Length is <1 or >100 ||
           !words[4].All(c=>char.IsAsciiLetterOrDigit(c) || c=='_') || !catalog.ContainsKey(words[4]) ||
           !int.TryParse(words[5],out int amount) || amount is <-2 or >10000000 ||
           words[6] is not ("0" or "1") || !int.TryParse(words[7],out int paid) || paid is <0 or >10000)
            return false;
        seen[peer]=seq;
        total=amount;spent=paid;
        return true;
    }

    internal static string Plan(string scope,string id,int x,int y)=>
        FormattableString.Invariant($"roomBlueprint|{scope}|{id}|{x}|{y}");
    internal static bool ReadPlan(string[] p,bool host,int sender,IReadOnlyDictionary<string,int> catalog,
        out int x,out int y)
    {
        x=y=0;
        return host && sender is >=2 and <=PartyLimits.MaxPlayers && p.Length==5 && p[0]=="roomBlueprint" &&
            p[1].Length>0 && catalog.ContainsKey(p[2]) &&
            int.TryParse(p[3],out x) && int.TryParse(p[4],out y);
    }
    internal static bool Near(string expected,string scope,int px,int py,int x,int y)=>
        CoopWorldScope.Matches(expected,scope) &&
        System.Math.Abs((long)px-x)<=9 && System.Math.Abs((long)py-y)<=6;
}

internal sealed class CollectorVisitors
{
    private readonly Dictionary<int,(long Lease,long Until,string Scope)> active=[];
    internal void Clear()=>active.Clear();
    internal bool Open(int peer,long lease,long now)=>
        lease>0 && active.TryGetValue(peer,out var row) && row.Lease==lease && now<row.Until;
    internal bool Open(int peer,long lease,long now,string scope)=>
        Open(peer,lease,now) && CoopWorldScope.Matches(scope,active[peer].Scope);
    internal bool Observe(int peer,long lease,bool open,long now,string scope="")
    {
        if(peer is <1 or >PartyLimits.MaxPlayers || lease<=0 || active.TryGetValue(peer,out var row) && row.Lease>lease)return false;
        if(open)active[peer]=(lease,now+3000,scope);
        else if(!active.TryGetValue(peer,out var prior) || prior.Lease<lease || prior.Scope==scope)active.Remove(peer);
        else return false;
        return true;
    }
}
