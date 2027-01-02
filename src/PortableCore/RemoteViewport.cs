using System;
namespace DeadCellsMultiplayerMod;

// Off-screen simulation is relative to each live explorer, not to P1's
// camera. This gate never grants aggro, changes a camera or settles a hit.
internal static class RemoteViewport
{
    internal const double X=24*32, Y=24*18;
    internal static bool Covers(double dx,double dy,bool pickup) =>
        Math.Abs(dx)<=(pickup?24*16:X) && Math.Abs(dy)<=(pickup?24*12:Y);

    internal static bool Admits(bool active,bool sameGrid,long lease,int peer,int self,CombatSeat? seat) =>
        active && sameGrid && lease>0 && peer is >=1 and <=PartyLimits.MaxPlayers && peer!=self &&
        (self==1 || seat!=null && seat.Contains(self) && seat.Contains(peer) &&
            (seat.Owner==self || seat.MotionOwner==self));

    internal static int HoldMs(int actors,int budget) =>
        Math.Clamp(80+Math.Max(1,(actors+Math.Max(budget,1)-1)/Math.Max(budget,1))*55,400,1150);
}
