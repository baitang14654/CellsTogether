using System.Globalization;

namespace DeadCellsMultiplayerMod;

// A visual id is scoped to a player and a room, never a native pointer.
// The new attack marker is paired only with the immediately following
// Queen prepare. The existing cue still carries the release geometry.
internal enum QueenObject { Grenade=1, Turret=2, Pet=3, Owl=4, PetMob=5 }
internal readonly record struct QueenPick(int Peer,int Visual,QueenObject Kind)
{
    internal const string Prefix="@qpick:";
    internal string Skill=>Kind switch
    {
        QueenObject.Grenade=>"disableGrenade",QueenObject.Turret=>"destroyTurret",
        QueenObject.Pet or QueenObject.Owl or QueenObject.PetMob=>"killPet",_=>""
    };
    internal bool Valid=>Peer is >=1 and <=PartyLimits.MaxPlayers && Visual is >0 and <=10000000 && Skill.Length>0;
    internal int? Pack()=>Valid?0x20000000|((int)Kind<<26)|((Peer-1)<<24)|Visual:null;
    internal static bool Read(int? marker,string skill,int owner,out QueenPick pick)=>
        ReadVisual(marker,skill,out pick) && pick.Peer!=owner;

    // An owner can also point to its own published visual. This is
    // accepted from a dated boss cue only, never from an item offer.
    internal static bool ReadVisual(int? marker,string skill,out QueenPick pick)
    {
        pick=default;
        if(marker is not int value || value<0x20000000 || value>=0x40000000)return false;
        pick=new(((value>>24)&3)+1,value&0xffffff,(QueenObject)((value>>26)&7));
        return pick.Skill==skill && pick.Pack()==marker;
    }
}

internal readonly record struct QueenProp(long Run,long Epoch,int Owner,int Generation,int Boss,
    int Serial,QueenPick Pick,int Packed,int Heading,bool Touching,int Guard,int Anchor)
{
    internal string Wire=>FormattableString.Invariant(
        $"qprop|{Run}|{Epoch}|{Owner}|{Generation}|{Boss}|{Serial}|{Pick.Pack()}|{Packed}|{Heading+1}|{(Touching?1:0)}|{Guard}|{Anchor}");
    internal static bool Read(string[] p,long run,CombatSeat seat,int boss,int sender,out QueenProp prop)
    {
        prop=default;
        if(p.Length!=13 || p[0]!="qprop" || run<=0 || seat.Epoch<=0 || !seat.Contains(seat.Owner) ||
           !seat.Contains(sender) || sender==seat.Owner || boss is <=0 or >10000000 ||
           p[1]!=run.ToString(CultureInfo.InvariantCulture) || p[2]!=seat.Epoch.ToString(CultureInfo.InvariantCulture) ||
           !Number(3,out int owner) || owner!=seat.Owner || !Number(4,out int gen) || gen<=0 ||
           gen!=seat.World.Generation || !Number(5,out int id) || id!=boss ||
           !Number(6,out int serial) || serial is <=0 or >10000000 || !Number(7,out int mark) ||
           !Number(8,out int at) || at<(1<<29) || !Number(9,out int dir) || dir>2 ||
           !Number(10,out int touch) || touch>1 || !Number(11,out int guard) || guard>10000000 ||
           !Number(12,out int spot) || spot<(1<<30))return false;
        var skill=((mark>>26)&7) switch{1=>"disableGrenade",2=>"destroyTurret",_=>"killPet"};
        if(!QueenPick.Read(mark,skill,owner,out var pick) || pick.Peer!=sender ||
           pick.Kind!=QueenObject.Owl && at<(1<<30) ||
           pick.Kind==QueenObject.Owl && (at<(1<<29) || at>=0x30000000) ||
           (pick.Kind!=QueenObject.Grenade && dir!=1) ||
           (pick.Kind==QueenObject.Grenade && guard==0 && (dir==1 || touch!=1)))return false;
        prop=new(run,seat.Epoch,owner,gen,id,serial,pick,at,dir-1,touch!=0,guard,spot);
        return true;
        bool Number(int i,out int value)=>int.TryParse(p[i],NumberStyles.None,CultureInfo.InvariantCulture,out value);
    }

    // #8748 PC110..295 accepts a tower on the opposite side, nearer to
    // the Queen, or separated from the victim by at least props.distance.
    internal static bool Turret(QueenPoint boss,QueenPoint hero,QueenPoint tower,double distance)
    {
        static double Dist(QueenPoint a,QueenPoint b)
        {
            double x=a.X-b.X,y=a.Y-b.Y;
            return x*x+y*y;
        }
        return (boss.X>tower.X)!=(boss.X>hero.X) || Dist(boss,tower)<Dist(boss,hero) ||
            distance is >=0 and <=96 && Dist(hero,tower)>=Math.Pow(distance*24,2);
    }
}
