namespace DeadCellsMultiplayerMod;

internal static class CoopWorldScope
{
    internal static string Encode(string? area,int runSeed,int mapSeed,int branch,ulong layout=0)
    {
        if (string.IsNullOrEmpty(area) || area.Length>42 ||
            area.IndexOfAny(['|','@','\r','\n'])>=0) return "";
        return layout==0?FormattableString.Invariant($"{area}@{runSeed}:{mapSeed}:{branch}"):
            FormattableString.Invariant($"{area}@{runSeed}:{mapSeed}:{branch}:{layout:x16}");
    }

    internal static bool Matches(string? current,string? incoming) =>
        !string.IsNullOrEmpty(current) && string.Equals(current,incoming,StringComparison.Ordinal);
}
