using dc.en.mob.boss.death;
#if TOGETHER_QA
using System.Text.Json;
using Serilog;
#endif

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Standalone thrown scythe (#10791). Do not redirect any of the
    // independently spawned DeathSickles, the soul orbs or the choke.
    private sealed class ScytheRelease(Death boss,ScytheFlight? confirmed)
    {
        internal readonly Death Owner=boss;
        internal readonly ScytheFlight? Confirmed=confirmed;
        internal bool Used;
        internal int? Data;
    }

    [ThreadStatic] private static ScytheRelease? scytheRelease;

    private static int? WithScythe(Death boss,ScytheFlight? confirmed,Action execute)
    {
        var prior=scytheRelease;
        var release=new ScytheRelease(boss,confirmed);
        scytheRelease=release;
        try {execute();return release.Data;}
        finally {scytheRelease=prior;}
    }

    private static void InstallDeathScythe()
    {
#if TOGETHER_QA
        var pending=new System.Runtime.CompilerServices.ConditionalWeakTable<DeathScythe,object>();
        Log.Information("[ScytheQA] enabled");
        Hook_DeathScythe.postUpdate+=(orig,blade)=>
        {
            orig(blade);
            if(blade.destroyed || blade.spr is not {destroyed:false,visible:true,parent:not null,alpha:>0} spr ||
               !pending.Remove(blade))return;
            Log.Information("[ScytheQA] {Json:l}",JsonSerializer.Serialize(new {
                kind="visible",at=Environment.TickCount64,uid=blade.__uid,
                group=spr.groupName?.ToString(),spr.alpha,x=GetWorldX(blade),y=GetWorldY(blade)}));
        };
#endif
        Hook__DeathScythe.__constructor__+=(orig,blade,level,x,y,owner,target,power,speed)=>
        {
            var release=scytheRelease;
            bool bound=release is {Used:false} && target!=null && IsSameNativeEntity(release.Owner,owner) &&
                SameNativeMobLevel(level,release.Owner._level);
#if TOGETHER_QA
            double local=target?.y??0;
#endif
            if(bound)
            {
                release!.Used=true;
                if(release.Confirmed is {} flight)
                {
                    // The FPoint was freshly allocated by #30190. Correct it
                    // before init() starts MvFly, never swap the guest Hero.
                    target!.y=flight.Y;
                    speed=flight.Speed;
                }
                release.Data=ScytheFlight.Encode(target!.y,speed);
            }
            orig(blade,level,x,y,owner,target!,power,speed);
#if TOGETHER_QA
            if(bound)
            {
                pending.Add(blade,new object());
                Log.Information("[ScytheQA] {Json:l}",JsonSerializer.Serialize(new {
                    kind="spawn",at=Environment.TickCount64,uid=blade.__uid,id=ApiTryGetSyncId(release!.Owner),
                    data=release.Data,owner.dir,x,y,tx=blade.target.x,ty=blade.target.y,
                    speed,local,confirmed=release.Confirmed.HasValue}));
            }
#endif
        };
    }
}
