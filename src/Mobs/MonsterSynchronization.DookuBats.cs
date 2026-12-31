using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using dc.en;
using dc.en.bu;
using dc.en.mob.boss;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // DookuArena has a single phase-one caster. Keep the lease with this
    // level, not a transient managed wrapper for a pooled native bullet.
    private sealed class BatCast(NetNode net,Dooku boss,int id,long seq,DookuBatVolley plan)
    {
        internal readonly NetNode Net=net;
        internal readonly bool Authority=net.DrivesCombat;
        internal readonly int Generation=s_levelIdentityGeneration;
        internal readonly Dooku Boss=boss;
        internal readonly int Mob=id;
        internal readonly long Seq=seq;
        internal readonly DookuBatVolley Plan=plan;
        internal readonly double Start=boss.delayer.now;
        internal readonly Queue<(DookuBatBullet Bat,DookuBatVolley.Launch Shot)> Pending=new(2);
    }

    private static readonly ConditionalWeakTable<dc.pr.Level,BatCast> batCasts=new();

    private static int PublishDookuBats(NetNode net,Dooku boss,int id,long seq,double x,double y)
    {
        if(!net.DrivesCombat || !net.HasRemote || net.CombatPartySize<2 ||
           boss._level?.map is not {} map || map.id?.ToString()!="DookuArena")return 0;
        int seed=DookuBatVolley.Encode(RandomNumberGenerator.GetInt32(1,1<<30),y-boss.get_shootY());
        var plan=DookuBatVolley.Open(seed,seq,x,y,map.wid,map.hei);
        return plan!=null && StartDookuBats(boss,id,seq,plan)?seed:0;
    }

    // @29268 only queues delayed tasks. Even delay zero waits for the next
    // Delayer.update (#1483), so bind only after a real execute returned.
    private static bool StartDookuBats(Dooku boss,int id,long seq,DookuBatVolley plan)
    {
        if(currentLevel is not {destroyed:false} level || !SameNativeMobLevel(level,boss._level) ||
           LobbySession.NetRef is not {IsAlive:true} net || !LobbySession._inActualRun ||
           !boss.started || boss.destroyed || boss.life<=0 || id<=0 ||
           boss.delayer is not {fps:>0} timer || !timer.hasId("shootBat".AsHaxeString()))return false;
        var cast=new BatCast(net,boss,id,seq,plan);
        batCasts.AddOrUpdate(level,cast);
#if TOGETHER_QA
        QaBatStart(cast);
#endif
        return true;
    }

    private static void StopDookuBats(Dooku boss)
    {
        if(currentLevel is {} level && batCasts.TryGetValue(level,out var cast) &&
           IsSameNativeEntity(boss,cast.Boss))batCasts.Remove(level);
    }

    private static void InstallDookuBats()
    {
        Hook_Dooku.interruptSkills+=(orig,boss)=>{StopDookuBats(boss);InterruptSlash(boss);orig(boss);};
        Hook_Dooku.destroy+=(orig,boss)=>{StopDookuBats(boss);orig(boss);};

        Hook_DookuBatManager.createBat+=(orig,pool,from,attack,angle,speed,dir,amp,freq,splatters)=>
        {
            var bat=orig(pool,from,attack,angle,speed,dir,amp,freq,splatters);
            if(from is not Dooku boss || currentLevel is not {} level ||
               !batCasts.TryGetValue(level,out var cast) || !IsSameNativeEntity(boss,cast.Boss))return bat;

            // V35 last callback is at 119 * .022 s. Use native time so a
            // pause never cuts a volley short. Release a stale lease on any
            // lifetime change or unexpected pool/launch order.
            if(!ReferenceEquals(cast.Net,LobbySession.NetRef) || !cast.Net.IsAlive ||
               cast.Net.DrivesCombat!=cast.Authority || cast.Generation!=s_levelIdentityGeneration ||
               !LobbySession._inActualRun || boss.destroyed || boss.life<=0 || level.destroyed ||
               !SameNativeMobLevel(level,boss._level) || !IsSameNativeEntity(pool,boss.manager?.dookuBatManager) ||
               boss.delayer is not {} timer || timer.now<cast.Start || timer.now-cast.Start>3.5*timer.fps ||
               bat is not {destroyed:false,activated:true} || !IsSameNativeEntity(bat.parent,boss) ||
               cast.Pending.Count!=(dir==1?0:1) || !cast.Plan.TryNext(dir,angle,out var shot))
            {
                batCasts.Remove(level);
                return bat!;
            }

            // #1748 also sets ocx/ocy and lastStablePt for the native range
            // test. Its inner setPosPixel must run before enqueuing this bat.
            if(bat.ox!=cast.Plan.Ox || bat.oy!=cast.Plan.Oy)
                bat.initOrigin(cast.Plan.Ox,cast.Plan.Oy);
            cast.Pending.Enqueue((bat,shot));
            return bat;
        };

        // #29270 creates right, creates left, then places right and left.
        // Only consume those two final writes, after vanilla RNG and scale.
        dc.Hook_Entity.setPosPixel+=(orig,entity,x,y)=>
        {
            if(entity is not DookuBatBullet bat || currentLevel is not {} level ||
               !batCasts.TryGetValue(level,out var cast) || !cast.Pending.TryPeek(out var next) ||
               !IsSameNativeEntity(next.Bat,bat))
            {
                orig(entity,x,y);
                return;
            }
            var shot=cast.Pending.Dequeue().Shot;
            orig(entity,shot.X(cast.Plan.Ox),shot.Y(cast.Plan.Oy,bat.hei));
            if(shot.Last)batCasts.Remove(level);
#if TOGETHER_QA
            QaBatSpawn(level,cast,shot,bat);
#endif
        };
#if TOGETHER_QA
        InstallDookuBatsQa();
#endif
    }
}
