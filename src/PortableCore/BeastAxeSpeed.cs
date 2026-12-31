namespace DeadCellsMultiplayerMod;

internal static class BeastAxeSpeed
{
    // One existing positive Int32 field. No float parsing or locale conversion.
    internal static int? Encode(double speed)=>speed is >=.001 and <=8
        ? BitConverter.SingleToInt32Bits((float)speed):null;
    internal static double? Read(int? value)
    {
        if(value is not >0)return null;
        float speed=BitConverter.Int32BitsToSingle(value.Value);
        return speed is >=.001f and <=8?speed:null;
    }
}

// #27635 sends the constructor one of six discrete angles. Keep the
// tiny integer code distinct from a speed and bound it to the direction.
internal static class BeastBoneArc
{
    internal static double? Read(int? code,int? dir)=> (code,dir) switch
    {
        (1555 or 1583 or 1611,1) or (1444 or 1416 or 1389,-1)
            =>(code.Value/1000d)*Math.PI,
        _=>null
    };

    internal static int? Encode(double angle)
    {
        if(!double.IsFinite(angle) || angle is <4 or >6)return null;
        int code=(int)Math.Round(angle*1000d/Math.PI);
        return Read(code,angle>1.5*Math.PI?1:-1) is {} exact &&
            Math.Abs(exact-angle)<1e-6?code:null;
    }
}
