namespace DeadCellsMultiplayerMod;

// A rune is permanent for the selected co-op save. Only the *ground* item belongs
// to a particular combat grid. Never use a native __uid as a cross-level token.
internal readonly record struct RuneOffer(long Run,long Seat,long Token,string Key,int Kind,int X,int Y)
{
    internal string Encode(bool handoff=false)=>$"{(handoff?"runePlace":"runeDrop")}|{Run}|{Seat}|{Token}|{Key}|{Kind}|{X}|{Y}";
    internal string Take()=>$"runeTake|{Run}|{Seat}|{Token}";
    internal string Close(int picker=0)=>picker>0 ?
        $"runeTaken|{Run}|{Seat}|{Token}|{Key}|{picker}" : $"runeGone|{Run}|{Seat}|{Token}|{Key}";

    internal static bool ReadClose(string[] fields,long run,CombatSeat group,out string key,out long token,out int picker)
    {
        key="";
        token=0;
        picker=0;
        if(fields.Length is not (5 or 6) || run<=0 ||
           !long.TryParse(fields[1],out long actor) || actor!=run ||
           !long.TryParse(fields[2],out long epoch) || epoch!=group.Epoch ||
           !long.TryParse(fields[3],out token) || token<=0 || !TogetherRules.SharedRune(fields[4]))return false;
        key=fields[4];
        return fields.Length==5 ? fields[0]=="runeGone" : fields[0]=="runeTaken" &&
            int.TryParse(fields[5],out picker) && picker>=2 && group.Contains(picker);
    }

    internal static bool Parse(string[] fields,long run,CombatSeat seat,out RuneOffer offer,bool handoff=false)
    {
        offer=default;
        if(fields.Length!=8 || fields[0]!=(handoff?"runePlace":"runeDrop") || run<=0 ||
           !long.TryParse(fields[1],out long scope) || scope!=run ||
           !long.TryParse(fields[2],out long epoch) || epoch!=seat.Epoch ||
           !long.TryParse(fields[3],out long token) || token<=0 ||
           !TogetherRules.SharedRune(fields[4]) ||
           !int.TryParse(fields[5],out int kind) || kind is not (1 or 2) ||
           !int.TryParse(fields[6],out int x) || !int.TryParse(fields[7],out int y) ||
           !JoinReturnPoint.ValidCell(x,y))return false;
        offer=new(run,epoch,token,fields[4],kind,x,y);
        return true;
    }
}

// Only a recently verified physical drop can survive a transfer. The
// previous ticket remains invalid. Its coordinates let the new driver
// restore one world item, which must pass normal observation and pickup.
internal readonly record struct RuneHandoff(RuneOffer Drop,CombatSeat Before,int Witness,long Lease,long Seen)
{
    internal const long Window=10000;
    internal RuneOffer? Transfer(long run,CombatSeat next,int peer,long lease,int stock,long now)
    {
        if(run<=0 || Drop.Run!=run || Before.Epoch!=Drop.Seat || next.Epoch<=Before.Epoch ||
           next.MapOwner==Before.MapOwner || !next.World.SameGrid(Before.World) || !next.World.IsValid ||
           Witness!=peer || peer is <2 or >PartyLimits.MaxPlayers || Lease<=0 || Lease!=lease ||
           !Before.Contains(peer) || !next.Contains(peer) || now-Seen is <0 or >Window ||
           !TogetherRules.SharedRune(Drop.Key) || (stock&TogetherRules.RoomRuneBit(Drop.Key))!=0)return null;
        return Drop with {Seat=next.Epoch};
    }
}

internal sealed class RuneExchange<T> where T:class
{
    internal sealed record Ground(RuneOffer Offer,CombatSeat Group,long Lease,T? Native,long Seen);
    private readonly Dictionary<(long Seat,string Key),Ground> drops=[];
    private long serial;
    internal IEnumerable<Ground> All=>drops.Values;
    internal void Reset()=>drops.Clear(); // never recycle a token after a reset
    internal void Forget(Ground drop)=>drops.Remove((drop.Offer.Seat,drop.Offer.Key));

    internal Ground? Observe(long run,CombatSeat seat,int source,long lease,T? native,
        string key,int kind,int x,int y,int stock,long now)
    {
        if(run<=0 || seat.Epoch<=0 || !seat.World.IsValid || seat.MapOwner!=source ||
           (seat.MapDelegated ? native!=null || lease<=0 || !seat.Contains(source) : native==null || lease!=0) ||
           !TogetherRules.SharedRune(key) || (stock&TogetherRules.RoomRuneBit(key))!=0 ||
           kind is not (1 or 2) || !JoinReturnPoint.ValidCell(x,y))return null;
        var index=(seat.Epoch,key);
        long token=drops.TryGetValue(index,out var old) && old.Group==seat && old.Offer.Run==run &&
            old.Lease==lease && Equals(old.Native,native) && old.Offer.Kind==kind &&
            now-old.Seen is >=0 and <=3200 ? old.Offer.Token : ++serial;
        return drops[index]=new(new(run,seat.Epoch,token,key,kind,x,y),seat,lease,native,now);
    }

    // Callers also verify the picker's live connection, the level (including
    // dormant parents) and, on a native floor, the current entity and position.
    internal Ground? Request(string[] fields,long run,CombatSeat group,long ownerLease,int picker,
        NativeWorldWitness world,int x,int y,long now)
    {
        if(fields.Length!=4 || fields[0]!="runeTake" || run<=0 || picker is <2 or >PartyLimits.MaxPlayers ||
           !group.Contains(picker) || !world.SameGrid(group.World) ||
           !long.TryParse(fields[1],out long scope) || scope!=run ||
           !long.TryParse(fields[2],out long epoch) || epoch!=group.Epoch ||
           !long.TryParse(fields[3],out long token) || token<=0)return null;
        foreach(var row in drops.Values)
            if(row.Group==group && row.Lease==ownerLease && row.Offer.Run==run && row.Offer.Token==token &&
               now-row.Seen is >=0 and <=3200 && DynamicDrop.WithinReach(x,y,row.Offer.X,row.Offer.Y))
                return row;
        return null;
    }

    // Prefer a real native entity even if a mirror arrived first, or if the
    // two loot paths use different classes. Position only breaks ties.
    internal static bool Prefer(bool mirror,bool priorMirror,int kind,int priorKind,int expected,
        long distance,long priorDistance) =>
        mirror!=priorMirror ? !mirror : (kind==expected)!=(priorKind==expected) ?
        kind==expected : distance<priorDistance;
}
