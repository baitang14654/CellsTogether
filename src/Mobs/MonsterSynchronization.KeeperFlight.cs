using dc.en.mob.boss;
using dc.tool;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static void InstallKeeperHook()
    {
        InstallKeeperReturn();
        Hook_HookChainTimeKeeper.launch+=(orig,hook,attack,angle)=>
        {
            if(hook.owner is not TimeKeeper b || !ModEntry.SameNativeProxy(hook,b.hook) ||
               CurrentKeeperFlight(b) is not {} shot)
            {orig(hook,attack,angle);return;}
            if(shot.Net.DrivesCombat)
            {
                if(shot.Flight!=0 || shot.Launched){orig(hook,attack,angle);return;}
                shot.Peer=ResolveHostTargetUserId(b.nemesisTarget,shot.Net.id);
                shot.Aim=KeeperHookCue.Flight(b.dir,angle,shot.Rush,shot.Open);
            }
            else
            {
                if(!ReferenceEquals(playingKeeperHook,shot) || shot.Flight<=0 || shot.Launched ||
                   !IsHostCommittedFinish(shot.Cast))return;
                angle=shot.Angle;
            }
            // Preserve the attack, its original tags and all #7305 native
            // obstruction, dodge, pull, parry and local Hero rules.
            orig(hook,attack,angle);
            shot.Launched=true;
            if(!shot.Net.DrivesCombat)StartKeeperReturn(shot,shot.Peer);
#if TOGETHER_QA
            QaKeeperHook("launch",shot,KeeperHookCue.Launch,shot.Flight,shot.Aim,new
            {
                hook.ang,hook.wx,hook.wy,hook.dx,hook.dy,hook.grapplingWid,hook.maxChainLength,
                sx=b.shootXHook(),sy=b.shootYHook(),
                active=!hook.isBack && hook.grappling is {visible:true} &&
                    ModEntry.SameNativeProxy(hook.atkData,attack)
            });
#endif
        };
        Hook_HookChainTimeKeeper.update+=(orig,hook)=>
        {
            if(hook.isBack || hook.owner is not TimeKeeper b || !ModEntry.SameNativeProxy(hook,b.hook) ||
               CurrentKeeperFlight(b) is not {Launched:true,Flight:>0} shot)
            {orig(hook);return;}
            var prior=tickingKeeperHook;
            tickingKeeperHook=shot;
#if TOGETHER_QA
            bool wasCaught=hook.hooked!=null;
#endif
            try{orig(hook);}
            finally{tickingKeeperHook=prior;}
            TickKeeperReturn(shot);
#if TOGETHER_QA
            if(!wasCaught && hook.hooked!=null)
                QaKeeperHook("caught",shot,KeeperHookCue.Launch,shot.Flight,shot.Aim,new
                {
                    local=IsSameNativeEntity(hook.hooked,ModEntry.me),
                    success=hook.atkData?.isSuccess()==true,
                    hook.wx,hook.wy
                });
            if(hook.isBack)
                QaKeeperHook("back",shot,KeeperHookCue.Launch,shot.Flight,shot.Aim,new
                {empty=hook.hooked==null,hook.isBack,hook.canRetract});
#endif
        };
        // #7305 PC1266 -> @30069 also calls prepare locally on a catch.
        // Only skip that nested windup. The real local root and original
        // cooldown run, then the host names the successful follow-up.
        Hook_OldSkill.prepare+=(orig,skill,data)=>
        {
            if(tickingKeeperHook is {Net.DrivesCombat:false} shot &&
               ModEntry.SameNativeProxy(skill,shot.Sword) && shot.Hook.isBack && shot.Hook.hooked!=null)
                return false;
            bool prepared;
            if(skill.owner is TimeKeeper boss && ModEntry.SameNativeProxy(skill,boss.hookAttack) &&
               LobbySession.NetRef is {DrivesCombat:true} n && EarlyBossLive(boss,n) &&
               KeeperTarget(boss,n,out var point)!=null)
                prepared=WithKeeperAim(boss,point,()=>orig(skill,data));
            else prepared=orig(skill,data);
            if(prepared && skill.owner is TimeKeeper next &&
               CurrentKeeperFlight(next) is {Ticket:{} ticket,Slash:0} last &&
               !ModEntry.SameNativeProxy(skill,last.Sword) && !ModEntry.SameNativeProxy(skill,last.Cast))
                ticket.Close();
            return prepared;
        };
        Hook_OldSkill.execute+=(orig,skill,ratio)=>
        {
            if(skill.owner is not TimeKeeper b || !ModEntry.SameNativeProxy(skill,b.hookAttack) ||
               CurrentKeeperFlight(b) is not {Net.DrivesCombat:true,Launched:false,Flight:0,Focus:{} focus} shot ||
               !KeeperAimBody(b,shot.Net,focus,out var point))
            {orig(skill,ratio);return;}
            WithKeeperAim(b,point,()=>{orig(skill,ratio);return true;});
        };
        Hook_OldSkill.interrupt+=(orig,skill)=>
        {
            if(skill.chargeF<=0 || skill.owner is not TimeKeeper b || CurrentKeeperFlight(b) is not {} shot ||
               !shot.Net.DrivesCombat)
            {orig(skill);return;}
            long opened=shot.Flight==0 && ModEntry.SameNativeProxy(shot.Cast,skill) ? shot.Open :
                shot.Strike==0 && ModEntry.SameNativeProxy(shot.Sword,skill) ? shot.Slash : 0;
            orig(skill);
            if(opened<=0 || skill.chargeF>0 || !ReferenceEquals(shot,CurrentKeeperFlight(b)) ||
               opened==shot.Open && shot.Flight!=0 || shot.Strike!=0)return;
            keeperFlights.Remove(KeeperActor(b));
            PublishEarlyBody(b,KeeperHookCue.Cancel,(int)opened,GetWorldX(b),GetWorldY(b));
#if TOGETHER_QA
            QaKeeperHook("cancel",shot,KeeperHookCue.Cancel,0,(int)opened,new {});
#endif
        };
#if TOGETHER_QA
        InstallKeeperHookEvidence();
#endif
    }
}
