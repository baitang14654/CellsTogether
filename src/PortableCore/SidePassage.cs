namespace DeadCellsMultiplayerMod;

// v35 ChallengeManager.success destroys the entrance on the dormant parent.
// Taking the chest can also destroy the return portal in one's own rift.
internal static class SidePassage
{
    internal static bool IsRift(string? from,string? to)=>from=="Challenge" || to=="Challenge";
    internal static bool SharePortal(string action,string? from,string? to)=>
        action=="show" || action=="close" && !IsRift(from,to);

    // The public identity is one reward per rift. The contact test must still
    // use the actual (possibly bouncing) item, never the sentinel (-1,-1).
    internal static bool RiftScroll(string area,string type,bool dynamic,int x,int y)=>
        area=="Challenge" && type=="scroll" && dynamic && x==-1 && y==-1;

    // A parked TriggeredDoor is not ticking its switches or encounter.
    // Its stale baseline must never close a live explorer's route.
    internal static bool PublishTrigger(bool parked,bool broken,bool locked,bool open,bool collector) =>
        broken || !collector && (!parked || open && !locked);

    internal static bool EarnedChallenge(bool vanillaChallenge,bool arrival,bool locked,int state)=>
        vanillaChallenge && !arrival && !locked && state==1;
}
