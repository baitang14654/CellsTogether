namespace DeadCellsMultiplayerMod;

internal enum KeySettlementOutcome
{
    Pending,
    Retry,
    Commit
}

// Identity and outcome are separate: the same physical scroll occupies the same slot
// even if a replica originally invented a different colour for that slot.
internal sealed class WorldPickups
{
    internal const int Limit=2048;
    internal sealed record Receipt(string Scope,string Type,int X,int Y,string Kind,int Ticket,bool Dynamic=false,int DropId=0);
    internal sealed record Save(Receipt[] Taken,Dictionary<string,int> Keys);
    // Different native key kinds may occupy one tile. Scroll colour is an
    // outcome and cannot give a replica a second claim to the same shrine.
    internal readonly record struct Site(string Scope,string Type,int X,int Y,string KeyKind,int DropId=0);
    internal static Site At(string scope,string type,int x,int y,string kind)=>
        new(scope,type,x,y,type=="key"?kind:"");
    // A resident native scroll is identified by its host InventItem
    // permanentId+1 (#555). A bounce changes the tile but cannot make a
    // second reward. Zero preserves old saves, shrines and Challenge.
    private static Site ReceiptSite(Receipt r)=>r.DropId>0?
        new(r.Scope,r.Type,0,0,"",r.DropId):At(r.Scope,r.Type,r.X,r.Y,r.Kind);
    internal Receipt? Lookup(Receipt r)=>taken.GetValueOrDefault(ReceiptSite(r));
    internal Receipt? Scroll(string scope,int x,int y,int dropId=0)=>dropId>0
        ? taken.GetValueOrDefault(new(scope,"scroll",0,0,"",dropId))
        : taken.GetValueOrDefault(At(scope,"scroll",x,y,""));
    private readonly Dictionary<Site,Receipt> taken=[];
    private readonly Dictionary<Site,int> inFlight=[];
    private readonly Dictionary<string,int> stocks=new(StringComparer.Ordinal);
    internal int Count => taken.Count;
    internal int InFlightCount => inFlight.Count;
    internal int KeyCount(string kind)=>stocks.GetValueOrDefault(kind);
    internal bool HasStock(string kind)=>stocks.ContainsKey(kind);
    internal void SetStock(string kind,int value) {if(ValidName(kind) && value is >=0 and <=64)stocks[kind]=value;}
    internal static bool ValidName(string? value)=>value is {Length:>0 and <=48} && value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-');
    internal static bool Valid(Receipt? r)=>r is {Scope:{Length:>0 and <=112},Type:"key" or "scroll",
        X:>=-1 and <=50000,Y:>=-1 and <=50000,Ticket:>0} && ValidName(r.Kind) &&
        (r.DropId==0 || r is {Type:"scroll",Dynamic:true,DropId:>0,X:>=0,Y:>=0} &&
         !r.Scope.StartsWith("Challenge@",StringComparison.Ordinal));
    internal bool IsInFlight(string scope,string type,int x,int y,string kind)=>
        inFlight.ContainsKey(At(scope,type,x,y,kind));
    internal bool TryBeginInFlight(string scope,string type,int x,int y,string kind,int ticket)
    {
        var site=At(scope,type,x,y,kind);
        return Valid(new(scope,type,x,y,kind,ticket)) &&
            taken.Count+inFlight.Count<Limit && !taken.ContainsKey(site) && inFlight.TryAdd(site,ticket);
    }
    internal bool CancelInFlight(string scope,string type,int x,int y,string kind)=>
        inFlight.Remove(At(scope,type,x,y,kind));
    internal void ClearInFlight()=>inFlight.Clear();
    internal static bool IsRelatedKeyStock(string pickedKind,string candidate)
    {
        if(candidate==pickedKind)return true;
        if(pickedKind is "TridentMapQuarter" or "TridentKey")return candidate=="TridentMap";
        if(pickedKind is "STSAltarKey" or "STSEliteKey" or "STSMerchantKey")
            return candidate is "STSAltarKey" or "STSEliteKey" or "STSMerchantKey";
        return false;
    }
    internal static bool HasKeyPickupBagMutation(
        string pickedKind,
        ReadOnlySpan<string> stockKinds,
        ReadOnlySpan<int> before,
        ReadOnlySpan<int> after)
    {
        if(stockKinds.Length!=before.Length || before.Length!=after.Length)return false;
        for(int i=0;i<stockKinds.Length;i++)
        {
            string k=stockKinds[i];
            if(!IsRelatedKeyStock(pickedKind,k))continue;
            if(k==pickedKind)
            {
                if(pickedKind=="TridentMapQuarter" ? after[i]!=before[i] : after[i]>before[i])
                    return true;
            }
            else if(pickedKind=="TridentMapQuarter" && k=="TridentMap")
            {
                if(after[i]>before[i])return true;
            }
            else if(after[i]<before[i])
            {
                return true;
            }
        }
        return false;
    }
    internal static KeySettlementOutcome ClassifyKeySettlement(
        bool threw,
        bool callbackInvoked,
        bool callbackPicked,
        bool bagMutated,
        bool sourceDestroyed,
        bool hasAsyncCallback)
    {
        if(bagMutated || (callbackInvoked && callbackPicked))return KeySettlementOutcome.Commit;
        if(callbackInvoked && !callbackPicked)return KeySettlementOutcome.Retry;
        if(threw)return KeySettlementOutcome.Retry;
        if(!hasAsyncCallback)return KeySettlementOutcome.Commit;
        return sourceDestroyed?KeySettlementOutcome.Commit:KeySettlementOutcome.Pending;
    }
    internal Receipt? Get(string scope,string type,int x,int y,string kind)=>
        taken.GetValueOrDefault(At(scope,type,x,y,kind));
    internal Receipt? Get(string scope,string type,int x,int y)
    {
        if(type is not ("key" or "scroll"))return Get(scope,type,x,y,"");
        // A coordinate-only diagnostic cannot disambiguate stacked items.
        Receipt? found=null;
        foreach(var r in InScope(scope))
            if(r.Type==type && r.X==x && r.Y==y)
            {
                if(found!=null)return null;
                found=r;
            }
        return found;
    }
    internal bool Commit(Receipt r)
    {
        if(!Valid(r) || taken.Count>=Limit)return false;
        var site=ReceiptSite(r);
        if(!taken.TryAdd(site,r))return false;
        inFlight.Remove(site);
        return true;
    }
    internal bool Observe(Receipt r)=>Valid(r) &&
        (Lookup(r) is {} old ? old with {Dynamic=r.Dynamic}==r : Commit(r));

    internal Receipt[] NextPage(string scope,ref int offset)
    {
        if(offset<0 || offset>=taken.Count)offset=0;
        var page=InScope(scope).Skip(offset).Take(160).ToArray();
        if(page.Length==0 && offset!=0)
        {
            offset=0;
            page=InScope(scope).Take(160).ToArray();
        }
        offset=page.Length<160?0:offset+page.Length;
        return page;
    }
    internal IEnumerable<Receipt> InScope(string scope)=>taken.Values.Where(v=>v.Scope==scope);
    internal Save Capture()=>new(taken.Values.ToArray(),new(stocks,StringComparer.Ordinal));
    internal void Restore(Save? save)
    {
        taken.Clear(); stocks.Clear();
        if(save?.Taken is not {Length:<=Limit} rows || save.Keys is not {Count:<=64})return;
        foreach(var r in rows)if(Valid(r))Commit(r);
        foreach(var (k,v) in save.Keys)SetStock(k,v);
    }
}
