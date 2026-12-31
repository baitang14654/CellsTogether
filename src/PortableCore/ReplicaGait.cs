using System;
namespace DeadCellsMultiplayerMod;

// Count only distinct, in-order samples from the driver. Render interpolation
// and a local correction after a missed packet are not evidence of walking.
internal static class ReplicaGait
{
    internal static bool Moving(string payload) => payload.StartsWith("walk~",StringComparison.Ordinal)
        || payload.StartsWith("run~",StringComparison.Ordinal);
    internal static bool Passive(string group) => group is "idle" or "walk" or "run" or "rise" or "land" or "fall";

    internal static int Step(int previous,double frames,double x,double y,double dx,double dy,bool snap)
    {
        if(snap || !(frames is >0 and <=16) || !(Math.Abs(x) is >=0.22 and <40) ||
           !(Math.Abs(y)<=1.25) || !(Math.Abs(dy)<=0.045) || !(Math.Abs(dx)<0.26) ||
           Math.Abs(x)>frames*3.8+1 || x*dx < -0.004)return 0;
        return x>0 ? previous>0 ? 2 : 1 : previous<0 ? -2 : -1;
    }

    internal static bool InferWalk(string payload,int steps,double age) =>
        Math.Abs(steps)==2 && age is >=0 and <=12 &&
        (payload.Length==0 || payload.StartsWith("idle~",StringComparison.Ordinal));

    internal static bool Repair(bool moving,bool sameGroup,bool state,bool paused,int queued) =>
        moving && queued<=1 && (!sameGroup || state || paused);
}
