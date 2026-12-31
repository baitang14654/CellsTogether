using dc;
using dc.en;
using dc.haxe.ds;
using dc.hl.types;
using dc.tool;
using ModCore.Utilities;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

/// <summary>Only game resources, never a serialized User, disk path, identity, health, or position.</summary>
internal static partial class LobbySession
{
    private static volatile RoomResources? hostResources,guestResources;
    private static string hostResourcesCanonical="";
    private static long roomResourcesRevision,nextRoomResourceSample;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<User,RoomResourceProjection> guestProjections=new();

    private sealed class RoomResourceProjection
    {
        internal readonly Dictionary<string,ItemProgress> Rows=new(StringComparer.Ordinal);
        internal RoomResources? Progress,Carried;
        internal nint Carrier;
    }

    internal static bool IsRoomResourceId(string? id) => PersonalProfile.Resource(id);

    private static RoomResources? AdvertisedRoomResources(string world) =>
        _role==NetRole.Host && hostResources is {} p && p.World==world?p:null;

    private static RoomResources? MatchingRoomResources(int? seed=null) =>
        _role==NetRole.Client && guestResources is {} p &&
        _remoteCoopStates.TryGetValue(1,out var host) && host.CoopId==p.World &&
        (!seed.HasValue || p.Seed==seed.Value)?p:null;

    private static void ClearRoomResources()
    {
        hostResources=null;
        guestResources=null;
        hostResourcesCanonical="";
        nextRoomResourceSample=0;
    }

    internal static bool CaptureRoomResources(User? user,int seed,Hero? hero=null,bool force=false)
    {
        if (_role!=NetRole.Host || user==null || seed<=0 || GetAdvertisedCoopWorld() is not {} world) return false;
        long now=Environment.TickCount64;
        if(!force && now<nextRoomResourceSample) return false;
        nextRoomResourceSample=now+350;
        try
        {
            var meta=user.itemMeta;
            var rows=meta?.itemProgress;
            var owned=meta?.permanentItems;
            if(rows?.length>4096 || owned?.length>4096) return false;
            var projects=new List<RoomProject>();
            for(int i=0;rows!=null && i<rows.length;i++)
                if(rows.getDyn(i) is ItemProgress r && r.itemId?.ToString() is {} id &&
                    IsRoomResourceId(id) && r.investedCells is >=-2 and <=100000000)
                    projects.Add(new(id,r.investedCells,r.unlocked,r.isNew));
            var permanent=new List<string>();
            for(int i=0;owned!=null && i<owned.length;i++)
                if(((object?)owned.getDyn(i))?.ToString() is {} id && IsRoomResourceId(id))
                    permanent.Add(id);
            var forge=new Dictionary<int,int>();
            var keys=meta?.forgeInvestedCells?.keys();
            while(keys!=null && keys.hasNext() && forge.Count<128)
            {
                var tier=keys.next();
                if(meta!.forgeInvestedCells.get(tier) is int cells && cells is >=0 and <=100000000) forge[tier]=cells;
            }
            var carried=new List<string>();
            var pending=hero?.blueprints??user.mainGameData?.blueprints;
            if(pending?.length>512) return false;
            for(int i=0;pending!=null && i<pending.length;i++)
                if(((object?)pending.getDyn(i))?.ToString() is {} id && IsRoomResourceId(id)) carried.Add(id);
            var p=new RoomResources(world,seed,0,projects.DistinctBy(r=>r.Id).ToArray(),
                permanent.Distinct().ToArray(),forge,carried.Distinct().ToArray());
            var canonical=JsonSerializer.Serialize(p);
            if(hostResourcesCanonical==canonical) return false;
            hostResourcesCanonical=canonical;
            hostResources=p with {Revision=Interlocked.Increment(ref roomResourcesRevision)};
            return true;
        }
        catch(Exception e) { _log?.Warning(e,"[Together][RoomSave] Cannot capture host resources"); return false; }
    }

    private static void ReceiveRoomResources(string? world,RoomResources? p)
    {
        if (_role!=NetRole.Client || p is not {Seed:>0,Revision:>0,Projects:{Length:<=4096},Permanent:{Length:<=4096},Forge:{Count:<=128},Blueprints:{Length:<=512}} ||
            MUser.NormalizeCoopId(world) is not {} id || p.World!=id ||
            !_remoteCoopStates.TryGetValue(1,out var host) || host.CoopId!=id ||
            p.Projects.Any(r=>r==null || !IsRoomResourceId(r.Id) || r.Cells is <-2 or >100000000) ||
            p.Permanent.Any(r=>!IsRoomResourceId(r)) || p.Blueprints.Any(r=>!IsRoomResourceId(r)) ||
            p.Forge.Values.Any(v=>v is <0 or >100000000)) return;
        lock(Sync)
        {
            if(guestResources is {} previous && p.World==previous.World && p.Revision<=previous.Revision) return;
            guestResources=p;
        }
    }

    internal static bool ApplyRoomResources(User user,int seed,Hero? hero=null)
    {
        RoomResources? res;
        lock(Sync) res=MatchingRoomResources(seed);
        if(res==null) return false;
        var view=guestProjections.GetOrCreateValue(user);
        bool changed=false;
        try
        {
            if(view.Progress!=res)
            {
                var first=view.Progress==null || view.Progress.World!=res.World || view.Progress.Seed!=res.Seed;
                var meta=user.itemMeta??new ItemMetaManager(user);
                var projects=ArrayUtils.CreateDyn();
                var permanent=ArrayUtils.CreateDyn();
                var forge=new IntMap();
                var updates=new List<(ItemProgress Row,RoomProject Data)>(res.Projects.Length);
                foreach(var p in res.Projects.DistinctBy(r=>r.Id))
                {
                    if(!view.Rows.TryGetValue(p.Id,out var row))
                        view.Rows[p.Id]=row=new ItemProgress(p.Id.AsHaxeString());
                    updates.Add((row,p));
                    projects.array.pushDyn(row);
                }
                foreach(var id in res.Permanent.Distinct()) permanent.array.pushDyn(id.AsHaxeString());
                foreach(var (tier,cells) in res.Forge) forge.set(tier,cells);
                // Shared rows may still be bound to the open Collector panel.
                // Finish constructing the entire revision before editing them.
                foreach(var (row,p) in updates)
                {
                    row.investedCells=p.Cells;
                    row.unlocked=p.Unlocked;
                    row.isNew=p.New;
                }
                meta.itemProgress=(ArrayObj)projects.array;
                meta.permanentItems=(ArrayObj)permanent.array;
                meta.forgeInvestedCells=forge;
                meta._user=user;
                user.itemMeta=meta;
                view.Progress=res;
                changed=true;
                if(first) _log?.Information("[Together][RoomSave] Host projection seed={Seed} projects={Count} permanent={Runes}",
                    seed,res.Projects.Length,res.Permanent.Length);
            }
            // A room User can survive a native Hero replacement during travel.
            if(hero!=null && (view.Carried!=res || view.Carrier!=hero.HashlinkPointer))
            {
                var blueprints=ArrayUtils.CreateDyn();
                foreach(var id in res.Blueprints.Distinct()) blueprints.array.pushDyn(id.AsHaxeString());
                hero.blueprints=(ArrayObj)blueprints.array;
                if(user.mainGameData is {} game) game.blueprints=(ArrayObj)blueprints.array;
                view.Carrier=hero.HashlinkPointer;
                view.Carried=res;
                changed=true;
            }
        }
        catch(Exception e) { _log?.Warning(e,"[Together][RoomSave] Cannot project host resources"); }
        return changed;
    }
}
