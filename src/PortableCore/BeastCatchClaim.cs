namespace DeadCellsMultiplayerMod;

// Granted only by a host @oldcc:grab or its accepted replay. At #29407
// the asynchronous animation callback must not follow a later AI retarget.
internal sealed class BeastCatchClaim(long actor,CombatSeat? seat,long lease,int boss,
    int target,int local,long sequence,bool authored)
{
    internal long Sequence=>sequence;
    internal int Target=>target;
    private bool spent;

    internal bool Take(long run,CombatSeat? group,long currentLease,int index,int player,bool owns)
    {
        if(spent)return false;
        spent=true;
        return target==local && player==local && actor>0 && actor==run && sequence>0 &&
            index==boss && boss>0 && lease>0 && lease==currentLease &&
            seat is {Epoch:>0,Count:>=2} && seat==group && seat.Contains(local) &&
            seat.Contains(seat.Owner) && (local==seat.Owner)==authored && authored==owns;
    }
}
