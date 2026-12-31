namespace DeadCellsMultiplayerMod;

// Permanent room runes follow the chosen host run. Temporary traversal
// capabilities are announced separately for the observed native world.
internal static class RoomRuneWire
{
    internal static string Room(string room,int seed,int mask)=>
        FormattableString.Invariant($"roomRuneStock|{room}|{seed}|{mask}");

    internal static string Floor(string scope,int mask)=>
        FormattableString.Invariant($"runRuneStock|{scope}|{mask}");

    internal static bool ApplyRoom(string[] p,bool host,int sender,string room,int seed,
        ref int known,ref int traversal)
    {
        if(host || sender!=1 || p.Length!=4 || p[0]!="roomRuneStock" || string.IsNullOrEmpty(room) ||
           p[1]!=room || seed<=0 || !int.TryParse(p[2],out var run) || run!=seed ||
           !int.TryParse(p[3],out int stock) || stock is <0 or >TogetherRules.RoomRuneMaskLimit)return false;
        known|=stock;
        traversal|=stock&15;
        return true;
    }

    internal static bool ApplyFloor(string[] p,bool host,int sender,string current,ref int traversal)
    {
        if(host || sender!=1 || p.Length!=3 || p[0]!="runRuneStock" || !CoopWorldScope.Matches(current,p[1]) ||
           !int.TryParse(p[2],out int stock) || stock is <0 or >15)return false;
        traversal|=stock;
        return true;
    }
}
