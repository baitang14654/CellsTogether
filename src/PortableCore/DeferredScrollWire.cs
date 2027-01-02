namespace DeadCellsMultiplayerMod;

// ScrollTake describes the object. These messages apply the saved award to
// an individual inventory. Keep their epoch, sender and tier checks together.
// The real game still checks the live profile, map, cooldown and trade state.
internal static class DeferredScrollWire
{
    internal readonly record struct Choice(int Ticket,char Color,PersonalTierSnapshot Tiers,bool Live=false);
    internal readonly record struct Bag(long Serial,int Number,string Kind,int Count,PersonalTierSnapshot? Floor,bool Triple);
    internal readonly record struct Offer(int Owner,WorldPickups.Receipt Receipt);

    internal static string Request(long actor,int number,char color,PersonalTierSnapshot tiers,bool live) =>
        $"{(live?"scrollPick":"scrollSpend")}|{actor}|{number}|{color}|{tiers.Brutality}|{tiers.Tactics}|{tiers.Survival}";

    internal static string Grant(long actor,int number,char color,PersonalTierSnapshot result) =>
        $"scrollGrant|{actor}|{number}|{color}|{result.Brutality}|{result.Tactics}|{result.Survival}";

    internal static string Announce(long actor,int owner,WorldPickups.Receipt r) =>
        $"scrollOffer|{actor}|{r.Scope}|{r.Ticket}|{r.Kind}:{r.X}:{r.Y}|{owner}|{(r.Dynamic?1:0)}"+(r.DropId>0?$"|{r.DropId}":"");

    internal static string Status(long actor,long serial,int number,string kind,int count,PersonalTierSnapshot? floor,bool triple) =>
        $"scrollBag|{actor}|{serial}|{number}|{kind}|{count}|{floor?.Brutality??0}|{floor?.Tactics??0}|{floor?.Survival??0}|{(triple?1:0)}";

    internal static Choice? ReadChoice(string[] p,long actor,int sender,bool host)
    {
        if(p.Length!=7 || !PickupWire.Current(p,actor) ||
           (host ? sender is <2 or >PartyLimits.MaxPlayers || p[0] is not ("scrollSpend" or "scrollPick") :
                   sender!=1 || p[0]!="scrollGrant") ||
           !int.TryParse(p[2],out int number) || number<=0 || p[3] is not ("A" or "B" or "T" or "S") ||
           !int.TryParse(p[4],out int b) || !int.TryParse(p[5],out int t) || !int.TryParse(p[6],out int s))return null;
        var tiers=new PersonalTierSnapshot(b,t,s);
        return tiers.FromInventory ? new Choice(number,p[3][0],tiers,p[0]=="scrollPick") : null;
    }

    internal static Offer? ReadOffer(string[] p,long actor,int sender,string scope,int last)
    {
        if(sender!=1 || p.Length is not (7 or 8) || p[0]!="scrollOffer" || !PickupWire.Current(p,actor) ||
           p[2]!=scope || !int.TryParse(p[3],out int offered) || offered<=last ||
           !PickupWire.Spot(p[4],out string kind,out int x,out int y) ||
           !int.TryParse(p[5],out int owner) || owner is <1 or >PartyLimits.MaxPlayers || p[6] is not ("0" or "1"))return null;
        int dropId=0;
        if(p.Length==8 && (p[6]!="1" || !int.TryParse(p[7],out dropId) || dropId<=0))return null;
        var receipt=new WorldPickups.Receipt(scope,"scroll",x,y,kind,offered,p[6]=="1",dropId);
        return DeferredScrollBook.Valid(receipt) ? new Offer(owner,receipt) : null;
    }

    internal static Bag? ReadStatus(string[] p,long actor,int sender,long last)
    {
        if(sender!=1 || p.Length!=10 || p[0]!="scrollBag" || !PickupWire.Current(p,actor) ||
           p[9] is not ("0" or "1") || !long.TryParse(p[2],out long serial) || serial<=last ||
           !int.TryParse(p[3],out int number) || number<0 || !int.TryParse(p[5],out int count) ||
           count is <0 or >DeferredScrollBook.Limit || (count>0)!=(number>0) ||
           (count==0?p[4]!="-":!TogetherRules.Scroll(p[4])) ||
           !int.TryParse(p[6],out int b) || !int.TryParse(p[7],out int t) || !int.TryParse(p[8],out int s))return null;
        var stock=new PersonalTierSnapshot(b,t,s);
        if(!stock.IsValid || (b+t+s>0 || p[9]=="1") && !stock.FromInventory)return null;
        return new Bag(serial,number,p[4],count,b+t+s>0?stock:null,p[9]=="1");
    }
}
