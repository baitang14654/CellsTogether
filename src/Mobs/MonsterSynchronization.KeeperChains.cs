using dc.en.mob.boss;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Both stock callbacks can call their own prepare() synchronously,
    // before the outer OldSkill.execute hook returns to the publisher.
    // Hold that one outgoing windup on this call stack until the attack
    // which caused it has a sequence. No work survives this tick.
    private sealed class KeeperChain(TimeKeeper b,string skill)
    {
        internal readonly TimeKeeper Boss=b;
        internal readonly string Skill=skill;
        internal dc.en.bu.TimeKeeperShuriken? Dart;
        internal Action? FollowUp;
        internal bool Owns(TimeKeeper b,string id)=>Skill==id && IsSameNativeEntity(Boss,b);
    }
    [ThreadStatic] private static KeeperChain? executingKeeperChain;

    private static int KeeperChainKey(TimeKeeper b,string skill,bool preparing)
    {
        if(skill=="front")
        {
            int stroke=b.curFrontAttk??0;
            return EarlyBossCue.Chain(skill,stroke,b.nFrontAttk,stroke>0);
        }
        // The continuation flag matters only on a windup. The terminal
        // callback just needs the exact number of throws still available.
        bool follow=preparing ? executingKeeperChain?.Owns(b,skill)==true :
            b.curShurikenAttk<b.nShurikenAttk;
        return EarlyBossCue.Chain(skill,b.curShurikenAttk,b.nShurikenAttk,follow);
    }

    private static int CaptureKeeperChain(TimeKeeper b,string skill,Action original,out KeeperChain chain)
    {
        int key=KeeperChainKey(b,skill,false);
        var saved=executingKeeperChain;
        executingKeeperChain=chain=new KeeperChain(b,skill);
        try
        {
            original();
            return skill=="shuriken" ? FinishKeeperDart(chain,key) : key;
        }
        finally{executingKeeperChain=saved;}
    }

    private static void ReplayKeeperChain(TimeKeeper b,OldSkill skill,string name,int? key,bool preparing)
    {
        if(!EarlyBossCue.ReadChain(name,key,out int current,out int count,out bool nested))return;
        // #30057, #30059 and #30061 all branch on this nullable integer
        // before the replica AI could ever run #7449. Preserve atkA/atkB,
        // hitFrame 14/16 and the real short step between strikes.
        int previous=b.nFrontAttk;
        if(name=="front")
        {
            b.nFrontAttk=count;
            b.curFrontAttk=current;
        }
        else
        {
            if(!preparing)
            {
                if(keeperTrajectory is not {} launch || !launch.Owns(b,skill) ||
                   launch.Dart.Chain!=key || b.nemesisTarget==null)return;
                PlaceReplicaFeet(b,launch.X,launch.Y);
                b.dir=launch.Dart.Direction;
            }
            b.curShurikenAttk=current;
        }
        try
        {
            if(preparing)
            {
                skill.resetCoolDown();
                if(skill.prepare(null) && name=="shuriken" && nested && skill.chargeF>0)
                    skill.chargeF=Math.Max(1,skill.chargeF-skill.secToFrames(.2)); // @30048 PCs 290..306
            }
            else
            {
                skill.chargeF=0;
                ReplayHostCommittedFinish(skill,()=>skill.execute(null));
            }
#if TOGETHER_QA
            Serilog.Log.Information("[KeeperChainQA] skill={Skill} prepare={Preparing} id={Id} key={Key} step={Step} count={Count} hitFrame={Frame} charge={Charge} at={At}",
                name,preparing,ApiTryGetSyncId(b),key,current,count,skill.hitFrame,skill.chargeF,Environment.TickCount64);
#endif
        }
        finally{if(name=="front")b.nFrontAttk=previous;}
    }
}
