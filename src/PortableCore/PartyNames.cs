namespace DeadCellsMultiplayerMod;

// An on-screen hint only. A peer's room number can change after reconnecting.
// Never send the decorated name over the wire or use it as a save identity.
internal sealed class PartyNames
{
    private readonly (string? Name,string Label)[] cached=new (string?,string)[PartyLimits.Slots];

    internal string Label(int peer,string fallback,ReadOnlySpan<string?> names,bool showSeat=false)
    {
        if(peer is <1 or >PartyLimits.MaxPlayers)return fallback;
        string? name=peer<=names.Length ? names[peer-1] : null;
        // Combat, rescue and map cues identify party members by P1–P8.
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
        if(!showSeat)
        {
            bool duplicate=false;
            for(int i=0;i<names.Length;i++)
                if(i!=peer-1 && Same(name,names[i])){duplicate=true;break;}
            if(!duplicate)return name;
        }
        ref var entry=ref cached[peer];
        if(entry.Name!=name)entry=(name,name.Length==0?$"P{peer}":$"P{peer} {name}");
        return entry.Label;
    }
}
