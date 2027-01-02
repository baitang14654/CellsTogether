namespace DeadCellsMultiplayerMod;

// One actual simulator's lowered Garden bridge. Rejoining P1 is the only permitted
// destination. No follower receipt, unchanged latch, spawn request or disk record.
internal sealed class BridgeHandoff
{
    private readonly object connection;
    private readonly long actor;
    private CombatSeat source;
    private CombatSeat? destination;
    private long first, next;
    private int attempts=2;

    private BridgeHandoff(object session,long run,CombatSeat seat)
    {connection=session;actor=run;source=seat;}

    internal static BridgeHandoff? Capture(object session,long actor,int peer,CombatSeat? seat,NativeWorldWitness here)
    {
        if(actor<=0 || peer is <2 or >PartyLimits.MaxPlayers || seat is not {Epoch:>0,MotionOwner:0} ||
           seat.Owner!=peer || !seat.Contains(peer) || seat.Contains(1) || !here.IsValid ||
           here.Map!="PurpleGarden" || here.Branch!=0 || !here.SameGrid(seat.World))return null;
        return new(session,actor,seat);
    }

    // Extra guests can join this simulator without replacing its native level.
    // Only a strict superset of the current guest roster preserves the proof.
    // The normal caller discards this instance on any false return.
    internal bool Change(CombatSeat? prior,CombatSeat? seat,long now)
    {
        if(destination!=null || prior!=source || seat is not {MotionOwner:0} ||
           seat.Epoch<=source.Epoch || !seat.World.SameGrid(source.World))return false;
        if(seat.Owner==source.Owner)
        {
            if((seat.Mask&~PartyLimits.GuestMask)!=0 || seat.Mask==source.Mask || (seat.Mask&source.Mask)!=source.Mask)
                return false;
            source=seat;
            return true;
        }
        if(seat.Owner!=1 || !seat.Contains(1) || !seat.Contains(source.Owner))return false;
        destination=seat;
        first=next=now;
        return true;
    }

    // Queue attribution is provisional. Only the same current simulator can
    // adopt a member's already authenticated input after its own native bridge
    // actually moved from raised to lowered. A follower receipt cannot qualify.
    internal bool MayAdopt(object session,long epoch,int peer,int sender,CombatSeat? seat,
        NativeWorldWitness here,long age)=>
        destination==null && age is >=0 and <2400 && sender is >=2 and <=PartyLimits.MaxPlayers && sender!=peer &&
        ReferenceEquals(connection,session) && actor==epoch && source.Owner==peer &&
        seat==source && source.Contains(sender) && source.World.SameGrid(here);

    internal bool Returning=>destination!=null;
    internal bool Active(object session,long epoch,int peer,CombatSeat? seat,NativeWorldWitness here,long now)=>
        destination!=null && attempts>0 && now>=first && now-first<6000 &&
        ReferenceEquals(connection,session) && actor==epoch && source.Owner==peer &&
        seat==destination && source.World.SameGrid(here);

    // The seat can precede P1's fresh world witness. Allow at most one retry,
    // separated by a whole normal heartbeat period.
    internal bool Due(NativeWorldWitness host,long now)
    {
        if(destination==null || attempts<=0 || now<next || now-first>=6000 ||
           !source.World.SameGrid(host))return false;
        attempts--;
        next=now+2000;
        return true;
    }
}
