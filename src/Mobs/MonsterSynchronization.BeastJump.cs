using dc.en.mob;
using dc.tool.skill;
using dc.tool.skill.mobSkill;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Werewolf inherits #20658 / #20663. Its jump is prepared directly
    // (#20663 pc287), not by prepareOnOwnerTarget. #28506 cancels the
    // combo and then calls TeleJump. Other teleport skills remain filtered.
    private const string WolfJump="teleportJump", WolfPrep="@oldprep:teleportJump",
        WolfFinish="@oldcc:teleportJump", WolfCancel="@wolf:cancelJump";
    [ThreadStatic] private static TeleJump? preparingWolf;

    private const string WolfRagePrep="@oldprep:rampage";
    [ThreadStatic] private static OldMobSkill? targetedRage;

    private static bool WolfStrike(string? name)=>name is "rampage" or "chain 1" or "chain 2" or "jumpBack";

    private static bool AutonomousWolfStrike(OldMobSkill s) =>
        s.owner is Werewolf w && IsClient(LobbySession.NetRef) && !IsClientNetworkAttackReplayAllowed(w) &&
        BeastArenaAdd(w) && WolfStrike(s.id?.ToString()) && IsSyncMob(w) && TryGetMobSyncId(w,out int id) && id>0;

    // A hero falling through the floor can briefly put an active attacker
    // outside the local view. Wake only an initialized add of the same fight.
    private static bool LiveWolfCast(Werewolf w,ClientMobAttackIntent i,long seq,out int id)
    {
        id=0;
        if(seq<=0 || i.RequiresTargetInArea || i.AttackDir is not (-1 or 1) ||
           i.TargetUserId is <1 or >PartyLimits.MaxPlayers || !w.initDone || w.destroyed || w.life<=0 ||
           w.cd?.fastCheck==null || w.spr is not {destroyed:false,_animManager:not null} || w.move==null ||
           LobbySession.NetRef is not {DrivesCombat:false,LocalSeat:{} seat} net || !IsClient(net) ||
           !BeastAllySeat(w,net,seat) || !seat.Contains(i.TargetUserId) ||
           (id=ApiTryGetSyncId(w))<=0 || !IsSameNativeEntity(w,ApiTryGetMobBySyncId(id)) ||
           ModEntry.me is not {destroyed:false,life:>0} hero || !SameNativeMobLevel(w._level,hero._level) ||
           !TryResolveClientExecuteTargetEntity(w,i.TargetUserId,out _))return false;
        return true;
    }

    private static void RestoreWolfForCast(Werewolf w,ClientMobAttackIntent i,long seq)
    {
        if(!LiveWolfCast(w,i,seq,out int id))return;
        string name=RootAttackSkill(i.SkillId);
        if(name!=WolfJump && !WolfStrike(name) ||
           (i.SkillId!=OldSkillPreparePacketPrefix+name && i.SkillId!=OldSkillChargeCompletePacketPrefix+name) ||
           !TryGetMobOldSkill(w,name,out var skill) || skill is not OldMobSkill ||
           !IsSameNativeEntity(skill.owner,w))return;
        if(IsMobCulledLocally(w))
        {
            PromoteMobToSyncVisibleState(w);
#if TOGETHER_QA
            Log.Information("[WolfCastQA] wake id={Id} seq={Seq} name={Name}",id,seq,name);
#endif
        }
        // #28506 abandons the previous chain on teleport. The old timer
        // cannot execute after a newer, different confirmed windup.
        if(w.getChargingOldSkill() is OldMobSkill {chargeF:>0,ignoreInterrupt:false} held &&
           IsSameNativeEntity(held.owner,w) && held.id?.ToString() is {} old && old!=name && WolfStrike(old))
        {
            held.interrupt();
#if TOGETHER_QA
            Log.Information("[WolfCastQA] close id={Id} seq={Seq} stale={Old} next={Name}",id,seq,old,name);
#endif
        }
    }

    private static bool BeastWolfJump(OldSkill s) =>
        s.owner is Werewolf w && s.id?.ToString()==WolfJump && BeastArenaAdd(w) &&
        SameOriginalSkill(s,w.teleJump);

    private static bool HeldWolfJump(OldMobSkill s) =>
        s is TeleJump && !SameOriginalSkill(s,preparingWolf) &&
        s.owner is Werewolf w && IsClient(LobbySession.NetRef) && BeastWolfJump(s) &&
        IsSyncMob(w) && TryGetMobSyncId(w,out int id) && id>0;

    private static int WolfGoal(TeleJump? jump) =>
        jump?.point is {} point ? LighthouseCue.Target(LighthouseCue.Player,point.x,point.y) : 0;

    private static void InstallBeastJump()
    {
        // #7130 reads this.point back from #7133. A second local draw can
        // telegraph a different ledge from #7136 even if movement converges.
        Hook_TeleJump.chooseDestination+=(orig,jump)=>
            preparingWolf is {} live && SameOriginalSkill(live,jump) && live.point!=null ?
                live.point:orig(jump);
        Hook_OldSkill.interrupt+=(orig,s)=>
        {
            if(s is not TeleJump {chargeF:>0,ignoreInterrupt:false,owner:Werewolf w} leap ||
               !IsHost(LobbySession.NetRef) || !BeastWolfJump(s))
            { orig(s);return; }
            int goal=WolfGoal(leap);
            orig(s);
            if(goal!=0 && s.chargeF<=0 && !w.destroyed && w.life>0 &&
               SameNativeMobLevel(w._level,currentLevel))
                TrySendHostMobAttack(w,WolfCancel,false,goal);
        };
    }

    private static bool ReplayBeastJump(Werewolf w,ClientMobAttackIntent i,long seq)
    {
        if(i.SkillId is not (WolfPrep or WolfFinish or WolfCancel))return false;
        if(seq<=0 || i.RequiresTargetInArea || i.TargetUserId is <1 or >PartyLimits.MaxPlayers || i.AttackDir is not (-1 or 1) ||
           LobbySession.NetRef is not {DrivesCombat:false,LocalSeat:{} seat} net || !IsClient(net) ||
           !BeastAllySeat(w,net,seat) || !w.initDone ||
           w.cd==null || w.spr?._animManager==null || w._level?.map is not {} map ||
           ApiTryGetSyncId(w) is not (>0 and var id) || !IsSameNativeEntity(w,ApiTryGetMobBySyncId(id)) ||
           w.teleJump is not {jumpData:{jumpFrom:not null,jumpTo:not null}} jump ||
           !IsSameNativeEntity(w,jump.owner) || !BeastWolfJump(jump) ||
           !LighthouseCue.ReadTarget(i.Data,map.wid,map.hei,out int kind,out int x,out int y) ||
           kind!=LighthouseCue.Player)return true;
        if(i.SkillId==WolfCancel)
        {
            if(jump.chargeF>0 && !jump.ignoreInterrupt && WolfGoal(jump)==i.Data)jump.interrupt();
            return true;
        }
        // #28981 dereferences class bucket 28900 inside listAlikes.
        if(!seat.Contains(i.TargetUserId) ||
           w._level.entitiesByClass?.get(28900) is not dc.hl.types.ArrayObj {length:>0} ||
           !TryResolveClientExecuteTargetEntity(w,i.TargetUserId,out var target) || target==null ||
           !SameNativeMobLevel(w._level,target._level))return true;
        var clean=new ClientMobAttackIntent(i.SkillId,false,null,i.TargetUserId,i.AttackDir);
        var previous=preparingWolf;
        try
        {
            NoteClientAttackCommit(w,clean,seq);
            RegisterClientNetworkAttackExecuted(w);
            TrySetClientMobAttackTarget(w,i.TargetUserId,i.AttackDir,forceRetarget:true);
            TryWakeMobForForcedSimulation(w);
            void Bind()
            {
                w.aTarget=target;
                w.dir=i.AttackDir;
                jump.forceSetPoint(x,y);
            }
            Bind();
            if(i.SkillId==WolfPrep)
            {
                if(jump.chargeF>0 || jump.chargeMaxF<=0 || jump.chargeMul<=0 || !jump.isReady())return true;
                preparingWolf=jump;
                if(!jump.prepare(null))return true;
                Bind();
            }
            else
            {
                // The owner's sequenced finish is authoritative even when a
                // previous wind-up was culled. Never feed the cell into the skill.
                var book=clientCommittedArea.GetOrCreateValue(w);
                if(book.Skills.TryGetValue(WolfJump,out var old) && old.HasExecuted)book.Skills[WolfJump]=new();
                WithReplicaNativeEffectTransaction(w,()=>
                {
                    jump.chargeF=0;
                    InvokeOldSkillChargeComplete(jump);
                    Bind();
                    ReplayHostCommittedFinish(jump,()=>jump.execute(null));
                });
                lock(Sync)clientQueuedOldSkillMarkers.Remove(w);
            }
#if TOGETHER_QA
            Log.Information("[WolfJumpQA] skill={Skill} seq={Seq} id={Id} goal={Goal} x={X} y={Y}",
                i.SkillId,seq,ApiTryGetSyncId(w),WolfGoal(jump),jump.jumpData.jumpTo.x,jump.jumpData.jumpTo.y);
#endif
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobsSync] Beast Werewolf jump {Skill} seq={Seq}",i.SkillId,seq);
        }
        finally{preparingWolf=previous;}
        return true;
    }
}
