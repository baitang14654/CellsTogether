using dc.en.mob.boss;
using dc.tool.skill;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // @29319 checks the distance to Game.hero only on the second slash.
    // Capture the queue decision inside the authoritative native execute.
    // #10950 supplies no bump to cc1 (the bump belongs to cc2).
    private sealed class DookuChoice(Dooku b)
    {
        internal readonly Dooku Boss=b;
        internal bool HasFinisher;
    }
    // @29317 creates a non-looping slash. On a replica, #1505 can start
    // the final FX and synchronously reach #10957 before the first render.
    // Complete the native interrupt now, deferring only that particle's kill
    // until the draw. Never delay a hit, a teleport or a combat decision.
    private sealed class FreshSlash(Dooku b,dc.libs.heaps.HParticle p,string name)
    {
        internal readonly Dooku Boss=b;
        internal readonly dc.libs.heaps.HParticle Particle=p;
        internal readonly string Name=name;
        internal readonly int Generation=s_levelIdentityGeneration;
        internal readonly long Born=Environment.TickCount64;
        internal double Stamp;
    }
    [ThreadStatic] private static FreshSlash? replicaSlash;
    private static long slashStamp;

    private static void NoteSlash(dc.libs.heaps.HParticle? p,string name)
    {
        if(p is not {killed:false,animLoop:false,batch:{visible:true,parent:not null}} ||
           currentLevel?.boss is not Dooku b || !ModEntry.SameNativeProxy(p.batch,b.sbDookuFx) ||
           !ReplicaDooku(b) || replicaSlash is {Stamp: <0})return;
        replicaSlash=new(b,p,name);
    }

    private static void InterruptSlash(Dooku b)
    {
        if(replicaSlash is not {Stamp:0} row || row.Generation!=s_levelIdentityGeneration ||
           Environment.TickCount64-row.Born>200 || !IsSameNativeEntity(row.Boss,b) ||
           clientCommittedFinish is not OldMobSkill {owner:Dooku owner} skill ||
           !IsSameNativeEntity(owner,b) || !ReplicaDooku(b) ||
           skill.id?.ToString()!=(row.Name=="fxAtkBEnd"?"cc1":"cc2") ||
           b.atkFx is not {killed:false,animLoop:false,visible:true,a:>0} p ||
           !ModEntry.SameNativeProxy(row.Particle,p) || !ModEntry.SameNativeProxy(p.batch,b.sbDookuFx) ||
           p.animId?.ToString()!=row.Name || !double.IsNaN(p.data7))return;
        // #2248 clears all scratch values on pool reuse, including data7.
        p.data7=row.Stamp=-(++slashStamp);
        b.atkFx=null;
#if TOGETHER_QA
        ModEntry.Instance?.QaDuelDefer(b,row.Name);
#endif
    }

    private static void FinishSlashDraw()
    {
        var row=replicaSlash;
        replicaSlash=null;
        if(row is not {Stamp:<0} || row.Generation!=s_levelIdentityGeneration ||
           row.Boss.destroyed || !SameNativeMobLevel(row.Boss._level,currentLevel))return;
        var p=row.Particle;
        if(!p.killed && p.data7==row.Stamp && p.animId?.ToString()==row.Name &&
           ModEntry.SameNativeProxy(p.batch,row.Boss.sbDookuFx))p.kill();
    }

    [ThreadStatic] private static DookuChoice? dookuChoice;
    private const int EndsWithB=0x4d4201, FinishesWithC=0x4d4202;

    private static int CaptureDookuSlash(Dooku b,Action original)
    {
        var prior=dookuChoice;
        var decision=new DookuChoice(b);
        dookuChoice=decision;
        try {original();}
        finally {dookuChoice=prior;}
#if TOGETHER_QA
        ReportSlash(b,decision.HasFinisher,true);
#endif
        return decision.HasFinisher?FinishesWithC:EndsWithB;
    }

    private static void MirrorDookuSlash(Dooku b,OldMobSkill skill,int code)
    {
        // Only the decision closure is replaced for the duration of #1505.
        // Original animation, sound, area, collision and #29320 still run.
        // The next strike starts only on its own @oldprep, never on Queue.
        var previous=skill.dynOnExecute;
        try
        {
            skill.dynOnExecute=_=>
            {
                if(code==EndsWithB)
                {
                    double wait=1.3;
                    b.resetAndWait(Ref<double>.From(ref wait),Ref<bool>.Null);
                    var anim=b.spr?.get_anim()?.play("atkBEndIdle".AsHaxeString(),null,null);
                    if(anim is {destroyed:false,stack:{length:>0} stack} &&
                       stack.getDyn(stack.length-1) is dc.libs.heaps.slib._AnimManager.AnimInstance item)
                        item.speed=.75;
                }
#if TOGETHER_QA
                ReportSlash(b,code==FinishesWithC,false);
#endif
            };
            skill.execute(null);
        }
        finally {skill.dynOnExecute=previous;}
    }

#if TOGETHER_QA
    private static void ReportSlash(Dooku b,bool next,bool driver)
    {
        var row=new {id=ApiTryGetSyncId(b),driver,next,at=Environment.TickCount64,dir=b.dir,
            group=b.spr?.groupName?.ToString()};
        Serilog.Log.Information("[DookuChainQA] {Row}",System.Text.Json.JsonSerializer.Serialize(row));
    }
#endif
}
