using System;
using System.Globalization;

namespace DeadCellsMultiplayerMod;

// This is a direction fence for room setup, not the complete routing table.
// RUNREADY and COOPID travel both ways. Handshakes, FM and combat traffic
// have their own peer, connection and generation checks in NetNode.
internal static class RoomControl
{
    internal static bool Accepts(bool isHost,ReadOnlySpan<char> line)
    {
        int end=line.IndexOf('|');
        if(end<=0)return true;
        ReadOnlySpan<char> tag=line[..end];
        return tag switch
        {
            "RUNACK" or "RUNQUEUED" or "LSEEDREQ" or "LGRAPHREQ" or "WRECIPEREQ"=>isHost,
            "RUNCOMMIT" or "RUNEXEC" or "RUNCANCEL" or "SEED" or "RESTART" or "GEN" or
            "HXSYNC" or "BOSSRUNE" or "HPMULT" or "LDESC" or "LSEED" or "LGRAPH" or "WRECIPE"=>!isHost,
            _=>!isHost || !(tag.Equals("LAUNCHMODE",StringComparison.OrdinalIgnoreCase) ||
                            tag.Equals("CGDATA",StringComparison.OrdinalIgnoreCase))
        };
    }
}

internal enum LifeClass { Ordinary, Elite, Boss }

// Zero means follow the number of present players. An explicit 1.00 is
// distinct from default. Ratios are final multiples of the native maximum.
internal readonly record struct RoomHealth(double Mobs,double Bosses,double Elites=0,int FirePercent=0,long Revision=0)
{
    internal const double Min=.25, Max=8;
    // The manual setting is still capped at 8x. Automatic elite and boss
    // health follows the existing +2x per additional participant curve.
    internal const double MaxAutomaticBoss=1+2*(PartyLimits.MaxPlayers-1);
    internal static RoomHealth FromPreferences(double mobs,double bosses) =>
        new(mobs==1?0:mobs,bosses==1?0:bosses);

    internal static double Automatic(LifeClass kind,int players) =>
        1+(Math.Clamp(players,1,PartyLimits.MaxPlayers)-1)*(kind==LifeClass.Ordinary?.25:2.0);
    internal double Override(LifeClass kind)=>kind switch
    {
        LifeClass.Elite=>Elites, LifeClass.Boss=>Bosses,_=>Mobs
    };
    internal double Factor(LifeClass kind,int players) =>
        Override(kind) is >0 and var v ? v : Automatic(kind,players);

    internal RoomHealth Set(LifeClass kind,double value)=>kind switch
    {
        LifeClass.Elite=>this with {Elites=value},LifeClass.Boss=>this with {Bosses=value},
        _=>this with {Mobs=value}
    };

    internal static bool Setting(string text,out double value) =>
        double.TryParse(text.Trim().Replace('，','.').Replace(',','.'),NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,out value) && InRange(value) && Math.Abs(value-Math.Round(value,2))<.000001;
    internal static bool InRange(double value)=>value==0 || value is >=Min and <=Max;
    internal bool Valid=>InRange(Mobs) && InRange(Elites) && InRange(Bosses) && FirePercent is >=0 and <=100 && Revision>=0;
    internal bool NewerThan(RoomHealth? old)=>Valid && (old==null || old.Value.Revision==0 || Revision>old.Value.Revision);
    internal string Payload=>FormattableString.Invariant($"v2|{Mobs:R}|{Elites:R}|{Bosses:R}|{FirePercent}|{Revision}");

    internal static bool TryRead(ReadOnlySpan<char> payload,out RoomHealth result)
    {
        result=default;
        if(payload.Length>120)return false;
        var p=payload.ToString().Split('|');
        static bool Value(string s,out double x)=>double.TryParse(s,NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,out x) && InRange(x);
        if(p.Length==2 && Value(p[0],out double first) && first>0 && Value(p[1],out double second) && second>0)
        {
            result=new(first,second);
            return true;
        }
        long revision=0;
        if(p.Length is not (5 or 6) || p[0]!="v2" || !Value(p[1],out var mobs) || !Value(p[2],out var elites) ||
           !Value(p[3],out var bosses) || !int.TryParse(p[4],NumberStyles.None,CultureInfo.InvariantCulture,out var fire) ||
           fire>100 || p.Length==6 && !long.TryParse(p[5],NumberStyles.None,CultureInfo.InvariantCulture,out revision))return false;
        result=new(mobs,bosses,elites,fire,revision);
        return true;
    }
}
