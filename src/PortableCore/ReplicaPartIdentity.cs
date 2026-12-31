namespace DeadCellsMultiplayerMod;

internal static class ReplicaPartIdentity
{
    // Beholder/Messenger components are attached by native scripts. The ordinary
    // SewerTtcl is an independently constructible hostile, not a Boss component.
    private static readonly HashSet<string> AttachedTentacles=new(StringComparer.OrdinalIgnoreCase)
    { "BeholderTtcl", "MessengerTtcl" };

    // With exactly one proven local birth, the parent plus all older siblings
    // must leave exactly this one new ID in a complete host manifest.
    internal static bool SingleBirth(MobRosterManifest roster,int parent,int incoming,
        IReadOnlyCollection<int> siblings)
    {
        if(parent<=0 || incoming<=parent || incoming>roster.IssuedThrough ||
           roster.Present.Count!=siblings.Count+2 ||
           !roster.Present.Contains(parent) || !roster.Present.Contains(incoming))return false;
        var known=new HashSet<int>{parent};
        foreach(int id in siblings)
            if(id<=0 || id>=incoming || !known.Add(id) || !roster.Present.Contains(id))return false;
        return true;
    }

    internal static bool IsScriptOwnedTentacle(string? signature)
    {
        if(string.IsNullOrWhiteSpace(signature))return false;
        foreach(string value in signature.Split('|',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            int last=value.LastIndexOf('.');
            if(AttachedTentacles.Contains(value[(last+1)..]))return true;
        }
        return false;
    }
}
