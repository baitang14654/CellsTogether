namespace DeadCellsMultiplayerMod.Mobs.Bosses;

public static class BossSyncConstants
{
    public const bool DisableBossSyncTemporarily = false;
    // Both bosses and ordinary enemies gain twice their base HP per extra player.
    public static double PartyHpMultiplier(int players) => 1 + 2 * (Math.Clamp(players, 1, 4) - 1);
}
