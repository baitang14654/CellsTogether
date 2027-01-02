using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Positive visual ids are unique only within one sender's current room.
// An empty origin keeps the original host-only q. orbit format.
internal readonly record struct QueenArrowId(int Peer,int Visual)
{
    internal bool Valid=>Peer is >=1 and <=PartyLimits.MaxPlayers && Visual is >0 and <=10000000;
    internal string Suffix=>this==default?"":FormattableString.Invariant($".{Peer}.{Visual}");
}

internal readonly record struct QueenArrow(long Run,long Epoch,int Owner,int Generation,int Boss,
    int Serial,QueenArrowId Source,int Token,int Heading,bool Heavy,int Point,int Anchor,bool HeroRadius=false)
{
    // Token 0 only reports #8746. It is never a capture, even with a
    // previous batch's visual id. A held arrow needs the live token.
    internal string Wire=>FormattableString.Invariant(
        $"qarrow|{Run}|{Epoch}|{Owner}|{Generation}|{Boss}|{Serial}|{Source.Peer}|{Source.Visual}|{Token}|{Heading+1}|{(Heavy?1:0)+(HeroRadius?2:0)}|{Point}|{Anchor}");

    internal static bool Read(string[] p,long run,CombatSeat seat,int boss,int sender,out QueenArrow arrow)
    {
        arrow=default;
        if(p.Length!=14 || p[0]!="qarrow" || run<=0 || seat.Epoch<=0 || !seat.Contains(seat.Owner) ||
           sender is <1 or >PartyLimits.MaxPlayers || sender==seat.Owner || !seat.Contains(sender) || boss is <=0 or >10000000 ||
           p[1]!=run.ToString(CultureInfo.InvariantCulture) || p[2]!=seat.Epoch.ToString(CultureInfo.InvariantCulture) ||
           !Num(3,out int owner) || owner!=seat.Owner || !Num(4,out int gen) || gen<=0 || gen!=seat.World.Generation ||
           !Num(5,out int id) || id!=boss || !Num(6,out int serial) || serial is <=0 or >10000000 ||
           !Num(7,out int peer) || peer!=sender || !Num(8,out int visual) || visual is <=0 or >10000000 ||
           !Num(9,out int token) || token>QueenBatch.MaxToken ||
           !Num(10,out int heading) || heading>2 || (token==0)==(heading==1) ||
           !Num(11,out int flags) || flags>3 || !Num(12,out int point) || point<(1<<30) ||
           !Num(13,out int anchor) || anchor<(1<<30))return false;
        arrow=new(run,seat.Epoch,owner,gen,id,serial,new(peer,visual),token,heading-1,(flags&1)!=0,point,anchor,(flags&2)!=0);
        return true;
        bool Num(int i,out int n)=>int.TryParse(p[i],NumberStyles.None,CultureInfo.InvariantCulture,out n);
    }

    internal bool Geometry(int w,int h,QueenPoint live,out QueenPoint at)
    {
        if(!QueenPoint.Read(Point,w,h,out at) || !QueenPoint.Read(Anchor,w,h,out var origin) ||
           !live.Inside(w,h) || Math.Abs(live.X-origin.X)>5*24 || Math.Abs(live.Y-origin.Y)>4*24)
            return false;
        return Token==0 ? Heading==(at.X>origin.X?-1:1) && Math.Abs(at.X-origin.X)<=48*24 &&
            Math.Abs(at.Y-origin.Y)<=24*24 :
            Heading==0 && Math.Abs(at.X-origin.X)<=16*24 && Math.Abs(at.Y-origin.Y)<=12*24;
    }
}
