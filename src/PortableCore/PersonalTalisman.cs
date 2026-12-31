namespace DeadCellsMultiplayerMod;

// Ordinary amulets are passive equipment. Never include them among trade
// offers, count their affixes as scrolls or import a scripted quest item.
internal sealed record PersonalTalisman(string Id,int Level,string[] Affixes,string[] Inactive)
{
    internal static bool Ordinary(string? kind)=>kind is "PrisonerCloth" or "Talisman1" or
        "Talisman2" or "Talisman3" or "Talisman4" or "Talisman5";

    internal bool Valid(Func<string,bool> identifier) =>
        Ordinary(Id) && Level is >=0 and <=200 &&
        Affixes is {Length:<=16} && Inactive is {Length:<=16} &&
        Affixes.All(identifier) && Inactive.All(identifier) &&
        Inactive.Distinct(StringComparer.Ordinal).Count()==Inactive.Length &&
        !Inactive.Intersect(Affixes,StringComparer.Ordinal).Any();

    // A record compares array references. Restored rows need value equality
    // with multiplicity: e.g. two BrutalityUp rolls on one amulet.
    internal static bool Same(PersonalTalisman? left,PersonalTalisman? right)=>
        ReferenceEquals(left,right) || left!=null && right!=null &&
        left.Id==right.Id && left.Level==right.Level &&
        left.Affixes.SequenceEqual(right.Affixes,StringComparer.Ordinal) &&
        left.Inactive.SequenceEqual(right.Inactive,StringComparer.Ordinal);
}
