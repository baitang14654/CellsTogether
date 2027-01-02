using System.Runtime.InteropServices;
using dc.hl.types;
using dc.level;
using dc.pr;
using ModCore.Utilities;
using MapRef=Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private string travelNonce="";
    private ArrayObj? savedMaps;
    private NativeWorldWitness savedMapWitness;
    private long mapsUntil;
    private readonly Dictionary<int,long> lastMapRequest=new();

    // Legacy mod saves can contain a live native level but no retained recipe (for
    // example, a cache eviction in 6.5.2). Only permit the exact live host layout
    // as a recovery source, never invented seeds or a guest's original data.
    internal static bool SameNativeProxy(HaxeProxy.Runtime.HaxeProxyBase? a,HaxeProxy.Runtime.HaxeProxyBase? b)
    {
        if(ReferenceEquals(a,b))return true;
        if(a==null || b==null)return false;
        nint pa=a.HashlinkPointer,pb=b.HashlinkPointer;
        return pa!=0 && pa==pb;
    }

    internal static bool CanOfferLegacyNativeMap(NetNode n,string map,int run)
    {
        // A continued single-player import has no mod-generated entrance graph.
        // It can supply only its own, live, verifiable main floor.
        if(!n.IsHost)return false;
        if(n.HasHostedLevelBootstrap("PrisonStart"))
        {
            if(n.HasHostedLevelBootstrap(map))return false;
        }
        else if(!SaveIdentity.IsImported(NativeRoomFor(n)))return false;
        if(me?._level is not {destroyed:false,isSubLevel:false} active || !SameNativeProxy(active.game?.curLevel,active) ||
           active.map?.id?.ToString()!=map || active.game?.data.gameSeed!=run)return false;
        return CurrentNativeWorld(active).IsValid;
    }

    private void InstallTravelMaps()
    {
        Hook_LevelGen.generate+=(orig,g,user,seed,desc,flag)=>{
            if(savedMaps is {} maps && Environment.TickCount64<mapsUntil && _net is {IsHost:false,IsAlive:true}
                && following==1 && s_nativeWorldBuild is {ArchivedGuest:{} exact} build &&
                exact.SameGrid(savedMapWitness) && desc.id?.ToString()==exact.Map)
            {
                savedMaps=null; savedMapWitness=default;
                for(int i=0;i<maps.length;i++)
                {
                    var part=(LevelMap)maps.getDyn(i);
                    part.infos=desc;
                    if(!part.initDone)part.init();
                }
                if(SaveIdentity.IsImported(build.Room))StageImportedRooms(build,maps);
                Logger.Information("[Travel] Instantiated authenticated native host layout {Map} ({Count} maps)",exact.Map,maps.length);
                return maps;
            }
            return orig(g,user,seed,desc,flag);
        };
    }

    // v35 #3152 restores the rolled room contents. #31847 and #19033 have
    // to run on empty lists for the platform reservations used by #2370,
    // but their guest rolls must not replace or append to the saved ones.
    private sealed class ImportedPopulation(LevelMap root)
    {
        internal readonly List<(Room Room,ArrayObj Mobs,ArrayObj Loot,ArrayObj Rifts)> Rooms=[];

        internal bool Matches(ArrayObj? maps) =>
            maps is {length:>0} && maps.getDyn(0) is LevelMap first && SameNativeProxy(first,root);

        internal void Restore()
        {
            foreach(var (room,mobs,loot,rifts) in Rooms)
                (room.mobs,room.loots,room.secretLevels)=(mobs,loot,rifts);
        }
    }

    private static void StageImportedRooms(WorldBuild build,ArrayObj maps)
    {
        var saved=new ImportedPopulation((LevelMap)maps.getDyn(0));
        for(int i=0;i<maps.length;i++)
        {
            var rooms=((LevelMap)maps.getDyn(i)).rooms;
            for(int j=0;j<rooms.length;j++)
            {
                var room=(Room)rooms.getDyn(j);
                saved.Rooms.Add((room,room.mobs,room.loots,room.secretLevels));
                room.mobs=(ArrayObj)ArrayUtils.CreateDyn().array;
                room.loots=(ArrayObj)ArrayUtils.CreateDyn().array;
                room.secretLevels=(ArrayObj)ArrayUtils.CreateDyn().array;
            }
        }
        build.Population=saved;
    }

    private bool CanSendSavedMapsTo(NetNode n,int sender,NativeWorldWitness live,long now)
    {
        if(!locations.TryGetValue(sender,out var peer) || now-peer.Seen>4000)return false;
        if(n.HasHostedLevelBootstrap("PrisonStart"))return peer.Map!=live.Map;
        // Only the host sends seeds in loc. Get the joining guest's run from
        // its fresh world witness, including when both entrances share a name.
        return SaveIdentity.IsImported(NativeRoomFor(n)) &&
            TryGetAuthorityPeer(n,sender,out var origin,out _,out _) &&
            origin.Map=="PrisonStart" && origin.Branch==0 && !live.SameGrid(origin);
    }

    private void SendSavedMaps(NetNode n,int sender,string[] p)
    {
        long now=Environment.TickCount64;
        if(!n.IsHost || sender is <2 or >PartyLimits.MaxPlayers || p.Length!=7 || p[1]!=Area || p[2].Length!=32 ||
           !Guid.TryParseExact(p[2],"N",out _) || now-lastMapRequest.GetValueOrDefault(sender)<1800 ||
           !int.TryParse(p[3],out int run) || !int.TryParse(p[4],out int seed) ||
           !ulong.TryParse(p[5],System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture,out var layout) ||
           !int.TryParse(p[6],out int mask) || mask is <0 or >31 ||
           !TravelReady || !CanOfferLegacyNativeMap(n,p[1],run) ||
           me?._level is not {} active)return;
        int content=LobbySession.NativeWorldContentMask();
        var live=CurrentNativeWorld(active);
        if(live.Seed!=seed || live.Layout!=layout || content!=mask || !CanSendSavedMapsTo(n,sender,live,now))return;
        lastMapRequest[sender]=now;
        var parts=active.game.subLevels;
        if(parts?.length>64)return;
        var exactMaps=new List<LevelMap>{active.map};
        var seenMaps=new HashSet<nint>{0,((HaxeProxy.Runtime.HaxeProxyBase)active.map).HashlinkPointer};
        for(int i=0;parts!=null && i<parts.length;i++)
        {
            if(parts.getDyn(i) is not Level {destroyed:false,map:{}} l || l.map.id?.ToString()!=live.Map)continue;
            nint ptr=((HaxeProxy.Runtime.HaxeProxyBase)l.map).HashlinkPointer;
            if(!seenMaps.Add(ptr))continue;
            if(l.map.seed!=seed)return; // Don't give an incomplete or mixed-seed native map group.
            exactMaps.Add(l.map);
        }
        if(exactMaps.Count>64)return;
        var ser=new dc.hxbit.Serializer();
        ser.begin();
        foreach(var map in exactMaps)ser.addAnyRef((MapRef)map);
        var bytes=ser.end();
        if(bytes.length is <64 or >SavedMapPacket.MaxSize)return;
        var raw=new byte[bytes.length];
        Marshal.Copy(bytes.b,raw,0,raw.Length);
        var packet=SavedMapPacket.Pack(p[2],live.Map,exactMaps.Count,seed,raw);
        if(packet==null)return;
        n.SendTravelPacket(sender,packet);
        Logger.Information("[Travel] Sent exact legacy native layout {World} maps={Count}",live.Summary(),exactMaps.Count);
    }

    private bool ReadSavedMaps(NetNode n,NativeWorldWitness expected)
    {
        if(following!=1 || n.IsHost || expected.Branch!=0 || expected.Map!=loadingMap || travelNonce.Length!=32 ||
           !expected.IsValid || n.TakeTravelPacket() is not {} packet)return false;
        var raw=SavedMapPacket.Unpack(packet,travelNonce,loadingMap,out int count,out int seed);
        if(raw==null || seed!=expected.Seed)return false;
        try
        {
            var bytes=dc.haxe.io.Bytes.Class.alloc(raw.Length);
            Marshal.Copy(raw,0,bytes.b,raw.Length);
            var rd=new dc.hxbit.Serializer();
            rd.begin();
            rd.setInput(bytes,0);
            var arr=ArrayUtils.CreateDyn();
            // Serializer.getAnyRef (#278) may return a previous reference.
            // The sender emits each map once, so repeated references cannot
            // stand in for a missing member of the group.
            var seen=new HashSet<nint>{0};
            for(int i=0;i<count;i++)
            {
                var map=(LevelMap)rd.getAnyRef();
                if(map==null || !seen.Add(((HaxeProxy.Runtime.HaxeProxyBase)map).HashlinkPointer) || map.id?.ToString()!=loadingMap || map.seed!=seed ||
                   map.rooms is not {length:>=0 and <=4096} || map.wid is <=0 or >50000 || map.hei is <=0 or >50000 ||
                   i==0 && NativeLayoutFingerprint(map)!=expected.Layout)return false;
                arr.array.pushDyn(map);
            }
            if(rd.inPos!=raw.Length)return false;
            savedMaps=(ArrayObj)arr.array;
            savedMapWitness=expected;
            mapsUntil=Environment.TickCount64+12000;
            return true;
        }
        catch(Exception e)
        {
            Logger.Warning(e,"[Travel] Could not attest legacy map snapshot; old level retained");
            return false;
        }
    }

    private bool HasValidatedArchivedJoinMap(NetNode n,NativeWorldWitness host)=>
        IsJoinPassage(n) && host.Branch==0 && host.IsValid &&
        (savedMaps!=null && Environment.TickCount64<mapsUntil && savedMapWitness.SameGrid(host) ||
         ReadSavedMaps(n,host));
}
