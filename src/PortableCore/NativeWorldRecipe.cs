using System.Text.Json;

namespace DeadCellsMultiplayerMod;

internal sealed record NativeWorldGraph(string Map,int Seed,long Graph,string Digest,double PreGraphRand)
{
    internal bool IsValid()=>NativeWorldRecipe.Name(Map,64) && Graph>0 && Digest is {Length:64} &&
        Digest.All(char.IsAsciiHexDigit) && double.IsFinite(PreGraphRand) && System.Math.Abs(PreGraphRand)<=4294967296.0;
    internal bool Matches(long graph,string? hash)=>Graph==graph && string.Equals(Digest,hash,StringComparison.OrdinalIgnoreCase);
}

internal sealed record NativeWorldRoute(bool BankAppeared,string? BankEntrance,string? BankReplaced,
    string? Cursed,string? Incentivized,bool NextShopMimic)
{
    internal bool IsValid()=>new[]{BankEntrance,BankReplaced,Cursed,Incentivized}.All(x=>string.IsNullOrEmpty(x) || NativeWorldRecipe.Name(x,64));
}

// A bounded description of one host-authored native generation, not a save file.
// Every field concerns the shared environment. Never include Hero or User archive data.
internal sealed record NativeWorldRecipe(
    string Room, long Serial, int EntryRun, int Run, string Map, int Seed, ulong Layout,
    long Graph, string GraphDigest, double PreGraphRand, int BossCells, bool Custom, string[] Permanent,
    int[] LorePlan, Dictionary<string,int> Story, Dictionary<string,bool> Seen, NativeWorldGraph[]? Sides=null, Dictionary<string,int>? LoreDecisions=null, string[]? Unlocked=null, NativeWorldRoute? Route=null, int Content=0, string[]? Revealed=null)
{
    internal const int MaxWireChars=49152;
    internal static bool Name(string? key,int max=96)=>
        key is {Length:>0} && key.Length<=max &&
        key.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal bool IsValid() =>
        Name(Room,128) && Name(Map,64) && Serial>0 && EntryRun>0 && Run>0 &&
        Layout!=0 && Graph>0 && GraphDigest is {Length:64} && GraphDigest.All(char.IsAsciiHexDigit) && double.IsFinite(PreGraphRand) &&
        System.Math.Abs(PreGraphRand)<=4294967296.0 &&
        BossCells is >=0 and <=5 &&
        Permanent is {Length:<=512} && Permanent.All(x=>Name(x,128)) &&
        LorePlan is {Length:<=64} && LorePlan.All(x=>x is >=-1 and <=512) &&
        Story is {Count:<=256} && Story.All(x=>Name(x.Key,128)) &&
        Seen is {Count:<=256} && Seen.All(x=>Name(x.Key,128)) &&
        (Sides==null || Sides.Length<=8 && Sides.All(x=>x!=null && x.IsValid() && x.Map!=Map)) &&
        (LoreDecisions==null || LoreDecisions.Count<=256 && LoreDecisions.All(x=>Name(x.Key,160))) &&
        (Revealed==null || Revealed.Length<=1024 && Revealed.All(x=>Name(x,128)) &&
            (Unlocked==null || !Unlocked.Except(Revealed,StringComparer.Ordinal).Any())) &&
        (Unlocked==null || Unlocked.Length<=1024 && Unlocked.All(x=>Name(x,128))) && (Route?.IsValid()??true) && Content is >=0 and <=31;

    internal NativeWorldGraph? GraphFor(string map)=>
        Map==map ? new(Map,Seed,Graph,GraphDigest,PreGraphRand) : Sides?.LastOrDefault(g=>g.Map==map);

    internal bool Matches(string room,int run,string map,long after) =>
        Serial>after && Room==room && Map==map && (Run==run || EntryRun==run);

    internal bool IsFreshEntrance(string room,int run,long recipeFloor)=>
        Run==run && run>0 && recipeFloor>0 && Matches(room,run,"PrisonStart",recipeFloor);

    internal bool IsCellChange(NativeWorldRecipe? previous,NativeWorldWitness here)=>
        previous!=null && previous.Room==Room && Serial>previous.Serial && BossCells!=previous.BossCells &&
        here.IsValid && here.Branch==0 && Map=="PrisonStart" && Map==here.Map && previous.Map==Map &&
        previous.Run==Run && Run==here.Run && previous.Layout==here.Layout;

    internal static string Digest(string value)=>System.Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    internal bool MatchesGraph(long graph,string? hash)=>Graph==graph &&
        string.Equals(GraphDigest,hash,StringComparison.OrdinalIgnoreCase);

    internal static bool TrySelectLegacySides(string mainMap,IEnumerable<(string Map,int Seed)> candidates,
        out List<(string Map,int Seed)> selected)
    {
        selected=new List<(string Map,int Seed)>();
        if(candidates==null)return true;
        var seedByMap=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var (map,seed) in candidates)
        {
            if(!Name(map,64) || string.Equals(map,mainMap,StringComparison.Ordinal))continue;
            if(seedByMap.TryGetValue(map,out var existingSeed))
            {
                if(existingSeed!=seed)
                {
                    selected.Clear();
                    return false;
                }
                continue;
            }
            if(selected.Count>=8)
            {
                selected.Clear();
                return false;
            }
            seedByMap[map]=seed;
            selected.Add((map,seed));
        }
        return true;
    }

    internal static NativeWorldRecipe? Parse(string json)
    {
        if(json.Length is <20 or >MaxWireChars)return null;
        try
        {
            var recipe=JsonSerializer.Deserialize<NativeWorldRecipe>(json);
            return recipe?.IsValid()==true?recipe:null;
        }
        catch(JsonException){return null;}
    }
}

internal readonly record struct NativeWorldWitness(int Run,string Map,int Seed,int Branch,int Generation,ulong Layout)
{
    internal bool IsValid => Run>0 && NativeWorldRecipe.Name(Map,64) && Branch>=0 &&
        Generation>0 && Layout!=0;
    internal bool SameGrid(NativeWorldWitness other)=>
        Run==other.Run && Map==other.Map && Seed==other.Seed && Branch==other.Branch &&
        Generation==other.Generation && Layout==other.Layout;
    internal bool SameBranch(NativeWorldWitness other)=>Run==other.Run && Map==other.Map && Branch==other.Branch;
    internal string Summary()=>FormattableString.Invariant($"{Map}@{Run}:{Seed}:{Branch}/{Generation}/{Layout:x16}");
}
