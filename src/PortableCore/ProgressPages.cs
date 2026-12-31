namespace DeadCellsMultiplayerMod;

// Apply the whole snapshot or none. A delayed part can never roll an accepted
// version back. Parts can arrive out of order and duplicates are harmless.
internal sealed class ProgressPages
{
    private long version,complete;
    private int missing;
    private string?[] parts=[];
    public static IEnumerable<string> Encode(string data,long version,string header="book")
    {
        if (version<=0 || data.Length is 0 or >120000) yield break;
        int count=(data.Length+399)/400;
        for(int i=0;i<count;i++)
            yield return $"{header}|{version}|{i}|{count}|{data.Substring(400*i,Math.Min(400,data.Length-400*i))}";
    }

    // The caller verifies scope, tier or layout before handing us the full
    // envelope. These formats end in version | index | count | data.
    internal string? Read(string[] p,string expected="book",string? digest=null)
    {
        int length=expected switch
        {
            "book" or "wpage"=>5,
            "roster" or "restore" or "mobBranch" or "floorPage"=>7,
            _=>0
        };
        if (length==0 || p.Length!=length || p[0]!=expected ||
            !long.TryParse(p[^4],out long v) || v<=complete || v<version ||
            !int.TryParse(p[^3],out int i) || !int.TryParse(p[^2],out int count) || count is <1 or >300 ||
            i<0 || i>=count || p[^1].Length is 0 or >400) return null;
        // A digest-bound transfer may restart a damaged batch at the same version.
        if (v!=version || digest!=null && parts.Length!=count)
        { parts=new string?[count]; version=v; missing=count; }
        if (count!=parts.Length || parts[i]!=null) return null;
        parts[i]=p[^1];
        if (--missing!=0) return null;
        var data=string.Concat(parts);
        parts=[];
        if (digest!=null && !string.Equals(NativeWorldRecipe.Digest(data),digest,StringComparison.OrdinalIgnoreCase))
            return null;
        complete=v;
        return data;
    }
}
