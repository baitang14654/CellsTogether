namespace DeadCellsMultiplayerMod;

// Voluntary rally before any arena exists. Coordinates identify a native trigger.
// Neither a destination nor an instruction to move is sent over the wire.
internal readonly record struct ArenaInvite(long Run, long Seat, int From, int X, int Y)
{
    internal const int LifetimeMs = 15000;
    internal static string? Entrance(string map) => ArenaGate.Entrance(map);

    internal bool Matches(CombatSeat group, long run) =>
        Run > 0 && Run == run && Seat > 0 && Seat == group.Epoch &&
        group is { Arena:0, Count:>=2, World.Branch:0 } &&
        group.World.IsValid && Entrance(group.World.Map) != null &&
        group.Contains(group.Owner) && (group.Delegated!=group.Contains(1)) && group.Contains(From) &&
        JoinReturnPoint.ValidCell(X, Y);

    internal bool Near(int x, int y) =>
        Math.Abs((long)X - x) <= 12 && Math.Abs((long)Y - y) <= 9;

    internal string Encode() => FormattableString.Invariant($"arena|{Run}|{Seat}|{From}|{X}|{Y}");

    internal static ArenaInvite? Read(string[] p, CombatSeat group, long run, int sender, int local)
    {
        if (p.Length != 6 || p[0] != "arena" || !long.TryParse(p[1], out var ownerRun) ||
            !long.TryParse(p[2], out var seat) || !int.TryParse(p[3], out int from) ||
            !int.TryParse(p[4], out int x) || !int.TryParse(p[5], out int y)) return null;
        var call = new ArenaInvite(ownerRun, seat, from, x, y);
        if (!call.Matches(group, run) || from == local ||
            (local == 1 ? sender != from : sender != 1 || !group.Contains(local))) return null;
        return call;
    }
}
