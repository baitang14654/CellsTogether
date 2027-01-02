using System.Globalization;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

// The host owns the slot, the guest owns its loadout. actorLoad establishes
// the attempt on join. All other pages require an existing matching attempt.
internal readonly record struct PersonalChannel(string World,int Seed,long Epoch,bool Host)
{
    internal readonly record struct Page(long Serial,int Index,int Count,long Epoch,string Data)
    {
        internal bool Append(PersonalAssembly buffer,out string full) =>
            buffer.Read(Epoch,Serial,Index,Count,Data,out full);
    }

    internal static bool Hex(string? value,int length) =>
        value!=null && value.Length==length && value.All(char.IsAsciiHexDigit);

    private static bool Number(string text,out long value) =>
        long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out value);

    private bool Slot(string[] p) =>
        World.Length>0 && Seed>0 && p[1]==World && Number(p[2],out long seed) && seed==Seed;

    internal bool Hello(string[] p,int sender) =>
        Host && sender is >=2 and <=PartyLimits.MaxPlayers && p is ["actorHello",_,_,_] && Slot(p) && Hex(p[3],40);

    internal static bool MayBind(int sender,long lease,string token,
        IReadOnlyDictionary<int,(long Lease,string Key)> peers,Func<int,long> current)
    {
        if(lease<=0 || current(sender)!=lease ||
           peers.TryGetValue(sender,out var prior) && prior.Lease==lease && prior.Key!=token)return false;
        return !peers.Any(kv=>kv.Key!=sender && kv.Value.Key==token && kv.Value.Lease==current(kv.Key));
    }

    // Save acknowledgements are for one in-flight serial, not a cumulative
    // watermark. A replacement actor may be using the same world and seed.
    internal bool Acknowledges(string[] p,int sender,long pending) =>
        !Host && sender==1 && p is ["actorSaved",_,_,_,"0" or "1"] && Slot(p) &&
        pending>0 && Number(p[3],out var serial) && serial==pending;

    private string FormatPage(string action,long serial,int index,int count,string data) =>
        FormattableString.Invariant($"{action}|{World}|{Seed}|{serial}|{index}|{count}|{Epoch}|{data}");

    internal static int PageCount(string data) => data.Length==0?0:(data.Length-1)/PersonalAssembly.Size+1;

    internal string Slice(string action,long serial,int index,int count,string encoded)
    {
        int off=index*PersonalAssembly.Size;
        return FormatPage(action,serial,index,count,
            encoded.Substring(off,System.Math.Min(encoded.Length-off,PersonalAssembly.Size)));
    }

    internal bool Read(string[] p,int sender,out Page page)
    {
        page=default;
        if(p.Length!=8 || !Slot(p) || !Number(p[3],out long serial) || serial<=0 ||
           !Number(p[4],out long index) || index>=PersonalAssembly.Limit ||
           !Number(p[5],out long count) || count>PersonalAssembly.Limit ||
           !Number(p[6],out long epoch) || epoch<=0)return false;
        bool permitted=p[0] switch
        {
            "actorLoad"=>!Host && sender==1,
            "actorState"=>Host && sender is >=2 and <=PartyLimits.MaxPlayers && epoch==Epoch,
            "actorTrade" or "tradeFeed"=>!Host && sender==1 && epoch==Epoch,
            _=>false
        };
        if(!permitted || p[7]=="-" && p[0]!="actorLoad" ||
           !PersonalAssembly.ValidPage((int)index,(int)count,p[7]))return false;
        page=new(serial,(int)index,(int)count,epoch,p[7]);
        return true;
    }

    internal bool Request(string[] p,int sender)
    {
        if(!Host || sender is <2 or >PartyLimits.MaxPlayers || Epoch<=0 || p.Length is <4 or >6 || p[0]!="tradeReq" ||
           !Number(p[1],out long epoch) || epoch!=Epoch)return false;
        return p[2] switch
        {
            "retry" or "cancel"=>p.Length==4 && Hex(p[3],32),
            "start" or "give" or "flask"=>p.Length==5 && Number(p[3],out long peer) && peer is >=1 and <=PartyLimits.MaxPlayers &&
                peer!=sender && (p[2]=="flask"?p[4]=="-":Hex(p[4],24)),
            "join"=>p.Length==5 && Hex(p[3],32) && (p[4]=="-" || Hex(p[4],24)),
            "accept"=>p.Length==6 && Hex(p[3],32) && Hex(p[4],24) && Hex(p[5],64),
            _=>false
        };
    }

    // A checkpoint asks guests on other floors to flush too. It has never
    // been an instruction to load a slot, transfer gear or change worlds.
    internal static bool Flush(string[] p,int sender,bool host,bool playing) =>
        p.Length>=2 && p[0]=="saveSync" && !host && sender==1 && playing;
}

