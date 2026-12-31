using System.Globalization;

namespace DeadCellsMultiplayerMod;

[Flags]
internal enum ChestState { New=0, TrapSpent=1, OpenedHere=2 }

// A receipt describes a fixed ordinary chest, never its randomly rolled
// contents. Opening consumes the trap for the group but the gear only for
// the profile that ran its own native open callback.
// For a paid stall, Stock identifies the exact offer. It is never used
// to create an item, change anyone's gold or deliver gear over the network.
internal readonly record struct ChestSite(NativeWorldWitness Grid,int X,int Y,string? Stock=null)
{
    internal bool Valid => Grid.IsValid && Grid.Branch==0 && SoloRescue.AllowsMap(Grid.Map) &&
        X is >=0 and <5000 && Y is >=0 and <5000 && (Stock==null || ValidOffer(Stock));

    internal static bool ValidOffer(string? stock)
    {
        if(stock is not {Length:>=5 and <=384})return false;
        var fields=stock.Split(',');
        return fields.Length is >=3 and <=19 &&
            int.TryParse(fields[0],NumberStyles.None,CultureInfo.InvariantCulture,out int price) && price is >0 and <=1000000 &&
            int.TryParse(fields[1],NumberStyles.None,CultureInfo.InvariantCulture,out int level) && level is >=0 and <=200 &&
            fields.Skip(2).All(s=>s.Length is >0 and <=128 && s!="ShopRerolled" &&
                s.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'));
    }

    internal string Report(long run,long seat) => Stock!=null
        ? FormattableString.Invariant($"shopBought|{run}|{seat}|{X}|{Y}|{Stock}") :
        FormattableString.Invariant($"chestSeen|{run}|{seat}|{X}|{Y}");

    internal string Project(long run,long seat,ChestState state) => Stock!=null
        ? FormattableString.Invariant($"shopSold|{run}|{seat}|{X}|{Y}|{Stock}") :
        FormattableString.Invariant($"chestState|{run}|{seat}|{X}|{Y}|{(int)state}");

    internal static bool Read(string[] p,long run,CombatSeat? seat,int member,bool host,
        out ChestSite site,out ChestState state)
    {
        site=default;
        state=ChestState.New;
        bool shop=p.Length==6 && p[0]==(host?"shopBought":"shopSold");
        if(run<=0 || seat==null || seat.Epoch<=0 || !seat.Contains(member) ||
            !shop && (p.Length!=(host?5:6) || p[0]!=(host?"chestSeen":"chestState")) ||
            !long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var epoch) || epoch!=run ||
            !long.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out var seq) || seq!=seat.Epoch ||
            !int.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out int x) ||
            !int.TryParse(p[4],NumberStyles.None,CultureInfo.InvariantCulture,out int y))return false;
        site=new(seat.World,x,y,shop?p[5]:null);
        if(shop && !host)state=ChestState.OpenedHere;
        else if(!host)
        {
            if(p[5] is not ("1" or "2" or "3"))return false;
            state=(ChestState)(p[5][0]-'0');
        }
        return site.Valid;
    }
}

internal sealed class ChestBook
{
    internal sealed record Entry(ChestSite Site,bool TrapSpent,string[] Players);
    private readonly Dictionary<ChestSite,Entry> records=new();
    private const int MaxChests=256,MaxPerMap=24,MaxPlayers=16;
    private static bool Key(string? id)=>id is {Length:40} && id.All(char.IsAsciiHexDigit);
    internal void Reset()=>records.Clear();
    internal Entry[] Capture()=>records.Values.ToArray();
    internal void Restore(int seed,Entry[]? entries)
    {
        Reset();
        if(entries is not {Length:<=MaxChests})return;
        foreach(var entry in entries)
        {
            if(entry is not {Players:{Length:>0 and <=MaxPlayers}} || entry.Site.Grid.Run!=seed)continue;
            foreach(var player in entry.Players)Remember(entry.Site,player,entry.TrapSpent);
        }
    }

    internal bool Remember(ChestSite site,string player,bool driver)
    {
        if(!site.Valid || !Key(player))return false;
        if(site.Stock!=null)driver=false;
        if(!records.TryGetValue(site,out var entry))
        {
            if(records.Count>=MaxChests || records.Keys.Count(c=>c.Grid==site.Grid && (c.Stock==null)==(site.Stock==null))>=MaxPerMap)return false;
            records[site]=new(site,driver,[player]);
            return true;
        }
        bool add=entry.Players.Length<MaxPlayers && !entry.Players.Contains(player);
        if(!add && (!driver || entry.TrapSpent))return false;
        records[site]=entry with { TrapSpent=entry.TrapSpent || driver,
            Players=add?[..entry.Players,player]:entry.Players };
        return true;
    }

    internal ChestState View(ChestSite site,string player)
    {
        if(!records.TryGetValue(site,out var row))return ChestState.New;
        return (row.TrapSpent?ChestState.TrapSpent:0) |
            (row.Players.Contains(player)?ChestState.OpenedHere:0);
    }

    internal IEnumerable<ChestSite> In(NativeWorldWitness grid)=>records.Keys.Where(c=>c.Grid==grid);
}
