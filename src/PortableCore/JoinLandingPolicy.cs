namespace DeadCellsMultiplayerMod;

internal sealed record JoinReturnPoint(NativeWorldWitness World,int X,int Y)
{
    internal bool ValidFor(int run)=>World.IsValid && World.Run==run && ValidCell(X,Y);
    internal static bool ValidCell(int x,int y)=>x is >0 and <50000 && y is >0 and <50000;
}

internal enum JoinLandingAction { Hold, Converge, Keep, RestoreOwn, MeetHost, Expired }

internal static class JoinLandingPolicy
{
    internal static JoinLandingAction Decide(
        bool expired, NativeWorldWitness here, NativeWorldWitness initial, NativeWorldWitness host,
        bool locallyReady, bool hostReady, bool personalKnown, JoinReturnPoint? old,
        bool ownCellSafe, bool hostCellSafe)
    {
        if(expired)return JoinLandingAction.Expired;
        if(!locallyReady || !hostReady || !here.IsValid || !host.IsValid)return JoinLandingAction.Hold;
        if(!here.SameGrid(host))return JoinLandingAction.Converge;
        if(!personalKnown)return JoinLandingAction.Hold;
        if(old?.ValidFor(host.Run)!=true)old=null;
        if(old!=null && old.World.SameGrid(host))
            return ownCellSafe?JoinLandingAction.RestoreOwn:JoinLandingAction.Keep;
        // No legacy coordinate: an already matching entry keeps its native spawn.
        // A genuinely different instance must wait for a newly witnessed host tile.
        if(old==null && initial.IsValid && initial.SameGrid(host))return JoinLandingAction.Keep;
        return hostCellSafe?JoinLandingAction.MeetHost:JoinLandingAction.Hold;
    }
}
