namespace DeadCellsMultiplayerMod;

// A connection slot is reusable. The host keeps only a run-local reminder
// under the same verified actor identity used for gear and clock recovery.
// The reminder is neither a roster slot nor permission to change maps.
internal sealed class ArenaReturns
{
    internal readonly record struct Prior(long Arena,long Lease,bool Down);
    private readonly Dictionary<string,Prior> saved=new(StringComparer.Ordinal);
    internal void Clear()=>saved.Clear();

    internal void Observe(string key,long lease,long arena,bool down)
    {
        if(lease<=0 || arena<=0 || string.IsNullOrEmpty(key))return;
        if(saved.TryGetValue(key,out var prior) && prior.Down && prior.Lease!=lease && !down)return;
        saved[key]=new(arena,lease,down);
    }

    internal void Leave(string key,long lease,long arena)
    {
        if(saved.TryGetValue(key,out var prior) && prior.Lease==lease && prior.Arena==arena && !prior.Down)
            saved.Remove(key);
    }

    // The first healthy beacon after reconnect can belong to the temporary
    // hero used to load a map. An actual Down followed by Up on *that same*
    // connection is required to clear an outstanding knockdown.
    internal void Witness(string key,long lease,bool down)
    {
        if(lease<=0 || !saved.TryGetValue(key,out var prior) || !prior.Down)return;
        if(down)saved[key]=prior with {Lease=lease};
        else if(prior.Lease==lease)saved[key]=prior with {Down=false};
    }

    internal Prior? Rejoin(string key,long lease)=>
        lease>0 && saved.TryGetValue(key,out var prior) && prior.Lease!=lease?prior:null;
    internal bool HasBody(string key,long lease,long arena)=>
        saved.TryGetValue(key,out var prior) && prior.Down && prior.Lease==lease && prior.Arena==arena;
    internal bool Waiting(string key)=>saved.TryGetValue(key,out var prior) && prior.Down;

    internal static string Encode(long run,long arena,bool down)=>
        FormattableString.Invariant($"pitBack|{run}|{arena}|{(down?1:0)}");
    internal static (long Run,long Arena,bool Down)? Read(string[] p,int sender,long expected)
    {
        if(sender!=1 || expected<=0 || p.Length!=4 || p[0]!="pitBack" ||
           !long.TryParse(p[1],out long run) || run!=expected ||
           !long.TryParse(p[2],out long arena) || arena<=0 || p[3] is not ("1" or "0"))return null;
        return (run,arena,p[3]=="1");
    }
}
