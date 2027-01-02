using System.Globalization;

namespace DeadCellsMultiplayerMod;

// A single hint can describe multiple simultaneous boss combatants.
// The bits are network player ids, matching the current combat group.
internal readonly record struct BossFocus(int Mask)
{
    internal bool Includes(int id) => id is >=1 and <=PartyLimits.MaxPlayers && (Mask & (1 << id)) != 0;
    internal string Encode(string scope) => FormattableString.Invariant($"bossFocus|{scope}|{Mask}");

    internal static BossFocus? Receive(string[] p, string scope, int sender, bool drives, int members)
    {
        if (drives || sender != 1 || p.Length != 3 || p[0] != "bossFocus" ||
            !CoopWorldScope.Matches(scope, p[1]) ||
            !int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out int bits) ||
            (bits & ~PartyLimits.MemberMask) != 0 || (bits & ~members) != 0) return null;
        return new BossFocus(bits);
    }
}
