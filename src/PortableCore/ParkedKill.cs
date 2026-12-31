namespace DeadCellsMultiplayerMod;

// v35 #1061 reads the current Game.hero even for an enemy killed on a
// suspended level. Suppress only direct personal triggers on that host.
// Keys, runes, world effects, loot lists and ordinary local kills pass through.
internal static class ParkedKill
{
    internal static bool SkipPerk(bool parked,string? key)=>parked && key is
        "P_DeathShield" or "P_HealOnKill" or "P_InvisibilityOnKill" or "P_CDR_Kill"
        or "P_CDR_Distance" or "ASP_Grenadier" or "P_DeathBomb";
    internal static bool SkipAffix(bool parked,string? key)=>parked && key is
        "RunSpeedOnKill" or "GlobalShieldOnKill";
}
