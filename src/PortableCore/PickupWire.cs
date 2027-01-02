namespace DeadCellsMultiplayerMod;

// The authenticated connection and the native interaction radius remain
// game-side. The wire shape is shared by the real inbox and offline replay.
internal static class PickupWire
{
    internal static bool Current(string[] fields,long actor) =>
        fields.Length>=3 && actor>0 && long.TryParse(fields[1],out long epoch) && actor==epoch;

    internal static readonly string[] StockKinds=TogetherRules.Keys.Order(StringComparer.Ordinal).ToArray();

    internal static string Ask(long epoch,string scope)=>FormattableString.Invariant($"keyAskV2|{epoch}|{scope}");
    internal static string Use(long epoch,string scope,string kind,long revision)=>
        FormattableString.Invariant($"keyUseV2|{epoch}|{scope}|{kind}|{revision}");
    internal static string Gain(long epoch,string scope,string kind,int x,int y,bool dropped)=>
        FormattableString.Invariant($"keyGainV2|{epoch}|{scope}|{kind}|{x}|{y}")+(dropped?"|drop":"");
    internal static string Stock(long epoch,long revision,string room,IEnumerable<int> amounts)=>
        FormattableString.Invariant($"keyStockV2|{epoch}|{revision}|{room}|{string.Join(',',amounts)}");

    // Authenticate the peer, placement and level in ReceiveKey. At the wire
    // boundary, bind the request to that peer's witnessed floor and attempt.
    internal static bool KeyScope(string[] p,int sender,long actor,string witnessed)=>
        sender is >=2 and <=PartyLimits.MaxPlayers && Current(p,actor) && CoopWorldScope.Matches(witnessed,p[2]);

    internal static bool RequestPage(string[] p,long now,long due)=>
        p.Length==3 && p[0]=="keyAskV2" && now>=due;

    internal static bool ReadUse(string[] p,long revision)=>
        p.Length==5 && p[0]=="keyUseV2" && TogetherRules.Keys.Contains(p[3]) &&
        long.TryParse(p[4],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,
                      out long supplied) && supplied==revision;

    internal static bool ReadGain(string[] p,out int x,out int y)
    {
        x=y=0;
        return p.Length is 6 or 7 && p[0]=="keyGainV2" && (p.Length==6 || p[6]=="drop") &&
            TogetherRules.Keys.Contains(p[3]) && int.TryParse(p[4],out x) && int.TryParse(p[5],out y) &&
            JoinReturnPoint.ValidCell(x,y);
    }

    // Validate the complete vector before exposing a new revision or the
    // first native item. Equal revisions deliberately allow periodic resync.
    internal static bool ReadStock(string[] p,int sender,long actor,string room,long current,
        out long revision,out int[] counts)
    {
        revision=current;counts=[];
        if(sender!=1 || p.Length!=5 || p[0]!="keyStockV2" || !Current(p,actor) ||
           string.IsNullOrEmpty(room) || p[3]!=room ||
           !long.TryParse(p[2],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,
                          out var version) || version<current)return false;
        var csv=p[4].Split(',');
        if(csv.Length!=StockKinds.Length)return false;
        var parsed=new int[csv.Length];
        for(int i=0;i<parsed.Length;i++)
            if(!int.TryParse(csv[i],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,
                            out parsed[i]) || parsed[i]>64)return false;
        revision=version;
        counts=parsed;
        return true;
    }

    internal static bool Spot(string text,out string kind,out int x,out int y)
    {
        x=y=0;
        var parts=text.Split(':');
        kind=parts[0];
        return parts.Length==3 && int.TryParse(parts[1],out x) && int.TryParse(parts[2],out y) &&
            x is >=-1 and <=50000 && y is >=-1 and <=50000;
    }

    internal static string Take(long actor,string scope,string spot,long press,bool dynamic,int dropId) =>
        $"scrollTake|{actor}|{scope}|{spot}|{press}"+(dynamic?"|drop":"")+(dropId>0?$"|{dropId}":"");

    internal static bool ReadTake(string[] p,string scope,out long press,out int dropId)
    {
        press=dropId=0;
        if(p.Length is not (5 or 6 or 7) || p[0]!="scrollTake" || p[2]!=scope ||
           !long.TryParse(p[4],out press) || press<=0 || p.Length>=6 && p[5]!="drop")return false;
        return p.Length!=7 || int.TryParse(p[6],out dropId) && dropId>0;
    }

    internal static string Spent(long actor,WorldPickups.Receipt receipt,int picker=0,int requestX=0,int requestY=0)
    {
        string line=$"pickupSpent|{actor}|{receipt.Scope}|{receipt.Type}|{receipt.Kind}|{receipt.X}|{receipt.Y}|{receipt.Ticket}";
        if(receipt.Dynamic)
        {
            line+="|drop";
            if(receipt.DropId>0)line+=$"|{receipt.DropId}";
            // Only the first live result can retire a matching local attempt
            // and play its pickup cue. Ordinary replay never includes this.
            if(receipt.Type=="key" && picker is >=2 and <=PartyLimits.MaxPlayers)line+=$"|{picker}|{requestX}|{requestY}";
        }
        return line;
    }

    // A key cue is optional. ReceiveKey checks its origin against the local
    // request separately. An invalid cue cannot suppress a valid receipt.
    internal static WorldPickups.Receipt? ReadSpent(string[] p,string scope)
    {
        if(p.Length is not (8 or 9 or 10 or 12) || p[0]!="pickupSpent" || p[2]!=scope ||
           !int.TryParse(p[5],out int x) || !int.TryParse(p[6],out int y) || !int.TryParse(p[7],out int number) ||
           p.Length>=9 && p[8]!="drop" || p.Length==12 && p[3]!="key")return null;
        int dropId=0;
        if(p.Length==10 && (p[3]!="scroll" || !int.TryParse(p[9],out dropId) || dropId<=0))return null;
        var receipt=new WorldPickups.Receipt(p[2],p[3],x,y,p[4],number,p.Length>=9,dropId);
        return WorldPickups.Valid(receipt)?receipt:null;
    }
}
