using dc;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record RunMapping(string World,int Seed,NetNode.HostedLevelBootstrap[] Maps,NativeWorldRecipe[]? Recipes=null);
    private static string RunMappingPath(int slot,string world) => LobbySession.GetAbsoluteSavePath(
        $"MSave/layout_{slot}_{PersonalSaveBoundary.WorldHash(world)}.json");
    private (string File,int Seed,NetNode.HostedLevelBootstrap[] Maps,NativeWorldRecipe[] Recipes)? lastWrittenMapping;
    private static (NetNode Net,string File,int Seed)? lastRestoredMapping;

    private static bool CanReuseMap(NetNode.HostedLevelBootstrap map) =>
        map.Map is {Length:>0 and <=64} && map.Map.All(c=>char.IsAsciiLetterOrDigit(c) || c=='_') &&
        double.IsFinite(map.Seed) && map.Graph is {Length:>3 and <=2097152};

    private void PersistRoomBlueprint(User user,string world)
    {
        if (_net is not {IsAlive:true,IsHost:true} host || user.mainGameData is not {gameSeed:>0} data) return;
        var mapList=host.SnapshotHostedLevelBootstrap().Where(CanReuseMap).ToList();
        if (mapList.Count==0) return;
        var path=RunMappingPath(LobbySession.ResolveSaveSlotNumber(null),world);
        var recipes=host.SnapshotNativeWorldRecipes(world,data.gameSeed);
        var seenDigests=new HashSet<(string Map,string Digest)>(
            mapList.Select(m=>(m.Map,NativeWorldRecipe.Digest(m.Graph))));
        foreach(var r in recipes)
            foreach(var side in r.Sides??[])
            {
                if(mapList.Count>=32)break;
                if(!host.TryGetNativeRecipeGraphJson(side.Map,side.Graph,out var sideJson) || string.IsNullOrEmpty(sideJson))continue;
                var candidate=new NetNode.HostedLevelBootstrap(side.Map,side.PreGraphRand,sideJson);
                if(!CanReuseMap(candidate))continue;
                var d=NativeWorldRecipe.Digest(sideJson);
                if(seenDigests.Add((side.Map,d)))mapList.Add(candidate);
            }
        var maps=mapList.OrderBy(x=>x.Map,StringComparer.Ordinal)
            .ThenBy(x=>NativeWorldRecipe.Digest(x.Graph),StringComparer.Ordinal).ToArray();
        if(lastWrittenMapping is {} prior && prior.File==path && prior.Seed==data.gameSeed &&
           prior.Maps.SequenceEqual(maps) && prior.Recipes.SequenceEqual(recipes)) return;
        try
        {
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new RunMapping(world,data.gameSeed,maps,recipes));
            if(bytes.Length>33554432) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp=path+"."+Environment.ProcessId+".tmp";
            File.WriteAllBytes(tmp,bytes);
            File.Move(tmp,path,true);
            lastWrittenMapping=(path,data.gameSeed,maps,recipes);
        }
        catch(IOException ex) {Logger.Warning("[Together][Join] Could not archive world layout: {Reason}",ex.Message);}
        catch(UnauthorizedAccessException ex) {Logger.Warning("[Together][Join] Could not archive world layout: {Reason}",ex.Message);}
    }

    internal static bool EnsureHostBlueprint(NetNode host,int slot,string world,int seed,string level)
    {
        if(!host.IsHost || string.IsNullOrWhiteSpace(level))return false;
        bool cached=host.HasHostedLevelBootstrap("PrisonStart") && host.HasHostedLevelBootstrap(level);
        if(cached && host.GetNativeWorldRecipe(world,seed,"PrisonStart")!=null && host.GetNativeWorldRecipe(world,seed,level)!=null)return true;
        var path=RunMappingPath(slot,world);
        if(lastRestoredMapping is {} last && last.Net==host && last.File==path && last.Seed==seed) return cached;
        lastRestoredMapping=(host,path,seed);
        try
        {
            var f=new FileInfo(path);
            if(!f.Exists || f.Length is <12 or >33554432) return cached;
            var saved=JsonSerializer.Deserialize<RunMapping>(File.ReadAllBytes(path));
            if(saved==null || saved.World!=world || saved.Seed!=seed || saved.Maps is not {Length:>0 and <=32})
                return cached;
            // Only read this locally written world data. No User, gear or Collector fields.
            var preExisting=new HashSet<string>(StringComparer.Ordinal);
            var restoredByDigest=new Dictionary<(string Map,string OrigDigest),(long Graph,string Digest,double PreGraphRand)>();
            foreach(var map in saved.Maps)
            {
                if(map==null || !CanReuseMap(map)) continue;
                if(!restoredByDigest.Keys.Any(k=>k.Map==map.Map) && host.HasHostedLevelBootstrap(map.Map))
                    preExisting.Add(map.Map);
                if(preExisting.Contains(map.Map)) continue;
                var origDigest=NativeWorldRecipe.Digest(map.Graph);
                if(restoredByDigest.ContainsKey((map.Map,origDigest))) continue;
                if(GameDataSync.RestoreHostGraphSequence(map.Map,map.Graph) is not {} verified) continue;
                if(!host.HasHostedLevelBootstrap(map.Map))
                {
                    host.SendLevelSeed(map.Map,map.Seed);
                    host.SendLevelGraph(map.Map,verified);
                }
                if(host.RegisterRestoredRecipeGraph(map.Map,verified,out var restoredSeq,out var restoredDigest))
                    restoredByDigest[(map.Map,origDigest)]=(restoredSeq,restoredDigest,map.Seed);
            }
            if(saved.Recipes is {Length:>0 and <=24})
                foreach(var r in saved.Recipes)
                    if(r?.IsValid()==true && r.Room==world && r.Run==seed &&
                        host.GetNativeWorldRecipe(world,seed,r.Map)==null)
                    {
                        long graph;
                        string graphDigest;
                        double rand;
                        if(restoredByDigest.TryGetValue((r.Map,r.GraphDigest),out var mainMat))
                        {
                            (graph,graphDigest,rand)=mainMat;
                        }
                        else if(saved.Maps.Any(m=>m!=null && m.Map==r.Map && NativeWorldRecipe.Digest(m.Graph)==r.GraphDigest) &&
                            host.TryGetNativeWorldRecipeMaterial(r.Map,out graph,out graphDigest,out rand))
                        {
                        }
                        else continue;
                        var sides=new List<NativeWorldGraph>();
                        foreach(var side in r.Sides??[])
                        {
                            if(restoredByDigest.TryGetValue((side.Map,side.Digest),out var sideMat))
                            {
                                sides.Add(side with {Graph=sideMat.Graph,Digest=sideMat.Digest,PreGraphRand=sideMat.PreGraphRand});
                                continue;
                            }
                            if(!saved.Maps.Any(m=>m!=null && m.Map==side.Map && NativeWorldRecipe.Digest(m.Graph)==side.Digest) ||
                               !host.TryGetNativeWorldRecipeMaterial(side.Map,out var sideGraph,out var sideDigest,out var sideRand))
                                break;
                            sides.Add(side with {Graph=sideGraph,Digest=sideDigest,PreGraphRand=sideRand});
                        }
                        if(sides.Count!=(r.Sides?.Length??0))continue;
                        host.PublishNativeWorldRecipe(r with {Serial=host.NextNativeWorldRecipeSerial(),Graph=graph,GraphDigest=graphDigest,
                            PreGraphRand=rand,Sides=sides.ToArray()});
                    }
            bool ready=host.HasHostedLevelBootstrap("PrisonStart") && host.HasHostedLevelBootstrap(level);
            if(ready) Serilog.Log.Information("[Together][Join] Restored authoritative map graph from host's local save; seed={Seed} level={Level}",seed,level);
            return ready;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Serilog.Log.Warning("[Together][Join] Stored host world layout ignored: {Reason}",ex.Message);
            return false;
        }
    }
}
