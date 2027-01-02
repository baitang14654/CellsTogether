namespace DeadCellsMultiplayerMod;

// The room stock may arrive before runeTaken and retire the actual drop.
// Preserve the last submitted token independently of the rendering cache.
internal sealed class RunePresentation
{
    private readonly Dictionary<string,RuneOffer> sent=[];
    private readonly Queue<RuneOffer> ready=[];
    private int seen;

    internal void Submit(RuneOffer offer)
    {
        if(offer.Token>0 && TogetherRules.SharedRune(offer.Key))sent[offer.Key]=offer;
    }

    internal bool Confirm(long run,long seat,int local,int picker,string key,long token)
    {
        if(!sent.TryGetValue(key,out var offer) || run!=offer.Run || seat!=offer.Seat || token!=offer.Token)return false;
        sent.Remove(key);
        int bit=TogetherRules.RoomRuneBit(key);
        if(local is <2 or >PartyLimits.MaxPlayers || picker!=local || bit==0 || (seen&bit)!=0)return false;
        seen|=bit;
        ready.Enqueue(offer);
        return true;
    }

    internal bool Take(long run,out RuneOffer offer)
    {
        while(ready.TryDequeue(out offer))if(offer.Run==run)return true;
        offer=default;
        return false;
    }

    internal void ClearFloor(){sent.Clear();ready.Clear();}
    internal void Reset(){ClearFloor();seen=0;}
}
