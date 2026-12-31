using dc.cine;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    [ThreadStatic] private static bool committingGiantWalk;

    // v35 #11742 and #12042. Each chosen timeline has one "walk"
    // wait. @11750, @11893, @12066 walk to combatZoneCXMid * 24.
    // A group can already be in the middle of the 35-cell trigger.
    // @8301 then signals BEFORE the 1250 ms lead-in has played. #2419
    // only sees a queue's head: the hand stops raised forever.
    private void InstallGiantEntrance()
    {
        dc.libs.misc.Hook_Cinematic.signal+=(orig,queue,name)=>
        {
            if(committingGiantWalk || _net is not {IsAlive:true,HasRemote:true} ||
               !LobbySession._inActualRun || Area!="Giant" || name?.ToString()!="walk" ||
               me is not {destroyed:false,life:>0,_level:{destroyed:false} level} hero ||
               level.game?.curCine is not {destroyed:false} cine ||
               !SameNativeProxy(cine.cm,queue))
            {orig(queue,name!);return;}
            Giant? giant=cine switch
            {
                EnterGiantRoom standard=>standard.boss,
                EnterModifiedGiantRoom changed=>changed.boss,
                _=>null
            };
            if(giant is not {destroyed:false,life:>0,combatZoneCXMid:>0} || giant.isReady() ||
               !SameNativeProxy(giant._level,level) || queue.queues==null ||
               Math.Abs((hero.cx+hero.xr)-giant.combatZoneCXMid)>.01)
            {orig(queue,name!);return;}
            // #2420 latches this actual completion on this cm only and
            // calls #2419. Do not skip dialogue, complete a wait on a
            // timer, move the player, set Ready or unlock AI manually.
            try
            {
                committingGiantWalk=true;
#if TOGETHER_QA
                if(qaCirMap=="Giant")CirLog("giant-walk",new {
                    center=giant.combatZoneCXMid,position=hero.cx+hero.xr,armed=giant.isReady()});
#endif
                queue.persistantSignal(name!);
            }
            finally {committingGiantWalk=false;}
        };
#if TOGETHER_QA
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")!="boss651")return;
        Hook_HandBase.cineStomp+=(orig,h)=>
        {
            if(qaCirMap=="Giant" && h.giant is {destroyed:false} g && SameNativeProxy(h._level,me?._level))
                CirLog("giant-slam",new {h.right,armed=g.isReady(),kind=h.GetType().Name});
            orig(h);
        };
        Hook_Giant.setReady+=(orig,g)=>
        {
            orig(g);
            if(qaCirMap=="Giant" && !g.destroyed && SameNativeProxy(g._level,me?._level))
                CirLog("giant-ready",new {armed=g.isReady(),hands=g.hands?.length,eye=g.eye?.life});
        };
#endif
    }
}
