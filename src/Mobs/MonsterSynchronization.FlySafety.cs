using dc;
using dc.en.mob;
using dc.haxe.ds;
using dc.tool;
using dc.tool.atk;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static long s_nextFlyCooldownWarning;

    private static bool FlyCoopSafetyActive()=>LobbySession.NetRef is {IsAlive:true} && LobbySession._inActualRun;

    private static bool EnsureNativeFlyCooldown(Fly self)
    {
        if(self.destroyed || self._level is not {destroyed:false} level)
            return false;
        if(self.cd is {fastCheck:{},cdList:{}}) return true;
        // A resumed/woken Fly can still be attached when its runtime cooldown has
        // not been set up. Keep every existing cooldown and reconstruct only its
        // native index, or use the same native class when no instance exists.
        if(self.cd==null)self.cd=new Cooldown(level.game?.hero?.cd?.baseFps??60,null);
        if(self.cd.cdList==null)self.cd.cdList=(dc.hl.types.ArrayObj)ModCore.Utilities.ArrayUtils.CreateDyn().array;
        if(self.cd.fastCheck==null)
        {
            var index=new IntMap();
            for(int i=0;i<self.cd.cdList.length;i++)
                if(self.cd.cdList.getDyn(i) is dc.tool._Cooldown.CdInst item)index.set(item.k,item);
            self.cd.fastCheck=index;
        }
        Serilog.Log.Information("[MobSync] Initialized an attached Fly's native cooldown before use");
        return true;
    }

    private static void Hook_Entity_applyAttackResult_FlyLifecycle(Hook_Entity.orig_applyAttackResult orig,Entity self,AttackData attack)
    {
        // Entity.applyAttackResult itself can read cooldowns, before Fly.onDamage.
        if(FlyCoopSafetyActive() && self is Fly fly && !EnsureNativeFlyCooldown(fly))return;
        SampleMobAttack(orig,self,attack);
    }

    private static void Hook_Fly_onDamage(Hook_Fly.orig_onDamage orig,Fly self,AttackData attack)
    {
        if(FlyCoopSafetyActive() && (!EnsureNativeFlyCooldown(self) || self._team?.asMobs==null))return;
        orig(self,attack);
    }

    private static void Hook_Fly_fixedUpdate(Hook_Fly.orig_fixedUpdate orig,Fly self)
    {
        if(FlyCoopSafetyActive() && !EnsureNativeFlyCooldown(self))return;
        orig(self);
    }

    private static bool Hook_Fly_tryToFlee(Hook_Fly.orig_tryToFlee orig,Fly self)
    {
        if(!FlyCoopSafetyActive())return orig(self);
        // Fly.onDamage iterates teammates, some of whom are off-screen or already
        // disposed. The optional group flee reaction must not touch an unready
        // sibling. This does not veto a valid hit or awaken distant creatures.
        if(self.destroyed || self.cd?.fastCheck==null || self.cd.cdList==null ||
            self.flee is not {owner:{destroyed:false} owner} || owner.cd?.fastCheck==null)
        {
            long now=Environment.TickCount64;
            if(now>=s_nextFlyCooldownWarning)
            {
                s_nextFlyCooldownWarning=now+8000;
                Serilog.Log.Warning("[MobSync] Skipped an unready Fly flee cooldown; the original damage is retained");
            }
            return false;
        }
        return orig(self);
    }
}
