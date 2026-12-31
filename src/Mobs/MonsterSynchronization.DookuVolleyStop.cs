using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #10978 pc7 checks Game.hero even on a non-simulating client.
    // One bystander going behind the coat used to remove all remaining
    // #29257 or #29262 launches on just that machine. Preserve that check
    // on the simulator and replay its actual #10957 cancellation.
    private sealed class GridCast(NetNode net,Dooku caster,int seq,string timer)
    {
        internal readonly NetNode Net=net;
        internal readonly Dooku Boss=caster;
        internal readonly int Seq=seq;
        internal readonly int Generation=s_levelIdentityGeneration;
        internal readonly bool Drives=net.DrivesCombat;
        internal readonly string Timer=timer;
        internal readonly long Epoch=net.LocalSeat?.Epoch??0;

        internal bool Live(Dooku b)=>ReferenceEquals(Net,LobbySession.NetRef) && Net.IsAlive &&
            Net.HasRemote && Net.DrivesCombat==Drives && (Net.LocalSeat?.Epoch??0)==Epoch &&
            Generation==s_levelIdentityGeneration && LobbySession._inActualRun &&
            !b.destroyed && b.life>0 && IsSameNativeEntity(Boss,b) &&
            SameNativeMobLevel(b._level,currentLevel) && b.delayer is {} timer &&
            timer.hasId(Timer.AsHaxeString());
    }

    private static readonly ConditionalWeakTable<dc.pr.Level,GridCast> dookuGrids=new();
    [ThreadStatic] private static Dooku? gridReplicaTick;

    private static void OpenDookuGrid(Dooku boss,string skill,long seq)
    {
        if(DookuPattern.Timer(skill) is not {} timer || seq is <=0 or >int.MaxValue ||
           currentLevel is not {destroyed:false} level || !SameNativeMobLevel(level,boss._level) ||
           level.map?.id?.ToString()!="DookuArena" || LobbySession.NetRef is not {IsAlive:true,HasRemote:true} n ||
           !n.DrivesCombat && !ReplicaDooku(boss))return;
        var cast=new GridCast(n,boss,(int)seq,timer);
        if(cast.Live(boss))dookuGrids.AddOrUpdate(level,cast);
    }

    private static void CheckDookuGrid(Dooku boss,Action tick)
    {
        if(currentLevel is not {} level || !dookuGrids.TryGetValue(level,out var cast) ||
           !IsSameNativeEntity(cast.Boss,boss)){tick();return;}
        if(!cast.Live(boss))
        {
            dookuGrids.Remove(level);
            tick();return;
        }
        if(cast.Drives || !ReplicaDooku(boss)){tick();return;}
        var before=gridReplicaTick;
        gridReplicaTick=boss;
        try {tick();}
        finally {gridReplicaTick=before;}
    }

    private static void InstallGridStop()
    {
        dc.Hook_Entity.isBehind+=(orig,self,other)=>
        {
            if(gridReplicaTick is {} caster && other is Dooku && IsSameNativeEntity(caster,other) &&
               IsSameNativeEntity(self,caster._level?.game?.hero))return false;
            return orig(self,other);
        };
        Hook_Dooku.interruptSkills+=(orig,boss)=>
        {
            if(currentLevel is {} level && dookuGrids.TryGetValue(level,out var cast) &&
               IsSameNativeEntity(cast.Boss,boss))
            {
                dookuGrids.Remove(level);
                if(cast.Drives && cast.Live(boss))
                {
                    TrySendHostMobAttack(boss,DookuPattern.Stop,false,cast.Seq,fixedGripPeer:cast.Net.id);
#if TOGETHER_QA
                    Serilog.Log.Information("[DookuPatternQA] stop sent commit={Seq} timer={Timer}",cast.Seq,cast.Timer);
#endif
                }
            }
            orig(boss);
        };
    }

    private static void ReceiveGridStop(Dooku b,long seq,int? data,int peer,bool requiresTarget)
    {
        if(currentLevel is not {} level || !dookuGrids.TryGetValue(level,out var cast) ||
           cast.Drives || !DookuPattern.MatchesStop(cast.Seq,seq,data,peer,cast.Net.LocalSeat?.Owner??1,requiresTarget) ||
           !cast.Live(b) || !ReplicaDooku(b))return;
        dookuGrids.Remove(level);
        b.spr?.get_anim()?.play("atkCoatEnd".AsHaxeString(),null,null);
        double wait=.5;
        b.resetAndWait(Ref<double>.From(ref wait),Ref<bool>.Null);
        // resetAndWait can return early during a replicated cooldown.
        if(!b.destroyed && b.delayer is {} timer && timer.hasId(cast.Timer.AsHaxeString()))
            timer.cancelById(cast.Timer.AsHaxeString());
#if TOGETHER_QA
        Serilog.Log.Information("[DookuPatternQA] stop applied commit={Seq} timer={Timer}",cast.Seq,cast.Timer);
#endif
    }
}
