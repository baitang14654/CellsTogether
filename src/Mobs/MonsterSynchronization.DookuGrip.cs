using dc;
using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost.GhostBase;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A landing may synchronously enqueue a prepare (#29277). Retain only
    // value snapshots and the live boss for this one call stack.
    private sealed class DookuStep(Dooku boss)
    {
        internal readonly Dooku Boss=boss;
        internal readonly List<Action> FollowUps=[];
    }
    [ThreadStatic] private static DookuStep? steppingDooku;

    private static bool ReplicaDooku(Dooku b) => IsClient(LobbySession.NetRef) &&
        b is {destroyed:false,life:>0,started:true,_level:{destroyed:false} level} &&
        level.map?.id?.ToString()=="DookuArena" && level.game?.curCine is not {destroyed:false} &&
        SameNativeMobLevel(level,currentLevel) && IsSyncMob(b) && !HasResidentBranchPresentation(b) &&
        ModEntry.Instance?.CombatSourceOnThisFloor()==true;

    private static bool TryPrepareStep(Dooku boss,double x,double y,bool shadow)
    {
        // #29277 reads tcx/tcy chosen in #10959. Replica AI has no
        // authoritative destination. Use the existing receipt's feet,
        // including the (cy+1)*24 floor boundary, only in the same arena.
        if(!ReplicaDooku(boss) || boss._level is not {map:{} map} level ||
           !double.IsFinite(x) || !double.IsFinite(y) ||
           x<24 || y<24 || x>=map.wid*24 || y>=map.hei*24)return false;
        int cx=(int)(x/24),cy=(int)(y/24);
        if(ReplicaFloor(level,cx,cy,y))cy--;
        if(cy<=0 || map.getRoomAt(cx,cy) is not {} room ||
           map.getRoomAt(boss.cx,boss.cy)?.id!=room.id)return false;
        ModEntry.Instance?.LeaveDrainPosition(boss);
        boss.tcx=cx;boss.tcy=cy;
#if TOGETHER_QA
        if(shadow)Serilog.Log.Information("[StepQA] cell={X},{Y} left={Charge} at={At}",cx,cy,
            boss.getChargingOldSkill()?.id?.ToString()??"none",Environment.TickCount64);
        else Serilog.Log.Information("[DookuTpQA] cell={X},{Y} left={Charge} at={At}",cx,cy,
            boss.getChargingOldSkill()?.id?.ToString()??"none",Environment.TickCount64);
#endif
        return true;
    }

    internal static GhostKing? RemoteDrainActor(int player) =>
        ResolveHostPlayerCombatEntity(player) as GhostKing;

    // The native target picker can prefer the local player on every replica.
    // #29302 tests nemesisTarget rather than the explicit OldMobSkill target.
    // Restrict this correction to the committed grab and restore it on exit.
    [ThreadStatic] private static (Dooku Boss,int Target,int Dir)? replayGrab;

    private static void PlayDookuCommit(Dooku boss,int peer,int dir,long seq,string id,Action play)
    {
        if(id==OldSkillChargeCompletePacketPrefix+"soulEater" && ModEntry.Instance is {} mod &&
            mod.DeferReplicaDrain(boss,peer,seq,()=>
            {
                play();
                mod.DookuCommitted(boss,ApiTryGetSyncId(boss),peer,seq,id,false);
            }))return;
        var old=replayGrab;
        if(id==OldSkillChargeCompletePacketPrefix+"grab")replayGrab=(boss,peer,dir);
        bool watching=id==OldSkillChargeCompletePacketPrefix+"soulEater" && boss.grabbedHero==null;
        var before=watching ? boss.grabFxAlpha : null;
        try { play(); }
        finally
        {
            replayGrab=old;
            if(watching)ModEntry.Instance?.DiscardDrainReprepare(boss,before);
        }
        ModEntry.Instance?.DookuCommitted(boss,ApiTryGetSyncId(boss),peer,seq,id,false);
    }

    // Only the authority owns boss HP. The replica still runs the entire
    // native update, including the real Hero's separate AttackUtils.hit.
    [ThreadStatic] private static Dooku? tickingReplicaDrain;

    private static void ExecuteGrip(NetNode n,Dooku boss,Entity? target,Action play)
    {
        var previous=boss.nemesisTarget;
        if(!n.DrivesCombat)
        {
            // A bystander must never be grabbed, including when their Hero
            // is inside the hit box and the selected player dodged.
            target=null;
            if(replayGrab is {} cast && IsSameNativeEntity(cast.Boss,boss))
            {
                if(cast.Dir is -1 or 1)boss.dir=cast.Dir;
                if(cast.Target==n.id && ModEntry.me is {destroyed:false,life:>0} mine &&
                    !ModEntry.IsEntityDownedForCombat(mine) && SameNativeMobLevel(mine._level,boss._level))
                    target=mine;
            }
        }
        if(TryGetHybridHeroProbeGhost(target,out var ghost))target=ghost;
#if TOGETHER_QA
        Serilog.Log.Information("[DookuGripQA] visitor p={Seat} id={Id} peer={Peer} empty={Empty} at={At}",
            n.id,ApiTryGetSyncId(boss),ResolveHostTargetUserId(target,n.id),target==null,Environment.TickCount64);
#endif
        boss.nemesisTarget=target;
        try { play(); }
        finally { boss.nemesisTarget=previous; }
    }

    // Called *inside* the ordinary AI scope only for the native drain's
    // update. #29307 needs a Hero to compute its native boss healing ticks.
    // The probe guards discard damage and control calls. #29309 can remove
    // the reference itself. No frame or viewport ever owns this body.
    private static void UpdateRemoteDrain(Dooku boss,Action update)
    {
        if(boss.grabbedHero!=null || ModEntry.Instance?.DrainTarget(boss) is not {} remote ||
           !TryGetSafeSpatialHeroProbe(remote,boss._level,out var body))
        {update();return;}
        boss.grabbedHero=body;
        try { update(); }
        finally
        {
            if(IsSameNativeEntity(boss.grabbedHero,body))boss.grabbedHero=null;
        }
    }
}
