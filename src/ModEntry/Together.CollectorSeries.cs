using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal CombatSeat? CollectorSeriesSeat(NetNode n,Collector c)=>
        c is {destroyed:false,life:>0,_level:{destroyed:false} level} &&
        SameNativeProxy(c,level.boss) && SameNativeProxy(level,me?._level) &&
        ListeningGroup(n,Environment.TickCount64) is {Epoch:>0,World.Map:"Observatory"} seat &&
        seat.Contains(seat.Owner) && n.DrivesCombat==(n.id==seat.Owner) && MayMergeNativeWorld(n)
        ? seat:null;
}
