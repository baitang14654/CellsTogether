namespace DeadCellsMultiplayerMod;

// Mob.onTouch and Mob.contactAttack can both fire on each physics step.
// The native damage cooldown still runs on every local collision. Limit
// only redundant network hints, independently for each touched hero.
internal sealed class ContactNotice
{
    private int focused;
    private readonly long[] next = new long[PartyLimits.MaxPlayers];

    internal void TrackFocus(int current)
    {
        if (focused != current) focused = 0;
    }

    internal bool ShouldSend(int player, long now)
    {
        if (player is < 1 or > PartyLimits.MaxPlayers || focused == player || now < next[player - 1])
            return false;
        focused = player;
        next[player - 1] = now + 320;
        return true;
    }
}
