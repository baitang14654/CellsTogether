namespace DeadCellsMultiplayerMod;

// A component needs a replay cursor without owning the arena. In particular
// it must not inherit a primary boss identity, AI lock or death barrier.
// Mob registrations occupy a different key space than the positive bid.
internal static class EncounterSequence
{
    internal static int Component(string? map,string type,int netId)
    {
        if(netId<0 || netId==int.MaxValue)return 0;
        if(type=="Pitcher" && !string.IsNullOrEmpty(map))return ~netId;
        bool live=map switch
        {
            "Giant"=>type is "Hand" or "SecondaryHand" or "Eye",
            "BeholderPit"=>type is "Tentacle" or "BeholderTtcl",
            "SwampHeart"=>type is "Claw" or "TickEye" or "TickArm" or "Arm",
            "DookuArena"=>type is "DookuHead" or "Merman" or "Harpy" or "BoneThrower" or
                                  "HauntedArmor" or "LancerPurple" or "Werewolf",
            "Throne"=>type=="Shocker",
            "DeathArena"=>type is "DeathScythe" or "DeathChain" or "DeathSickle",
            _=>false
        };
        return live?~netId:0;
    }
}
