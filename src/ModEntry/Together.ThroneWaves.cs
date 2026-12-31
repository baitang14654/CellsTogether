using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Reuse precisely the same actor, floor, lease, epoch and owner checks
    // as the active King's Hand stomp stream.
    internal CombatSeat? ActiveThroneSeat(NetNode n,KingsHand boss) =>
        ThroneRoute(n,boss,Environment.TickCount64,out _);
}
