using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.haxe.ds;
using dc.hl.types;
using dc.level;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class MapStamp(LevelMap map)
    {
        internal readonly ulong Layout=BuildLayout(map);
    }
    private static readonly ConditionalWeakTable<LevelMap,MapStamp> s_worldMapStamps=new();
    private sealed record WorldBuild(NetNode Net,string Room,string Map,int EntryRun,long Serial, int Cells,bool Custom,
        string[] Permanent,int[] Plan,Dictionary<string,int> Story,Dictionary<string,bool> Seen, NativeWorldRecipe? Guest)
    {
        internal readonly List<NativeWorldGraph> Sides=new();
        internal readonly Dictionary<string,int> NativeLoreReads=new(StringComparer.Ordinal);
        internal readonly Dictionary<string,int> SideReads=new(StringComparer.Ordinal);
        internal NativeWorldGraph? ActiveSide;
        internal int SideDepth;
        internal string[]? Unlocked,Revealed;
        internal NativeWorldRoute? Route;
        internal NativeWorldWitness? ArchivedGuest;
        internal ImportedPopulation? Population;
        internal bool LocalGeneration;
    }
    [ThreadStatic] private static WorldBuild? s_nativeWorldBuild;
    private (NetNode Net,string Map,long After,long Until)? worldDoorReservation;
    private (NetNode Net,NativeWorldRecipe Recipe)? localWorldRecipe;
    private (NetNode Net,string Reason,long Until)? worldSyncHold;
    private (NetNode Net,int Run,long Floor)? victoryEntrance;
    private long victoryDoorFloor;

    internal void ArmVictoryEntrance(NetNode net,int run)
    {
        long floor=localWorldRecipe is {} prev && prev.Net==net?prev.Recipe.Serial:0;
        victoryEntrance=(net,run,System.Math.Max(floor,victoryDoorFloor));
        victoryDoorFloor=0;
        worldDoorReservation=null;
        localWorldRecipe=null;
        worldRecoveryTarget=default;
        worldSyncHold=null;
    }

    internal void ReserveVictoryDoor(NetNode net,long floor)
    {
        if(_net==net && !net.IsHost)victoryDoorFloor=floor;
    }

    internal static ulong NativeLayoutFingerprint(LevelMap? map)
    {
        if(map is not {wid:>0,hei:>0,rooms:{length:>=0 and <=4096}})return 0;
        return s_worldMapStamps.GetValue(map,m=>new MapStamp(m)).Layout;
    }

    private static ulong BuildLayout(LevelMap map)
    {
        // Only stable, generated spatial structures. Never include HP, map fog,
        // unlocked/opened doors, inventory, camera, moving mobs, or live NPC progress.
        ulong hash=14695981039346656037UL;
        void Num(int v){unchecked{hash^=(uint)v;hash*=1099511628211UL;}}
        void Name(dc.String? s)
        {
            var v=s?.ToString()??"";
            Num(v.Length);
            unchecked{foreach(var ch in v){hash^=ch;hash*=1099511628211UL;}}
        }
        try
        {
            Num(map.wid);Num(map.hei);Name(map.id);
            var rooms=new List<Room>();
            var source=map.rooms;
            for(int i=0;i<source.length;i++)if(source.getDyn(i) is Room r)rooms.Add(r);
            Num(rooms.Count);
            foreach(var r in rooms.OrderBy(r=>r.id).ThenBy(r=>r.x).ThenBy(r=>r.y))
            {
                Num(r.id);Num(r.x);Num(r.y);Num(r.wid);Num(r.hei);
                Name(r.rType);Name(r.tplName);Name(r.exitLevel);
                Num(r.isZChild?1:0);
            }
            return hash==0?1:hash;
        }
        catch{return 0;}
    }

    internal static NativeWorldWitness CurrentNativeWorld(Level? level)
    {
        if(level?.map is not {} map || level.game?.data is not {gameSeed:>0} data)return default;
        return new NativeWorldWitness(data.gameSeed,map.id?.ToString()??"",map.seed,ComputeCanonicalBranchToken(level),
            MobSync.GetNativeGenerationToken(level),NativeLayoutFingerprint(map));
    }

    private static (string[] Permanent,int[] Lore,Dictionary<string,int> Story) CaptureWorldInputs(User? u)
    {
        var owned=new SortedSet<string>(StringComparer.Ordinal);
        var store=u?.itemMeta?.permanentItems;
        for(int i=0;store!=null && i<store.length && i<4096;i++)
            if(((object?)store.getDyn(i))?.ToString() is {} s && NativeWorldRecipe.Name(s,128))owned.Add(s);
        var lore=new List<int>();
        var planned=u?.story?.plannedLores;
        for(int i=0;planned!=null && i<planned.length && i<64;i++)
            if(planned.getDyn(i) is int n && n is >=-1 and <=512)lore.Add(n);
        var history=new Dictionary<string,int>(StringComparer.Ordinal);
        if(u?.story?.counters is {} counters)
        {
            var keys=counters.keys();
            int j=0;
            while(keys.hasNext() && j++<1024 && history.Count<256)
            {
                if(keys.next() is dc.String key && NativeWorldRecipe.Name(key.ToString(),128) &&
                    counters.get(key) is int v)history[key.ToString()]=v;
            }
        }
        return(owned.Take(512).ToArray(),lore.ToArray(),history);
    }

    private static string[] CaptureWorldUnlocks(User? user,bool revealed=false)
    {
        var unlocks=new SortedSet<string>(StringComparer.Ordinal);
        var items=user?.itemMeta?.itemProgress;
        for(int i=0;items!=null && i<items.length && i<4096 && unlocks.Count<1024;i++)
            if(items.getDyn(i) is ItemProgress p && (revealed || p.unlocked) && p.itemId?.ToString() is {} id && NativeWorldRecipe.Name(id,128))
                unlocks.Add(id);
        return unlocks.ToArray();
    }

    private static NativeWorldRoute CaptureWorldRoute(Game g)=>new(
        g.data.hasBankAppeared,g.data.bankEntranceLevel?.ToString(),g.data.bankReplacedLevel?.ToString(),
        g.data.currentCursedLevel?.ToString(),g.data.currentIncentivizedLevel?.ToString(),g.spawnMimicInNextLevel);

    private static Level? FindLoadedNativeMain(Game game,string target)
    {
        if(game.curLevel is {isSubLevel:false,destroyed:false} cur && cur.map?.id?.ToString()==target)return cur;
        if(game.subLevels is {} subs)
            for(int i=0;i<subs.length;i++)
                if(subs.getDyn(i) is Level {isSubLevel:false,destroyed:false} level && level.map?.id?.ToString()==target)
                    return level;
        return null;
    }

    private static bool TryRecoverLegacyNativeSides(NetNode net,Level main,out NativeWorldGraph[] sides)
    {
        // A pre-recipe save may already contain a generated Challenge. Its
        // ordinary portal exposes the actual native map seed even when the
        // current process never ran the corresponding generation hook.
        // Deduplicate by native LevelMap pointer and (map, seed), and refuse
        // ambiguous same-name side maps with distinct seeds or missing graphs.
        sides=[];
        var mainName=main.map?.id?.ToString()??"";
        var seenPtrs=new HashSet<nint>{0};
        if(main.map!=null)seenPtrs.Add(((HaxeProxyBase)main.map).HashlinkPointer);
        var raw=new List<(string Map,int Seed)>();
        void Collect(LevelMap? map)
        {
            if(map==null || !seenPtrs.Add(((HaxeProxyBase)map).HashlinkPointer))return;
            if(map.id?.ToString() is not {} name || name==mainName)return;
            raw.Add((name,map.seed));
        }
        if(main.entities is {} entities)
            for(int i=0;i<entities.length;i++)if(entities.getDyn(i) is dc.en.inter.Portal {destroyed:false} portal)Collect(portal.destMap);
        if(main.game?.subLevels is {} subLevels)
            for(int i=0;i<subLevels.length;i++)if(subLevels.getDyn(i) is Level {destroyed:false} sub && !SameNativeProxy(sub,main))Collect(sub.map);
        if(!NativeWorldRecipe.TrySelectLegacySides(mainName,raw,out var unique))
        {
            Serilog.Log.Warning("[WorldSeed] Older host checkpoint has ambiguous same-name side maps; refusing legacy recipe");
            return false;
        }
        var result=new List<NativeWorldGraph>(unique.Count);
        foreach(var (name,seed) in unique)
        {
            if(!net.TryGetNativeWorldRecipeMaterial(name,out var seq,out var hash,out var pre))
            {
                Serilog.Log.Warning("[WorldSeed] Older host checkpoint missing side graph material for {Side}; refusing legacy recipe",name);
                return false;
            }
            result.Add(new(name,seed,seq,hash,pre));
        }
        sides=result.ToArray();
        Serilog.Log.Information("[WorldSeed] Older host checkpoint recovered exact side recipes count={Count}",sides.Length);
        return true;
    }

    internal static NativeWorldGraph? ActiveGuestWorldGraph(string level)=>
        s_nativeWorldBuild is {Guest:{} guest} b?
            (b.Map==level?guest.GraphFor(level):b.ActiveSide?.Map==level?b.ActiveSide:null):null;

    private void InstallWorldGeneration()
    {
        Hook_LevelGen.generate += (orig,g,user,candidate,desc,flag)=>
        {
            var build=s_nativeWorldBuild;
            var name=desc?.id?.ToString();
            if(build==null || name==null || name==build.Map || build.SideDepth>0)return orig(g,user,candidate,desc!,flag);
            build.SideDepth++;
            try
            {
                if(name=="Challenge" && build.ArchivedGuest is {IsValid:true} archived && SaveIdentity.IsImported(build.Room))
                {
                    // v35 #650, #656, #652 allocate consecutive level IDs. A
                    // joining Hero skipped floors. Its own counter is unrelated
                    // to the saved main map, which has no multiplayer rift graph.
                    int ordinal=build.SideReads.GetValueOrDefault(name)+1;
                    build.SideReads[name]=ordinal;
                    build.LocalGeneration=true;
                    try{return orig(g,user,unchecked(archived.Seed+ordinal),desc!,flag);}
                    finally{build.LocalGeneration=false;}
                }
                if(build.Guest?.Sides is {} sides)
                {
                    int ordinal=build.SideReads.GetValueOrDefault(name);
                    build.SideReads[name]=ordinal+1;
                    build.ActiveSide=sides.Where(s=>s.Map==name).Skip(ordinal).FirstOrDefault();
                    if(build.ActiveSide is {} side)candidate=side.Seed;
                }
                var groups=orig(g,user,candidate,desc!,flag);
                if(build.Net.IsHost && build.Sides.Count<8 && groups is {length:>0} &&
                    groups.getDyn(0) is LevelMap generated &&
                    build.Net.TryGetNativeWorldRecipeMaterial(name,out var graph,out var digest,out var rand))
                    build.Sides.Add(new(name,generated.seed,graph,digest,rand));
                return groups;
            }
            finally{build.ActiveSide=null;build.SideDepth--;}
        };
        Hook_StoryManager.hasEverVisitedLoreRoom += (orig,story,id)=>ReadNativeLore("visited",id?.ToString(),()=>orig(story,id)?1:0)!=0;
        Hook_StoryManager.wasLoreRoomGeneratedRecently += (orig,story,id)=>ReadNativeLore("recent",id?.ToString(),()=>orig(story,id)?1:0)!=0;
        Hook_StoryManager.getNpcProgress += (orig,story,id)=>
        {
            int v=ReadNativeLore("npc",id?.ToString(),()=>orig(story,id)??int.MinValue);
            return v==int.MinValue?null:v;
        };
        // #5099 filters every proposed boss by its native biome visit
        // count, even for a custom route. The in-memory guest User has no
        // history after #5644. Project the host's answers only during this
        // level build, never award visits or bypass native content checks.
        dc.Hook_UserStats.getReachedBiomeCount += (orig,stats,id)=>
            s_nativeWorldBuild is null ? orig(stats,id) :
                ReadNativeLore("biome",id?.ToString(),()=>orig(stats,id));
        dc.Hook_UserStats.hasSeenMob += (orig,stats,id)=>
        {
            var build=s_nativeWorldBuild;
            if(build==null || id?.ToString() is not {} key || !NativeWorldRecipe.Name(key,128))return orig(stats,id);
            if(build.Guest?.Seen.TryGetValue(key,out var expected)==true)return expected;
            bool result=orig(stats,id);
            if(build.Net.IsHost && build.Seen.Count<256)build.Seen[key]=result;
            return result;
        };
    }

    private static int ReadNativeLore(string query,string? name,Func<int> current)
    {
        if(s_nativeWorldBuild is not {} w || !NativeWorldRecipe.Name(name,128))return current();
        string key=query+"."+name;
        if(w.Guest?.LoreDecisions?.TryGetValue(key,out var value)==true)return value;
        value=current();
        if(w.Net.IsHost && w.NativeLoreReads.Count<256 && !w.NativeLoreReads.ContainsKey(key))w.NativeLoreReads[key]=value;
        return value;
    }

    private static string? NativeRoomFor(NetNode n)=>
        n.IsHost?LobbySession.GetAdvertisedCoopWorld():MUser.GetCurrentCoopId();

    internal bool TryReserveNativeDoorRecipe(NetNode n,int run,string map,long after)
    {
        if(NativeRoomFor(n) is not {} room || n.GetNativeWorldRecipe(room,run,map,after) is not {} recipe ||
           !GameDataSync.HasNativeRecipeGraphs(recipe))return false;
        ReserveNativeDoorRecipe(n,map,after);
        return true;
    }

    internal bool RecognizesAlreadyArrivedExit(NetNode n,NativeWorldWitness local,string destination,
        int fromRun,long after,int? existingSeed,ulong existingLayout)
    {
        if(destination!=local.Map || !TryGetLiveHostWorld(n,out var host) || !local.SameGrid(host))return false;
        if(existingSeed is int seed)return fromRun==local.Run && local.Seed==seed && local.Layout==existingLayout;
        if(after<0)return fromRun==local.Run;
        return NativeRoomFor(n) is {} room && n.GetNativeWorldRecipe(room,fromRun,destination,after) is {} recipe &&
            recipe.Run==local.Run && recipe.Seed==local.Seed && recipe.Layout==local.Layout;
    }

    internal void WithholdDivergentDoor(NetNode n,string reason)
    {
        DenyNativeWorld(n,reason,false);
        TriggerAutoCatchupToHost();
    }

    internal void ReserveNativeDoorRecipe(NetNode n,string map,long after)
    {
        worldDoorReservation=(n,map,after,Environment.TickCount64+24000);
    }

    private WorldBuild? PrepareNativeWorld(Game g,string? map,ref int? nativeSeed)
    {
        var n=LobbySession.NetRef;
        if(n is not {IsAlive:true,id:>0} || map is null || !NativeWorldRecipe.Name(map,64) ||
            g.data is not {gameSeed:>0} gameData || NativeRoomFor(n) is not {} room)return null;
        var user=g.user;
        int run=gameData.gameSeed;
        if(n.IsHost)
        {
            n.CommitContent();
            var pre=CaptureWorldInputs(user);
            return new WorldBuild(n,room,map,run,n.NextNativeWorldRecipeSerial(),GameDataSync.GetBossRuneInt(user),
                gameData.isCustom,pre.Permanent,pre.Lore,pre.Story,new(StringComparer.Ordinal),null)
                {Unlocked=CaptureWorldUnlocks(user),Revealed=CaptureWorldUnlocks(user,true),Route=CaptureWorldRoute(g)};
        }

        if(!IsGuestNativeRoomUser(user))
        {
            DenyNativeWorld(n,"room User was not isolated before native generation",true);
            return null;
        }

        // The next native level must start with empty combat queues. Waiting
        // until the first witness tick makes its initial registry use the
        // previous area's authority and transiently rebind every replica.
        if(n.LocalSeat is {} prior && (prior.World.Map!=map || prior.World.Run!=run))
        {
            n.LocalSeat=null;
            seatMenus=0;
            lastSeatAt=0;
        }

        long after=worldDoorReservation is {} pending && pending.Net==n &&
            pending.Map==map && Environment.TickCount64<=pending.Until?pending.After:0;
        if(worldDoorReservation?.Map==map)worldDoorReservation=null;
        int requestedRun=!n.IsHost && worldRecoveryTarget.IsValid && worldRecoveryTarget.Map==map?
            worldRecoveryTarget.Run:run;
        bool victory=map=="PrisonStart" && victoryEntrance?.Net==n && victoryEntrance?.Run==run;
        if(victory)
        {
            after=System.Math.Max(after,victoryEntrance!.Value.Floor);
            requestedRun=run;
            victoryEntrance=null;
            n.RequestNativeWorldRecipe(map);
            n.RequestLevelGraph(map);
        }
        var recipe=n.GetNativeWorldRecipe(room,requestedRun,map,after);
        // A confirmed cinematic needs the local terminal scenery and the
        // progression already granted by the script, never a pre-fight recipe.
        if (NeedsEndingLevel(n,g,map) ||
            ConsumeFreeExit(n,run,map) && (recipe==null || !GameDataSync.HasNativeRecipeGraphs(recipe)))
        {
            // The host has not played this route. Keep the native generator's own
            // seed/graph pair intact, including any linked rooms generated inside it.
            // A graph from some other load is never substituted mid-generation.
            var state=CaptureWorldInputs(user);
            Logger.Information("[Relay] Generating {Map} locally for this party run {Run}",map,run);
            return new WorldBuild(n,room,map,run,0,GameDataSync.GetBossRuneInt(user),
                gameData.isCustom,state.Permanent,state.Lore,state.Story,new(StringComparer.Ordinal),null)
                {LocalGeneration=true};
        }
        if(recipe==null && after==0 && IsJoinPassage(n) && savedMaps!=null &&
           Environment.TickCount64<mapsUntil && savedMapWitness is {IsValid:true,Branch:0} archived &&
           archived.Map==map && archived.Run==run && worldRecoveryTarget.SameGrid(archived))
        {
            // A locally verified copy of the authenticated host's native layout, not a new
            // generation and not a guest checkpoint. If the host advanced during the fade,
            // this approved layout is transit only; the landing gate follows the new witness.
            LobbySession.ApplyRoomResources(user,run);
            nativeSeed=archived.Seed;
            return new WorldBuild(n,room,map,run,0,GameDataSync.GetBossRuneInt(user),gameData.isCustom,
                [],[],new(StringComparer.Ordinal),new(StringComparer.Ordinal),null){ArchivedGuest=archived};
        }
        // A native import can predate every multiplayer map graph. Let the
        // isolated room User build a transit entrance once for this launch.
        // Only the live host witness or a verified archived layout releases the hold.
        if(recipe==null && map=="PrisonStart" && after==0 && !victory && !gameData.isCustom &&
           pendingJoinLanding is {Loads:0,Travel:""} join && join.Net==n && join.Room==room &&
           !join.Initial.IsValid && join.Run==run && Environment.TickCount64<join.End && SaveIdentity.IsImported(room) &&
           !GameDataSync.HasPendingRemoteLevelGraph(map))
        {
            worldSyncHold=(n,"imported entrance did not converge to the live host map",join.End);
            LobbySession.ApplyRoomResources(user,run);
            var inputs=CaptureWorldInputs(user);
            Logger.Information("[WorldSeed] Provisional native entrance for imported run={Run}",run);
            return new WorldBuild(n,room,map,run,0,GameDataSync.GetBossRuneInt(user),false,
                inputs.Permanent,inputs.Lore,inputs.Story,new(StringComparer.Ordinal),null){LocalGeneration=true};
        }
        if(recipe==null && map=="PrisonStart" && after==0 &&
            _continueCatchupUntilMs>Environment.TickCount64 && GameDataSync.HasPendingRemoteLevelGraph(map))
        {
            recipe=WaitNativeWorldRecipe(n,room,requestedRun,map,after,1600);
            if(recipe==null)
            {
                // Migration for a save missing the exact original entrance recipe.
                // This is a transit scene, never a playable signed-off room.
                worldSyncHold=(n,"older room bootstrap never reached the authoritative loaded map",Environment.TickCount64+40000);
                Logger.Information("[WorldSeed] Preserving older host checkpoint: provisional entrance will not merge world state");
                return null;
            }
        }
        recipe??=WaitNativeWorldRecipe(n,room,requestedRun,map,after,victory?65000:19000);
        if(recipe==null)
        {
            DenyNativeWorld(n,$"no matching authoritative generation for {map}, local run={run}, min serial>{after}",true);
            return null;
        }
        int localContent=LobbySession.NativeWorldContentMask();
        if(recipe.Content!=localContent)
        {
            DenyNativeWorld(n,$"installed content differs before {map}: local mask={localContent}, host={recipe.Content}",true);
            return null;
        }
        if(recipe.Custom!=gameData.isCustom)
        {
            DenyNativeWorld(n,$"room mode differs before {map}: local custom={gameData.isCustom}, host={recipe.Custom}",true);
            return null;
        }

        #if TOGETHER_QA
        Qa6411PerturbGenerator(g,map,ref nativeSeed);
        #endif
        var localRules=CaptureWorldInputs(user);
        var projected=!localRules.Permanent.SequenceEqual(recipe.Permanent) ||
            !localRules.Lore.SequenceEqual(recipe.LorePlan) ||
            localRules.Story.Count!=recipe.Story.Count ||
            localRules.Story.Any(p=>!recipe.Story.TryGetValue(p.Key,out var v) || v!=p.Value) ||
            recipe.Revealed is {} known && !CaptureWorldUnlocks(user,true).SequenceEqual(known) ||
            recipe.Unlocked is {} permits && !CaptureWorldUnlocks(user).SequenceEqual(permits) ||
            recipe.Route is {} route && CaptureWorldRoute(g)!=route;
        Logger.Information("[WorldSeed] Before native load map={Map} run={LocalRun}/{HostRun} forced={OldForced}/{HostSeed} graph={Graph} projectedInputs={Projection}",
            map,gameData.gameSeed,recipe.Run,nativeSeed,recipe.Seed,recipe.Graph,projected);

        // A native layout retry may have changed the host's actual run seed.
        // This write is to the isolated guest room run only, never a local slot.
        if(gameData.gameSeed!=recipe.Run)gameData.gameSeed=recipe.Run;
        LobbySession.ApplyRoomResources(user,recipe.EntryRun);
        ProjectWorldInputs(user,recipe);
        if(recipe.Route is {} actualRoute)
        {
            gameData.hasBankAppeared=actualRoute.BankAppeared;
            gameData.bankEntranceLevel=actualRoute.BankEntrance?.AsHaxeString();
            gameData.bankReplacedLevel=actualRoute.BankReplaced?.AsHaxeString();
            gameData.currentCursedLevel=actualRoute.Cursed?.AsHaxeString();
            gameData.currentIncentivizedLevel=actualRoute.Incentivized?.AsHaxeString();
            g.spawnMimicInNextLevel=actualRoute.NextShopMimic;
        }
        if(GameDataSync.GetBossRuneInt(user)!=recipe.BossCells)
            GameDataSync.ApplyRecipeBossRune(user,recipe.BossCells);
        nativeSeed=recipe.Seed;
        return new WorldBuild(n,room,map,run,recipe.Serial,recipe.BossCells,recipe.Custom,recipe.Permanent,
            recipe.LorePlan,recipe.Story,recipe.Seen,recipe);
    }

    private static void ProjectWorldInputs(User user,NativeWorldRecipe recipe)
    {
        var arr=ArrayUtils.CreateDyn();
        foreach(var item in recipe.Permanent)arr.array.pushDyn(item.AsHaxeString());
        if(user.itemMeta is {} meta)
        {
            meta.permanentItems=(ArrayObj)arr.array;
            if(recipe.Unlocked is {} unlocked)
            {
                var allowed=unlocked.ToHashSet(StringComparer.Ordinal);
                var revealed=recipe.Revealed?.ToHashSet(StringComparer.Ordinal);
                var seen=new HashSet<string>(StringComparer.Ordinal);
                var rows=ArrayUtils.CreateDyn();
                if(meta.itemProgress is {} existing)
                    for(int i=0;i<existing.length && i<4096;i++)
                        if(existing.getDyn(i) is ItemProgress p && p.itemId?.ToString() is {} id)
                        {
                            if(revealed?.Contains(id)==false || !seen.Add(id))continue;
                            p.unlocked=allowed.Contains(id);
                            rows.array.pushDyn(p);
                        }
                // Native getItemProgress throws for host-only entries until they are
                // revealed in the journal (observed with VortexBadSeed). This is the
                // guest's isolated User: build the same projected rows as RoomResources.
                foreach(var id in (revealed??allowed).Where(i=>!seen.Contains(i)))
                    if(dc.Data.Class.item.byId.get(id.AsHaxeString())!=null)
                    {
                        var row=new ItemProgress(id.AsHaxeString());
                        row.unlocked=allowed.Contains(id);
                        rows.array.pushDyn(row);
                    }
                meta.itemProgress=(ArrayObj)rows.array;
            }
        }
        if(user.story is {} story)
        {
            var lore=new ArrayBytes_Int();
            foreach(var depth in recipe.LorePlan)lore.push(depth);
            story.plannedLores=lore;
            var counters=new StringMap();
            foreach(var (id,v) in recipe.Story)counters.set(id.AsHaxeString(),v);
            story.counters=counters;
        }
    }

    private NativeWorldRecipe? WaitNativeWorldRecipe(NetNode n,string room,int run,string map,long after,int timeout=19000)
    {
        long end=Environment.TickCount64+timeout, request=0;
        while(n.IsAlive && _net==n && Environment.TickCount64<end)
        {
            if(n.GetNativeWorldRecipe(room,run,map,after) is {} recipe)return recipe;
            if(Environment.TickCount64>=request)
            {
                request=Environment.TickCount64+1000;
                n.RequestNativeWorldRecipe(map);
                n.RequestLevelGraph(map);
            }
            if(SteamP2PInProcessBridge.HasActiveBridge)
            {
                PumpInProcessSteamIoOnMainThread();
                TryRunSteamCallbacksSerialized();
            }
            Thread.Sleep(20);
        }
        return null;
    }

    private void CompleteNativeWorld(Game g,WorldBuild? build)
    {
        if(build==null || LobbySession.NetRef!=build.Net || FindLoadedNativeMain(g,build.Map) is not {} native)
            return;
        var observed=CurrentNativeWorld(native);
        if(!observed.IsValid)return;
#if TOGETHER_QA
        Qa6411CaptureNativeLore(native,build.Net.IsHost?"host":"guest");
        Qa6412CaptureGenerator(native,build.Net.IsHost?"host":"guest");
#endif
        if(build.Net.IsHost)
        {
            if(!build.Net.TryGetNativeWorldRecipeMaterial(build.Map,out var graph,out var graphDigest,out var rand))return;
            var recipe=new NativeWorldRecipe(build.Room,build.Serial,build.EntryRun,observed.Run,build.Map,observed.Seed,
                observed.Layout,graph,graphDigest,rand,build.Cells,build.Custom,build.Permanent,build.Plan,build.Story,build.Seen,build.Sides.ToArray(),build.NativeLoreReads,build.Unlocked,build.Route,LobbySession.NativeWorldContentMask(),build.Revealed);
            if(!recipe.IsValid())
            {
                Logger.Warning("[WorldSeed] Native recipe inputs invalid; did not advertise map={Map}",build.Map);
                return;
            }
            if(build.Map=="PrisonStart" &&
               build.Net.GetNativeWorldRecipe(build.Room,observed.Run,build.Map) is {} prior &&
               prior.Run==observed.Run && prior.BossCells!=recipe.BossCells)
                previousCellGrid=(build.Net,prior,recipe.Serial,Environment.TickCount64+8000);
            build.Net.PublishNativeWorldRecipe(recipe);
            Logger.Information("[WorldSeed] Published native world {World} serial={Serial} graph={Graph}",observed.Summary(),build.Serial,graph);
            return;
        }
        if(build.LocalGeneration)
        {
            localWorldRecipe=null;
            Logger.Information("[Relay] Entered native world {Grid}",observed.Summary());
            return;
        }
        if(build.ArchivedGuest is {} archive)
        {
            if(build.Population!=null || !archive.SameGrid(observed))
            {DenyNativeWorld(build.Net,$"legacy native layout differs: guest {observed.Summary()}, host {archive.Summary()}",false);return;}
            localWorldRecipe=null;
            worldSyncHold=null;
            Logger.Information("[WorldSeed] Authenticated saved host world verified {World}",observed.Summary());
            return;
        }
        if(build.Guest is not {} r)return;
        if(observed.Run!=r.Run || observed.Seed!=r.Seed || observed.Layout!=r.Layout)
        {
            DenyNativeWorld(build.Net,$"native world after load differs: guest {observed.Summary()}, host run={r.Run}, seed={r.Seed}, layout={r.Layout:x16}",false);
            return;
        }
        localWorldRecipe=(build.Net,r);
        ObserveRecoveredNativeParent(build.Net,r);
        worldSyncHold=null;
        Logger.Information("[WorldSeed] Native world verified {World} serial={Serial} graph={Graph}",observed.Summary(),r.Serial,r.Graph);
    }

    private void DenyNativeWorld(NetNode n,string reason,bool abort)
    {
        worldSyncHold=(n,reason,Environment.TickCount64+18000);
        Logger.Warning("[WorldSeed] Withheld world sync: {Reason}",reason);
        if(abort)LobbySession.AbortClientWorldSync(reason);
#if TOGETHER_QA
        // The lobby abort is final for this scenario. Avoid burning the full
        // arena timeout waiting for an actor that cannot join this process.
        if(abort && qaRushActor!=null)QaFail("Boss Rush world rejected: "+reason);
#endif
    }

    internal static bool MayMergeNativeWorld(NetNode? n)=>
        s_applyFrozenCheckpoint || !IsRecoveryBarrierBlocking(n) &&
        (n is not {IsAlive:true,IsHost:false} || Instance?.worldSyncHold is not {} hold || hold.Net!=n);
}
