namespace DeadCellsMultiplayerMod;

// One active scroll per team. Keep a receipt for each consumed spot until the level changes.
internal sealed class ScrollLedger
{
    private readonly Dictionary<string,int> completed = new(StringComparer.Ordinal);
    private int lastClosed;
    public int Ticket { get; private set; }
    public string Active { get; private set; } = "";
    // The challenge chest spits the same reward to different floor tiles on
    // each machine. Its single scroll is identified by the room and item kind.
    public static string RewardKey(string area,string kind,int x,int y) =>
        area=="Challenge" ? $"{kind}:-1:-1" : $"{kind}:{x}:{y}";
    public int Receipt(string spot) => completed.GetValueOrDefault(spot);
    public bool Spent(string spot) => completed.ContainsKey(spot);
    public bool HasReceipts => completed.Count != 0;

    public bool Open(int number,string spot)
    {
        if (number <= lastClosed || Spent(spot)) return false;
        if (Ticket != 0) return Ticket == number && Active == spot;
        Ticket = number;
        Active = spot;
        return true;
    }

    public bool Finish(int number,string spot)
    {
        // An end may precede a local open (spectator or late join). Never release a
        // different active scroll or grant a second upgrade on a retransmission.
        if (number <= lastClosed || (Ticket != 0 && (Ticket != number || Active != spot))
            || !completed.TryAdd(spot,number)) return false;
        lastClosed = number;
        Ticket = 0;
        Active = "";
        return true;
    }

    public void CancelActive()
    {
        lastClosed = Math.Max(lastClosed, Ticket);
        Ticket = 0;
        Active = "";
    }

    public void ClearLevel()
    {
        CancelActive();
        completed.Clear();
    }

    public void ResetSession()
    {
        ClearLevel();
        lastClosed = 0;
    }
}
