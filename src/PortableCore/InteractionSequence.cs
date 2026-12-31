namespace DeadCellsMultiplayerMod;

// A newly connected player may reuse an id and start again at sequence 1.
// A queued pulse from their predecessor must not replace the new state.
internal readonly record struct InteractionSequence(long Connection,long Number)
{
    internal bool Follows(long live,InteractionSequence previous) =>
        live>0 && Connection==live && Number>0 &&
        (previous.Connection!=live || Number>previous.Number);
}
