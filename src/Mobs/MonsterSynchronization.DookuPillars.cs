using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Native #18630 still checks the original damage zone, draws its
    // random number, plays rumble and destroys the warning body. Its two
    // equivalent animation variants should agree at the same impacted
    // tile on every peer. No particle pointers survive the callback.
    private sealed record FlameRun(Dooku Boss,int Id,long Sequence,int Generation);
    private static readonly ConditionalWeakTable<dc.pr.Level,FlameRun> flameRuns=new();
    [ThreadStatic] private static DookuGroundPillar? activeFlame;

    private static void BindDookuFlames(Dooku boss,long seq)
    {
        if(seq<=0 || !LobbySession._inActualRun ||
           LobbySession.NetRef is not {IsAlive:true,HasRemote:true,CombatPartySize:>=2} ||
           currentLevel is not {destroyed:false} level ||
           !SameNativeMobLevel(boss._level,level))return;
        int id=ApiTryGetSyncId(boss);
        if(id>0)flameRuns.AddOrUpdate(level,new(boss,id,seq,s_levelIdentityGeneration));
    }

    private static void InstallDookuPillars()
    {
        Hook_DookuGroundPillar.initPillar+=(orig,pillar)=>
        {
            var save=activeFlame;
            activeFlame=pillar;
            try{orig(pillar);}
            finally{activeFlame=save;}
        };
        dc.Hook_Fx.playDookuAnim+=(orig,fx,batch,name,x,y,dir,loop,n,ox,oy)=>
        {
            const string a="verticaleflame1/verticalflame1", b="verticaleflame2/verticalflame2";
            if(activeFlame is not {destroyed:false} p || name?.ToString() is not (a or b) ||
               p.skillName?.ToString()!="pillar" || currentLevel is not {destroyed:false} level ||
               !flameRuns.TryGetValue(level,out var run) || run.Generation!=s_levelIdentityGeneration ||
               !LobbySession._inActualRun || LobbySession.NetRef is not {IsAlive:true,HasRemote:true} ||
               !SameNativeMobLevel(p._level,level) || !IsSameNativeEntity(p.dooku,run.Boss) ||
               Math.Abs(x-24*p.cx)>.01 || Math.Abs(y-24*p.cy+378)>.01)
            {
                var native=orig(fx,batch,name!,x,y,dir,loop,n,ox,oy);
                if(name?.ToString() is ("fxAtkBEnd" or "fxAtkCEnd") && IsClient(LobbySession.NetRef))
                    NoteSlash(native,name.ToString()!);
                return native!;
            }
            int variation=DookuPattern.Flame(run.Sequence,p.cx,p.cy);
            string variant=variation==0?a:b;
            var effect=orig(fx,batch,variant.AsHaxeString(),x,y,dir,loop,n,ox,oy);
#if TOGETHER_QA
            ModEntry.Instance?.VolleyFlame(run.Boss,run.Id,run.Sequence,p.__uid,p.cx,p.cy,x,y,variant,
                effect is {batch:{visible:true,parent:not null}} && effect.animId?.ToString()==variant);
#endif
            return effect!;
        };
    }
}
