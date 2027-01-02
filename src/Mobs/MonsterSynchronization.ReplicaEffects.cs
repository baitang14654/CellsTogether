using dc.en;
using dc.pr;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class ProvisionalNativeEffects(Level level)
    {
        internal readonly Level Owner=level;
        internal List<dc.Entity>? Entities;
    }
    [ThreadStatic] private static ProvisionalNativeEffects? localReplicaEffects;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Grenade,object> abandonedGrenades=new();

    internal static void ObserveProvisionalReplicaEffect(Level level,dc.Entity? entity)
    {
        if(entity is not (Grenade or Bullet) || localReplicaEffects is not {} action || !SameNativeMobLevel(action.Owner,level))return;
        (action.Entities??=[]).Add(entity);
    }

    private static void WithReplicaNativeEffectTransaction(Mob mob,Action work)
    {
        if(mob._level is not {destroyed:false} level)return;
        var previous=localReplicaEffects;
        var step=new ProvisionalNativeEffects(level);
        localReplicaEffects=step;
        try{work();}
        catch
        {
            // A native callback can throw after constructing a grenade but before
            // setting its source/launch fields. Retire only this replay's effects.
            foreach(var e in step.Entities??[])
            {
                if(e is Grenade g)abandonedGrenades.GetValue(g,_=>new());
                try{if(!e.destroyed)e.destroy();}
                catch(Exception ex){Log.Debug(ex,"[MobSync] Returning a failed replica projectile to the native disposer");}
            }
            throw;
        }
        finally{localReplicaEffects=previous;}
    }

    private static void InstallReplicaEffectFence()
    {
        Hook_Grenade.fixedUpdate+=(orig,e)=>{
            if(e.destroyed || abandonedGrenades.TryGetValue(e,out _))return;
            orig(e);
        };
    }
}
