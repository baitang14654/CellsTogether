namespace DeadCellsMultiplayerMod;

// Scope only short-lived, actionable feed entries. The chat history is a record
// of what the team actually said and is never edited by a change of state.
internal enum PartyHint { None, Travel, Fallen, Rescue, Up, Clear }

internal static class PartyHints
{
    internal static bool Displays(this PartyHint value) =>
        value is PartyHint.Travel or PartyHint.Fallen or PartyHint.Rescue;

    // Either the old DOWN event or the team card + location can arrive first.
    // The generic translation must not replace the more useful location.
    internal static bool Preserve(PartyHint current, PartyHint incoming) =>
        current == PartyHint.Rescue && incoming == PartyHint.Fallen ||
        current == PartyHint.Travel && incoming == PartyHint.Up;
}
