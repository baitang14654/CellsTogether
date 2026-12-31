using dc.en.mob;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal CombatSeat? MedusaSeat(NetNode n,Medusa m)=>
        m is {destroyed:false,life:>0,isPlayingDeathAnim:false,_level:{destroyed:false} level} &&
        SameNativeProxy(level,me?._level) && !IsRecoveryBarrierBlocking(n) &&
        ListeningGroup(n,Environment.TickCount64) is {Epoch:>0,Count:>=2} seat &&
        seat.Contains(seat.Owner) && n.DrivesCombat==(n.id==seat.Owner) && MayMergeNativeWorld(n)
            ?seat:null;
}
