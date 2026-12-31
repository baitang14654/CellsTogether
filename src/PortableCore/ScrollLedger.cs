namespace DeadCellsMultiplayerMod;

// One open picker per player. Keep a receipt for each consumed spot until the level changes.
internal sealed class ScrollLedger
{
    private readonly Dictionary<(string Spot,int Drop),int> completed=[];
    private int currentDrop;
    private int lastClosed;
    public int Ticket { get; private set; }
    public string Active { get; private set; } = "";
    // The challenge chest spits the same reward to different floor tiles on
    // each machine. Its single scroll is identified by the room and item kind.
    public static string RewardKey(string area,string kind,int x,int y) =>
        area=="Challenge" ? $"{kind}:-1:-1" : $"{kind}:{x}:{y}";
    private static (string,int) Source(string spot,int drop)=>drop>0?("",drop):(spot,0);
    public int Receipt(string spot,int drop=0) => completed.GetValueOrDefault(Source(spot,drop));
    public bool Spent(string spot,int drop=0) => completed.ContainsKey(Source(spot,drop));
    public bool HasReceipts => completed.Count != 0;

    public bool Open(int number,string spot,int drop=0)
    {
        if (drop<0 || number <= lastClosed || Spent(spot,drop)) return false;
        if (Ticket != 0) return Ticket == number && Active == spot && currentDrop==drop;
        currentDrop=drop;
        Ticket = number;
        Active = spot;
        return true;
    }

    public bool Finish(int number,string spot)
    {
        // An end may precede a local open (spectator or late join). Never release a
        // different active scroll or grant a second upgrade on a retransmission.
        if (number <= lastClosed || (Ticket != 0 && (Ticket != number || Active != spot))
            || !completed.TryAdd(Source(spot,currentDrop),number)) return false;
        currentDrop = 0;
        lastClosed = number;
        Ticket = 0;
        Active = "";
        return true;
    }

    public void CancelActive()
    {
        lastClosed = Math.Max(lastClosed, Ticket);
        currentDrop = 0;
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
