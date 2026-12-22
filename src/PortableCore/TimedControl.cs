namespace DeadCellsMultiplayerMod;

// Mob.onAffectChange, vanilla 35. Only time-limited combat controls belong here.
// In particular EliteSleep (33), invulnerability and script locks are never client input.
internal static class TimedControl
{
    internal static bool Supports(int id)=>id is 8 or 15 or 23 or 46;
    internal static bool Valid(int id,double seconds)=>Supports(id) && double.IsFinite(seconds) && seconds>0 && seconds<=12;
    internal static double Remaining(string payload,int id)
    {
        if(!Supports(id))return 0;
        var prefix=id.ToString(System.Globalization.CultureInfo.InvariantCulture)+":";
        foreach(var part in payload.Split('.'))
            if(part.StartsWith(prefix,StringComparison.Ordinal) &&
               int.TryParse(part.AsSpan(prefix.Length),System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture,out var ms) && ms is >0 and <=12000)
                return ms/1000.0;
        return 0;
    }

    // Entity.minTimeAffect raises the lower bound. multiplyAffect scales existing
    // frames without applying resistance a second time or extending a shorter timer.
    internal static double ResumeFactor(int id,double current,long remainingMs)
    {
        if(!double.IsFinite(current) || current<=0 || current>(id==5?2:12) ||
           (id!=5 && !Supports(id)))return 1;
        return Math.Clamp(remainingMs/(1000.0*current),0,1);
    }

    internal static bool InReach(double x,double y,double originX,double originY,int px,int py) =>
        CoopCombatScopeRules.MayConsiderBranchIntent(x,y,px,py,24) &&
        Math.Abs(x-originX)<=17*24 && Math.Abs(y-originY)<=10*24;
}
