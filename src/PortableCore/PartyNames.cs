namespace DeadCellsMultiplayerMod;

// An on-screen hint only. A peer's room number can change after reconnecting.
// Never send the decorated name over the wire or use it as a save identity.
internal sealed class PartyNames
{
    private readonly (string? Name,string Label)[] cached=new (string?,string)[5];

    internal string Label(int peer,string fallback,string? first,string? second,string? third,string? fourth,
        bool showSeat=false)
    {
        if(peer is <1 or >4)return fallback;
        string? name=peer switch {1=>first,2=>second,3=>third,_=>fourth};
        // Combat, rescue and map cues identify party members by P1–P4.
        // The roster is the key to those short labels, even with distinct nicknames.
        if(string.IsNullOrWhiteSpace(name))
        {
            if(!showSeat)return fallback;
            name=fallback;
        }
        name=name.Trim();
        if(showSeat)
        {
            // A fallback world label can include speech above the name.
            int start=name.LastIndexOf('\n')+1;
            if(start>0)name=name[start..].Trim();
        }
        static bool Same(string value,string? other)=>
            other!=null && value.AsSpan().Equals(other.AsSpan().Trim(),StringComparison.OrdinalIgnoreCase);
        if(!showSeat && !(peer!=1 && Same(name,first) || peer!=2 && Same(name,second) ||
             peer!=3 && Same(name,third) || peer!=4 && Same(name,fourth)))return name;
        ref var entry=ref cached[peer];
        if(entry.Name!=name)entry=(name,name.Length==0?$"P{peer}":$"P{peer} {name}");
        return entry.Label;
    }
}
