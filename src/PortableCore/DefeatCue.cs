using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Native terminal tryToPreventDeath implementations. Mid-fight transitions
// (e.g. Dooku, Servants) and the Collector have their own protocols.
internal readonly record struct DefeatCue(string Kind,int Entity)
{
    internal string Wire=>FormattableString.Invariant($"{Kind}:{Entity}");
    internal bool Supported=>Entity>0 && Kind is "Beholder" or "Behemoth" or "TimeKeeper" or "KingsHand"
        or "MamaTick" or "GardenerBoss" or "Death" or "DookuBeast" or "Queen" or "GiantDeath" or "GiantDeath4";

    internal static bool TryRead(string text,out DefeatCue cue)
    {
        cue=default;
        int sep=text.IndexOf(':');
        if(sep<=0 || text.Length>32 ||
           !int.TryParse(text.AsSpan(sep+1),NumberStyles.None,CultureInfo.InvariantCulture,out int id))return false;
        var parsed=new DefeatCue(text[..sep],id);
        if(!parsed.Supported)return false;
        cue=parsed;
        return true;
    }
}

// The authoritative death and the local animation's Entity.kill can arrive in
// either order. Only one call may enter native onDie, with the real kill owner.
internal sealed class DefeatPlayback
{
    internal bool LocalFinished {get;private set;}
    internal bool Confirmed {get;private set;}
    internal bool Committed {get;private set;}
    internal bool Finish(bool authoritative)
    {
        if(authoritative)Confirmed=true;
        else LocalFinished=true;
        if(!Confirmed||!LocalFinished||Committed)return false;
        return Committed=true;
    }
}
