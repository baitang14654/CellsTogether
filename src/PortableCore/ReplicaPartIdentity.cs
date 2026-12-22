namespace DeadCellsMultiplayerMod;

internal static class ReplicaPartIdentity
{
    // Beholder/Messenger components are attached by native scripts. The ordinary
    // SewerTtcl is an independently constructible hostile, not a Boss component.
    private static readonly HashSet<string> AttachedTentacles=new(StringComparer.OrdinalIgnoreCase)
    { "BeholderTtcl", "MessengerTtcl" };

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
