namespace DeadCellsMultiplayerMod;

internal sealed record PersonalTierSnapshot(int Brutality,int Tactics,int Survival)
{
    internal bool IsValid=>Brutality is >=0 and <=128 && Tactics is >=0 and <=128 && Survival is >=0 and <=128;
    // During a validated live attempt legitimate scroll gains are monotonic.
    // A relaunch or isolated loading screen must not erase their saved result.
    internal static PersonalTierSnapshot? MostProgress(PersonalTierSnapshot? before,PersonalTierSnapshot? after)=>
        before?.IsValid!=true?after?.IsValid==true?after:null:
        after?.IsValid!=true?before:new(Math.Max(before.Brutality,after.Brutality),
            Math.Max(before.Tactics,after.Tactics),Math.Max(before.Survival,after.Survival));
}