// Only an active host keeps these values. Position, gear, gold and flasks
// continue to follow the existing durable personal profile rules.
internal sealed record GuestSessionState(int Hp,int MaxHp,long Damage,int Rescues,int Gifts)
{
    internal bool Valid=>Hp>0 && Hp<=MaxHp && Damage is >=0 and <=TeamStatus.MaxDamage &&
        Rescues is >=0 and <=9999 && Gifts is >=0 and <=9999;

    // The receiving Hero owns its maximum. Restoring after equipment and
    // scrolls are applied keeps the exact value if the maximum is unchanged.
    internal int LifeAt(int maximum)=>
        Valid && maximum>0 ? (int)(((long)Hp*maximum+MaxHp-1)/MaxHp) : 0;
}

internal static class PersonalProfile
{
    internal static string Encode(PersonalRun? run) =>
        run==null?"-":Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(run));

    internal static PersonalRun? DecodeActor(string encoded,out GuestSessionState? session)
    {
        session=null;
        if(encoded=="-")return null;
        var incoming=JsonSerializer.Deserialize<PersonalRun>(Convert.FromBase64String(encoded));
        if(incoming==null || incoming.Session is {Valid:false})return null;
        if(incoming.ResumeSeconds is double t && !PresenceWire.ValidTime(t) ||
           incoming.ResumeCooldowns!=null && (incoming.ResumeSeconds==null || !ActiveCooldown.Read(incoming.ResumeCooldowns,out _)))return null;
        var durable=incoming with {Session=null};
        if(!Valid(durable))return null;
        session=incoming.Session;
        return durable;
    }

    internal static bool Resource(string? id) =>
        id is {Length:>0 and <=128} && id.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static bool Valid(PersonalRun? p) => p is {Session:null,Cells:>=0 and <=100000000,Gold:>=0 and <=100000000,Fragments:>=0 and <=3,Gear:{Length:<=8}} &&
        (p.PendingTier==null || p.PendingTier=="QuarterUp" && p.Fragments==0 || DeferredScrollBook.Eligible(p.PendingTier)) &&
        (p.Tiers==null || p.Tiers.IsValid) && (p.Flask==null || p.Flask.Valid) &&
        (p.Talisman==null || p.Talisman.Valid(Resource)) &&
        (p.TradeMark==null || PersonalChannel.Hex(p.TradeMark,32)) &&
        p.Gear.All(ValidGear);

    internal static bool ValidGear(PersonalGear? g) =>
        g is {Level:>=0 and <=200,Slot:>=-16 and <=64,Affixes:{Length:<=16}} &&
        Resource(g.Id) && g.Affixes.All(Resource);

    internal static bool AwaitingTrade(PersonalRun incoming,string? current,string? seal) =>
        Valid(incoming) && incoming.TradeMark is {} mark && mark!=current && mark==seal;

    internal static PersonalRun Merge(PersonalRun? previous,PersonalRun update,bool pointAccepted) =>
        update with {
            Gear=previous is {Gear.Length:>0} && update.Gear.Length==0 ? previous.Gear : update.Gear,
            Tiers=PersonalTierSnapshot.MostProgress(previous?.Tiers,update.Tiers),
            ReturnPoint=pointAccepted && update.ReturnPoint!=null ? update.ReturnPoint : previous?.ReturnPoint
        };
}

// Wire fields are also read from the host's serialized trade previews.
internal sealed record TradeView(string Id,int Partner,string Phase,TradeMode Mode,
    string Hash="-",PersonalGear? Own=null,PersonalGear? Other=null,string? Before=null,
    FlaskStock? Stock=null,int Delta=0)
{
    internal bool ValidFor(int player) =>
        PersonalChannel.Hex(Id,32) && Partner is >=1 and <=PartyLimits.MaxPlayers && player!=Partner &&
        Enum.IsDefined(Mode) && Delta is >=-1 and <=1 && Stock is not {Valid:false} &&
        (Own==null || PersonalProfile.ValidGear(Own)) && (Other==null || PersonalProfile.ValidGear(Other)) &&
        Phase is "invite" or "waiting" or "confirm" or "cancel" or "done" &&
        (Phase!="confirm" || PersonalChannel.Hex(Hash,24) && PersonalChannel.Hex(Before,64));
}
