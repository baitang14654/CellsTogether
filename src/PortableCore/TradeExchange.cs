namespace DeadCellsMultiplayerMod;

// These records are also the room save format. Older slots may lack a flask
// count. Never infer charges from an empty field or raise anyone's capacity.
internal sealed record PersonalGear(string Id,int Level,int Slot,bool Backpack,string[] Affixes)
{
    internal string UpgradeSuffix()=>Affixes.Contains("Legendary") ? "-L" :
        Affixes.Count(a=>a=="QualityUp") switch {0=>"",1=>"+",2=>"++",3=>"-S",_=>"-??"};
}
internal sealed record PersonalRun(int Gold,PersonalGear[] Gear,JoinReturnPoint? ReturnPoint=null,
    PersonalTierSnapshot? Tiers=null,string? TradeMark=null,int Cells=0,FlaskStock? Flask=null,int Fragments=0,string? PendingTier=null,
    PersonalTalisman? Talisman=null)
{
    // Sent only inside the validated actor state/load envelopes. The
    // receiver detaches this field before validating any durable profile.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GuestSessionState? Session {get;init;}
    // Only present on actorLoad. Kept out of trade hashes and gear uploads.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? ResumeSeconds {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ResumeCooldowns {get;init;}
}

internal sealed record FlaskStock(int Count,int Max)
{
    public bool Valid => Max is >=0 and <=99 && Count>=0 && Count<=Max;
}

internal enum TradeMode { Swap, Gift, Flask }

internal sealed record TradeExchange(PersonalRun Left,PersonalRun Right,PersonalGear? ToLeft,PersonalGear? ToRight)
{
    // The host may have saved its native inventory just before the process
    // stopped, leaving an older room journal behind. Legacy gift plans append
    // the hand to the array even when a skill or backpack comes after it in
    // EquippedSlots. Match only this already-applied post-image by contents.
    // Pending offers and pre-image digests still use their original order.
    internal static bool MatchesAppliedGear(PersonalRun live,PersonalRun journal)
    {
        if(live.Gear.Length!=journal.Gear.Length || live.Gear.Length>8)return false;
        int used=0;
        foreach(var expected in journal.Gear)
        {
            int i=0;
            for(;i<live.Gear.Length;i++)
            {
                var row=live.Gear[i];
                if((used&(1<<i))!=0 || row.Id!=expected.Id || row.Level!=expected.Level ||
                   row.Slot!=expected.Slot || row.Backpack!=expected.Backpack ||
                   !row.Affixes.SequenceEqual(expected.Affixes,StringComparer.Ordinal))continue;
                used|=1<<i;
                break;
            }
            if(i==live.Gear.Length)return false;
        }
        return true;
    }

    // The host takes both inventories from the same room slot. A proposer
    // picks a token, never an item definition, charge count or destination.
    internal static TradeExchange? Plan(TradeMode mode,string id,PersonalRun left,PersonalRun right,
        PersonalGear? give,PersonalGear? receive,Func<PersonalGear,int> family)
    {
        if (mode==TradeMode.Flask)
        {
            if (give!=null || receive!=null || left.Flask is not {Valid:true,Count:>0} a ||
                right.Flask is not {Valid:true} b || b.Count>=b.Max) return null;
            return new(left with {TradeMark=id,Flask=a with {Count=a.Count-1}},
                right with {TradeMark=id,Flask=b with {Count=b.Count+1}},null,null);
        }
        if (give==null || !left.Gear.Contains(give) || family(give) is not (1 or 2 or >=10)) return null;
        // A guest's saved rows have no native pairedItem pointer. Never
        // infer a spare hand from an unrecognized or non-tradeable family.
        if(left.Gear.Any(g=>family(g)<0) || right.Gear.Any(g=>family(g)<0))return null;
        int source=Array.IndexOf(left.Gear,give);
        var l=left.Gear.ToArray();
        PersonalGear[] r;
        PersonalGear incoming;
        PersonalGear? back=null;
        if (mode==TradeMode.Swap && receive!=null)
        {
            int other=Array.IndexOf(right.Gear,receive);
            if (other<0 || family(receive)!=family(give)) return null;
            r=right.Gear.ToArray();
            r[other]=incoming=give with {Slot=receive.Slot,Backpack=receive.Backpack};
            l[source]=back=receive with {Slot=give.Slot,Backpack=give.Backpack};
        }
        else if (mode==TradeMode.Gift && receive==null && right.Gear.Length<8)
        {
            // A regular weapon and an item from the backpack can each fill
            // a free weapon hand. Skills share the two active slots.
            bool weapon=family(give) is 1 or 2;
            bool Busy(int slot)=>right.Gear.Any(g=>!g.Backpack && g.Slot==slot &&
                (family(g) is 1 or 2)==weapon);
            int free=!Busy(0)?0:!Busy(1)?1:-1;
            if(free<0)return null;
            incoming=give with {Slot=free,Backpack=false};
            l=l.Where((_,index)=>index!=source).ToArray();
            // Match CapturePersonalRun's stable order by slot. A weapon is
            // enumerated before an active in the same slot, even with a bag.
            r=weapon ? [incoming,..right.Gear] : [..right.Gear,incoming];
            r=r.OrderBy(g=>g.Slot).ToArray();
        }
        else return null;
        return new(left with {Gear=l,TradeMark=id},right with {Gear=r,TradeMark=id},back,incoming);
    }
}
