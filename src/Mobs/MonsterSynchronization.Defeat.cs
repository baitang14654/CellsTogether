using dc;
using dc.en;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static Mob? replayingDefeat;
    private sealed record ReplicaDefeat(NetNode Net,Level Level,Mob Target,int Uid)
    {
        internal GameCinematic? Scene;
        internal readonly DefeatPlayback Event=new();
        internal bool Matches(Mob m)=>Net==LobbySession.NetRef&&!Net.DrivesCombat &&
            !m.destroyed&&m.__uid==Uid&&SameNativeMobLevel(m._level,Level)&&IsSameNativeEntity(Target,m);
    }

    private static ReplicaDefeat? presentingDefeat;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob,ReplicaDefeat> shownDefeats=new();

    internal static bool OwnsDefeatScene(GameCinematic? scene)=>
        scene!=null && presentingDefeat is {Scene:{} f} && ModEntry.SameNativeProxy(f,scene);

    internal static void ResetDefeat()
    {
        presentingDefeat=null;
        shownDefeats.Clear();
    }

    // #846 normally dispatches onDie directly, including subclass effects.
    // Wait for the original kill owner's MOBDIE before entering that callback.
    private static void InstallDefeat()
    {
        Hook_Entity.kill+=(orig,self)=>
        {
            if(presentingDefeat is {} playback&&self is Mob m&&playback.Matches(m))
            {
                FinishLocalDefeat(playback);
                return;
            }
            orig(self);
        };
    }

    private static void FinishLocalDefeat(ReplicaDefeat playback)
    {
        if(!playback.Event.Finish(false))return;
        presentingDefeat=null;
        RunClientAuthoritativeBossDeath(playback.Target,"local-defeat-finished");
    }

    internal static void MonitorDefeat(NetNode n,Level level)
    {
        if(presentingDefeat is not {} play)return;
        if(play.Net!=n||n.DrivesCombat||!SameNativeMobLevel(level,play.Level)||!play.Matches(play.Target))
        {presentingDefeat=null;return;}
        if(play.Scene is not {destroyed:false} || !OwnsDefeatScene(level.game?.curCine))
            FinishLocalDefeat(play);
    }

    internal static bool PlayDefeat(NetNode n,Level level,DefeatCue cue)
    {
        if(!cue.Supported||!IsClient(n)||n!=LobbySession.NetRef||IsSyncQuiescedForTransition()||
           !SameNativeMobLevel(level,currentLevel)||level.game?.curCine is {destroyed:false}||
           ModEntry.me is not {destroyed:false,life:>0} h||!IsSameNativeEntity(h,level.game?.hero)||
           ApiTryGetMobBySyncId(cue.Entity) is not {destroyed:false,initDone:true,life:>0,spr:{},cd:{},delayer:{}} b ||
           !IsSyncMob(b)||!BossSyncHelpers.IsBossMob(b)||
           ApiTryGetSyncId(b)!=cue.Entity||!SameNativeMobLevel(level,b._level))return false;
        bool giant=cue.Kind is "GiantDeath" or "GiantDeath4";
        if(giant)
        {
            if(b is not dc.en.mob.boss.Giant {leftHand:{destroyed:false},jaws:{}} ||
               !IsSameNativeEntity(level.boss,b) || level.map?.id?.ToString()!="Giant")return false;
        }
        else if(b.GetType().Name!=cue.Kind)return false;
        if(shownDefeats.TryGetValue(b,out var prior)&&prior.Matches(b))return true;
        if(presentingDefeat!=null)return false;
        var play=new ReplicaDefeat(n,level,b,b.__uid);
        shownDefeats.AddOrUpdate(b,play);
        presentingDefeat=play;
        var saved=replayingDefeat;
        replayingDefeat=b;
        ModEntry.Instance?.AuthorizeBossOutro();
        try
        {
            // No local hit, damage or kill credit. Use the vanilla animation
            // entry, including the original hero, pose and camera callbacks.
            bool started=true;
            if(cue.Kind=="GiantDeath")_=new dc.cine.GiantDeath(h);
            else if(cue.Kind=="GiantDeath4")_=new dc.cine.GiantDeath4(h);
            else started=b.tryToPreventDeath(new AttackData(),b.life);
            if(started && level.game?.curCine is {destroyed:false} cine)play.Scene=cine;
#if TOGETHER_QA
            Serilog.Log.Information("[DefeatQA] p={P} played={Cue} scene={Scene}",n.id,cue.Wire,play.Scene?.GetType().Name);
#endif
        }
        finally
        {
            if(play.Scene==null)presentingDefeat=null;
            replayingDefeat=saved;
        }
        return true;
    }

    private static bool ReportNativeDefeat(Mob? b,Func<bool> native)
    {
        if(b==null||LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} n||
           !SameNativeMobLevel(b._level,currentLevel)||!IsSyncMob(b)||
           !TryGetMobSyncId(b,out int id)||id<=0)return native();
        var before=b._level?.game?.curCine;
        bool prevented=native();
        if(prevented&&!b.destroyed&&b.life==1&&b._level?.game?.curCine is {destroyed:false} after&&
           (before==null||!ModEntry.SameNativeProxy(before,after)))
            ModEntry.Instance?.AnnounceDefeat(n,b,new DefeatCue(b.GetType().Name,id));
        return prevented;
    }
}
