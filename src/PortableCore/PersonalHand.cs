namespace DeadCellsMultiplayerMod;

// Native Inventory.swapWeapons can leave either half in the left hand.
// Only the base's catalogue names the off-hand used by createPairedItem.
// Legacy rows lack the native link. A partial pair or an unfamiliar variant
// must remain as it was loaded, without synthesizing, deleting or moving gear.
internal readonly record struct PersonalHand(string Id,int Slot,bool IsBase,bool IsOffhand,string? Companion)
{
    internal bool NeedsPairWith(PersonalHand other) =>
        IsBase && !IsOffhand && !other.IsBase && other.IsOffhand &&
        Slot is 0 or 1 && other.Slot is 0 or 1 && Slot!=other.Slot &&
        Id.Length!=0 && other.Id.Length!=0 && Id!=other.Id &&
        string.Equals(Companion,other.Id,StringComparison.Ordinal);
}
