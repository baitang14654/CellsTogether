using System.Globalization;

namespace DeadCellsMultiplayerMod;

// @29952's origin is gone by the time @oldcc is sent. The regular
// MOBEVENT X/Y are the *landing*. Keep a quarter-pixel origin as well.
internal readonly record struct QueenPoint(double X,double Y)
{
    private const int Tag=1<<30;
    internal int? Pack()=>double.IsFinite(X) && double.IsFinite(Y) &&
        X is >=0 and <=8191.75 && Y is >=0 and <=8191.75
        ?Tag|((int)Math.Round(X*4)<<15)|(int)Math.Round(Y*4):null;

    internal bool Inside(int width,int height)=>width>0 && height>0 &&
        X>=0 && Y>=0 && X<width*24.0 && Y<height*24.0;

    internal static bool Read(int? data,int width,int height,out QueenPoint point)
    {
        point=default;
        if(data is not int bits || bits<Tag)return false;
        point=new(((bits>>15)&32767)*.25,(bits&32767)*.25);
        return point.Inside(width,height);
    }
    // An optional two-bit local variant fits alongside a 14+13 bit
    // arena position. Use the wider point for a larger custom arena.
    internal int? PackIndexed(int index)
    {
        if(index is <0 or >4 || Pack() is not int full)return null;
        int x=(full>>15)&32767,y=full&32767;
        return index==0 || x>16383 || y>8191 ? full :
            0x20000000|((index-1)<<27)|(x<<13)|y;
    }
    internal static bool ReadIndexed(int? data,int w,int h,out QueenPoint point,out int index)
    {
        index=0;
        if(data is >=0x20000000 and <0x40000000)
        {
            int key=data.Value;
            index=1+((key>>27)&3);
            data=0x40000000|(((key>>13)&16383)<<15)|(key&8191);
        }
        return Read(data,w,h,out point);
    }
}

internal readonly record struct QueenLanding(QueenPoint From,int Cx,int Cy,double Xr,int Line=0)
{
    internal static bool Recovery(int? data,int w,int h,double x,double y,int dir,out QueenLanding landing)
    {
        // #8757 returns at .25 when facing right, .75 otherwise. It
        // does not select an environmental reaction line like #29952.
        return Read(data,w,h,x,y,out landing) && landing.Line is 0 or 1 &&
            dir is -1 or 1 && landing.Xr==(dir==1?.25:.75);
    }
    internal static bool Read(int? data,int w,int h,double x,double y,out QueenLanding landing)
    {
        landing=default;
        if(!QueenPoint.ReadIndexed(data,w,h,out var from,out int line) || !new QueenPoint(x,y).Inside(w,h) ||
           Math.Abs(from.X-x)>48*24 || Math.Abs(from.Y-y)>24*24)return false;
        int cx=(int)(x/24),cy=(int)Math.Round(y/24)-1;
        double xr=x-cx*24<12?.25:.75;
        if(cy<0 || Math.Abs((cy+1)*24-y)>.25 || Math.Abs((cx+xr)*24-x)>.25)return false;
        landing=new(from,cx,cy,xr,line);
        return true;
    }
}

internal static class QueenReply
{
    internal const string Stop="@qstop:";
    internal const string Recovery="@qrecover";
    internal const string ShieldFury="@qshield";
    internal static bool ValidShieldLine(int? oneBased,int count)=>
        count is >0 and <=64 && oneBased is >0 && oneBased<=count;
    internal static bool Device(string name)=>
        name is "repelBullets" or "disableGrenade" or "destroyTurret" or "killPet";

    internal static bool Regular(string action) =>
        action is "ccStrongOvershield" or "ccStrongComboA" or "ccStrongComboB" or
            "firewave" or "dispelAOE" or "taunt" or "stompAnswer" or "removeRoot" or
            "parry" or "parryCounterAtk" or "shockWave";

    internal static bool Stage(string raw,string action) =>
        raw is Recovery or ShieldFury?true:
        raw.StartsWith(QueenPick.Prefix,StringComparison.Ordinal)?Device(raw[QueenPick.Prefix.Length..]):
        raw.StartsWith(Stop,StringComparison.Ordinal)?Device(raw[Stop.Length..]):
        (Regular(action) || action=="fallTp" || Device(action)) &&
        (raw=="@oldprep:"+action || raw==(action=="parry"?"@oldexec:":"@oldcc:")+action);
}

// @29935 reuses an incoming bullet. It is no longer the player's weapon,
// and has no enemy constructor of its own. The ordinary shot id carries
// motion and retirement. This cue binds one exact authorized batch.
internal readonly record struct QueenBatch(int Token,int Count)
{
    private const int Tag=0x15000000;
    internal const int Limit=64,MaxToken=0x1ffff;
    internal int? Pack()=>Token is >0 and <=MaxToken && Count is >=0 and <=Limit
        ?Tag|(Token<<7)|Count:null;
    internal static bool Read(int? value,out QueenBatch batch)
    {
        batch=default;
        if(value is not int bits || (bits>>24)!=(Tag>>24))return false;
        batch=new((bits>>7)&MaxToken,bits&127);
        return batch.Pack()==bits;
    }
}

