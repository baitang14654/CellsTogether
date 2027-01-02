namespace DeadCellsMultiplayerMod;

// A delegated simulator can lose a floorHP in flight when a roster change
// advances the seat epoch. Only local RecordFloorHealth commits enter pending.
// A host snapshot can acknowledge those commits, never create new ones.
internal sealed class FloorReconciliation
{
    private readonly FloorDownload snapshot = new();
    private readonly Dictionary<FloorSpawn,int> pending = [];
    private readonly Queue<FloorSpawn> replay = new();
    private object? connection;
    private NativeWorldWitness grid;
    private int owner;
    private long actor, epoch, verifyAt, sendAt;

    internal bool Active => connection != null;
    internal bool Replaying => replay.Count != 0;
    internal bool HasBaseline { get; private set; }

    internal void Reset()
    {
        if (!Active) return;
        connection = null;
        HasBaseline = false;
        grid = default;
        owner = 0;
        actor = epoch = verifyAt = sendAt = 0;
        pending.Clear();
        replay.Clear();
        snapshot.Invalidate();
    }

    // On the guest, the connection is the actual NetNode instance. Its numeric
    // player id is reusable. Only the host knows the transport's per-peer lease.
    internal bool Bind(object session, long run, int local, CombatSeat? seat, NativeWorldWitness here)
    {
        if (run <= 0 || local is <2 or >PartyLimits.MaxPlayers || seat is not {Delegated:true, Epoch:>0, World.Branch:0} ||
            !here.IsValid || !seat.World.SameGrid(here) || seat.Owner != local || !seat.Contains(local))
        {
            Reset();
            return false;
        }
        if (!ReferenceEquals(connection, session) || actor != run || owner != local || !grid.SameGrid(here))
        {
            Reset();
            connection = session;
            actor = run;
            grid = here;
            owner = local;
        }
        if (seat.Epoch < epoch) return false;
        if (epoch != seat.Epoch)
        {
            epoch = seat.Epoch;
            HasBaseline = false;
            replay.Clear(); // Await this epoch's complete host snapshot before replay.
        }
        return true;
    }

    internal void Record(FloorSpawn key, int hp, long now)
    {
        if (!Active || !key.Valid || hp is <0 or >=FloorProgress.Full ||
            (pending.TryGetValue(key, out int old) ? old <= hp : pending.Count >= 512)) return;
        if (pending.Count == 0) verifyAt = Math.Max(verifyAt, now + 5000);
        pending[key] = hp;
    }

    internal string? Request(long now) => Active
        ? snapshot.Begin(actor, epoch, now, pending.Count > 0 && !Replaying && now >= verifyAt)
        : null;

    internal Dictionary<FloorSpawn,int>? Accept(string[] p, long now)
    {
        if (!Active || snapshot.Accept(actor, epoch, p) is not {} confirmed) return null;
        HasBaseline = true;
        if (pending.Count != 0) verifyAt = now + 15000;
        foreach (var (key, hp) in confirmed)
            if (pending.TryGetValue(key, out int ours) && hp <= ours) pending.Remove(key);
        replay.Clear();
        foreach (var item in pending.OrderBy(row => row.Value)) replay.Enqueue(item.Key);
        return confirmed;
    }

    internal void Pump(long now, Action<string> send)
    {
        if (!Replaying || now < sendAt) return;
        sendAt = now + 100;
        for (int i = 0; i < 4 && replay.TryDequeue(out var key); i++)
            send(key.Encode(actor, epoch, pending[key]));
    }
}
