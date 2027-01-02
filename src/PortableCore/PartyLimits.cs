namespace DeadCellsMultiplayerMod;

// Wire ids are 1-based. The host is 1. Index zero stays unused on per-id
// arrays. A guest's remote list includes the host and excludes that guest.
internal static class PartyLimits
{
    internal const int MaxPlayers = 8;
    internal const int MaxGuests = MaxPlayers - 1;
    internal const int Slots = MaxPlayers + 1;
    internal const int MemberMask = (1 << Slots) - 2;
    internal const int GuestMask = MemberMask & ~(1 << 1);

    internal static bool GuestDigit(string value) =>
        value.Length == 1 && value[0] - '0' is >= 2 and <= MaxPlayers;
}
