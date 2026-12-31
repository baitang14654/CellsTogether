using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Native #7740 and #7762 compare against the enum's *global object*.
    // A new proxy with the same Index is enough for a switch (#7777)
    // but can skip onRecover, leaving a solid platform in the air.
    // Ask #29635 for the original no-payload constructor. The complete
    // input is one constant tag from this switch. No wire bytes are read.
    private static GHAction? GiantAction(Giant giant,int index)=>NativeBossActions.Hand(giant,index);

    private sealed record LandingWatch(int Uid,NetNode Net,long Lease,long Room,double Until);
    private static readonly ConditionalWeakTable<HandBase,LandingWatch> giantPlatforms=new();

    private static void KeepGiantPlatform(HandBase hand)
    {
        if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false} n ||
           n.LocalSeat is not {} seat || ModEntry.Instance is not {PassageRoom:>0} mod)return;
        giantPlatforms.Remove(hand);
        // #7860 and #12057 retain their normal timers. If the guest clock
        // expires first, wait briefly for the last host pose. Do not start
        // a second knockdown on the last in-flight positive snapshot.
        giantPlatforms.Add(hand,new(hand.__uid,n,n.MobLease(seat.Owner),mod.PassageRoom,
            hand._level.ftime+(hand is Hand?480:720)));
    }

    private static bool AwaitGiantRecovery(HandBase hand,LandingWatch watch)=>
        LobbySession.NetRef is {IsAlive:true,DrivesCombat:false,LocalSeat:{} seat} n &&
        n==watch.Net && hand.__uid==watch.Uid && watch.Room==ModEntry.Instance?.PassageRoom &&
        n.MobLease(seat.Owner)==watch.Lease && watch.Lease>0 && hand._level.ftime<=watch.Until &&
        hand.curAction is GHAction.GH_Grounded && InGiantBattle(hand.giant,n);

    private static void InstallGiantLanding()
    {
        InstallGiantColumns();
        InstallGiantStomps();
        InstallSideFalls();
        // #7769 chooses an action independently even before the first host cue.
        // A local swipe can own charging during an entire remote grid. Keep
        // #7758/#7777 and their native motion, firing and recovery callbacks.
        Hook_HandBase.behaviourAi+=(orig,hand)=>
        {
            if(LobbySession.NetRef is {IsAlive:true,DrivesCombat:false} n &&
               hand is {destroyed:false,life:>0,giant:{} parent} && InGiantBattle(parent,n) &&
               SameNativeMobLevel(hand._level,parent._level))return;
            orig(hand);
        };
        Hook_HandBase.resetAction+=(orig,hand)=>
        {
            if(giantPlatforms.TryGetValue(hand,out var watch))
            {
                if(AwaitGiantRecovery(hand,watch))return;
                giantPlatforms.Remove(hand);
            }
            orig(hand);
        };
        Hook_HandBase.fixedUpdate+=(orig,hand)=>
        {
            CheckGiantGrid(hand);
            if(giantPlatforms.TryGetValue(hand,out var watch) && !AwaitGiantRecovery(hand,watch))
            {
                giantPlatforms.Remove(hand);
                if(!hand.destroyed && hand.__uid==watch.Uid && hand.curAction is GHAction.GH_Grounded &&
                   hand.giant is {destroyed:false,life:>0} && hand._level is {destroyed:false})
                    hand.resetAction();
            }
            orig(hand);
        };
    }

    private static void RecoverGiantHand(HandBase hand)
    {
        giantPlatforms.Remove(hand);
        hand.resetAction();
    }

    private static void EnterGiantPlatform(Giant giant,Hand down,int cell)
    {
        if(giant.hands is not {length:2 or 4} hands || !down.initDone || down.maxLife<=0 ||
           down._level is not {destroyed:false,fx:{},lAudio:{}} || down.cd==null ||
           down.delayer==null || down.move==null || down.spr==null)return;
        for(int i=0;i<hands.length;i++)
            if(hands.getDyn(i) is not HandBase {destroyed:false,initDone:true,delayer:{},cd:{}} part ||
               !IsSameNativeEntity(part.giant,giant) || !SameNativeMobLevel(part._level,down._level))return;
        down.setPosCase(cell,down.cy,0.0,down.yr);
        // Replay the confirmed knockdown transition itself. #1070 reads
        // source, so provide an empty native context. No AttackUtils.hit,
        // item attribution or extra HP debit. #7764 and #7866 own the
        // original burst, ammo, charge decrement, opposing-hand stun,
        // shootBall cancellation, #7822, and the canonical grounded state.
        _=down.tryToPreventDeath(new dc.tool.atk.AttackData(),down.life);
        if(down.curAction is GHAction.GH_Grounded)KeepGiantPlatform(down);
    }
}
