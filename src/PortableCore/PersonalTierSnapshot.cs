namespace DeadCellsMultiplayerMod;

internal sealed record PersonalTierSnapshot(int Brutality,int Tactics,int Survival)
{
    internal bool IsValid=>Brutality is >=0 and <=128 && Tactics is >=0 and <=128 && Survival is >=0 and <=128;
    internal bool FromInventory=>IsValid && Brutality>=1 && Tactics>=1 && Survival>=1;
    internal PersonalTierSnapshot? Increase(char color)
    {
        if(!FromInventory)return null;
        PersonalTierSnapshot? next=color switch
        {
            'A'=>new(Brutality+1,Tactics+1,Survival+1),
            'B'=>this with {Brutality=Brutality+1},
            'T'=>this with {Tactics=Tactics+1},
            'S'=>this with {Survival=Survival+1},
            _=>null
        };
        return next?.IsValid==true?next:null;
    }
    // Relay 1 persisted HUD totals, including equipped slot affixes. Remove
    // only bonuses explicitly present in the loadout. An unequipped backpack
    // cannot increase a tier. Never guess which stat a missing item affected.
    internal PersonalTierSnapshot FromLegacyDisplay(IEnumerable<PersonalGear> gear)
    {
        var equipped=gear.Where(g=>!g.Backpack).SelectMany(g=>g.Affixes).ToArray();
        return new(Math.Max(1,Brutality-equipped.Count(id=>id=="BrutalityUp")),
            Math.Max(1,Tactics-equipped.Count(id=>id=="TacticUp")),
            Math.Max(1,Survival-equipped.Count(id=>id=="SurvivalUp")));
    }
    // During a validated live attempt legitimate scroll gains are monotonic.
    // A relaunch or isolated loading screen must not erase their saved result.
    internal static PersonalTierSnapshot? MostProgress(PersonalTierSnapshot? before,PersonalTierSnapshot? after)=>
        before?.IsValid!=true?after?.IsValid==true?after:null:
        after?.IsValid!=true?before:new(Math.Max(before.Brutality,after.Brutality),
            Math.Max(before.Tactics,after.Tactics),Math.Max(before.Survival,after.Survival));
}
