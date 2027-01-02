namespace DeadCellsMultiplayerMod;

// The scheduled slot can be skipped by #27284. It is not the count of bullets
// seen so far. All surviving slots share the one attack created by #27282.
internal readonly record struct ServantArrow(int Cast,int Slot,int X16,int Y16,int Axis,int Bow)
{
    internal const int Max=12;
    internal double X=>X16/16.0;
    internal double Y=>Y16/16.0;
    internal double Angle=>(Axis&((1<<30)-1))/1e8-Math.PI;
    // #7231 uses the signed bow offset at the delayed release. The
    // archer can turn mid-volley without changing the aim of the shot.
    internal bool Down=>Bow is -5 or 5;
    internal bool Airborne=>Bow is not (-18 or 18);
    internal int Direction=>Down?-Math.Sign(Bow):Math.Sign(Bow);
    internal string Wire=>$"a.{Cast}.{Slot}.{X16}.{Y16}.{Axis}.{Bow}";

    internal static bool Parse(string text,out ServantArrow value)
    {
        value=default;
        if(text.Length is <20 or >50 || !text.StartsWith("a.",StringComparison.Ordinal))return false;
        var p=text.Split('.');
        if(p.Length!=7 || !int.TryParse(p[1],out int cast) || cast<=0 ||
           !int.TryParse(p[2],out int slot) || slot is <0 or >=Max ||
           !int.TryParse(p[3],out int x) || x is <0 or >16000000 ||
           !int.TryParse(p[4],out int y) || y is <0 or >16000000 ||
           !int.TryParse(p[5],out int axis) || !LighthouseCue.ReadAngle(axis,out _) ||
           !int.TryParse(p[6],out int bow) || bow is not (-28 or -18 or -5 or 5 or 18 or 28))return false;
        value=new(cast,slot,x,y,axis,bow);
        return text==value.Wire;
    }

    internal bool Launch(int id,ShotPoint p,string group,double dx,double dy,int w,int h)=>
        id is >0 and <=10000000 && ShotLedger.BelongsTo(id,1) && p is {Owner:>0,Kind:1} && group=="amazonArrow" &&
        Bow is (-28 or -18 or -5 or 5 or 18 or 28) && X>=0 && Y>=0 && X<24.0*w && Y<=24.0*h &&
        Math.Abs(p.X-X)<80 && Math.Abs(p.Y-Y)<80 &&
        Math.Abs(dx+.45*Math.Cos(Angle))<=.001 && Math.Abs(dy+.45*Math.Sin(Angle))<=.001;

    // Only the exact, just-launched native arrow can use the host's
    // first-step receipt. Stale tombstones must not prolong a projectile.
    internal bool AwaitFirstStep(string marker,long age,bool stepped) =>
        !stepped && age is >=0 and <=110 && Parse(marker,out var other) && other==this;

    // Admission remains strict. After admission the next simulation
    // update can follow an asset load, e.g. 328ms crossing a tower gate.
    // Keep one step only, expiring on either game or wall time.
    internal static bool StepPending(bool stepped,double elapsed,long age) =>
        !stepped && elapsed is >=0 and <=6 && age is >=0 and <=750;

    internal bool Take(int count,ref int used)
    {
        if(count is <=0 or >Max || Slot<0 || Slot>=count || (used&(1<<Slot))!=0)return false;
        used|=1<<Slot;
        return true;
    }
}
