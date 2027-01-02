using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Issued uses the room host's monotonic clock. Guests echo it verbatim, never
// compare their clocks to it, and fail closed when the heartbeat goes quiet.
internal readonly record struct FireRule(long Run,long Revision,bool Enabled,long Issued,int Percent=25)
{
    internal const int Period=1200, Timeout=4200, EchoLimit=3000;
    internal string Encode()=>FormattableString.Invariant($"ffrule|{Run}|{Revision}|{(Enabled?1:0)}|{Issued}|{Percent}");
    internal bool Live(long run,long seen,long now)=>Enabled && Run==run && run>0 &&
        now>=seen && now-seen<Timeout;

    internal static FireRule? Read(string[] p,int sender,long run,FireRule previous)
    {
        if(sender!=1 || run<=0 || p.Length!=6 || p[0]!="ffrule" || !Number(p[1],out var r) || r!=run ||
           !Number(p[2],out var rev) || rev<1 || p[3] is not ("0" or "1") ||
           !Number(p[4],out var stamp) || stamp<=0 || !Number(p[5],out long pct) || pct is <1 or >100)return null;
        bool enabled=p[3]=="1";
        if(previous.Run==r && (rev<previous.Revision || stamp<previous.Issued ||
           rev==previous.Revision && (stamp==previous.Issued || enabled!=previous.Enabled || pct!=previous.Percent)))return null;
        return new(r,rev,enabled,stamp,(int)pct);
    }

    internal static bool Number(string v,out long n)=>long.TryParse(v,NumberStyles.None,CultureInfo.InvariantCulture,out n);
}

internal enum FireKind { Melee=1, Projectile=2, Blast=3 }

internal readonly record struct PartyHit(long Run,long Revision,long Seat,long Issued,int From,int To,
    long Serial,FireKind Kind,int Damage,int X,int Y)
{
    internal string Encode(bool delivery)=>FormattableString.Invariant(
        $"{(delivery?"ffhit":"ffask")}|{Run}|{Revision}|{Seat}|{Issued}|{From}|{To}|{Serial}|{(int)Kind}|{Damage}|{X}|{Y}");

    internal static PartyHit? Read(string[] p,bool host,int sender,int local,FireRule rule)
    {
        if(!rule.Enabled || p.Length!=12 || p[0]!=(host?"ffask":"ffhit"))return null;
        Span<long> v=stackalloc long[11];
        for(int i=0;i<v.Length;i++)if(!FireRule.Number(p[i+1],out v[i]))return null;
        if(v[0]!=rule.Run || v[1]!=rule.Revision || v[2]<=0 || v[3]<=0 ||
           v[4] is <1 or >PartyLimits.MaxPlayers || v[5] is <1 or >PartyLimits.MaxPlayers || v[4]==v[5] || v[6]<=0 ||
           v[7] is <1 or >3 || v[8] is <1 or >100000000 || v[9]>2000000 || v[10]>2000000 ||
           (host ? sender!=v[4] || sender==1 : sender!=1 || local!=v[5] || local==1))return null;
        return new(v[0],v[1],v[2],v[3],(int)v[4],(int)v[5],v[6],(FireKind)v[7],(int)v[8],(int)v[9],(int)v[10]);
    }

    internal bool Current(FireRule rule,long seat,int mask,long hostNow)=>
        rule.Enabled && Run==rule.Run && Revision==rule.Revision && Seat==seat && seat>0 &&
        From is >=1 and <=PartyLimits.MaxPlayers && To is >=1 and <=PartyLimits.MaxPlayers && From!=To && (mask&(1<<From))!=0 && (mask&(1<<To))!=0 &&
        Damage is >0 and <=100000000 && Serial>0 && Issued>0 && hostNow>=Issued &&
        hostNow-Issued<FireRule.EchoLimit;

    internal bool Near(double x,double y,int radius)=>Math.Abs(X-x)<=radius && Math.Abs(Y-y)<=radius;
}

