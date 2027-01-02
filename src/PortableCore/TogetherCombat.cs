namespace DeadCellsMultiplayerMod;

internal static class TogetherCombat
{
    public static int ShieldDamage(int before,int after) => Math.Max(0,before-Math.Max(0,after));

    public static int ApplyShieldDamage(int current,double delta) =>
        double.IsFinite(delta) && delta>0 && current>0 ? current-(int)Math.Min(current,delta) : current;

    public static int ResolvedShieldDamage(int before,int after,int inflicted) =>
        Math.Clamp(Math.Max(ShieldDamage(before,after),inflicted),0,Math.Max(0,before));

    // Compare candidates in pixels. A modest retention advantage limits turning
    // while an attacker gets priority for a short time, regardless of player id.
    public static double ThreatScore(double dx,double dy,bool retained,bool recentHit) =>
        Math.Sqrt(dx*dx+dy*dy*2.25) - (retained?36:0) - (recentHit?96:0);

    public static bool CanRestoreControls(bool downed,bool transitioning,bool paused,bool cinematic,
        bool scroll,bool perks) => !(downed || transitioning || paused || cinematic || scroll || perks);

    public static bool WaitingOnPerks(bool local,IReadOnlyDictionary<int,long> remote,ISet<int> online,long now) =>
        local || remote.Any(kv=>online.Contains(kv.Key) && kv.Value>now);

    public static bool AirPose(string group) =>
        group.StartsWith("jump",StringComparison.OrdinalIgnoreCase) ||
        group.StartsWith("fall",StringComparison.OrdinalIgnoreCase) ||
        group.StartsWith("air",StringComparison.OrdinalIgnoreCase);

    public static string GroundPose(string group,long stillY,bool moving) =>
        stillY >= 160 && AirPose(group) ? (moving ? "run" : "idle") : group;
}

internal sealed class PeerMovement
{
    private double x,y;
    private long lastY,lastX;
    private int steps,direction;
    private bool initialized;
    public void Observe(double px,double py,long now)
    {
        if(!double.IsFinite(px) || !double.IsFinite(py))return;
        bool vertical=!initialized || Math.Abs(py-y)>=0.8;
        if(vertical){lastY=now;y=py;steps=0;}
        double distance=Math.Abs(px-x);
        if(!initialized || distance>=0.8)
        {
            int dir=Math.Sign(px-x);
            steps=vertical || distance>24 || now-lastX>150 ? 0 :
                dir==direction ? Math.Min(steps+1,3) : 1;
            direction=dir;
            lastX=now;
            x=px;
        }
        initialized=true;
    }
    // Position and art travel independently after a room switch. A warp or
    // a single correction is not evidence that a new body is walking.
    public bool Walking(long now) => steps>=3 && now-lastX is >=0 and <120 && now-lastY>=160;
    public string Resolve(string group,long now) =>
        initialized ? TogetherCombat.GroundPose(group,now-lastY,now-lastX < 120) : group;
}
