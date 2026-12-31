namespace DeadCellsMultiplayerMod;

// The engine also uses a plain GameCinematic for some boss deaths. Never
// infer a personal dialogue solely from the class name on an arena map.
internal static class PersonalScene
{
    internal static bool Supports(string? name,string? map,bool arena)
    {
        if(arena || string.IsNullOrEmpty(map))return false;
        return name switch
        {
            "HomunculusAnal" or "GiantDisapeared" or "GiantEscape" or "GiantNoise" => map=="PrisonStart",
            "GameCinematic" or "TailorDaughterCine" or "MeetBlacksmith" or "MeetCollector" or
            "MeetCollectorIntern" or "MeetScribe" or "MeetSmallBS" or "TreasureOpening" or
            "CursedTreasureOpening" or "SecretExitOpening" or "MajorItemFound" or "TierItemFound" or
            "TierItemFoundScoring" or "TwitchUpItemFound" or "HealFountain" or "ShovelSleep" or
            "FlyingSwordCine" or "FlyingSwordJealous" or "NunchuckPanIntro" => true,
            _=>false
        };
    }

    internal static bool ContinueCombat(bool personal,bool simulation,bool remoteStrike,bool paused,
        bool transition,bool recovering,int members)=>
        personal && (simulation || remoteStrike) && !paused && !transition && !recovering && members>1;
}
