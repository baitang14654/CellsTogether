namespace DeadCellsMultiplayerMod.Mobs.Bosses;

public static class BossSyncConstants
{
    public const bool DisableBossSyncTemporarily = false;
    // Arena bosses and elites retain the original curve.
    public static double PartyHpMultiplier(int players) => RoomHealth.Automatic(LifeClass.Boss,players);
}