// One window per directed pair. The host and the recipient have independent
// replay filters, including when a guest hits the host. The recipient alone
// rounds damage. Carry hundredths so many small hits add up to the same damage.
internal sealed class FireWindow
{
    private long seat,serial,start;
    private int count,remainder=50;
    internal bool Take(PartyHit h,long now)
    {
        if(h.Seat!=seat)
        {
            seat=h.Seat;
            serial=start=count=0;
            ResetFraction();
        }
        if(h.Serial<=serial)return false;
        serial=h.Serial;
        if(now-start>=1000){start=now;count=0;}
        return ++count<=64;
    }

    // curRally is an absolute recovery ceiling. Friendly fire grants no new
    // rally and should not erase the unspent recovery from an enemy hit.
    internal static double Rally(int life,double rally,int max,int loss)
    {
        if(loss>=life)return 1;
        return double.IsFinite(rally)?Math.Clamp(rally,life,Math.Max(life,max))-loss:life-loss;
    }

    internal int Scaled(int amount,int percent)
    {
        if(amount<=0 || percent is <1 or >100)return 0;
        long sum=(long)amount*percent+remainder;
        remainder=(int)(sum%100);
        return (int)(sum/100);
    }
    internal int Quarter(int amount)=>Scaled(amount,25);
    internal void ResetFraction()=>remainder=50;
}

internal static class PartyWeaponRules
{
    // #35238 stores the charge in frames at 30 Hz, even at 60 Hz simulation.
    internal static double HammerRatio(int frames,double seconds,bool instant)
    {
        if(instant)return 1;
        return seconds>0 && double.IsFinite(seconds)?Math.Clamp(frames/(30d*seconds),0,1):0;
    }

    // #35447: use the owner's money. No cap at the reference cost.
    internal static double RichBonus(int money,int count,double prct)=>
        money>0 && count>0 && double.IsFinite(prct) && prct>1?1+money/(double)count*(prct-1):1;

    // #35514: one cell always qualifies, two only toward the wall.
    internal static bool AgainstWall(bool near,bool far,int dir,double xr)=>
        near || far && (dir==1 && xr>=.4 || dir==-1 && xr<=.6);

    // #35307 uses the same slope and support flags as #3163. Do not call
    // getGroundYr across the native bridge, or treat a missing tile as air.
    internal static bool Airborne(int cell,int below,double floor,double xr,double yr,double dy,bool ignoreSlopes)
    {
        if(!double.IsFinite(floor+xr+yr+dy))return false;
        if((below&1)==0)return true;
        bool slope=(cell&512)!=0;
        if(slope && ((below&128)!=0 || yr!=1))floor=(cell&1024)!=0?xr:1-xr;
        return !(yr>=floor && dy==0 || slope && !ignoreSlopes && Math.Abs(dy)<.1);
    }

    // #35618 uses strict half health. #35708 includes the threshold.
    internal static bool LowTarget(double? fraction,double threshold,bool include) =>
        fraction is >0 && double.IsFinite(fraction.Value) && threshold is >0 and <=1 &&
        (include?fraction.Value<=threshold:fraction.Value<threshold);
}

internal static class PartyTrajectory
{
    // Intersect the actual swept segment with the player's box expanded by
    // the projectile radius. A bounding rectangle alone hits empty corners.
    internal static bool Crosses(double x,double y,double endX,double endY,double radius,
        double targetX,double feet,double halfWidth,double height)
    {
        if(!double.IsFinite(x+y+endX+endY+targetX+feet+halfWidth+height+radius) ||
           radius<0 || halfWidth<=0 || height<=0)return false;
        double enter=0,leave=1;
        bool Axis(double at,double delta,double low,double high)
        {
            if(Math.Abs(delta)<1e-6)return at>=low && at<=high;
            double a=(low-at)/delta,b=(high-at)/delta;
            enter=Math.Max(enter,Math.Min(a,b));
            leave=Math.Min(leave,Math.Max(a,b));
            return enter<=leave;
        }
        return Axis(x,endX-x,targetX-halfWidth-radius,targetX+halfWidth+radius) &&
            Axis(y,endY-y,feet-height-radius,feet+radius);
    }
}
