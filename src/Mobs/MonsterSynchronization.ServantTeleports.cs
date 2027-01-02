using dc.en;
using dc.en.mob;
using dc.tool.skill;
using dc.tool.skill.mobSkill;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // TeleJump uses #7136/#7142. The short warps use three different
    // callbacks: @27162, @27271, and @27123 (plain OldSkill).
    private static bool IsServantTravel(Mob mob,string skill) =>
        mob is (AmazonSurvival or AmazonTactic or AmazonBrutal) && skill=="teleport" ||
        mob is (AmazonSurvival or AmazonTactic) && skill=="teleportJump";

    private static int CaptureServantTravel(AmazonBase s,string skill)
    {
        if(skill=="teleportJump")
            return s.teleJump?.point is {} p ? LighthouseCue.Target(0,p.x,p.y) : 0;
        if(s.teleportTo is not {} to)return 0;
        int cell=LighthouseCue.Target(0,to.cx,to.cy);
        return cell==0 ? 0 : cell|(s.fledChase?1<<29:0)|((s.tpAwayFromHeroBool || archerTeleportAway!=null && IsSameNativeEntity(archerTeleportAway,s))?1<<28:0);
    }

    // @27271 consumes tpAwayFromHeroBool before execute sends the finish.
    // Retain the branch for this synchronous update only, never its position.
    [ThreadStatic] private static AmazonTactic? archerTeleportAway;
    private static void TickArcherTravel(AmazonTactic owner,Action run)
    {
        var prior=archerTeleportAway;
        archerTeleportAway=owner.tpAwayFromHeroBool ? owner : null;
        try{run();}
        finally{archerTeleportAway=prior;}
    }

    private sealed record ServantTravel(AmazonBase Owner,OldSkill Skill,int X,int Y);
    [ThreadStatic] private static ServantTravel? servantTravel;
    [ThreadStatic] private static OldMobSkill? targetedServantJump;

    private static bool HeldServantTravel(OldSkill skill) =>
        skill.owner is AmazonBase owner && IsClient(LobbySession.NetRef) &&
        IsServantTravel(owner,skill.id?.ToString()??"") &&
        !SameOriginalSkill(servantTravel?.Skill,skill) &&
        IsSyncMob(owner) && !HasResidentBranchPresentation(owner) &&
        TryGetMobSyncId(owner,out int id) && id>0;

    private static bool ServantWarpSpot(AmazonBase owner)
    {
        if(servantTravel is not {Skill: not TeleJump} t || !IsSameNativeEntity(owner,t.Owner))return false;
        owner.teleportTo=new dc.tool.CPoint(t.X,t.Y);
        return true;
    }

    private static void InstallServantTravel()
    {
        InstallServantRooms();
        InstallServantLanding();
        // #7191 creates the blade sister's warp with createOldSkill.
        // #1527 calls dynOnChargeComplete *before* execute, so gating just
        // execute still teleports her and draws a second set of particles.
        Hook_OldSkill.update+=(orig,s)=>
        {
            if(s is OldMobSkill || s.chargeF<=0){orig(s);return;}
            if(s.owner is LancerPurple lancer && s.id?.ToString() is {} jump &&
               VerticalBeastLance(lancer,jump) && IsClient(LobbySession.NetRef) && IsSyncMob(lancer))
            {
                UpdateBeastLance(lancer,s,jump,orig);
                return;
            }
            if(s.owner is not AmazonBrutal blade ||
               s.id?.ToString()!="teleport" || !HeldServantTravel(s)){orig(s);return;}
            var action=ClientAreaCompletion(blade,"teleport",false);
            if(blade.destroyed || blade.life<=0 || action.HasExecuted ||
               action.IsExpired(Environment.TickCount64) || blade.teleportTo==null)
            {
                if(!blade.destroyed && blade.life>0 && !s.ignoreInterrupt)s.interrupt();
                s.chargeF=0;
                return;
            }
            if(s.chargeF<=.010001)return;
            bool before=s.hasDynamicCharge;
            s.hasDynamicCharge=true;
            try{orig(s);}
            finally{s.hasDynamicCharge=before;}
        };
        Hook_AmazonBrutal.findSpotInBossRoom+=(orig,b)=>
        {
            if(servantTravel is {Skill: not TeleJump} travel && IsSameNativeEntity(b,travel.Owner))
                b.spotInBossRoom=new dc.tool.CPoint(travel.X,travel.Y);
            else orig(b);
        };
        // #7071 and #7264 call #4957 directly. Most other OldMobSkills
        // use #4959, already published by Hook_OldMobSkill_prepareOnOwnerTarget.
        Hook_OldMobSkill.prepareOnOwnerTarget+=(orig,s,area,data)=>
        {
            if(LocalBallWindup(s))return false;
            if(IsLocalWallCharge(s))
            {
#if TOGETHER_QA
                if(towerWitness && s.owner is AmazonBrutal sister)
                    TowerRecord(sister,"localWallBlocked","dashAtk",data:new {s.chargeF});
#endif
                return false;
            }
            if(HeldServantTravel(s) || HeldWolfJump(s) || AutonomousWolfStrike(s))return false;
            if(s.owner is Werewolf w && BeastArenaAdd(w) && SameOriginalSkill(s,w.rampageSkl))
            {
                var saved=targetedRage;
                targetedRage=s;
                try{return orig(s,area,data);}
                finally{targetedRage=saved;}
            }
            if(s is not TeleJump || s.owner is not (AmazonBase or Werewolf))return orig(s,area,data);
            var prior=targetedServantJump;
            targetedServantJump=s;
            try{return orig(s,area,data);}
            finally{targetedServantJump=prior;}
        };
        Hook_OldMobSkill.prepare+=(orig,s,data)=>
        {
            if(LocalBallWindup(s))return false;
            if(HeldServantTravel(s) || HeldWolfJump(s) || AutonomousWolfStrike(s))return false;
            bool prepared=orig(s,data);
            // #20663 pc572 calls prepare directly, bypassing the usual
            // prepareOnOwnerTarget hook. #28503 owns the roar and rage loop.
            if(prepared && s is {chargeF:>0,owner:Werewolf angry} && IsHost(LobbySession.NetRef) &&
               BeastArenaAdd(angry) && !SameOriginalSkill(s,targetedRage) &&
               SameOriginalSkill(s,angry.rampageSkl) && s.id?.ToString()=="rampage" &&
               !angry.destroyed && angry.life>0 && SameNativeMobLevel(angry._level,currentLevel))
                TrySendHostMobAttack(angry,WolfRagePrep,false,null,angry.aTarget);
            if(prepared && s is TeleJump {chargeF:>0,point:not null,owner:Werewolf w} &&
               !SameOriginalSkill(s,targetedServantJump) && IsHost(LobbySession.NetRef) &&
               !w.destroyed && w.life>0 && BeastWolfJump(s) && SameNativeMobLevel(w._level,currentLevel))
                TrySendHostMobAttack(w,WolfPrep,false,null,w.aTarget);
            if(prepared && s is TeleJump {chargeF:>0,point:not null,owner:AmazonBase owner} &&
               s.id?.ToString()=="teleportJump" && IsServantTravel(owner,"teleportJump") &&
               !SameOriginalSkill(s,targetedServantJump) && IsHost(LobbySession.NetRef) &&
               !owner.destroyed && owner.life>0 && SameNativeMobLevel(owner._level,currentLevel))
                TrySendHostMobAttack(owner,"@oldprep:teleportJump",false,null,owner.aTarget);
            return prepared;
        };
        Hook_OldSkill.interrupt+=(orig,s)=>
        {
            // Interrupts have no native release. Revoke the exact active charge.
            if(!IsHost(LobbySession.NetRef) ||
               s is not {owner:AmazonBase owner,chargeF:>0,ignoreInterrupt:false} ||
               s.id?.ToString() is not {} move || !IsServantTravel(owner,move) ||
               (move=="teleportJump" && !SameOriginalSkill(s,owner.teleJump)))
            {
                orig(s);
                return;
            }
            orig(s);
            if(s.chargeF<=0 && !owner.destroyed && owner.life>0 && SameNativeMobLevel(owner._level,currentLevel))
                TrySendHostMobAttack(owner,"@twcancel:"+move,false,null);
        };
        // Match the original picker only inside this exact charge, so its
        // tell uses the host's destination from the first rendered frame.
        Hook_AmazonSurvival.chooseDestination+=(orig,s)=>
            servantTravel is {Skill:TeleJump j} t && IsSameNativeEntity(s,t.Owner) ? j.point : orig(s);
        Hook_AmazonTactic.getSpotPosition+=(orig,s)=>
            servantTravel is {Skill:TeleJump j} t && IsSameNativeEntity(s,t.Owner) ? j.point : orig(s);
        Hook_AmazonBase.pickASpotToTP+=(orig,s,far,close)=>
        {
            if(!ServantWarpSpot(s))orig(s,far,close);
        };
        Hook_AmazonBase.findTPSpotBehindHero+=(orig,s,close)=>ServantWarpSpot(s) || orig(s,close);
        Hook_AmazonBase.teleportCloseToHero+=(orig,s,onPos)=>
        {
            if(!ServantWarpSpot(s))orig(s,onPos);
        };
    }

    // Only reached after culling, identity/level and monotonic sequence
    // validation. Other mobs retain the generic late-callback guard.
    private static bool ProcessServantTravel(Mob mob,ClientMobAttackIntent i,long seq,double x,double y,int warpFace)
    {
        if(ProcessServantRoom(mob,i,seq))return true;
        if(mob is not AmazonBase s || !IsServantTravel(s,RootAttackSkill(i.SkillId)))return false;
        string skill=RootAttackSkill(i.SkillId);
        bool prepare=i.SkillId==OldSkillPreparePacketPrefix+skill;
        bool jump=skill=="teleportJump";
        bool plain=s is AmazonBrutal;
        if(i.SkillId=="@twcancel:"+skill)
        {
            if(seq>0 && IsClient(LobbySession.NetRef) && !HasResidentBranchPresentation(s) &&
               !s.destroyed && s.initDone && s.life>0 && SameNativeMobLevel(s._level,currentLevel) &&
               TryGetMobOldSkill(s,skill,out var active) && active is {chargeF:>0,ignoreInterrupt:false} &&
               (jump?SameOriginalSkill(active,s.teleJump):plain==(active is not OldMobSkill)) &&
               IsSameNativeEntity(s,active.owner))
            {
                active.interrupt();
#if TOGETHER_QA
                TowerRecord(s,"cancelled",skill,seq,new {active.chargeF});
#endif
            }
            return true;
        }
        if(!prepare && i.SkillId!=(plain?OldSkillExecutePacketPrefix:OldSkillChargeCompletePacketPrefix)+skill)return true;
        int key=i.Data.GetValueOrDefault();
        if(seq<=0 || i.RequiresTargetInArea || i.TargetUserId is <1 or >PartyLimits.MaxPlayers || i.AttackDir is not (-1 or 1) ||
           !IsClient(LobbySession.NetRef) || !WaitForAuthoritativeCharge(s,skill) ||
           s.destroyed || !s.initDone || s.life<=0 || s.playingDeathAnim ||
           s.playingPotionAnim && !AfterServantDose(s,skill) ||
           s._level is not {destroyed:false,map:{} map,fx:not null} l || !SameNativeMobLevel(l,currentLevel) ||
           s.manager==null || s.cd==null || s.spr?._animManager==null ||
           key<(1<<30) || jump && (key>>28)!=4 ||
           !LighthouseCue.ReadTarget(key&~(3<<28),map.wid,map.hei,out _,out int cx,out int cy))return true;
        try
        {
            // #7064 pc49/50: bind the actual typed TeleJump. Do not require
            // an OldSkill lookup to materialize a subclassed managed wrapper.
            var tele=s.teleJump;
            if(!TryGetMobOldSkill(s,skill,out var found) || found==null ||
               !plain && (tele is not {jumpData:{jumpFrom:not null,jumpTo:not null}} ||
                   !IsSameNativeEntity(tele.owner,s) || jump && !SameOriginalSkill(found,tele)) ||
               s is AmazonBrutal {skillsPattern:null})return true;
            OldSkill native=jump?tele!:found;
            if(native.id?.ToString()!=skill || !IsSameNativeEntity(native.owner,s) ||
               (native is TeleJump)!=jump || plain!=(native is not OldMobSkill) ||
               !TryResolveClientExecuteTargetEntity(s,i.TargetUserId,out var target))return true;
            if(jump)
            {
                // #27165 and #27287 read .length on the class array.
                // Both closures address constant v35 class buckets directly.
                int clid=s is AmazonSurvival ? 17814 : 52880;
                if(l.entitiesByClass?.get(clid) is not dc.hl.types.ArrayObj {length:>0})return true;
                if(s is AmazonTactic && (!TryGetMobOldSkill(s,"airShoot",out var air) ||
                   air is not OldMobSkill || !IsSameNativeEntity(air.owner,s)))return true;
            }
            NoteClientAttackCommit(s,i,seq);
            RegisterClientNetworkAttackExecuted(s);
            TrySetClientMobAttackTarget(s,i.TargetUserId,i.AttackDir,forceRetarget:true);
            TryWakeMobForForcedSimulation(s);
            var prior=servantTravel;
            servantTravel=new(s,native,cx,cy);
            try
            {
                void Bind()
                {
                    s.aTarget=target;
                    s.dir=i.AttackDir;
                    if(jump)tele!.forceSetPoint(cx,cy);
                    else
                    {
                        s.teleportTo=new dc.tool.CPoint(cx,cy);
                        s.fledChase=(key&(1<<29))!=0;
                        s.tpAwayFromHeroBool=(key&(1<<28))!=0;
                    }
                }
                Bind();
                if(prepare)
                {
                    if(native.chargeF>0 || native.chargeMaxF<=0 || native.chargeMul<=0 ||
                       !native.isReady())return true;
                    // @27267 normally re-rolls the room and reads the
                    // local Hero. Its native pickASpot path draws the same
                    // after-image from the committed point (pc2727-2755).
                    if(!jump && s is AmazonTactic archer && !s.fledChase && !s.tpAwayFromHeroBool)
                    {
                        bool priorHold=archer.startHolding,priorEnd=archer.endBossFightBool;
                        bool priorAir=archer.acrossBossRoomAirShootForced;
                        archer.tpAwayFromHeroBool=true;
                        try{if(!native.prepare(null))return true;}
                        finally
                        {
                            archer.startHolding=priorHold;
                            archer.endBossFightBool=priorEnd;
                            archer.acrossBossRoomAirShootForced=priorAir;
                            archer.tpAwayFromHeroBool=false;
                        }
                    }
                    else if(!native.prepare(null))return true;
                    Bind();
#if TOGETHER_QA
                    TowerRecord(s,"armed",skill,seq,new {key=CaptureServantTravel(s,skill),native.chargeF});
#endif
                    return true;
                }
                // A direct jump can be committed without a prepare packet.
                // Do not re-run the picker or start another charge here.
                // The authenticated seq already rejected duplicates, including
                // adjacent jumps less than one attack cooldown apart.
                var book=clientCommittedArea.GetOrCreateValue(s);
                if(book.Skills.TryGetValue(skill,out var old) && old.HasExecuted)book.Skills[skill]=new();
                WithReplicaNativeEffectTransaction(s,()=>
                {
                    native.chargeF=0;
                    void Finish()
                    {
                        InvokeOldSkillChargeComplete(native);
                        if(jump)Bind();
                        else{s.aTarget=target;s.dir=i.AttackDir;}
                        ReplayHostCommittedFinish(native,()=>native.execute(null));
                    }
                    if(!jump && s is AmazonTactic arch)TickArcherTravel(arch,Finish);
                    else Finish();
                });
                if(!jump)SetServantArrival(s,x,y,key);
                if(!plain)TrackServantLeap(s,key,seq,!jump);
                else servantClimbs.Remove(ServantRoomKey(s));
                lock(Sync)clientQueuedOldSkillMarkers.Remove(s);
            }
            finally{servantTravel=prior;}
            if(warpFace!=0 && plain && !jump && !prepare)
                CommitServantGrip((AmazonBrutal)s,key,seq,x,y,warpFace);
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobsSync] Servant travel {Skill} seq={Seq}",skill,seq);
        }
        return true;
    }
}
