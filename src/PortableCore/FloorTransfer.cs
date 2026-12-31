using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Only the host sends snapshots. Live combat still uses individual floorHP
// messages in the other direction. Limit bursts on the shared CT1 queue.
internal sealed class FloorTransfer
{
    private readonly Queue<string> pages;
    private long nextSend;
    internal long Epoch { get; }
    internal bool Finished => pages.Count == 0;

    internal FloorTransfer(FloorProgress history, CombatSeat seat, long actor, long request)
    {
        Epoch = seat.Epoch;
        string body = string.Join(";", history.Entries(seat.World).Select(row =>
            FormattableString.Invariant($"{row.Key.Type},{row.Key.Class},{row.Key.X},{row.Key.Y},{row.Value}")));
        string header = FormattableString.Invariant($"floorPage|{actor}|{Epoch}");
        pages = new(ProgressPages.Encode(body.Length == 0 ? "-" : body, request, header));
    }

    internal void Pump(long now, Action<string> send)
    {
        if (now < nextSend) return;
        nextSend = now + 35;
        for (int i = 0; i < 4 && pages.TryDequeue(out var page); i++) send(page);
    }

    // Parse the complete snapshot first so a damaged suffix cannot leave
    // a partially applied floor. Spawn names never include delimiters.
    internal static Dictionary<FloorSpawn, int>? Decode(string body)
    {
        var changes = new Dictionary<FloorSpawn, int>();
        if (body == "-") return changes;
        if (body.Length is 0 or >100000) return null;
        foreach (string line in body.Split(';', 513))
        {
            var p = line.Split(',', 6);
            if (changes.Count == 512 || p.Length != 5 ||
                !int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
                !int.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out int y) ||
                !int.TryParse(p[4], NumberStyles.None, CultureInfo.InvariantCulture, out int hp) ||
                hp is <0 or >= FloorProgress.Full) return null;
            var site = new FloorSpawn(p[0], p[1], x, y);
            if (!site.Valid || !changes.TryAdd(site, hp)) return null;
        }
        return changes;
    }
}

internal sealed class FloorDownload
{
    private long request;
    private long actor, epoch, retryAt;
    private ProgressPages pages = new();
    private bool complete;

    internal void Invalidate()
    {
        // Keep request monotonic even when a transient seat loss is followed
        // by the same actor/epoch. Delayed pages must not match a new request.
        actor = epoch = retryAt = 0;
        complete = false;
        pages = new();
    }

    internal string? Begin(long run, long seat, long now, bool verify = false)
    {
        if (run <= 0 || seat <= 0 || run == actor && seat == epoch && (now < retryAt || complete && !verify))
            return null;
        actor = run;
        epoch = seat;
        complete = false;
        retryAt = now + 5000;
        pages = new();
        return FormattableString.Invariant($"floorRequest|{run}|{seat}|{++request}");
    }

    internal Dictionary<FloorSpawn, int>? Accept(long run, long seat, string[] p)
    {
        if (complete || request == 0 || run != actor || seat != epoch ||
            p.Length != 7 || p[0] != "floorPage" ||
            !long.TryParse(p[1], out long from) || from != actor ||
            !long.TryParse(p[2], out long grid) || grid != epoch ||
            !long.TryParse(p[3], out long round) || round != request ||
            pages.Read(p, "floorPage") is not {} body) return null;
        var records = FloorTransfer.Decode(body);
        complete = records != null;
        return records;
    }
}
