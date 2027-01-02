using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {
        // Ordinary contacts share the existing optional sequence field. Keep the counter
        // moving across same-floor registry rebuilds, independently of boss identities.
        private static int ordinaryContactSequence;
        private sealed class ContactReceipt
        {
            internal NetNode? Connection;
            internal long Lease, Last;
            internal int Owner, Generation, Index;
        }

        private static readonly ConditionalWeakTable<Mob,ContactReceipt> contactReceipts = new();

        private static bool AcceptNumberedContact(Mob mob,long sequence)
        {
            if (sequence <= 0) return true; // legacy MOBATK or unnumbered contact
            if (LobbySession.NetRef is not {IsAlive:true} n || !TryGetMobSyncId(mob,out int index) ||
                !TryGetCurrentLevelIdentityToken(out int generation)) return false;
            int owner=n.LocalSeat?.Owner ?? 1;
            long lease=n.MobLease(owner);
            if (lease<=0) return false;
            var receipt=contactReceipts.GetOrCreateValue(mob);
            if (receipt.Connection==n && receipt.Owner==owner && receipt.Lease==lease &&
                receipt.Generation==generation && receipt.Index==index && sequence<=receipt.Last) return false;
            receipt.Connection=n;
            receipt.Owner=owner;
            receipt.Lease=lease;
            receipt.Generation=generation;
            receipt.Index=index;
            receipt.Last=sequence;
            return true;
        }

        private static void TrySendHostMobAttack(Mob mob, string skillId, bool requiresTargetInArea, int? data, Entity? explicitTarget = null,
            int? fixedGripPeer=null,(double X,double Y)? swapOrigin=null)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            var net = LobbySession.NetRef;
            if (net==null || !MayPublishAttack(net,mob))
                return;

            if (!IsSyncMob(mob))
                return;

            if (!TryGetMobSyncId(mob, out var mobSyncId))
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            // Zero explicitly means a missed grab. A second fallback here
            // would name a bystander even after the native attack missed.
            var targetUserId = fixedGripPeer ?? ResolveHostTargetUserId(
                ResolveMobAttackTargetEntity(mob, explicitTarget), net!.id);
            // The reticle has its own native selection (#7260), made before
            // prepareOnOwnerTarget can re-score aTarget against the party.
            if(mob is dc.en.mob.AmazonTactic {curTargetIsHero:true,curTargetEntity:{} aimed} &&
               skillId is "@oldprep:shoot" or "@oldcc:shoot")
                targetUserId=ResolveHostTargetUserId(aimed,net!.id);
#if TOGETHER_QA
            ModEntry.Qa648NativeAttack(mob,targetUserId,skillId,mobSyncId);
            ModEntry.Qa6411NativeBossAttack(mob,targetUserId,skillId,mobSyncId);
            ModEntry.Qa6413CombatStage(mob,targetUserId,skillId);
#endif

            var x = swapOrigin?.X ?? GetWorldX(mob);
            var y = swapOrigin?.Y ?? GetWorldY(mob);
            var dir = CommitHostSwing(mob,skillId,targetUserId,NormalizeDir(mob.dir),x);
            if(steppingDooku is {} step && IsSameNativeEntity(step.Boss,mob))
            {
                // Freeze the facts now. #29277 prepares the next move inside
                // resetAction, before the outer execute hook gets control.
                step.FollowUps.Add(()=>PublishHostMobAttack(net,mob,skillId,requiresTargetInArea,data,
                    mobSyncId,identityToken,targetUserId,x,y,dir));
                return;
            }
            PublishHostMobAttack(net,mob,skillId,requiresTargetInArea,data,mobSyncId,identityToken,targetUserId,x,y,dir);
        }

        private static void PublishHostMobAttack(NetNode net,Mob mob,string skillId,bool requiresTargetInArea,
            int? data,int mobSyncId,int identityToken,int targetUserId,double x,double y,int dir)
        {
            if(net.LeadsResidentMotion)
            {
#if TOGETHER_QA
                ModEntry.QaResidentCast(mob,skillId,targetUserId,true);
#endif
                net.SendMobAttack(mobSyncId,skillId,requiresTargetInArea,data,x,y,targetUserId,dir,identityToken);
                return;
            }
            var encodedSkill = Uri.EscapeDataString(skillId);
            var reqTarget = requiresTargetInArea ? 1 : 0;
            // Shield.dash has no native finish data. Carry a single-use stop receipt id.
            var dataVal = mob is dc.en.mob.Shield shield && skillId==OldSkillChargeCompletePacketPrefix+"dash" &&
                targetUserId is >=2 and <=PartyLimits.MaxPlayers && dir!=0
                ? BeginShieldDash(shield,targetUserId,dir,x) : data ?? 0;
            if(mob is dc.en.mob.boss.giant.HandBase hand &&
                CoopCombatScopeRules.HandGridCue(skillId) is (CoopCombatScopeRules.GridCue.Prepare or CoopCombatScopeRules.GridCue.Finish))
                dataVal=GridSignature(hand.shootGrid);
            if(mob is dc.en.mob.Werewolf wolf && skillId is (WolfPrep or WolfFinish) && BeastArenaAdd(wolf))
                dataVal=WolfGoal(wolf.teleJump);
            if(mob is dc.en.mob.AmazonBase && ServantNeedsAim(mob,RootAttackSkill(skillId)))
                dataVal=CaptureServantAim(mob,skillId);
            if(mob is dc.en.mob.boss.KingsHand handBoss && skillId is (ThroneWave.Prepare or ThroneWave.Execute) &&
               ThroneWaveFor(handBoss,net) is {} wave)dataVal=wave.Code;
            if(mob is dc.en.mob.boss.Dooku volley && DookuPattern.HasCue(skillId))
            {
                dataVal=ReadDookuPattern(volley,skillId.EndsWith(":magmaBall",StringComparison.Ordinal));
#if TOGETHER_QA
                Log.Information("[DookuPatternQA] sent skill={Skill} key={Key}",skillId,dataVal);
#endif
            }
            var attackSeq = NextHostBossAttackSeq(mob);
            if (attackSeq==0 && skillId==ContactAttackPacketSkillId)
                attackSeq=System.Threading.Interlocked.Increment(ref ordinaryContactSequence);
            if(mob is dc.en.mob.boss.giant.SecondaryHand side && skillId=="@oldcc:stomp" && dataVal==0)
                dataVal=ArmSideFall(side,attackSeq,true);
            if(mob is dc.en.mob.boss.giant.HandBase gun && skillId is ("@oldcc:shootGrid" or "@oldcc:bulletHell"))
                TrackGiantGrid(gun,attackSeq,true,skillId=="@oldcc:bulletHell");
            if(mob is dc.en.mob.boss.giant.Hand fist && skillId=="@oldcc:stompHell")
                TrackGiantStomps(fist,attackSeq,true);
            if(mob is dc.en.mob.Harpy harpy && skillId is (HarpyFlightCue.Start or HarpyFlightCue.Aim or HarpyFlightCue.End))
                dataVal=SendHarpyFlight(harpy,skillId,attackSeq,targetUserId,dir,dataVal);
            if(mob is dc.en.mob.Medusa medusa && skillId is (MedusaStage.Gaze or MedusaStage.TailPrepare or MedusaStage.TailFinish))
                dataVal=PublishMedusaStage(medusa,skillId,attackSeq,dataVal);
            if(mob is dc.en.mob.boss.Queen guard && skillId=="@oldprep:parry")
                ModEntry.Instance?.ArmQueenGuard(guard,attackSeq);
            if(mob is dc.en.mob.boss.Queen caster)ArmQueenInventory(caster,skillId,attackSeq);
            if(mob is dc.en.mob.AmazonBase jumper && skillId is ("@oldcc:teleportJump" or "@oldcc:teleport"))
                TrackServantLeap(jumper,dataVal,attackSeq,skillId=="@oldcc:teleport");
            if(mob is dc.en.mob.AmazonBrutal sister && skillId=="@oldcc:dashAtk")
                BeginServantClimb(sister,dataVal,attackSeq);
            if(mob is dc.en.mob.AmazonTactic bow && skillId=="@oldcc:airShoot")
                ModEntry.Instance?.CommitAirVolley(bow,attackSeq);
            if(mob is dc.en.mob.boss.DookuBeast kindle && skillId==BeastKindleWarning && dataVal>0)
                WatchBeastPillars(kindle,net,attackSeq);
            if(mob is dc.en.mob.boss.DookuBeast jaw && skillId==BeastJawCue.Open && dataVal==0)
                dataVal=ArmBeastJaw(jaw,net,targetUserId,dir,attackSeq);
            if(mob is dc.en.mob.boss.TimeKeeper hookClock && KeeperHookCue.Known(skillId))
                dataVal=HostKeeperHook(hookClock,skillId,dataVal,attackSeq,ref targetUserId);
            if(mob is dc.en.mob.boss.TimeKeeper ringOwner && skillId is (KeeperRingCue.Rise or EarlyBossCue.Smoke))
                dataVal=PublishKeeperRing(ringOwner,net,skillId,dataVal,attackSeq);
            if(mob is dc.en.mob.boss.GardenerBoss garden)
                dataVal=PublishGardenCue(garden,skillId,dataVal,attackSeq);
            if(mob is dc.en.mob.boss.MamaTick swiping && EarlyArenaLive(swiping,net) &&
               TickBladeCue.Swing(skillId,swiping.bossLevel,swiping.slashHit) is int swing && swing!=0)
                dataVal=swing;
            if(mob is dc.en.mob.boss.MamaTick blade && skillId is (TickBladeCue.Prepare or TickBladeCue.Finish))
                dataVal=HostTickBlade(blade,skillId,attackSeq,dataVal);
#if TOGETHER_QA
            if(mob is dc.en.mob.boss.Behemoth or dc.en.mob.boss.Beholder or dc.en.mob.boss.MamaTick)
                QaImpactSent(mob,skillId,dataVal,attackSeq);
#endif
            if(mob is dc.en.mob.boss.MamaTick tick)
                ArmHostTickEffects(tick,skillId,dataVal,attackSeq);
            if(mob is dc.en.mob.boss.Beholder eye && skillId is (EyeVolleyCue.Ring or EyeVolleyCue.Mega) &&
               EarlyArenaLive(eye,net))
                dataVal=OpenHostEyeVolley(eye,skillId,attackSeq,net);
            if(mob is dc.en.mob.boss.BeholderTtcl arm && skillId==EyeSweepCue.Start && dataVal>0)
                ArmEyeSweep(arm,net,attackSeq,dataVal);
            if(mob is dc.en.mob.boss.KingsHand banner && skillId==ThroneStandard.Cast)
                ModEntry.Instance?.BindStandards(banner,attackSeq,dataVal);
            if(mob is dc.en.mob.boss.KingsHand bomber && skillId=="@oldcc:grenade")
                BindThronePair(bomber,attackSeq,dataVal);
            if(mob is dc.en.mob.boss.Dooku grid)OpenDookuGrid(grid,skillId,attackSeq);
            if(mob is dc.en.mob.boss.Dooku fire && skillId=="@oldcc:pillar")BindDookuFlames(fire,attackSeq);
            if(mob is dc.en.mob.boss.Dooku bats && skillId==DookuBatVolley.Finish)
                dataVal=PublishDookuBats(net,bats,mobSyncId,attackSeq,x,y);
            if(mob is dc.en.mob.boss.DookuBeast beast && skillId=="@oldcc:grab" &&
               BeastCue.TryRead("grab",dataVal,out _))
                ModEntry.Instance?.BeastCommitted(beast,mobSyncId,targetUserId,attackSeq,true);
            if(mob is dc.en.mob.boss.Dooku dooku)
                ModEntry.Instance?.DookuCommitted(dooku,mobSyncId,targetUserId,attackSeq,skillId,true);
            if(mob is dc.en.mob.boss.Queen queen && skillId=="@oldcc:grabHero")
                ModEntry.Instance?.QueenCommitted(queen,mobSyncId,targetUserId,attackSeq,true);
#if TOGETHER_QA
            if(mob is dc.en.mob.boss.TimeKeeper && skillId is (EarlyBossCue.Rain or EarlyBossCue.Smoke or EarlyBossCue.Dash) ||
               mob is dc.en.mob.boss.GardenerBoss && skillId==EarlyBossCue.Seed)
                QaEarlyBody("sent",mob,mob,dataVal,attackSeq,peer:targetUserId,skill:skillId);
            if(mob is dc.en.mob.boss.MamaTick or dc.en.mob.boss.Beholder or dc.en.mob.boss.BeholderTtcl)
                QaArenaSent(mob,skillId,dataVal,attackSeq,targetUserId);
            TowerWire(mob,skillId,targetUserId,dir,attackSeq,dataVal,true);
            if(skillId==BeastFinalCue && mob is dc.en.mob.boss.DookuBeast ending)
                ModEntry.Instance?.QaBeastFinal(ending,attackSeq,true);
            ModEntry.Qa651Wire(mob,mobSyncId,skillId,targetUserId,dir,attackSeq,true);
#endif
            // #27123 decides its wall side in the warp itself. It must
            // survive culling, delayed visibility and the next state snap
            // as part of this very commit, not a second motion event.
            int wireData=dataVal;
            if(mob is dc.en.mob.AmazonBrutal wallFighter && skillId=="@oldexec:teleport" &&
               attackSeq is >0 and <=int.MaxValue && ModEntry.Instance?.ServantSeat(net,wallFighter)!=null)
            {
                servantClimbs.Remove(ServantRoomKey(wallFighter));
                if(wallFighter.onWall && wallFighter.wallSide?.ToString() is "left" or "right")
                {
                    wireData=LighthouseCue.MountedWarp(dataVal,wallFighter.wallSide.ToString()=="right"?-1:1);
#if TOGETHER_QA
                    TowerRecord(wallFighter,"mount","teleport",attackSeq,new {key=dataVal,wallFighter.spinning,wallFighter.onWall,
                        side=wallFighter.wallSide?.ToString(),wallFighter.nextIsTPBool});
#endif
                }
            }
            var attackEvent = $"attack|{encodedSkill}|0|0|{reqTarget}|{wireData}|{targetUserId}|{dir}|{attackSeq}";
            var mobType = BuildMobStateTypeSignature(mob);
            var update = new NetNode.MobEventUpdate(mobSyncId, x, y, dir, SingleEvent(attackEvent), mobType, identityToken);
            MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(update));
            net.SendMobEvents(SingleUpdate(update));
            if(mob is dc.en.mob.boss.DookuBeast swarm && skillId==BeastWaveCue.Open &&
               dataVal is >0 and <int.MaxValue && !requiresTargetInArea &&
               ArmBeastWaves(swarm,net,targetUserId,dir,attackSeq))
                PublishHostMobAttack(net,swarm,IsBeastRush(swarm)?BeastWaveCue.Pulse:BeastLanes.Ordinary,
                    false,BeastWaveCue.Marker(attackSeq),
                    mobSyncId,identityToken,targetUserId,x,y,dir);
            Tools.GameTrace.Event("mob", "host sent attack syncId={SyncId} skill={Skill} targetUser={TargetUser} seq={Seq}",
                mobSyncId, skillId, targetUserId, attackSeq);
            
            // For bosses, force a state sync immediately after attack to sync spawned entities
            if (BossSyncHelpers.IsBossMob(mob))
            {
                lock (Sync)
                {
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                }
            }
        }

        private void Hook_Mob_setAttackTarget(Hook_Mob.orig_setAttackTarget orig, Mob self, Entity e)
        {
            // Never let our unconstructed spatial Hero probe land in Mob.aTarget.
            if (e != null && TryGetHybridHeroProbeGhost(e, out var probeGhost))
                e = probeGhost;
            // A native fallback to its local Hero can immediately erase an accepted co-op
            // decision before a skill sees it. Only redirect a requested, valid same-room player
            // to the briefly held valid winner while idle. Never block a clear, invalid target,
            // non-player mechanic or a native skill already in progress.
            if(nativeHostDecision==self && TryGetCommittedHostBossActor(self,out var committed) &&
               HasLocalQueuedOrChargingSkill(self) &&
               (e==null || IsHardInvalidPlayerTargetEntity(e) ||
                IsKnownPlayerEntity(e) && self.queuedOldSkill?.a is OldMobSkill queued &&
                bossOldSkillFocus.TryGetValue(queued,out var active) && IsSameNativeEntity(active.Player,committed)))
            {
                self.aTarget=committed;
                return;
            }
            if(e!=null && IsKnownPlayerEntity(e) &&
               (IsClientNetworkAttackReplayAllowed(self) || HasLocalQueuedOrChargingSkill(self)) &&
               TryGetNamedSpatialClientTarget(self,out var intended))
            {
                self.aTarget=intended;
                return;
            }
            if(TryGetNativeSurvivor(self,e,out var survivor))e=survivor;
            else if(TryGetScoredNativeFocus(self,e,out var alternative) && !ShouldSuppressHostRetarget(self))
                e=alternative;
            orig(self, e);
        }

        private static bool TryResolveFallbackPlayerCombatTarget(Mob? mob, Entity? currentTarget, out Entity fallbackTarget)
        {
            fallbackTarget = null!;
            if (mob == null)
                return false;
            if (!IsMobHostileToPlayers(mob))
                return false;
            if (currentTarget == null)
            {
                if (TryGetCurrentHostAttackTarget(mob, out _))
                    return false;

                if (TryGetCurrentHostNemesisTarget(mob, out var livingNemesisTarget))
                {
                    fallbackTarget = livingNemesisTarget;
                    return true;
                }

                return false;
            }
            else if (!IsInvalidPlayerTargetEntity(currentTarget))
                return false;

            if (TryGetAlternateCurrentHostCombatTarget(mob, currentTarget, out var existingTarget))
            {
                fallbackTarget = existingTarget;
                return true;
            }

            if (TryResolveDetectedHostCombatTarget(mob, out var detectedTarget))
            {
                fallbackTarget = detectedTarget;
                return true;
            }

            return false;
        }

        private static bool TryResolveSafeBossNemesisTarget(Mob? mob, Entity? requestedTarget, out Entity safeTarget)
        {
            safeTarget = null!;

            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return false;

            if (requestedTarget is Hero heroTarget)
            {
                safeTarget = heroTarget;
                return true;
            }

            try
            {
                var currentHeroTarget = mob.nemesisTarget as Hero;
                if (currentHeroTarget != null &&
                    !currentHeroTarget.destroyed &&
                    currentHeroTarget.life > 0 &&
                    !ModEntry.IsEntityDownedForCombat(currentHeroTarget))
                {
                    safeTarget = currentHeroTarget;
                    return true;
                }
            }
            catch
            {
            }

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null)
            {
                try
                {
                    if (!localHero.destroyed &&
                        localHero.life > 0 &&
                        !ModEntry.IsEntityDownedForCombat(localHero))
                    {
                        safeTarget = localHero;
                        return true;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private static bool TrySplitStateTypeSignature(string? rawValue, out string typeId, out string runtimeClass)
        {
            typeId = string.Empty;
            runtimeClass = string.Empty;

            if (string.IsNullOrWhiteSpace(rawValue))
                return false;

            var value = rawValue.Trim();
            var pipeIndex = value.IndexOf('|');
            if (pipeIndex < 0)
                return false;

            if (pipeIndex > 0)
                typeId = NormalizeMobTypeKey(value[..pipeIndex]);

            if (pipeIndex + 1 < value.Length)
                runtimeClass = NormalizeMobTypeKey(value[(pipeIndex + 1)..]);

            return !string.IsNullOrWhiteSpace(typeId) || !string.IsNullOrWhiteSpace(runtimeClass);
        }

        private static string GetMobTypeIdSafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                return NormalizeMobTypeKey(mob.type?.ToString());
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string GetMobRuntimeClassKeySafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var runtimeType = mob.GetType();
                if (runtimeType == null)
                    return string.Empty;

                return NormalizeMobTypeKey(runtimeType.FullName ?? runtimeType.Name);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string NormalizeMobTypeKey(string? rawType)
        {
            if (string.IsNullOrWhiteSpace(rawType))
                return string.Empty;

            var value = rawType.Trim();

            var slash = value.LastIndexOf('/');
            var dot = value.LastIndexOf('.');
            var colon = value.LastIndexOf(':');
            var separator = System.Math.Max(System.Math.Max(slash, dot), colon);
            if (separator >= 0 && separator + 1 < value.Length)
                value = value[(separator + 1)..];

            return value.Trim();
        }

        private static bool IsClientNetworkAttackActive(Mob? mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                return clientActiveNetworkAttackMobs.Contains(mob);
            }
        }

        private static void MarkClientNetworkAttackActive(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientActiveNetworkAttackMobs.Add(mob);
                clientNetworkAttackStartFrame[mob] = GetCurrentFrame(mob);
            }

            TryUnlockClientMobAiAuthority(mob);
        }

        private static void MarkClientBossSkillCallbackLease(Mob mob)
        {
            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return;

            lock (Sync)
            {
                clientBossSkillCallbackLeaseMobs.Add(mob);
            }

            MarkClientNetworkAttackActive(mob);
        }

        private static bool IsClientBossSkillCallbackLeaseActive(Mob? mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                return clientBossSkillCallbackLeaseMobs.Contains(mob);
            }
        }

        private static double GetCurrentFrame(Mob? mob)
        {
            try
            {
                var level = mob?._level ?? currentLevel;
                if (level != null)
                    return level.ftime;
            }
            catch
            {
            }

            return 0.0;
        }

        private static void RefreshClientNetworkAttackState(Mob mob)
        {
            if (mob == null || !IsClientNetworkAttackActive(mob))
                return;

            var queuedOrCharging = HasLocalQueuedOrChargingSkill(mob);
            var preserveMotion = ShouldPreserveClientAttackMotion(mob);
            var isBoss = BossSyncHelpers.IsBossMob(mob);
            var elapsed = 0.0;
            lock (Sync)
            {
                if (clientNetworkAttackStartFrame.TryGetValue(mob, out var startFrame))
                    elapsed = GetCurrentFrame(mob) - startFrame;
            }

            if (queuedOrCharging && (!isBoss || elapsed < ClientBossVisualAttackMaxActiveFrames))
                return;
            if (preserveMotion && (!isBoss || elapsed < ClientBossVisualAttackMaxActiveFrames))
                return;

            lock (Sync)
            {
                if (clientNetworkAttackStartFrame.TryGetValue(mob, out var startFrame))
                {
                    var lockedElapsed = GetCurrentFrame(mob) - startFrame;
                    if (lockedElapsed < ClientNetworkAttackMinActiveFrames)
                        return;
                }

                clientActiveNetworkAttackMobs.Remove(mob);
                clientBossSkillCallbackLeaseMobs.Remove(mob);
                clientNetworkAttackStartFrame.Remove(mob);
            }

            if (isBoss)
            {
                // Expiring the lease re-locks the brain but does NOT stop an already-running
                // looping action — Conjunctivius kept firing poison orbs long after the host had
                // moved on. Best-effort interrupt of the stale skill/action.
                // ONLY while the boss is alive: the final attack's lease expires seconds after
                // the killing blow, and interrupting then breaks the native death sequence the
                // victory cinematic is waiting on (Concierge froze in letterbox + paused timer).
                bool aliveForInterrupt;
                try { aliveForInterrupt = !mob.destroyed && mob.life > 0; }
                catch { aliveForInterrupt = false; }
                if (aliveForInterrupt)
                    Bosses.BossReflection.TryInterruptMobSkills(mob);
            }
        }

        private static void UpdateClientMobAiAuthority(Mob mob)
        {
            // Let the cine script drive the boss during a locally active boss-intro cinematic;
            // locking resumes automatically on the first update after the cine ends.
            if (ModEntry.IsLocalBossIntroCineActive() && BossSyncHelpers.IsBossMob(mob))
                return;

            if (mob == null)
                return;

            if(HasResidentBranchPresentation(mob))
            {
                TryUnlockClientMobAiAuthority(mob); // only releases a lock owned by this mod
                RefreshBranchTarget(mob);
                return;
            }
            RefreshClientNetworkAttackState(mob);
            var queuedOrCharging = HasLocalQueuedOrChargingSkill(mob);
            var networkAttackActive = IsClientNetworkAttackActive(mob);

            if (queuedOrCharging)
            {
                // A host-selected native skill may need the brain unlocked while it is being
                // queued/charged. Once the action is running, lock the decision-making brain again:
                // the native action/physics can finish, but the replica cannot independently pick a
                // second target/skill and diverge from the host during an online-latency window.
                TryUnlockClientMobAiAuthority(mob);
                TryRepairClientMobAttackTarget(mob);
                return;
            }

            TryLockClientMobAiAuthority(mob);
            if (networkAttackActive)
                TryRepairClientMobAttackTarget(mob);
        }

        /// <summary>
        /// Host HP thresholds can start transformations or scripted dialogue without a separate
        /// attack packet. Give the client boss a short bounded presentation lease so those native
        /// callbacks can run; host transform, HP, targeting and death remain authoritative.
        /// </summary>
        private static void MarkClientBossPresentationLease(Mob mob)
        {
            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return;

            MarkClientNetworkAttackActive(mob);
        }

        private static void TryRepairClientMobAttackTarget(Mob mob)
        {
            if (mob == null)
                return;
            if (!IsMobHostileToPlayers(mob))
                return;

            if(RecentSwing(clientTargetLease,mob,out var intended) && intended.Target>0)
            {
                if(TryResolveClientDirectPlayerCombatTarget(mob,intended.Target,out var target) && mob.aTarget!=target)mob.aTarget=target;
                return; // never repair into the local Hero when host named another player
            }
            TryClearClientMobInvalidPlayerTargets(mob);
            if (TryGetCurrentClientAttackTarget(mob, out _))
                return;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected == null)
                return;

            try
            {
                if (!IsSameNativeEntity(mob.aTarget, detected))
                    mob.setAttackTarget(detected);
            }
            catch { }
        }

        private static bool TryClearClientMobInvalidPlayerTargets(Mob mob)
        {
            if (mob == null)
                return false;

            var cleared = false;

            try
            {
                var at = mob.aTarget;
                if (at != null && IsKnownPlayerEntity(at) && !IsPreservablePlayerCombatTargetForMob(mob, at))
                {
                    var fallback = ResolveClientFallbackTargetForActiveSkill(mob, excludedTarget: at);
                    if (fallback != null && !IsSameNativeEntity(fallback, at))
                    {
                        mob.setAttackTarget(fallback);
                    }
                    else
                    {
                        if (HasLocalQueuedOrChargingSkill(mob) || IsClientNetworkAttackActive(mob))
                            TryInterruptMobSkillsSafe(mob, clearClientAttackState: true);
                        mob.setAttackTarget(null);
                    }
                    cleared = true;
                }
            }
            catch { }

            try
            {
                var nt = mob.nemesisTarget;
                if (nt != null && IsKnownPlayerEntity(nt) && !IsPreservablePlayerCombatTargetForMob(mob, nt))
                {
                    ForgetOrdinaryNemesis(mob);
                    cleared = true;
                }
            }
            catch { }

            return cleared;
        }

        private static nint TryGetNativeEntityPointer(Entity? entity)
        {
            if (entity == null)
                return 0;

            try
            {
                return ((HaxeProxy.Runtime.HaxeProxyBase)entity).HashlinkPointer;
            }
            catch
            {
                return 0;
            }
        }

        private static bool IsSameNativeEntity(Entity? left, Entity? right)
        {
            if (left == null || right == null)
                return false;
            if (ReferenceEquals(left, right))
                return true;

            var leftPtr = TryGetNativeEntityPointer(left);
            var rightPtr = TryGetNativeEntityPointer(right);
            return leftPtr != 0 && leftPtr == rightPtr;
        }

        private static void TryInterruptMobSkillsSafe(Mob? mob, bool clearClientAttackState)
        {
            if (mob == null)
                return;

            try
            {
                if (!mob.destroyed && mob.life > 0)
                    mob.interruptSkills();
            }
            catch
            {
                try { Bosses.BossReflection.TryInterruptMobSkills(mob); } catch { }
            }

            if (clearClientAttackState)
            {
                lock (Sync)
                {
                    clientActiveNetworkAttackMobs.Remove(mob);
                    clientBossSkillCallbackLeaseMobs.Remove(mob);
                    clientNetworkAttackStartFrame.Remove(mob);
                    clientQueuedOldSkillMarkers.Remove(mob);
                }
            }
        }

        private static Entity? ResolveClientFallbackTargetForActiveSkill(Mob? mob, Entity? excludedTarget = null)
        {
            if (mob == null)
                return null;

            Level? mobLevel = null;
            try { mobLevel = mob._level; } catch { }
            if (mobLevel == null)
                return null;

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (IsValidLivingSkillTargetOnLevel(mobLevel, localHero, excludedTarget))
                return localHero;

            for (var i = 0; i < ModEntry.clients.Length; i++)
            {
                var remote = ModEntry.clients[i];
                if (IsValidLivingSkillTargetOnLevel(mobLevel, remote, excludedTarget))
                    return remote;
            }

            return null;
        }

        private static bool IsValidLivingSkillTargetOnLevel(Level mobLevel, Entity? candidate, Entity? excludedTarget)
        {
            if (candidate == null || IsSameNativeEntity(candidate, excludedTarget))
                return false;

            try
            {
                if (candidate.destroyed || candidate.life <= 0 || !candidate._targetable || ModEntry.SilentGhost(candidate,forCombat:true))
                    return false;
                if (!SameNativeMobLevel(candidate._level, mobLevel))
                    return false;
                if (ModEntry.IsEntityDownedForCombat(candidate))
                    return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Called right before a remote GhostKing (or player shell) is destroyed/purged (e.g. during
        /// WriteGuestCheckpoint, ZDoor transitions, or pre-save purge). Interrupts any active skills
        /// and detaches/retargets mobs still referencing the disposing entity so vanilla closures
        /// (such as ClockTower Ninja/Comboter/Bomber/ClusterGrenader or OldMobSkill.update) cannot
        /// dereference a null or destroyed <c>aTarget.cx</c>.
        /// </summary>
        internal static void OnPlayerEntityDisposing(Level? level, Entity? disposingPlayer)
        {
            if (disposingPlayer == null)
                return;

            var net = LobbySession.NetRef;
            var isClient = IsClient(net);
            var isHost = IsHost(net);
            if (!isClient && !isHost)
                return;

            var affected = 0;
            var visited = new HashSet<nint>();
            var visitedRefs = new HashSet<Mob>(ReferenceEqualityComparer.Instance);

            void CleanMob(Mob? mob)
            {
                if (mob == null)
                    return;

                var ptr = TryGetNativeEntityPointer(mob);
                if (ptr != 0)
                {
                    if (!visited.Add(ptr))
                        return;
                }
                else if (!visitedRefs.Add(mob))
                {
                    return;
                }

                try
                {
                    if (mob.destroyed || mob.life <= 0)
                        return;

                    var atMatches = IsSameNativeEntity(mob.aTarget, disposingPlayer);
                    var ntMatches = IsSameNativeEntity(mob.nemesisTarget, disposingPlayer);
                    if (!atMatches && !ntMatches)
                        return;

                    affected++;
                    if (atMatches)
                    {
                        var fallback = ResolveClientFallbackTargetForActiveSkill(mob, excludedTarget: disposingPlayer);
                        if (isClient)
                        {
                            TryInterruptMobSkillsSafe(mob, clearClientAttackState: true);
                            mob.setAttackTarget(fallback);
                        }
                        else
                        {
                            if (HasLocalQueuedOrChargingSkill(mob) && fallback == null)
                                TryInterruptMobSkillsSafe(mob, clearClientAttackState: false);
                            mob.setAttackTarget(fallback);
                        }
                    }

                    if (ntMatches)
                        ForgetOrdinaryNemesis(mob);
                }
                catch
                {
                }
            }

            try
            {
                var entities = level?.entities;
                if (entities != null)
                {
                    for (var i = 0; i < entities.length; i++)
                    {
                        if (entities.getDyn(i) is Mob m)
                            CleanMob(m);
                    }
                }
            }
            catch
            {
            }

            List<Mob>? snapshot = null;
            lock (Sync)
            {
                if (trackedMobs.Count > 0)
                    snapshot = new List<Mob>(trackedMobs);
            }

            if (snapshot != null)
            {
                for (var i = 0; i < snapshot.Count; i++)
                    CleanMob(snapshot[i]);
            }

            if (affected > 0 && isHost)
                NotifyPlayerCombatStateChanged("ghost-disposing");
        }

        internal static bool EnsureClientMobSkillTargetOrAbort(Mob? mob, OldSkill? skill, bool requireTarget)
        {
            if (mob == null)
                return false;

            try
            {
                if (mob.destroyed || mob.life <= 0 || mob._level == null)
                {
                    try { skill?.interrupt(); } catch { }
                    return false;
                }

                // @29702 is a room script. Its only target read is inside
                // #10488, which is exclusively the simulator's spawn path.
                if(mob is dc.en.mob.boss.KingsHand hand && skill!=null && IsHostCommittedFinish(skill) &&
                   skill.id?.ToString()=="castElites" && ReplicaThroneWave(hand))return true;
                var at = mob.aTarget;
                if(HasResidentBranchPresentation(mob))
                {
                    RefreshBranchTarget(mob);
                    return !requireTarget || (mob.aTarget is {destroyed:false} live && SameNativeMobLevel(live._level,mob._level) &&
                        !ModEntry.IsEntityDownedForCombat(live));
                }
                if(RecentSwing(clientTargetLease,mob,out var exact) && exact.Target>0)
                {
                    if(TryResolveClientDirectPlayerCombatTarget(mob,exact.Target,out var intent))
                    {
                        if(at!=intent)mob.aTarget=intent; // never invoke a target change that cancels this committed skill
                        return true;
                    }
                    try {skill?.interrupt();}catch{}
                    return false;
                }
                var atValid = at != null && !at.destroyed && SameNativeMobLevel(at._level,mob._level) && !ModEntry.IsEntityDownedForCombat(at);
                if (atValid)
                    return true;

                if (!requireTarget && at == null)
                    return true;

                var fallback = ResolveClientFallbackTargetForActiveSkill(mob, excludedTarget: at);
                if (fallback != null)
                {
                    mob.setAttackTarget(fallback);
                    return true;
                }

                try { skill?.interrupt(); } catch { }
                TryInterruptMobSkillsSafe(mob, clearClientAttackState: true);
                try { mob.setAttackTarget(null); } catch { }
                return false;
            }
            catch
            {
                try { skill?.interrupt(); } catch { }
                TryInterruptMobSkillsSafe(mob, clearClientAttackState: true);
                return false;
            }
        }

        private static long s_lastClientSkillGuardWarnTicks;

        private static void HandleClientSkillReplayException(Mob? mob, OldSkill? skill, string context, Exception ex)
        {
            try { skill?.interrupt(); } catch { }
            TryInterruptMobSkillsSafe(mob, clearClientAttackState: true);
            var now = Stopwatch.GetTimestamp();
            var last = System.Threading.Interlocked.Read(ref s_lastClientSkillGuardWarnTicks);
            if (last == 0 || Stopwatch.GetElapsedTime(last, now).TotalSeconds >= 2.0)
            {
                System.Threading.Interlocked.Exchange(ref s_lastClientSkillGuardWarnTicks, now);
                Log.Warning(
                    "[MobsSync] Guarded client skill exception in {Context} mob={Mob} skill={Skill}: {Message}",
                    context,
                    GetMobRuntimeClassKeySafe(mob),
                    skill?.id?.ToString() ?? string.Empty,
                    ex.Message);
            }
        }

        private static readonly object ownedAiLock=new();
        private static void TryLockClientMobAiAuthority(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                if (clientAiLockedMobs.TryGetValue(mob,out _))
                    return;
                try
                {
                    mob.lockAiS(ClientAiAuthorityLockDurationSeconds);
                    clientAiLockedMobs.TryAdd(mob,ownedAiLock);
                }
                catch { }
            }
        }

        private static void TryUnlockClientMobAiAuthority(Mob mob)
        {
            if (mob == null)
                return;

            if(!clientAiLockedMobs.TryGetValue(mob,out _))return;
            lock (Sync)
            {
                if(!clientAiLockedMobs.TryGetValue(mob,out _))return;
                try
                {
                    mob.unlockAi();
                    clientAiLockedMobs.Remove(mob);
                }
                catch { }
            }
        }

        private static void TryAssignHostAttackTarget(Mob mob)
        {
            if (mob == null || mob.destroyed || ModEntry.IsRemoteKingTransitionActive ||
                mob.life <= 0 || !IsMobHostileToPlayers(mob) ||
                LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true} n) return;
            RefreshHostContactAttackState(mob);
            bool engaged=TryGetCurrentHostAttackTarget(mob,out var existingTarget) && existingTarget!=null &&
                IsPlayerCombatTargetStillRelevant(mob,existingTarget);
            if(engaged && n.CombatPartySize==1)return;
            bool committed;
            try {committed=HasLocalQueuedOrChargingSkill(mob) || mob.aiLocked();}
            catch {return;}
            var state=GetCurrentAttention(mob,n);
            long now=Environment.TickCount64;
            // Admit the verified entrant even outside the usual front cone.
            // No changes during native locks, windup, or a committed swing.
            if(!committed && BossSyncHelpers.IsBossMob(mob) && TryGetOpeningGuest(mob,n,now,out var entrant))
            {
                if(mob.aTarget!=entrant && TryBeginHostTargetSwitch(mob))
                {
                    RememberNativeFocus(mob,n,entrant);
                    mob.setAttackTarget(entrant);
                }
                return;
            }
            bool justReleased=state.NativeCommitLocked && !committed;
            state.NativeCommitLocked=committed;

            // Rank while the old attack is still in progress; change nothing until
            // its native lock is released. Sampling only on the 300ms idle timer
            // missed the short window between many enemy attacks and lost useful
            // co-op damage pressure even though it was correctly admitted.
            if(committed && !engaged && state.PendingPlayer==0)return;
            if((engaged || committed) && now<state.CheckAt && !(justReleased && state.PendingPlayer>0))return;
            state.CheckAt=now+(committed?150:300);
            var current=mob.aTarget;
            if(!TryResolveDetectedHostCombatTarget(mob,out var selected) || selected==null)
            {state.PendingPlayer=0;state.PendingLease=state.PendingSince=state.PendingSeen=0;return;}

            try
            {
                if (!AlternativeReadyForHost(mob,n,current,selected,canCommit:!committed))
                    return;

                // Hard backstop against oscillation. Even if some other path decides a mob should
                // reconsider, it cannot actually switch players more often than this. Without it a
                // single mis-scoped check flips every hostile mob every frame, which reads as
                // enemies running the wrong way and attacking empty air.
                if (!TryBeginHostTargetSwitch(mob))
                    return;

                state.PendingPlayer=0;state.PendingLease=state.PendingSince=state.PendingSeen=0;
                RememberNativeFocus(mob,n,selected);
                mob.setAttackTarget(selected);
#if TOGETHER_QA
                if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "threat6411" or "threat651")
                    Serilog.Log.Information("[QA6411][THREAT] native target changed mob={Mob} target={Peer} boss={Boss}",
                        ApiTryGetSyncId(mob),ResolveHostTargetUserId(mob.aTarget,n.id),BossSyncHelpers.IsBossMob(mob));
#endif
            }
            catch
            {
            }
        }

        /// <summary>Minimum frames a mob must keep a player target before it may switch again.</summary>
        private const double HostTargetSwitchCooldownFrames = 45.0;

        private static readonly ConditionalWeakTable<Mob, StrongBox<double>> s_hostLastTargetSwitchFrame = new();

        private static bool TryBeginHostTargetSwitch(Mob mob)
        {
            try
            {
                var now = GetCurrentFrame(mob);
                if (!double.IsFinite(now))
                    return true;

                if (s_hostLastTargetSwitchFrame.TryGetValue(mob, out var last) &&
                    last != null &&
                    now - last.Value < HostTargetSwitchCooldownFrames &&
                    now >= last.Value)
                {
                    return false;
                }

                s_hostLastTargetSwitchFrame.Remove(mob);
                s_hostLastTargetSwitchFrame.Add(mob, new StrongBox<double>(now));
                return true;
            }
            catch
            {
                return true;
            }
        }

        private static bool HasValidLivingPlayerCombatTarget(Mob mob)
        {
            if (mob == null)
                return false;

            if (TryGetCurrentHostAttackTarget(mob, out _))
                return true;
            if (TryGetCurrentHostNemesisTarget(mob, out _))
                return true;

            return false;
        }

        private static bool TryGetCurrentHostAttackTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var attackTarget = mob.aTarget;
                if (attackTarget != null && IsPreservablePlayerCombatTargetForMob(mob, attackTarget))
                {
                    target = attackTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryGetCurrentHostNemesisTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var nemesisTarget = mob.nemesisTarget;
                if (nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, nemesisTarget))
                {
                    target = nemesisTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryGetAlternateCurrentHostCombatTarget(Mob mob, Entity? excludedTarget, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            if (TryGetCurrentHostAttackTarget(mob, out var attackTarget) &&
                !IsSameNativeEntity(attackTarget, excludedTarget))
            {
                target = attackTarget;
                return true;
            }

            if (TryGetCurrentHostNemesisTarget(mob, out var nemesisTarget) &&
                !IsSameNativeEntity(nemesisTarget, excludedTarget))
            {
                target = nemesisTarget;
                return true;
            }

            return false;
        }

        private static bool TryRepairHostAttackTargetFromCurrentState(Mob mob)
        {
            if (mob == null)
                return false;

            if (!TryGetCurrentHostNemesisTarget(mob, out var livingNemesisTarget))
                return false;

            try
            {
                if (!IsSameNativeEntity(mob.aTarget, livingNemesisTarget))
                    mob.setAttackTarget(livingNemesisTarget);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldSuppressHostRetarget(Mob mob)
        {
            if (mob == null)
                return false;

            if (HasLocalQueuedOrChargingSkill(mob))
                return true;

            try
            {
                return mob.aiLocked();
            }
            catch
            {
                return false;
            }
        }

        // v35 Mob.setNemesisTarget(null) is a no-op (HL 1037). The
        // old forced target then wins again every frame. Follow HL
        // 1038, but keep a different, already selected live target.
        // Boss phases maintain their own target and skill contracts.
        private static void ForgetOrdinaryNemesis(Mob mob)
        {
            if (mob.nemesisTarget is not {} former || BossSyncHelpers.IsBossEncounterCombatant(mob))
                return;
            mob.nemesisTarget = null;
            if (mob.threatList != null) mob.removeAllThreatFor(former);
        }

        private static bool TryClearHostMobInvalidPlayerTargets(Mob mob)
        {
            if (mob == null)
                return false;

            var cleared = false;

            try
            {
                var at = mob.aTarget;
                if (at != null && IsKnownPlayerEntity(at) && !IsPreservablePlayerCombatTargetForMob(mob, at))
                {
                    mob.setAttackTarget(null);
                    cleared = true;
                }
            }
            catch
            {
            }

            try
            {
                var nt = mob.nemesisTarget;
                if (nt != null && IsKnownPlayerEntity(nt) && !IsPreservablePlayerCombatTargetForMob(mob, nt))
                {
                    if(mob is dc.en.mob.boss.Behemoth && TryGetCommittedHostBossActor(mob,out var committed))
                        mob.nemesisTarget=committed;
                    else if(!HasLocalQueuedOrChargingSkill(mob))
                        ForgetOrdinaryNemesis(mob);
                    else return cleared;
                    cleared = true;
                }
            }
            catch
            {
            }

            return cleared;
        }

        private static void TryCollectDetectedTarget(Mob mob, Entity? candidate)
        {
            if (candidate == null)
                return;
            if (IsSameNativeEntity(candidate, mob))
                return;
            if (!IsAcquirablePlayerCombatTargetForMob(mob, candidate, requireDetectArea: true) &&
                (LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true} n ||
                 !CanTrackArenaPlayer(mob,candidate,n) && !CanNoticeRecentAdmittedHit(mob,candidate,n)))
                return;

            try
            {
                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                    return;
                if (!DoesLevelMatchCurrentIdentityLocked(candidate._level))
                    return;
            }
            catch
            {
                return;
            }

            if (!hostDetectedTargets.Contains(candidate))
                hostDetectedTargets.Add(candidate);
        }

        private static void RefreshHostContactAttackState(Mob mob)
        {
            if (mob == null)
                return;

            var currentTargetUserId = ResolveHostTargetUserId(ResolveCurrentHostPlayerCombatTarget(mob), LobbySession.NetRef?.id ?? 0);
            lock (Sync)
            {
                if (contactNotices.TryGetValue(mob, out var notice))
                    notice.TrackFocus(currentTargetUserId);
            }
        }

#if TOGETHER_QA
        internal static int Qa648BossTarget(Mob mob) => ResolveHostTargetUserId(ResolveCurrentHostPlayerCombatTarget(mob), LobbySession.NetRef?.id ?? 0);
#endif
        private static Entity? ResolveCurrentHostPlayerCombatTarget(Mob mob)
        {
            if (mob == null)
                return null;

            if (TryGetCurrentHostAttackTarget(mob, out var attackTarget))
                return attackTarget;
            if (TryGetCurrentHostNemesisTarget(mob, out var nemesisTarget))
                return nemesisTarget;

            return null;
        }

        private static bool IsMobHostileToPlayers(Mob? mob)
        {
            if (mob == null)
                return false;

            try
            {
                var level = mob._level;
                var mobTeam = mob._team;
                if (level == null || mobTeam == null)
                    return false;

                // HashLink may allocate two managed proxies for the same native team.
                return mobTeam==level.teamMob;
            }
            catch
            {
                return false;
            }
        }

        private static int ResolveHostTargetUserId(Entity? target, int localUserId)
        {
            if (target == null || localUserId <= 0)
                return 0;
            if (TryGetHybridHeroProbeGhost(target, out var probeGhost))
                target = probeGhost;
            if (ModEntry.IsEntityDownedForCombat(target))
                return 0;

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && IsSameNativeEntity(target, localHero))
                return localUserId;

            var gameHero = ModCore.Modules.Game.Instance?.HeroInstance;
            if (gameHero != null && IsSameNativeEntity(target, gameHero))
                return localUserId;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var clientId = ModEntry.clientIds[i];
                var client = ModEntry.clients[i];
                if (clientId <= 0 || client == null)
                    continue;

                if (IsSameNativeEntity(target, client))
                    return clientId;
            }

            return 0;
        }

        private static Entity? ResolveHostPlayerCombatEntity(int userId)
        {
            var net = LobbySession.NetRef;
            if (net is not { IsAlive: true, LeadsEnemyActions: true } || userId <= 0 ||
                net.LeadsResidentMotion && net.MobLease(userId)==0)
                return null;

            var localId = net!.id;
            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (userId == localId)
                return localHero != null && IsPreservablePlayerCombatTargetEntity(localHero) ? localHero : null;

            if (!ModEntry.TryGetClientIndex(localId, userId, out var index))
                return null;

            var client = ModEntry.clients[index];
            return client != null && IsPreservablePlayerCombatTargetEntity(client) ? client : null;
        }

        private static void TryApplyHostMobHitCombatRefresh(Mob mob, int attackerUserId, int previousLife, int currentLife, bool replaySpecialHit)
        {
            if (mob == null || attackerUserId <= 0 || currentLife <= 0)
                return;

            if(currentLife<previousLife) RememberHit(mob,attackerUserId,previousLife-currentLife);
            // Threat refresh can interruptSkills mid-charge when aTarget is invalid, stranding the
            // host mob with no attack/move until a full reset. Skip while a skill is in flight.
            if (HasLocalQueuedOrChargingSkill(mob))
                return;

            var attacker = ResolveHostPlayerCombatEntity(attackerUserId);
            if (attacker == null || !IsPreservablePlayerCombatTargetForMob(mob, attacker))
                return;

            // A detached remote KingSkin is safe as an attack target but is not a safe key for all
            // vanilla threat/elite state containers. More importantly, no hit callback may rewrite
            // targets while either player is downed: that exact transition made mobs stop after the
            // survivor's first hit. The normal host update repairs a missing aTarget afterward.
            if (attacker is KingSkin || ModEntry.HasAnyPlayerDownedForCombat())
                return;

            var threatDelta = System.Math.Max(0, previousLife - currentLife);
            try
            {
                if (threatDelta > 0)
                    mob.addThreat(attacker, threatDelta, HaxeProxy.Runtime.Ref<double>.Null);
                else if (!replaySpecialHit)
                    return;

                mob.updateThreat();
            }
            catch
            {
                // Threat refresh is optional. Never fall back to force-setting attack/nemesis state
                // from inside damage application; vanilla will reacquire on its next update.
            }
        }

        private static bool TryResolveDetectedHostCombatTarget(Mob mob, out Entity selected)
        {
            selected = null!;
            if (mob == null || LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true} n)
                return false;

            lock (Sync)
            {
                hostDetectedTargets.Clear();
                try
                {
                    TryCollectDetectedTarget(mob, ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance);

                    for (int i = 0; i < ModEntry.clients.Length; i++)
                    {
                        if (ModEntry.clientIds[i] <= 0)
                            continue;

                        TryCollectDetectedTarget(mob, ModEntry.clients[i]);
                    }

                    var current=mob.aTarget ?? mob.nemesisTarget;
                    var currentId=ResolveHostTargetUserId(current,n.id);
                    var state=GetCurrentAttention(mob,n);
                    var now=Environment.TickCount64;
                    long chase=UpdateChaseAndForgetInvalid(mob,state,n,current,now);
                    if(current!=null && !hostDetectedTargets.Contains(current) &&
                        IsNamedCombatParticipant(mob,current,n,currentId) && IsPlayerCombatTargetStillRelevant(mob,current))
                        hostDetectedTargets.Add(current);

                    // Only verified room occupants can enter the ranking.
                    hostDetectedTargets.RemoveAll(e=>!IsNamedCombatParticipant(mob,e,n,ResolveHostTargetUserId(e,n.id)));
                    bool hasAlternatives=hostDetectedTargets.Count>1 && currentId>0 &&
                        hostDetectedTargets.Any(e=>ResolveHostTargetUserId(e,n.id)==currentId);
                    bool boss=BossSyncHelpers.IsBossMob(mob);
                    var mx=GetWorldX(mob);var my=GetWorldY(mob);
                    if(boss)
                    {
                        Span<ArenaFighter> roster=stackalloc ArenaFighter[PartyLimits.MaxPlayers];
                        int count=0,seen=0;
                        foreach(var e in hostDetectedTargets)
                        {
                            int id=ResolveHostTargetUserId(e,n.id);
                            if(id is <1 or >PartyLimits.MaxPlayers || (seen&(1<<id))!=0 || n.MobLease(id)<=0 ||
                               id!=n.id && ModEntry.Instance?.IsActiveCombatPeerOnCurrentGrid(n,id)!=true)continue;
                            seen|=1<<id;
                            var hit=state.Hits[id];
                            roster[count++]=new(id,n.MobLease(id),GetWorldX(e)-mx,GetWorldY(e)-my,
                                hit.Lease!=0 ? HostTargetPressure.Decay(hit.Damage,now-hit.At) : 0);
                        }
                        int winner=(state.Arena??=new()).Choose(roster[..count],currentId,mob.maxLife,chase,
                            state.ScoredPlayer,state.ScoredLease,now-state.ScoredAt,now);
                        if(winner==0 || ResolveHostPlayerCombatEntity(winner) is not {} chosen)return false;
                        // Extend only the native fallback guard when a fresh
                        // sample re-elects the same player. Never renew the
                        // temporary score bonus or rotate mid-windup.
                        if(winner==currentId && winner==state.ScoredPlayer &&
                            state.ScoredLease==n.MobLease(winner))
                            state.ScoredUntil=System.Math.Max(state.ScoredUntil,now+700);
                        selected=chosen;
                        return true;
                    }
                    double best=double.NegativeInfinity;
                    double occupied=double.NegativeInfinity;
                    Entity? currentCandidate=null;
                    int bestId=0;
                    foreach(var candidate in hostDetectedTargets)
                    {
                        int id=ResolveHostTargetUserId(candidate,n.id);
                        if(id is <1 or >PartyLimits.MaxPlayers)continue;
                        var observed=state.Hits[id];
                        double damage=observed.Lease!=0?HostTargetPressure.Decay(observed.Damage,now-observed.At):0;
                        double score=HostTargetPressure.Score(GetWorldX(candidate)-mx,GetWorldY(candidate)-my,
                            damage,mob.maxLife,id==currentId,boss,hasAlternatives,chase);
                        if(id==currentId){occupied=score;currentCandidate=candidate;}
                        if(score>best || score==best && (id==currentId || bestId!=currentId && id<bestId))
                        {best=score;bestId=id;selected=candidate;}
                    }
                    if(currentCandidate!=null && bestId!=currentId && !HostTargetPressure.LeadsByUsefulMargin(occupied,best,boss))
                        selected=currentCandidate;
                    return selected!=null;
                }
                finally
                {
                    hostDetectedTargets.Clear();
                }
            }
        }

        private static Entity? ResolveMobAttackTargetEntity(Mob mob, Entity? explicitTarget)
        {
            if (explicitTarget != null && IsPreservablePlayerCombatTargetForMob(mob, explicitTarget))
                return explicitTarget;

            try
            {
                if (mob.aTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.aTarget))
                    return mob.aTarget;
            }
            catch
            {
            }

            try
            {
                if (mob.nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.nemesisTarget))
                    return mob.nemesisTarget;
            }
            catch
            {
            }

            if (TryResolveDetectedHostCombatTarget(mob, out var detectedTarget))
                return detectedTarget;

            return null;
        }

        private static bool IsEntityOnCurrentCombatIdentity(Entity? entity)
        {
            if (entity == null)
                return false;

            try
            {
                lock (Sync)
                {
                    return DoesLevelMatchCurrentIdentityLocked(entity._level);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPreservablePlayerCombatTargetEntity(Entity entity)
        {
            if (entity == null)
                return false;
            if (IsCorpseLikeCombatTargetEntity(entity))
                return false;
            if (!IsKnownPlayerEntity(entity))
                return false;
            if (IsHardInvalidPlayerTargetEntity(entity))
                return false;

            return true;
        }

        private static bool IsInvalidPlayerTargetEntity(Entity? entity)
        {
            return IsHardInvalidPlayerTargetEntity(entity);
        }

        private static bool IsPreservablePlayerCombatTargetForMob(Mob mob, Entity entity)
        {
            if (mob == null || entity == null)
                return false;
            if (ModEntry.Instance is {ArenaRunning:true} mod && LobbySession.NetRef is {} net &&
                !mod.CanArenaTarget(mob,ResolveHostTargetUserId(entity,net.id)))
                return false;
            if (mob._level==null || !SameNativeMobLevel(mob._level,entity._level) || !IsPreservablePlayerCombatTargetEntity(entity))
                return false;

            try
            {
                if (!mob.isOpponent(entity))
                    return false;
            }
            catch
            {
                return false;
            }

            // Preserve a living opponent even when it is temporarily unhittable (roll i-frames,
            // shield/parry windows, revive protection, etc.). canBeHitBy is an acquisition/attack
            // check, not a reason to erase the mob's long-lived target; clearing it here is what made
            // mobs lose the surviving player immediately after that player attacked while a teammate
            // was downed.
            return true;
        }

        private static void TraceTargetAcquireRejected(Mob mob, Entity entity, string reason)
        {
            if (!MobSyncTrace.Enabled)
                return;

            MobSyncTrace.LogTargetAcquire(
                GetMobRuntimeClassKeySafe(mob),
                IsRemotePlayerCombatShell(entity),
                reason);
        }

        /// <summary>
        /// True when this entity is a remote player's networked shell rather than the local Hero.
        /// </summary>
        private static bool IsRemotePlayerCombatShell(Entity? entity)
        {
            if (entity == null)
                return false;

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && IsSameNativeEntity(entity, localHero))
                return false;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null && IsSameNativeEntity(entity, client))
                    return true;
            }

            return false;
        }

        private static bool IsAcquirablePlayerCombatTargetForMob(Mob mob, Entity entity, bool requireDetectArea = false)
        {
            if (!IsPreservablePlayerCombatTargetForMob(mob, entity))
                return false;

            // The remote player is a GhostKing (KingSkin), not a Hero. canBeDetected/canBeHitBy are
            // Hero-shaped vanilla checks — canBeHitBy is hooked for Hero only, and canBeDetected is
            // not hooked at all — so asking them about a KingSkin can reject a perfectly valid,
            // living target and leave the second player permanently un-aggroed. Use the mod's own
            // liveness rules for the shell instead; the detect-area test below still applies.
            var remoteShell = IsRemotePlayerCombatShell(entity);
            if (remoteShell)
            {
                if (IsHardInvalidPlayerTargetEntity(entity))
                {
                    TraceTargetAcquireRejected(mob, entity, "remote_shell_invalid");
                    return false;
                }
            }
            else
            {
                try
                {
                    if (!entity.canBeDetected())
                    {
                        TraceTargetAcquireRejected(mob, entity, "canBeDetected");
                        return false;
                    }
                    if (!entity.canBeHitBy(mob))
                    {
                        TraceTargetAcquireRejected(mob, entity, "canBeHitBy");
                        return false;
                    }
                }
                catch
                {
                    return false;
                }
            }

            if (!requireDetectArea)
                return true;

            try
            {
                if (remoteShell ? DetectRemote(mob, entity, keep: false) : mob.inDetectArea(entity))
                    return true;
            }
            catch { return false; }

            TraceTargetAcquireRejected(mob, entity, "inDetectArea");
            return false;
        }

        /// <summary>Horizontal reach of the remote-player proximity fallback (~6 tiles).</summary>
        internal const double RemotePlayerProximityAggroRangeXPx = 24.0 * 6.0;

        private static bool HasNativeLineToPlayer(Mob mob,Entity target)
        {
            bool ignoreOneWay=false;
            // A grounded actor's bottom anchor can be inside the supporting
            // collision tile, even while their body is clearly in the arena.
            // Query the visible body cell through the native collision trace.
            int bodyY=System.Math.Max(0,target.cy-1);
            return mob.sightCheckCase(target.cx,bodyY,HaxeProxy.Runtime.Ref<bool>.From(ref ignoreOneWay),null);
        }

        /// <summary>Vertical reach, kept short so mobs do not notice players through floors.</summary>
        internal const double RemotePlayerProximityAggroRangeYPx = 24.0 * 2.5;

        /// <summary>
        /// Retention envelope. Wider than the acquire ranges on purpose: the gap between acquiring
        /// and losing a target is what stops a mob oscillating between two players standing at
        /// similar distances.
        /// </summary>
        internal const double PlayerTargetRetentionRangeXPx = 24.0 * 14.0;

        internal const double PlayerTargetRetentionRangeYPx = 24.0 * 6.0;

        private static bool IsWithinRangeBox(Mob mob, Entity entity, double rangeX, double rangeY)
        {
            try
            {
                var dx = GetWorldX(entity) - GetWorldX(mob);
                var dy = GetWorldY(entity) - GetWorldY(mob);
                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    return false;

                return System.Math.Abs(dx) <= rangeX && System.Math.Abs(dy) <= rangeY;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Whether a mob should keep fighting its current player target. Only a target that is
        /// genuinely gone — dead, downed, off-level, or well outside the retention box — releases
        /// the mob to re-select.
        /// </summary>
        private static bool IsPlayerCombatTargetStillRelevant(Mob mob, Entity entity)
        {
            if (IsHardInvalidPlayerTargetEntity(entity))
                return false;

            if (LobbySession.NetRef is {IsAlive:true,DrivesCombat:true} n &&
                CanTrackArenaPlayer(mob,entity,n))return true;
            if (entity is Ghost.GhostBase.GhostKing)
                return DetectRemote(mob, entity, keep: true);

            try
            {
                if (mob.inDetectArea(entity))
                    return true;
            }
            catch
            {
                // If the game cannot answer, keep the existing target rather than thrash.
                return true;
            }

            return IsWithinRangeBox(mob, entity, PlayerTargetRetentionRangeXPx, PlayerTargetRetentionRangeYPx);
        }

        private static bool IsRemotePlayerWithinProximityAggro(Mob mob, Entity entity)
        {
            return IsWithinRangeBox(mob, entity, RemotePlayerProximityAggroRangeXPx, RemotePlayerProximityAggroRangeYPx);
        }

        private static bool IsHardInvalidPlayerTargetEntity(Entity? entity)
        {
            var safeEntity = entity;
            if (safeEntity == null)
                return false;
            if (ModEntry.SilentGhost(safeEntity,forCombat:true) || IsCorpseLikeCombatTargetEntity(safeEntity))
                return true;
            if (!IsKnownPlayerEntity(safeEntity))
                return false;
            if (ModEntry.IsEntityDownedForCombat(safeEntity))
                return true;
            if (!IsEntityOnCurrentCombatIdentity(safeEntity))
                return true;

            try
            {
                return safeEntity.destroyed || safeEntity.life <= 0 || !safeEntity._targetable;
            }
            catch
            {
                return true;
            }
        }

        private static bool IsCorpseLikeCombatTargetEntity(Entity? entity)
        {
            return entity is HeroDeadCorpse || entity is dc.en.deco.DeadCorpse;
        }


        private static bool IsKnownPlayerEntity(Entity? entity)
        {
            if (entity == null)
                return false;

            if (entity is Hero || entity is KingSkin)
                return true;

            var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && IsSameNativeEntity(entity, localHero))
                return true;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null && IsSameNativeEntity(entity, client))
                    return true;
            }

            return false;
        }

    }
}
