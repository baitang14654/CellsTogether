using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Membership is separate from interest-filtered state/delta packets. ID 0 is
// never a real mob. A complete empty roster is just as meaningful as a full one.
internal sealed record MobRosterManifest(int IssuedThrough,HashSet<int> Present)
{
    public const int MaxCount=4096;

    internal static string? Encode(int issuedThrough,IEnumerable<int> ids)
    {
        if (issuedThrough<0) return null;
        var sorted=ids.Distinct().Order().Take(MaxCount+1).ToArray();
        if (sorted.Length>MaxCount || sorted.Any(i=>i<=0 || i>issuedThrough)) return null;
        return issuedThrough.ToString(CultureInfo.InvariantCulture)+";"+
            string.Join(",",sorted.Select(i=>i.ToString(CultureInfo.InvariantCulture)));
    }

    internal static bool TryRead(string s,out MobRosterManifest? value)
    {
        value=null;
        int split=s.IndexOf(';');
        if (split<=0 || !int.TryParse(s.AsSpan(0,split),NumberStyles.None,CultureInfo.InvariantCulture,out int through)) return false;
        var seen=new HashSet<int>();
        if (split+1<s.Length)
        {
            var ids=s[(split+1)..].Split(',');
            if (ids.Length>MaxCount) return false;
            foreach(var id in ids)
                if(!int.TryParse(id,NumberStyles.None,CultureInfo.InvariantCulture,out int i) ||
                    i<=0 || i>through || !seen.Add(i)) return false;
        }
        value=new(through,seen);
        return true;
    }
}

internal sealed class MobRosterFence
{
    internal const long IntervalMs=1250;
    // A positive observation cannot be erased by a later burst. Keep the
    // union of presence for two consecutive periods, not two arbitrary packets.
    private sealed class Window(int through,long start)
    {
        internal readonly int FirstThrough=through;
        internal readonly long Start=start;
        internal readonly HashSet<int> Seen=[];
        internal bool Usable=true;

        internal void Include(HashSet<int> sample)
        {
            if(!Usable)return;
            foreach(int id in sample)
                if(Seen.Add(id) && Seen.Count>2*MobRosterManifest.MaxCount)
                {Usable=false;Seen.Clear();break;} // uncertain: never dispose
        }
    }
    private Window? previous,current;
    private long last;
    internal MobRosterManifest? Latest {get;private set;}
    internal bool Confirmed=>previous is {Usable:true} && current is {Usable:true};

    internal bool Observe(MobRosterManifest roster,long now)
    {
        if(Latest is {} latest && (roster.IssuedThrough<latest.IssuedThrough || now<last))return false;
        if(current==null || now-current.Start>=IntervalMs)
        {
            previous=current;
            current=new(roster.IssuedThrough,now);
        }
        current.Include(roster.Present);
        last=now;
        Latest=roster;
        return true;
    }

    internal bool Absent(int id)=>id>0 && previous is {Usable:true} a && current is {Usable:true} b &&
        id<=a.FirstThrough && !a.Seen.Contains(id) && !b.Seen.Contains(id);

    internal void Clear()
    {
        previous=current=null;
        Latest=null;
        last=0;
    }
}

// For an unbound local actor prove that the identical native pointer AND UID
// stayed unbound across an entire period of complete host/local membership.
// An incomplete roster, a temporarily missing actor or clock reversal breaks proof.
internal sealed class PersistentRosterMembers<T> where T:notnull
{
    private HashSet<T>? cohort;
    private long since,last;
    internal static readonly IReadOnlyCollection<T> None=Array.Empty<T>();

    internal IReadOnlyCollection<T> Observe(bool complete,long now,IReadOnlyCollection<T> sample)
    {
        if(!complete || sample.Count>MobRosterManifest.MaxCount || cohort!=null && now<last)
        {Clear();return None;}
        last=now;
        if(cohort==null){cohort=new(sample);since=now;return None;}
        cohort.IntersectWith(sample);
        if(now-since<MobRosterFence.IntervalMs)return None;
        var result=cohort;
        cohort=new(sample);
        since=now;
        return result;
    }
    internal void Clear(){cohort=null;since=last=0;}
}
