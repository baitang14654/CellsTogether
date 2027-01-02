using System.Globalization;

namespace DeadCellsMultiplayerMod;

// One sequence space per sender and connection. A quiet link expires the
// observation for gameplay, never the sequence floor. RefreshTravelLeases
// removes the previous occupant's frame before accepting a new occupant.
internal sealed record WorldPeerFrame(long Seq, NativeWorldWitness World, bool Ready, long At,
    (int X, int Y)? Cell, PlayerActivity Activity)
{
    internal static string Encode(long seq, NativeWorldWitness w, bool ready, PlayerActivity activity) =>
        FormattableString.Invariant($"wseed|{seq}|{w.Run}|{w.Map}|{w.Seed}|{w.Branch}|{w.Generation}|{w.Layout:x16}|{(ready?1:0)}|{(int)activity}");

    internal static WorldPeerFrame? Read(string[] p, bool host, int sender, long now, WorldPeerFrame? prior)
    {
        if ((host ? sender is < 2 or > PartyLimits.MaxPlayers : sender != 1) ||
            p.Length != 10 && (host || p.Length != 12) || p[0] != "wseed" ||
            !PartyRules.TryActivity(p[9], sender, out var activity) ||
            !long.TryParse(p[1], out var seq) || seq <= (prior?.Seq ?? 0) ||
            !int.TryParse(p[2], out var run) || !int.TryParse(p[4], out var seed) ||
            !int.TryParse(p[5], out var branch) || !int.TryParse(p[6], out var gen) ||
            !ulong.TryParse(p[7], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var layout) ||
            p[8] is not ("0" or "1")) return null;
        var world = new NativeWorldWitness(run, p[3], seed, branch, gen, layout);
        if (!world.IsValid) return null;
        (int, int)? cell = null;
        if (!host && p.Length == 12 && int.TryParse(p[10], out var x) && int.TryParse(p[11], out var y)
            && JoinReturnPoint.ValidCell(x,y)) cell = (x,y);
        return new(seq, world, p[8] == "1", now, cell, activity);
    }
}
