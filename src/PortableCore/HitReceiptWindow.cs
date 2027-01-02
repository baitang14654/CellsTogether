namespace DeadCellsMultiplayerMod;

// Damage credit can arrive after a death has already removed the mob. Keep a
// short ring per connection. Never retain native proxies just to count a hit.
internal sealed class HitReceiptWindow
{
    private readonly record struct Pending(int Serial, int Generation, int Id, long Epoch, long Expires);
    internal const int Capacity = 512;
    private readonly Pending[] hits = new Pending[Capacity];

    internal void Track(int serial, int generation, int id, long epoch, long now)
    {
        if (serial > 0 && generation > 0 && id > 0)
            hits[serial % hits.Length] = new(serial, generation, id, epoch, now + 5000);
    }

    internal bool Consume(int serial, int generation, int id, long epoch, long now)
    {
        if (serial <= 0) return false;
        ref var hit = ref hits[serial % hits.Length];
        if (hit.Serial != serial || hit.Generation != generation || hit.Id != id ||
            hit.Epoch != epoch || now > hit.Expires) return false;
        hit = default;
        return true;
    }
}

// A guest uses one increasing serial across all of its victims, including
// resident branches. Keep the same bounded reorder horizon as the credit
// side. A different TCP/Steam connection or delegated group can start at 1.
internal sealed class IncomingHitWindow
{
    private sealed class Source
    {
        internal long Lease;
        internal int Top;
        internal readonly int[] Seen = new int[HitReceiptWindow.Capacity];
    }

    private readonly Source?[] peers = new Source[PartyLimits.Slots];

    internal bool Accept(int peer, long lease, int serial)
    {
        if (peer is < 2 or > PartyLimits.MaxPlayers || lease <= 0 || serial <= 0) return false;
        var slot = peers[peer] ??= new();
        if (slot.Lease != lease)
        {
            Array.Clear(slot.Seen);
            slot.Lease = lease;
            slot.Top = 0;
        }
        if (serial <= slot.Top - slot.Seen.Length) return false;
        ref int seen = ref slot.Seen[serial % slot.Seen.Length];
        if (seen == serial) return false;
        seen = serial;
        slot.Top = Math.Max(slot.Top, serial);
        return true;
    }
}