internal readonly record struct QueenOrbit(long Run,long Seat,int Token,int Slot,int Delay,bool Heavy,
    QueenArrowId Source=default,int Arc=0,bool HeroRadius=false)
{
    internal double Remaining=>Delay/16.0;
    internal string Wire=>FormattableString.Invariant($"q.{Run}.{Seat}.{Token}.{Slot}.{Delay}.{(Heavy?1:0)}")+
        (Arc==0 && !HeroRadius?Source.Suffix:FormattableString.Invariant($".{Source.Peer}.{Source.Visual}.{Arc}"))+
        (HeroRadius?".1":"");
    internal bool Valid=>Run>0 && Seat>0 && Token is >0 and <=QueenBatch.MaxToken &&
        Slot is >=0 and <QueenBatch.Limit && Delay is >=0 and <=60*16*10 && (Source==default || Source.Valid) &&
        (Arc==0 || Heavy && Arc is >=1 and <=2767);

    internal bool BelongsTo(QueenBatch batch,int id,int owner,long run,long seat) =>
        Valid && batch.Pack()!=null && Token==batch.Token && run==Run && seat==Seat &&
        id is >=1 and <=10000000 && owner is >=1 and <=PartyLimits.MaxPlayers &&
        ShotLedger.BelongsTo(id,owner) && Source.Peer!=owner;

    // #8727 uses a fixed speed, multiplied by 1.5 for a heavy shot.
    // PC294 re-enables gravity. Check the signed initial vertical
    // component at 1/1024 precision, including on late first frames.
    internal double LaunchY(double dy)=>Arc==0?dy:(Arc-1384)/1024.0;
    internal bool Motion(double dx,double dy,int direction)
    {
        if(!Valid || direction is <-1 or >1 || !double.IsFinite(dx) || !double.IsFinite(dy) ||
           dx!=0 && Math.Sign(dx)!=direction)return false;
        double y=LaunchY(dy);
        return Math.Abs(dx*dx+y*y-(Heavy?1.8225:.81))<=.003 &&
            (Arc==0 || dy>=y-.002 && dy<=8 && (Delay==0 || Math.Abs(dy-y)<=.002));
    }

    internal static bool Read(string raw,out QueenOrbit turn)
    {
        turn=default;
        if(raw.Length is <13 or >80 || !raw.StartsWith("q.",StringComparison.Ordinal))return false;
        var p=raw.Split('.');
        static bool Number(string s,out int value)=>int.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out value);
        if(p.Length is not (7 or 9 or 10 or 11) || !long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out long run) ||
            !long.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out long seat) ||
            !Number(p[3],out int token) || !Number(p[4],out int slot) || !Number(p[5],out int delay) ||
            p[6] is not ("0" or "1"))return false;
        var source=default(QueenArrowId);
        int arc=0;
        if(p.Length>=9)
        {
            if(!Number(p[7],out int peer) || !Number(p[8],out int visual))return false;
            source=new(peer,visual);
            if(p.Length==9 && !source.Valid || p.Length>=10 && (!Number(p[9],out arc) || arc==0 && p.Length==10) ||
               p.Length==11 && p[10]!="1")return false;
        }
        turn=new(run,seat,token,slot,delay,p[6]=="1",source,arc,p.Length==11);
        return turn.Valid;
    }
}

// Each slot is consumed once, even when the local bullet has already
// hit a wall, has been parried or is waiting for a late gone packet.
internal sealed class QueenOrbitLedger
{
    private readonly Dictionary<int,(int Slot,int Delay,bool Heavy,QueenArrowId Source,int Arc,bool HeroRadius)> byId=new();
    private readonly HashSet<QueenArrowId> returned=new();
    private ulong seen;

    internal bool Accept(QueenOrbit orbit,QueenBatch batch,int id,int owner,long run,long seat,out bool spawn)
    {
        spawn=false;
        if(!orbit.BelongsTo(batch,id,owner,run,seat) || orbit.Slot>=batch.Count)return false;
        if(byId.TryGetValue(id,out var prev))
        {
            if(prev.Slot!=orbit.Slot || prev.Heavy!=orbit.Heavy || orbit.Delay>prev.Delay ||
               prev.Source!=orbit.Source || prev.Arc!=orbit.Arc || prev.HeroRadius!=orbit.HeroRadius)return false;
        }
        else
        {
            ulong bit=1UL<<orbit.Slot;
            if((seen&bit)!=0 || orbit.Source.Valid && !returned.Add(orbit.Source))return false;
            seen|=bit;
            spawn=true;
        }
        byId[id]=(orbit.Slot,orbit.Delay,orbit.Heavy,orbit.Source,orbit.Arc,orbit.HeroRadius);
        return true;
    }
}
