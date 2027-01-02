using System.Runtime.CompilerServices;
using dc.en;
using dc.pr;
using HaxeProxy.Runtime;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The active Level dispatch table is reset on every ZDoor. Identity belongs to the
    // still-live native entity, not to the host's camera or an activation counter.
    private sealed class ResidentMobScope
    {
        internal NetNode? Session;
        internal int Token;
        internal Dictionary<(nint Pointer,int Uid),FloorPlacement>? Starts;
        internal bool Rejoining;
        internal readonly Dictionary<(nint Pointer,int Uid),ResidentMob> Identities=[];
        internal readonly Dictionary<int,NetNode.MobStateSnapshot> Deaths=[];
        // Parked levels keep a HL entity alive but can lose its managed
        // wrapper. Retain only coordinates under the same native lifetime.
        internal Dictionary<(nint Pointer,int Uid),ShrineOrigin>? Shrines;
    }
    private sealed class ResidentMob(int id,double originX,double originY)
    {
        internal readonly int Id=id;
        internal readonly double OriginX=originX;
        internal readonly double OriginY=originY;
        internal double LastX=originX;
        internal double LastY=originY;
    }
    private static readonly Dictionary<(nint Pointer,int Uid,int Token),ResidentMobScope> residentMobScopes=[];
    private static NetNode? residentIdentityNet;

    internal static bool SameNativeMobLevel(Level? a,Level? b)
    {
        if(a==null || b==null)return a==b;
        if(a==b)return true;
        var ap=((HaxeProxyBase)a).HashlinkPointer;
        return ap!=0 && ap==((HaxeProxyBase)b).HashlinkPointer && a.__uid==b.__uid;
    }

    private static (nint,int) ResidentKey(Mob m)=>(TryGetNativeEntityPointer(m),m.__uid);

    private static ResidentMobScope? GetResidentScope(Level? level,NetNode? net,int generation)
    {
        if(level is not {destroyed:false} || net is not {IsAlive:true} || generation<=0)return null;
        if(residentIdentityNet!=net)
        {
            residentIdentityNet=net;
            residentMobScopes.Clear();
        }
        var pointer=((HaxeProxyBase)level).HashlinkPointer;
        if(pointer==0)return null;
        var key=(pointer,level.__uid,generation);
        if(!residentMobScopes.TryGetValue(key,out var scope))
        {
            if(residentMobScopes.Count>=96)residentMobScopes.Remove(residentMobScopes.Keys.First());
            scope=new ResidentMobScope(){Session=net,Token=generation};
            residentMobScopes[key]=scope;
        }
        return scope;
    }

    private static int GetHostResidentMobIdLocked(Mob m,int generation)
    {
        var scope=GetResidentScope(m._level,LobbySession.NetRef,generation);
        var key=ResidentKey(m);
        if(scope!=null && key.Item1!=0)
        {
            if(scope.Shrines is {} shrines && shrines.TryGetValue(key,out var origin) &&
                !hostShrineOrigin.TryGetValue(m,out _))
                hostShrineOrigin.AddOrUpdate(m,origin);
            if(scope.Identities.TryGetValue(key,out var old))return old.Id;
        }
        if(nextRuntimeSyncId<1)nextRuntimeSyncId=1;
        int id=nextRuntimeSyncId++;
        if(scope!=null && key.Item1!=0 && scope.Identities.Count<1600)
            scope.Identities[key]=new(id,GetWorldX(m),GetWorldY(m));
        return id;
    }

    private static bool TryGetResidentOrigin(Mob m,int generation,out double x,out double y)
    {
        if(GetResidentScope(m._level,LobbySession.NetRef,generation) is {} scope)
        {
            var key=ResidentKey(m);
            if(scope.Starts!=null && scope.Starts.TryGetValue(key,out var birth))
            {x=birth.X;y=birth.Y;return true;}
            if(scope.Identities.TryGetValue(key,out var r))
            {x=r.OriginX;y=r.OriginY;return true;}
        }
        x=y=0;
        return false;
    }

    private static void RememberGuestResidentBindings()
    {
        var n=LobbySession.NetRef;
        if(!IsClient(n) || GetResidentScope(currentLevel,n,s_levelIdentityToken) is not {} scope)return;
        foreach(var (id,mob) in IdToMob)
        {
            if(id<=0 || mob.destroyed || !SameNativeMobLevel(mob._level,currentLevel) || IsFinalDeath(s_levelIdentityToken,id) ||
               BossSyncHelpers.IsBossEncounterCombatant(mob))continue;
            var key=ResidentKey(mob);
            if(key.Item1!=0 && scope.Identities.Count<1600)
                scope.Identities[key]=new(id,GetWorldX(mob),GetWorldY(mob));
        }
    }

    private static void RestoreGuestResidentBindings(Level? level,int generation)
    {
        var n=LobbySession.NetRef;
        if(!IsClient(n) || GetResidentScope(level,n,generation) is not {} scope)return;
        foreach(var mob in trackedMobs)
        {
            var key=ResidentKey(mob);
            if(mob.destroyed || !SameNativeMobLevel(mob._level,level) || key.Item1==0 || !scope.Identities.TryGetValue(key,out var r) ||
               IdToMob.ContainsKey(r.Id) || BossSyncHelpers.IsBossEncounterCombatant(mob))continue;
            IdToMob[r.Id]=mob;MobToId[mob]=r.Id;
        }
    }

    private static bool TryGetGuestBoundMobLocked(Mob alias,out int id,out Mob canonical)
    {
        canonical=null!;
        return TryGetMobSyncId(alias,out id) && id>0 &&
               IdToMob.TryGetValue(id,out canonical!) && !canonical.destroyed &&
               IsSameNativeEntity(canonical,alias) && !IsFinalDeath(s_levelIdentityToken,id);
    }
}
