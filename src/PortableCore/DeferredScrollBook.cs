namespace DeadCellsMultiplayerMod;

// A held point exists only alongside an authoritative pickup receipt.
// Record the resulting tier vector with the claim, so replaying a request
// can recover the result but never increments a second time.
internal sealed class DeferredScrollBook
{
    internal const int Limit=512;
    internal sealed record Entry(string Key,WorldPickups.Receipt Receipt,PersonalTierSnapshot? Result=null,string? Choice=null);
    private readonly Dictionary<(string Player,int Ticket),Entry> entries=[];
    internal static bool Eligible(string? kind)=>kind is "BTUp" or "BSUp" or "TSUp" or "AnyUp";
    internal static bool Permitted(string? kind,char color)=>kind switch
    {
        "AnyUp"=>color is 'B' or 'T' or 'S',
        "BTUp"=>color is 'B' or 'T',
        "BSUp"=>color is 'B' or 'S',
        "TSUp"=>color is 'T' or 'S',
        _=>false
    };
    internal static bool CanClaim(string kind,char color)=>kind=="AllUp"?color=='A':Permitted(kind,color);
    private static bool Key(string? key)=>key is {Length:40} && key.All(char.IsAsciiHexDigit);
    internal static bool Valid(WorldPickups.Receipt? row)=>WorldPickups.Valid(row) &&
        row is {Type:"scroll"} && TogetherRules.Scroll(row.Kind) && (row.X>=0 && row.Y>=0 ||
        row.X==-1 && row.Y==-1 && row.Scope.StartsWith("Challenge@",StringComparison.Ordinal));

    internal Entry? Find(string key,int ticket)=>entries.GetValueOrDefault((key,ticket));
    internal void ImportLegacyResults(Dictionary<string,PersonalRun> profiles)
    {
        foreach(var (id,entry) in entries.ToArray())
            if(entry.Result is {} old && profiles.TryGetValue(id.Player,out var profile))
                entries[id]=entry with {Result=old.FromLegacyDisplay(profile.Gear)};
    }

    private void Compact()
    {
        if(entries.Count<=Limit-PartyLimits.MaxPlayers)return;
        // A later successful claim includes the previous floor, regardless
        // of ticket order. Keep pending tickets and one checkpoint per player.
        foreach(var group in entries.Values.Where(e=>e.Result!=null).GroupBy(e=>e.Key).ToArray())
        {
            var floor=Earned(group.Key);
            // Ticket numbers describe pickup order, not spend order. Preserve
            // the actual last choice (especially an automatic AllUp) on compaction.
            var keep=group.OrderByDescending(e=>e.Result==floor).ThenByDescending(e=>e.Receipt.Ticket).First();
            entries[(keep.Key,keep.Receipt.Ticket)]=keep with {Result=floor};
            foreach(var row in group)
                if(row.Receipt.Ticket!=keep.Receipt.Ticket)entries.Remove((row.Key,row.Receipt.Ticket));
        }
    }
    internal bool CanHold(string key,int number)=>Key(key) && number>0 &&
        entries.Count<Limit && !entries.ContainsKey((key,number));
    internal (Entry? First,int Count) Pending(string key)
    {
        Entry? next=null; int pending=0;
        foreach(var row in entries.Values)
        {
            if(row.Key!=key || row.Result!=null)continue;
            if(next==null || row.Receipt.Kind=="AllUp" && next.Receipt.Kind!="AllUp" ||
                (row.Receipt.Kind=="AllUp")== (next.Receipt.Kind=="AllUp") && row.Receipt.Ticket<next.Receipt.Ticket)next=row;
            pending++;
        }
        return (next,pending);
    }
    internal PersonalTierSnapshot? Earned(string key)
    {
        PersonalTierSnapshot? floor=null;
        foreach(var row in entries.Values)
            if(row.Key==key && row.Result!=null)floor=PersonalTierSnapshot.MostProgress(floor,row.Result);
        return floor;
    }
    internal bool WasAutomatic(string key,PersonalTierSnapshot? floor)=>floor!=null &&
        entries.Values.Any(e=>e.Key==key && e.Result==floor && e.Receipt.Kind=="AllUp" && e.Choice=="A");
    internal Entry[] Capture()=>entries.Values.ToArray();
    internal void Reset()=>entries.Clear();
    internal void Restore(Entry[]? saved,WorldPickups pickups)
    {
        Reset();
        if(saved==null || saved.Length>Limit)return;
        foreach(var entry in saved)
        {
            if(entry==null || !Key(entry.Key) || entry.Result is {IsValid:false} ||
               !Valid(entry.Receipt))continue;
            var r=entry.Receipt;
            if(pickups.Lookup(r)==r)
                entries.TryAdd((entry.Key,r.Ticket),entry);
        }
    }
    internal bool Record(IEnumerable<string> players,WorldPickups.Receipt receipt,Func<bool> commit)
    {
        string[] keys=players.Distinct().ToArray();
        if(keys.Length==0)return commit();
        Compact();
        if(!Valid(receipt) || keys.Length>PartyLimits.MaxPlayers || entries.Count>Limit-keys.Length ||
           keys.Any(k=>!CanHold(k,receipt.Ticket)))return false;
        foreach(var key in keys)entries.Add((key,receipt.Ticket),new(key,receipt));
        bool saved=false;
        try {return saved=commit();}
        finally {if(!saved)foreach(var key in keys)entries.Remove((key,receipt.Ticket));}
    }
    internal PersonalTierSnapshot? Claim(string key,int ticket,char color,PersonalTierSnapshot current,
        Func<PersonalTierSnapshot,bool> store,bool live=false)
    {
        if(!entries.TryGetValue((key,ticket),out var row) || !CanClaim(row.Receipt.Kind,color) || !current.IsValid)
            return null;
        if(row.Result!=null)return row.Result;
        if(!live && row!=Pending(key).First)return null;
        current=PersonalTierSnapshot.MostProgress(current,Earned(key))!;
        if(current.Increase(color) is not {} next)return null;
        entries[(key,ticket)]=row with {Result=next,Choice=color.ToString()};
        bool saved=false;
        try {saved=store(next);return saved?next:null;}
        finally {if(!saved)entries[(key,ticket)]=row;}
    }
}
