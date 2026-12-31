namespace DeadCellsMultiplayerMod;

// Called from the local hero update. The receiver re-applies its latest
// snapshot every frame, even between two identical network samples.
internal struct HeroPositionCadence
{
    private bool started;
    private string? map;
    private int facing;
    private double lastX,lastY,sentMs;

    internal bool Publish(double x,double y,int dir,string? level,double nowMs)
    {
        if(!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(nowMs))return false;
        if(started && nowMs>=sentMs && dir==facing && level==map)
        {
            double distance2=(x-lastX)*(x-lastX)+(y-lastY)*(y-lastY);
            // Correct even a stationary character regularly after a dropped
            // packet. Sending a new cell or turn must never wait on a timer.
            double elapsed=nowMs-sentMs;
            if(distance2<24*24 && elapsed<(distance2<.004 ? 100 : 14))return false;
        }
        started=true;
        lastX=x;
        lastY=y;
        facing=dir;
        map=level;
        sentMs=nowMs;
        return true;
    }
}
