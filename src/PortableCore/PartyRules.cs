namespace DeadCellsMultiplayerMod;

[Flags]
internal enum PlayerActivity { Menu = 1, Downed = 2, FreeRoutes = 4 }

internal static class PartyRules
{
    internal static bool TryActivity(string value, int sender, out PlayerActivity activity)
    {
        activity = default;
        if (sender is < 1 or > PartyLimits.MaxPlayers || value.Length != 1 || value[0] < '0' ||
            value[0] > (sender == 1 ? '7' : '3')) return false;
        activity = (PlayerActivity)(value[0] - '0');
        return true;
    }
}
