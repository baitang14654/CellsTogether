using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static bool QueenInstantSkill(Mob mob,string skill) =>
        mob is Queen && skill is ("splitScreenTest" or "swap" or "gapCloser" or "backDash") &&
        TryGetMobOldSkill(mob,skill,out var original) && original is OldMobSkill {chargeMaxF:<=0} &&
        original.owner is Mob owner && IsSameNativeEntity(mob,owner);

    // The mob-generation and sequence checks precede both the ordinary and
    // deferred attack routes. Each accepted @oldcc here is its own finished
    // action. #8707 PC94 sets the last round's cooldown to 0.01 seconds, so
    // neither a wall-clock delay nor a charge timer can distinguish its cuts.
    private static void ReplayQueenInstant(Queen queen,OldMobSkill original,string skill,
        ClientMobAttackIntent intent,long seq)
    {
        var n=LobbySession.NetRef;
        if(n is not {IsAlive:true} || !IsClient(n) || !LobbySession._inActualRun ||
           seq<=0 || intent.SkillId!=OldSkillChargeCompletePacketPrefix+skill ||
           intent.RequiresTargetInArea || intent.Data is not (null or 0) || intent.TargetUserId is <1 or >PartyLimits.MaxPlayers ||
           intent.AttackDir is not (-1 or 1) || queen.destroyed || queen.life<=0 ||
           !SameNativeMobLevel(queen._level,ModEntry.me?._level) ||
           original.chargeMaxF>0 || original.id?.ToString()!=skill ||
           original.owner is not Mob owner || !IsSameNativeEntity(owner,queen) ||
           !clientCommittedArea.TryGetValue(queen,out var book) || book.Session!=n ||
           !SameNativeMobLevel(book.Level,queen._level) ||
           !TryResolveClientExecuteTargetEntity(queen,intent.TargetUserId,out var target))return;
        RegisterClientNetworkAttackExecuted(queen);
        TrySetClientMobAttackTarget(queen,intent.TargetUserId,intent.AttackDir,forceRetarget:true);
        TryWakeMobForForcedSimulation(queen);
        if(target.destroyed || !SameNativeMobLevel(queen._level,target._level))return;
        book.Skills[skill]=new();
        var previous=queen.nemesisTarget;
        int prior=queen.bossLevel;
        bool finalCut=skill=="splitScreenTest" && (prior==6 ||
            s_dynamicBossSkillBuiltLevel.TryGetValue(queen,out var built) && built.Value==6);
        try
        {
            // @29874, @29876 and @29870 read nemesisTarget in addition to
            // aTarget. Never substitute the observer for the selected peer.
            queen.nemesisTarget=target;
            // #29870 batches level 6 into just one delayed release. The
            // phase used to build this skill is scoped to its native call.
            // CT1 carries the actual warning geometry and every #8708 pass.
            if(finalCut)queen.bossLevel=6;
            WithReplicaNativeEffectTransaction(queen,()=>
                ReplayHostCommittedFinish(original,()=>original.execute(null)));
        }
        finally
        {
            if(finalCut)
            {
                queen.bossLevel=prior;
                // #8790 shortens the final delay using the simulator's
                // safe spot. A replica must not advance its own release.
                queen.lastCutReady=false;
            }
            queen.nemesisTarget=previous;
        }
        lock(Sync)clientQueuedOldSkillMarkers.Remove(queen);
    }
}
