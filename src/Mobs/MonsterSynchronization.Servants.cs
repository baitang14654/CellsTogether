using dc;
using dc.en;
using dc.en.mob;
using dc.en.inter;
using dc.en.ltrap;
using dc.tool.skill;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed record ServantDash(int Cue,dc.pr.Level Level,long Until);
    private static readonly ConditionalWeakTable<AmazonBrutal,ServantDash> servantDashes=new();
    private static readonly ConditionalWeakTable<AmazonBase,ServantDash> activeDashAim=new();

    private static void ApplyServantDashPose(AmazonBrutal b,int pose)
    {
        if(servantDashes.TryGetValue(b,out var dash))
        {
            if(dash.Until<Environment.TickCount64 || !SameNativeMobLevel(dash.Level,b._level) ||
               b.playingDeathAnim || b.playingPotionAnim || b.move==null || b.spr==null || b.cd==null)
                servantDashes.Remove(b);
            else if(pose==0)
            {
                servantDashes.Remove(b);
                if(b.dashPhase || b.onWall)b.stopDashPhase();
            }
        }
        b.dashPhase=(pose&1)!=0;
        b.spinning=(pose&2)!=0;
        b.onWall=(pose&4)!=0;
    }

    // An interrupted windup has no @oldcc. #1506 returns without changing
    // chargeF when ignoreInterrupt is set. Only mirror a real transition.
    // #7198 may run from a local wall timer while the simulation has
    // already returned to an atkA -> atkB -> atkC chain. Its PC273 calls
    // #4959 on dashAtk. Keep the wall handling, suppress only this extra
    // replica charge. Network windups bind their own wall via @27116.
    [ThreadStatic] private static AmazonBrutal? localWallTimer;
    private static bool IsLocalWallCharge(OldMobSkill s) =>
        localWallTimer is {} b && s.id?.ToString()=="dashAtk" &&
        s.owner is AmazonBrutal owner && IsSameNativeEntity(owner,b);

    private static void InstallServantInterrupts()
    {
        InstallServantTravel();
        InstallServantWalls();
        // #7196 can fire the local wall CD one tick after the ordered
        // dash started. #7198 rerolls the target in #7193, then calls
        // prepare a second time. Leave the validated charge intact.
        Hook_AmazonBrutal.startDashPhase+=(orig,b,wall,force)=>
        {
            if(!b.destroyed && b.life>0 && LobbySession.NetRef is {IsAlive:true,DrivesCombat:false} n &&
               ModEntry.Instance?.ServantSeat(n,b)!=null && b.targetWallPos!=null && b.hasOldSkill("dashAtk".AsHaxeString()) &&
               b.getOldSkill("dashAtk".AsHaxeString()) is OldMobSkill {chargeF:>0} current &&
               IsSameNativeEntity(current.owner,b) &&
               activeDashAim.TryGetValue(ServantRoomKey(b),out var cue) && cue.Until>=Environment.TickCount64 &&
               SameNativeMobLevel(cue.Level,b._level) && CaptureServantAim(b,"@oldprep:dashAtk")==cue.Cue)
                return;
            var previous=localWallTimer;
            localWallTimer=!b.destroyed && b.life>0 && LobbySession.NetRef is {IsAlive:true,DrivesCombat:false} follower &&
                ModEntry.Instance?.ServantSeat(follower,b)!=null && !HasResidentBranchPresentation(b) ? b : null;
            try{orig(b,wall,force);}
            finally{localWallTimer=previous;}
        };
        Hook_OldSkill.interrupt+=(orig,s)=>
        {
            if(!IsHost(LobbySession.NetRef) || s is not OldMobSkill {owner:AmazonTactic {destroyed:false} owner} ||
               s.chargeF<=0 || s.ignoreInterrupt || s.id?.ToString() is not ("shoot" or "airShoot"))
            {
                orig(s);
                return;
            }
            string skill=s.id.ToString()!;
            orig(s);
            if(s.chargeF>0 || owner.destroyed || owner.life<=0 || !SameNativeMobLevel(owner._level,currentLevel))return;
            TrySendHostMobAttack(owner,"@twcancel:"+skill,false,null);
        };
    }

    private static void MirrorServantInterrupt(AmazonTactic owner,string packet,long seq)
    {
        if(seq<=0 || owner.life<=0 || !owner.initDone || owner.destroyed ||
           !SameNativeMobLevel(owner._level,currentLevel) || HasResidentBranchPresentation(owner) ||
           !TryGetMobOldSkill(owner,RootAttackSkill(packet),out var resolved) ||
           resolved is not OldMobSkill {chargeF:>0} skill || !IsSameNativeEntity(skill.owner,owner))return;
        CancelServantShot(owner,skill);
#if TOGETHER_QA
        TowerRecord(owner,"cancelled",RootAttackSkill(packet),seq,new
        {
            skill.chargeF,owner.isChargingTargetedShoot,airFx=owner.amazonAirShootArrowFx!=null
        });
#endif
    }

    // Both execution and interruption call @27273, which unconditionally
    // dereferences all three particles allocated by @27274.
    private static bool HasServantReticle(AmazonTactic a) =>
        a.amazonTargetFxBig!=null && a.amazonTargetFxMedium!=null && a.amazonTargetFxLittle!=null;

    private static void CancelServantShot(AmazonTactic archer,OldMobSkill skill)
    {
        if(skill.id?.ToString()=="airShoot" || HasServantReticle(archer))skill.interrupt();
        else archer.isChargingTargetedShoot=false;
        skill.chargeF=0;
    }

    private static bool ServantNeedsAim(Mob mob,string skill) =>
        IsServantTravel(mob,skill) ||
        mob is AmazonTactic && skill is ("shoot" or "topDownShoot" or "airShoot") ||
        mob is AmazonBrutal && skill=="dashAtk" ||
        mob is AmazonSurvival && skill=="wreckingBallThrow";

    private static bool IsServantCommit(Mob mob,string skill) =>
        ServantNeedsAim(mob,skill) ||
        mob is AmazonBrutal && LighthouseCue.IsBladeChain(skill) ||
        mob is AmazonBase && CoopCombatScopeRules.IsAuthorityTimedAmazonMelee(mob is AmazonSurvival,skill);

    // #7260 may select a barrel or a pulley's trigger plate instead of the
    // fighter in aTarget. Never reroll that selection on another machine.
    private static IEnumerable<(string?,double)> BladeCharges(AmazonBrutal sister)
    {
        if(sister.oldSkills is not {} list)yield break;
        for(int i=0;i<list.length;i++)
        {
            if(list.getDyn(i) is not OldSkill s || !IsSameNativeEntity(s.owner,sister))
            {
                yield return (null,0);
                yield break;
            }
            yield return (s.id?.ToString(),s.chargeF);
        }
    }

    private static int CaptureServantAim(Mob mob,string packet)
    {
        if(mob is AmazonBase sister && IsServantTravel(sister,RootAttackSkill(packet)))
            return CaptureServantTravel(sister,RootAttackSkill(packet));
        if(mob is AmazonSurvival survival)
            return survival.atkType is {} type ? LighthouseCue.Ball((int)type.Index) : 0;
        if(mob is AmazonBrutal brutal)
            return brutal.targetWallPos is {} wall ? LighthouseCue.Wall(brutal.wallSide?.ToString(),wall.x,wall.y) : 0;
        var archer=(AmazonTactic)mob;
        return packet switch
        {
            "@oldprep:shoot" when archer.curTarget is {} p && archer.curTargetEntity!=null =>
                LighthouseCue.Target(archer.curTargetIsHero ? LighthouseCue.Player :
                    archer.curTargetEntity is ExplosiveBarrel ? LighthouseCue.Barrel : LighthouseCue.Plate,p.cx,p.cy),
            "@oldcc:shoot" => LighthouseCue.Angle(archer.curTargetedShootAngle),
            "@oldprep:topDownShoot" or "@oldcc:topDownShoot" when archer.curTarget is {} d =>
                LighthouseCue.Target(LighthouseCue.Player,d.cx,d.cy),
            "@oldprep:airShoot" or "@oldcc:airShoot" => LighthouseCue.Air(
                archer.airShootTargetX,archer.airShootTargetY,archer.airShootIsDownAnim,
                archer.acrossBossRoomAirShootForced,archer.telejumping),
            _ => 0
        };
    }

    private static Entity? FindServantProp(AmazonTactic archer,int kind,int cx,int cy)
    {
        var level=archer._level;
        if(level==null)return null;
        // #7260 uses the concrete Pulley bucket but targets its *plate*.
        // Some replica maps register the attachment as its own Entity.
        // Resolve the exact cell only, and never fall back to the Hero.
        int clid=kind==LighthouseCue.Barrel ? ExplosiveBarrel.Class.__eclids.getDyn(0) : 29422;
        var bucket=level.entitiesByClass?.get(clid) as dc.hl.types.ArrayObj;
        Entity? result=null;
        bool Match(dc.hl.types.ArrayObj? objects)
        {
            if(objects==null)return true;
            for(int i=0;i<objects.length;i++)
            {
                Entity? candidate=objects.getDyn(i) switch
                {
                    ExplosiveBarrel barrel when kind==LighthouseCue.Barrel => barrel,
                    Pulley {destroyed:false} pulley when kind==LighthouseCue.Plate => pulley.triggerPlate,
                    PulleyAttachPoint plate when kind==LighthouseCue.Plate => plate,
                    _ => null
                };
                if(candidate==null || candidate.destroyed || !SameNativeMobLevel(level,candidate._level) ||
                   candidate.cx!=cx || candidate.cy!=cy)continue;
                if(result!=null && !IsSameNativeEntity(result,candidate))return false;
                result=candidate;
            }
            return true;
        }
        if(!Match(bucket) || result==null && !Match(level.entities))return null;
#if TOGETHER_QA
        TowerRecord(archer,"prop","shoot",data:new {kind,cx,cy,bucket=bucket?.length,uid=result?.__uid,
            resolved=result?.GetType().Name});
#endif
        return result;
    }

    private static bool BindServantAim(Mob mob,string skill,ClientMobAttackIntent intent,
        Entity target,bool afterPrepare)
    {
        if(mob._level is not {destroyed:false,map:{} map} || mob.destroyed || mob.life<=0 ||
            target.destroyed || !SameNativeMobLevel(mob._level,target._level))return false;
        if(mob is AmazonBrutal brutal)
        {
            // @27116 computes the telegraph in a private closure and
            // dereferences targetWallPos four times. Bind before preparing.
            if(!LighthouseCue.ReadWall(intent.Data,map.wid,map.hei,out string side,out int wx,out int wy))return false;
            if(afterPrepare)
            {
                if(CaptureServantAim(brutal,intent.SkillId)!=intent.Data)return false;
                if(intent.SkillId=="@oldprep:dashAtk")
                    activeDashAim.AddOrUpdate(ServantRoomKey(brutal),new ServantDash(intent.Data.GetValueOrDefault(),
                        mob._level,Environment.TickCount64+2000));
                if(intent.SkillId=="@oldcc:dashAtk")
                {
                    activeDashAim.Remove(ServantRoomKey(brutal));
                    servantDashes.AddOrUpdate(brutal,new ServantDash(intent.Data.GetValueOrDefault(),
                        mob._level,Environment.TickCount64+6500));
                }
                return true;
            }
            servantDashes.Remove(brutal);
            brutal.targetWallPos=new Hashlink.Virtuals.virtual_x_y_<int,int>{x=wx,y=wy};
            brutal.wallSide=side.AsHaxeString();
            return true;
        }
        if(mob is AmazonSurvival survival)
        {
            if(!LighthouseCue.ReadBall(intent.Data,out int index) ||
               survival.chainHookLeft==null || survival.chainHookRight==null)return false;
            if(afterPrepare && (survival.atkType==null || (int)survival.atkType.Index!=index))
            {
                // @27192 switches on the index, but @27191 and #6995
                // compare identity with the v35 enum globals. A freshly
                // allocated Top plays atkC and still launches horizontally.
                // #6725 returns the canonical value from __evalues__.
                if(NativeBossActions.Action<BallAtkType>(dc.Type.Class.createEnumIndex(BallAtkType.Class,index,null)) is not {} selected ||
                   (int)selected.Index!=index)return false;
                survival.atkType=selected;
                if(intent.SkillId=="@oldprep:wreckingBallThrow")
                {
                    string group=index switch {0=>"atkBLoad",1=>"atkCLoad",_=>"atkDLoad"};
                    survival.spr?._animManager?.play(group.AsHaxeString(),null,null)?.stopOnLastFrame(Ref<bool>.Null);
                }
            }
            return true;
        }
        var archer=(AmazonTactic)mob;
        if(skill=="airShoot")
        {
            if(!LighthouseCue.ReadAir(intent.Data,map.wid,map.hei,out int x,out int y,
               out bool down,out bool forced,out bool airborne))return false;
            archer.acrossBossRoomAirShootForced=forced;
            archer.airShootIsDownAnim=down;
            archer.airShootTargetX=x;
            archer.airShootTargetY=y;
            archer.telejumping=airborne;
            // @27282 unconditionally kills the particle made at @27281.
            return !afterPrepare || archer.amazonAirShootArrowFx!=null;
        }
        if(intent.SkillId=="@oldcc:shoot")
        {
            if(!archer.isChargingTargetedShoot || !HasServantReticle(archer) ||
               !LighthouseCue.ReadAngle(intent.Data,out var radians))return false;
            archer.angle=archer.curTargetedShootAngle=radians;
            return true;
        }
        if(!LighthouseCue.ReadTarget(intent.Data,map.wid,map.hei,out int kind,out int cx,out int cy) ||
            skill=="topDownShoot" && kind!=LighthouseCue.Player)return false;
        if(afterPrepare)return skill!="shoot" || HasServantReticle(archer);
        Entity? aim=kind==LighthouseCue.Player ? target : FindServantProp(archer,kind,cx,cy);
        if(aim==null)return false;
        archer.curTarget=new dc.tool.CPoint(cx,cy);
        archer.curTargetEntity=aim;
        archer.curTargetIsHero=kind==LighthouseCue.Player;
        return true;
    }

    private static bool PrepareServantAim(Mob mob,OldMobSkill oldSkill,string skill,
        ClientMobAttackIntent intent,Entity target)
    {
        if(oldSkill.owner is not Mob owner || !IsSameNativeEntity(owner,mob) ||
            !BindServantAim(mob,skill,intent,target,false))return false;
        // A late join with just the finish has neither a selected target
        // nor the three reticle particles required by @27273.
        if(intent.SkillId=="@oldcc:shoot")return false;
        // #7198 can have already prepared a replica dash while the real
        // sister was still teleporting. @27116 caches the wall endpoints
        // in its closure. A fresh host windup must replace that local load
        // even when the actor and skill object are the same.
        if(mob is AmazonBrutal blade && intent.SkillId=="@oldprep:dashAtk" && oldSkill.chargeF>0 &&
           LobbySession.NetRef is {IsAlive:true,DrivesCombat:false} replica &&
           ModEntry.Instance?.ServantSeat(replica,blade)!=null && !HasResidentBranchPresentation(blade) &&
           oldSkill.id?.ToString()=="dashAtk" && !oldSkill.ignoreInterrupt)
        {
            activeDashAim.Remove(ServantRoomKey(blade));
            oldSkill.interrupt();
            if(oldSkill.chargeF>0 || !BindServantAim(mob,skill,intent,target,false))return false;
        }
        mob.aTarget=target;
        if(intent.AttackDir is -1 or 1)mob.dir=intent.AttackDir;
        if(!BeginServantCharge(oldSkill,null,true))return false;
        if(!BindServantAim(mob,skill,intent,target,true))return false;
#if TOGETHER_QA
        if(towerWitness && intent.SkillId.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal))
        {
            var archer=mob as AmazonTactic;
            TowerRecord(mob,"armed",skill,data:new
            {
                key=CaptureServantAim(mob,intent.SkillId),
                reticle=archer?.isChargingTargetedShoot==true && archer.curTarget!=null &&
                    archer.curTargetEntity is {destroyed:false} && archer.amazonTargetFxBig!=null &&
                    archer.amazonTargetFxMedium!=null && archer.amazonTargetFxLittle!=null,
                target=ResolveHostTargetUserId(archer?.curTargetEntity,LobbySession.NetRef?.id??0)
            });
        }
#endif
        return true;
    }
}
