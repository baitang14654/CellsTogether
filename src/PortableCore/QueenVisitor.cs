using System.Globalization;

namespace DeadCellsMultiplayerMod;

// The optional hit tail only classifies #8753's source. It has no
// power, damage, tag list, attack id or client-controlled counter.
internal enum QueenSource { None, Melee, Ranged, Other, Active, Pet, Grenade, Stomp, StompMelee, StompRanged }
internal readonly record struct QueenOrigin(long Run,long Epoch,int Owner,QueenSource Source)
{
    internal string Wire=>FormattableString.Invariant($"q.{Run}.{Epoch}.{Owner}.{(int)Source}");

    internal static QueenSource Read(string? token,long run,long epoch,int owner)
    {
        if(token is not {Length:>=9 and <=45} || !token.StartsWith("q.",StringComparison.Ordinal) ||
           run<=0 || epoch<=0 || owner is <1 or >PartyLimits.MaxPlayers)return default;
        var kind=(QueenSource)(token[^1]-'0');
        return kind is >=QueenSource.Melee and <=QueenSource.StompRanged &&
            token==new QueenOrigin(run,epoch,owner,kind).Wire?kind:default;
    }

    // #18523 can give #8753 one generic Hero melee credit even for a
    // ranged or equipment replay. The caller has verified the same phase,
    // memory, unique origin, source lease and actual HP loss.
    internal static bool Reconcile(QueenSource source,int prior,int seen,int meleeBefore,int meleeAfter,
        out bool undoMelee,out bool addCredit)
    {
        undoMelee=addCredit=false;
        if(source is QueenSource.None or QueenSource.Stomp || prior is <0 or int.MaxValue ||
           seen<prior || seen-prior>1 || meleeBefore<0 || meleeAfter<meleeBefore || meleeAfter-meleeBefore>1)
            return false;
        if(source is QueenSource.Melee or QueenSource.StompMelee)
        {
            if(prior!=meleeBefore || seen!=meleeAfter)return false;
        }
        else undoMelee=meleeAfter>meleeBefore;
        addCredit=seen==prior;
        return true;
    }

    internal static QueenSource Hero(bool t17,bool carrier,bool t14,bool t18,bool t29)=>
        t18?!t17?QueenSource.Stomp:carrier || t14?QueenSource.StompRanged:QueenSource.StompMelee:
        !t17?QueenSource.None:carrier || t14?QueenSource.Ranged:
        t29?QueenSource.Other:QueenSource.Melee;
}

internal enum QueenNotice { Swing=1, Block=2, Stomp=3 }

// The simulator owns the attack sequence. Only a guard contact carries
// one. The other two notices are single-use observations of a local
// weapon frame or a local #8792 early return.
internal readonly record struct QueenSignal(long Run,long Epoch,int Owner,int Generation,int Boss,
    int Peer,int Serial,QueenNotice Kind,int Guard,int Spot)
{
    private static readonly CultureInfo Locale=CultureInfo.InvariantCulture;
    internal string Wire=>FormattableString.Invariant(
        $"qact|{Run}|{Epoch}|{Owner}|{Generation}|{Boss}|{Peer}|{Serial}|{(int)Kind}|{Guard}|{Spot}");
    internal static bool Read(string[] fields,int sender,long run,CombatSeat seat,int id,out QueenSignal notice)
    {
        notice=default;
        if(fields.Length!=11 || fields[0]!="qact" || !seat.Contains(sender) || sender==seat.Owner ||
           !seat.Contains(seat.Owner) || run<=0 || seat.Epoch<=0 || seat.World.Generation<=0 ||
           id is <=0 or >10000000 || fields[1]!=run.ToString(Locale) || fields[2]!=seat.Epoch.ToString(Locale) ||
           fields[3]!=seat.Owner.ToString(Locale) || fields[4]!=seat.World.Generation.ToString(Locale) ||
           fields[5]!=id.ToString(Locale) || fields[6]!=sender.ToString(Locale) ||
           !Number(7,out int serial) || serial is <=0 or >10000000 || !Number(8,out int raw) || raw is <1 or >3 ||
           !Number(9,out int guard) || guard>10000000 || (raw==2)!=(guard>0) ||
           !Number(10,out int spot) || spot<(1<<30))return false;
        notice=new(run,seat.Epoch,seat.Owner,seat.World.Generation,id,sender,serial,(QueenNotice)raw,guard,spot);
        return true;
        bool Number(int i,out int value)=>int.TryParse(fields[i],NumberStyles.None,Locale,out value);
    }
}

internal sealed class QueenVisitBook
{
    private readonly int[] hits=new int[PartyLimits.Slots],signals=new int[PartyLimits.Slots];
    internal int Guard{get;private set;}
    private long armed;

    internal bool Credit(int player,int serial)=>Next(hits,player,serial);
    internal bool Notice(int player,int serial)=>Next(signals,player,serial);
    private static bool Next(int[] high,int player,int serial)
    {
        if(player is <1 or >PartyLimits.MaxPlayers || serial is <=0 or >10000000 || serial<=high[player])return false;
        high[player]=serial;
        return true;
    }

    internal void Arm(long seq,long now)
    {
        Guard=seq is >0 and <=10000000?(int)seq:0;
        armed=now;
    }
    internal bool Consume(int expected,long now)
    {
        if(Guard<=0 || Guard!=expected || now-armed is <0 or >3500)return false;
        Guard=0;
        return true;
    }

    // #8747 PC128-968. Rectangular boxes use half-open edges. When the
    // other shape is circular the rectangular test uses 75% of its radius.
    internal static bool InWeaponArea(double dx,double dy,double w,double h,bool circle,
        double radius,double height,bool rect)
    {
        if(!double.IsFinite(dx) || !double.IsFinite(dy) || !double.IsFinite(w) ||
           !double.IsFinite(h) || w<0 || h<0 || radius<0 || height<0)return false;
        if(!rect && circle)return dx*dx+dy*dy<=Math.Pow(radius+w*.5,2);
        double x=rect?radius+(circle?w*.375:w*.5):radius*.75+w*.5;
        double y=rect?height*.5+(circle?w*.375:h*.5):radius*.75+h*.5;
        return rect?dx>=-x && dx<x && dy>=-y && dy<y:dx>-x && dx<=x && dy>-y && dy<=y;
    }
}
