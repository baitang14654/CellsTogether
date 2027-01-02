using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
using DeadCellsMultiplayerMod.Mobs.Levelinit;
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
        private static bool IsMobOnScreenForSync(Mob mob)
        {
            if (mob == null)
                return false;

            var hasVisibility = TryGetMobVisibilityState(mob, out var isOnScreen, out _, out _);
            if (hasVisibility && isOnScreen)
                return true;

            if (IsHost(LobbySession.NetRef) && TryGetMobSyncId(mob, out var mobSyncId) && mobSyncId >= 0 &&
                IsMobClientVisibleForSync(mobSyncId))
                return true;

            return false;
        }

        private static MobAudience Viewers(int mobSyncId)
        {
            lock (Sync)
                return hostClientInterestUsersBySyncId.GetValueOrDefault(mobSyncId);
        }

        private static bool IsMobClientVisibleForSync(int mobSyncId) => Viewers(mobSyncId).Any;

        private static void SetHostClientInterestLocked(int mobSyncId, int userId, bool isInterested, bool onScreen)
        {
            if (mobSyncId < 0 || userId is < 1 or > PartyLimits.MaxPlayers)
                return;
            var viewers = hostClientInterestUsersBySyncId.GetValueOrDefault(mobSyncId)
                .With(userId, isInterested, onScreen);
            if (viewers.Any)
            {
                hostClientInterestUsersBySyncId[mobSyncId] = viewers;
                return;
            }

            // Re-entering interest must rebuild type, state and animation even
            // if no other observers touched this actor in the meantime.
            if (hostClientInterestUsersBySyncId.Remove(mobSyncId))
            {
                hostObservedMobStatesBySyncId.Remove(mobSyncId);
                hostLastSentMobStatesBySyncId.Remove(mobSyncId);
            }
        }

        private static void ClearHostClientInterestLocked() => hostClientInterestUsersBySyncId.Clear();

        // A disconnect, menu return, or map change can happen without a final MOBDRAW.
        internal static void RemoveHostClientInterestForUser(int userId)
        {
            if (userId is < 1 or > PartyLimits.MaxPlayers)
                return;
            lock (Sync)
            {
                foreach (var syncId in hostClientInterestUsersBySyncId.Keys.ToArray())
                    SetHostClientInterestLocked(syncId, userId, false, false);
            }
        }

        private static void TryRecoverClientSyncMobLifeAfterLocalDamage(Mob? mob, int fallbackLife)
        {
            if (mob == null || mob.destroyed || fallbackLife <= 0 ||
                !IsClient(LobbySession.NetRef) || !IsSyncMob(mob))
                return;
            // The native hit still produces recoil/UI feedback and its resolved damage intent,
            // but the native client-side HP mutation is not a second health authority. The
            // cached movement target must not replace a more recent host receipt here either.
            try { if (mob.life != fallbackLife) mob.life = fallbackLife; } catch { }
        }

        private static void TryApplyHostClientVisibilityInterest(Mob mob)
        {
            if (mob == null)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId < 0)
                return;

            if (!IsMobClientVisibleForSync(syncId))
                return;

            PromoteMobToSyncVisibleState(mob);
        }

        private static void PromoteMobToSyncVisibleState(Mob mob)
        {
            if (mob == null)
                return;

            try
            {
                var wasOutOfGame = mob.isOutOfGame;
                mob.isOnScreen = true;
                if (mob.onScreenRecent < 1.0)
                    mob.onScreenRecent = 1.0;
                mob.isOutOfGame = false;
                mob.lastOutOfGame = false;
                if (wasOutOfGame)
                    mob.onOutOfGameChange();
            }
            catch
            {
            }
        }

        private static bool TryBuildHostMobDeltaSnapshot(
            Mob mob,
            int mobSyncId,
            bool forceFullState,
            out bool sendStateSnapshot,
            out NetNode.MobStateSnapshot stateSnapshot,
            out NetNode.MobMoveSnapshot moveSnapshot,
            HostMobSyncPriority? priorityHint = null,
            string? prebuiltAnimPayload = null)
        {
            sendStateSnapshot = true;
            stateSnapshot = default;
            moveSnapshot = default;
            if (mob == null)
                return false;

            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            DeadCellsMultiplayerMod.Mobs.Bosses.BossHpScaling.EnsureScaled(mob);
            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            var dir = NormalizeDir(mob.dir);
            var life = mob.life;
            var maxLife = mob.maxLife;
            var animPayload = string.Empty;
            var mobType = string.Empty;
            var statePayload = string.Empty;
            HostMobObservedState observed = default;
            var hasObserved = false;
            var payloadDirty = false;
            HostMobSentState previous;
            var hadPrevious = false;
            var ft = GetCurrentFrame(mob);
            double dx = 0.0, dy = 0.0;
            try { dx = mob.dx + mob.bdx; dy = mob.dy + mob.bdy; } catch { }

            lock (Sync)
            {
                hasObserved = hostObservedMobStatesBySyncId.TryGetValue(mobSyncId, out observed);
                payloadDirty = hostStatePayloadDirtySyncIds.Contains(mobSyncId);
                hadPrevious = hostLastSentMobStatesBySyncId.TryGetValue(mobSyncId, out previous);
            }

            if (hasObserved && !payloadDirty && !HasHostMobMetaChanged(mob, observed.StatePayload))
            {
                animPayload = prebuiltAnimPayload ?? observed.AnimPayload;
                mobType = observed.MobType;
                statePayload = observed.StatePayload;
            }
            else
            {
                animPayload = prebuiltAnimPayload ?? BuildAnimPayload(mob);
                mobType = BuildMobStateTypeSignature(mob);
                statePayload = BuildHostMobStatePayload(mob);
            }

            var current = new HostMobSentState(x, y, dir, life, maxLife, animPayload, mobType, statePayload);
            var resolvedPriority = priorityHint ?? GetHostMobSyncPriority(mob);
            var positionEpsilon = GetHostStatePositionEpsilon(resolvedPriority);
            var lifeChanged = !hadPrevious || previous.Life != life || previous.MaxLife != maxLife;
            var payloadChanged = !hadPrevious ||
                                 !string.Equals(previous.Type, mobType, StringComparison.Ordinal) ||
                                 !string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal);
            var animChanged = !hadPrevious ||
                              !string.Equals(previous.AnimPayload, animPayload, StringComparison.Ordinal);
            var positionChanged = !hadPrevious ||
                                  !IsApproximatelyEqual(previous.X, x, positionEpsilon) ||
                                  !IsApproximatelyEqual(previous.Y, y, positionEpsilon) ||
                                  previous.Dir != dir;
            var teleportDiscontinuity = hadPrevious &&
                                        ShouldTreatMobMoveAsTeleport(
                                            previous.X,
                                            previous.Y,
                                            x,
                                            y,
                                            animPayload);

            if (!forceFullState && hadPrevious && !lifeChanged && !payloadChanged && !animChanged && !positionChanged)
            {
                return false;
            }

            // Keep the comparison point at the last transmitted position. If we
            // advance it before throttling, a mob that stops between two sends
            // appears unchanged on retry and the replica misses its last step.
            if (!forceFullState && hadPrevious && !lifeChanged && !payloadChanged &&
                !animChanged && !teleportDiscontinuity && previous.Dir == dir &&
                !IsHostMobMoveDue(mob, mobSyncId, resolvedPriority))
            {
                lock (Sync)
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.Move);
                return false;
            }

            lock (Sync)
            {
                hostLastSentMobStatesBySyncId[mobSyncId] = current;
            }

            // Ordinary movement can use the droppable MOBMOVE stream. Teleports/warps must use a
            // reliable MOBSTATE keyframe so one lost realtime packet cannot leave the peer at the
            // pre-teleport position for the rest of the fight.
            if (!forceFullState && hadPrevious && !lifeChanged && !payloadChanged &&
                !teleportDiscontinuity && (positionChanged || animChanged))
            {
                sendStateSnapshot = false;
                moveSnapshot = new NetNode.MobMoveSnapshot(
                    mobSyncId,
                    x,
                    y,
                    dir,
                    // The start of an ordinary walk is droppable too. Repeat that
                    // compact pose on movement so a lost edge repairs itself.
                    animChanged || ReplicaGait.Moving(animPayload) ? animPayload : string.Empty,
                    identityToken,
                    ft,
                    dx,
                    dy);
                return true;
            }

            // A teleport keyframe includes full identity/animation/state metadata. If the client
            // lost the sync-id binding at the same moment, the reliable packet can repair it instead
            // of arriving as an untyped position that cannot be matched safely.
            var sendFullMetadata = forceFullState || teleportDiscontinuity;
            var snapshotAnimPayload = sendFullMetadata
                ? animPayload
                : hadPrevious && !animChanged ? string.Empty : animPayload;
            var snapshotMobType = sendFullMetadata
                ? mobType
                : hadPrevious &&
                                  string.Equals(previous.Type, mobType, StringComparison.Ordinal)
                ? string.Empty
                : mobType;
            var snapshotStatePayload = sendFullMetadata
                ? EncodeStatePayloadForWire(statePayload)
                : hadPrevious &&
                                       string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal)
                ? string.Empty
                : EncodeStatePayloadForWire(statePayload);

            stateSnapshot = new NetNode.MobStateSnapshot(
                mobSyncId,
                x,
                y,
                dir,
                life,
                maxLife,
                snapshotAnimPayload,
                snapshotMobType,
                snapshotStatePayload,
                identityToken,
                ft,
                dx,
                dy);
            return true;
        }

        private static bool TryGetMobVisibilityState(Mob mob, out bool isOnScreen, out bool isOutOfGame, out double onScreenRecent)
        {
            isOnScreen = false;
            isOutOfGame = true;
            onScreenRecent = 0.0;
            if (mob == null)
                return false;

            try
            {
                isOnScreen = mob.isOnScreen;
                isOutOfGame = mob.isOutOfGame;
                onScreenRecent = mob.onScreenRecent;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static HostMobSyncPriority GetHostMobSyncPriority(Mob? mob)
        {
            if (mob == null)
                return HostMobSyncPriority.Dormant;
            if (BossSyncHelpers.IsBossMob(mob) || mob.elite)
                return HostMobSyncPriority.Active;

            // A client can simulate an entire corridor while only looking at
            // its end. Keep all AI and hit processing; give distant off-camera
            // walkers the normal mid-range motion cadence and catch-up pass.
            var engaged = HasValidLivingPlayerCombatTarget(mob);
            if (TryGetMobSyncId(mob, out var syncId) && syncId >= 0 && Viewers(syncId) is {Any:true} viewers)
            {
                var near = remoteInterest.TryGetValue(mob, out var lease) && lease.Until >= Environment.TickCount64 ||
                    ModEntry.me is {} local && IsWithinRangeBox(mob, local, HostRemoteActivationRangeXPx, HostRemoteActivationRangeYPx);
                return viewers.RefreshesMovement(near, engaged)
                    ? HostMobSyncPriority.Active : HostMobSyncPriority.MidRange;
            }
            if (engaged)
                return HostMobSyncPriority.Active;

            TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent);

            if (isOnScreen)
                return HostMobSyncPriority.Active;
            if (onScreenRecent > 0.0 || !isOutOfGame)
                return HostMobSyncPriority.MidRange;

            return HostMobSyncPriority.Dormant;
        }

        private static double GetHostStatePositionEpsilon(HostMobSyncPriority priority) =>
            priority switch
            {
                HostMobSyncPriority.Active => MobStatePositionEpsilon,
                HostMobSyncPriority.MidRange => HostMobStateMidPositionEpsilon,
                _ => HostMobStateDormantPositionEpsilon
            };

        private static string BuildHostMobStatePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            var presencePayload = BuildMobAffectPresencePayload(mob);
            var isElite = false;
            var isHidden = false;
            try { isElite = mob.elite; } catch { }
            try { isHidden = IsNativeMobConcealed(mob); } catch { }
            var isRevealInvuln = HasMobCooldownKey(mob, MobRevealInvulnCdKey);
            var metaPayload = AppendMobMetaStateCore(presencePayload, isElite, isHidden, isRevealInvuln);
            // Phase 2: stamp the stable boss identity (host-only; 0 for non-bosses) so the client can
            // rebind this boss across native phase/proxy rebuilds by identity instead of proximity.
            var bossEntityId = GetOrAssignHostBossEntityId(mob);
            return BossStateSync.AppendBossState(AppendTowerPose(mob,AppendShrineOrigin(mob,metaPayload)), mob, bossEntityId);
        }

        private static bool IsApproximatelyEqual(double a, double b, double epsilon)
        {
            return System.Math.Abs(a - b) <= epsilon;
        }

        private static string BuildMobAffectPresencePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var affects = mob.getAllAffects();
                if (affects == null || affects.length <= 0)
                    return string.Empty;

                StringBuilder? builder = null;
                for (int i = 0; i < affects.length; i++)
                {
                    if (TryGetDynLength(affects.getDyn(i)) <= 0)
                        continue;

                    builder ??= new StringBuilder(affects.length * 3);
                    if (builder.Length > 0)
                        builder.Append('.');

                    builder.Append(i.ToString(CultureInfo.InvariantCulture));
                    if(TimedControl.Supports(i) && IsHost(LobbySession.NetRef))
                    {
                        double seconds=mob.getHighestAffectDurationS(i);
                        if(sleepingControls.TryGetValue((mob,i),out long end))
                            seconds=System.Math.Min(seconds,System.Math.Max(0,end-Environment.TickCount64)/1000.0);
                        if(TimedControl.Valid(i,seconds))
                            builder.Append(':').Append(((int)System.Math.Ceiling(seconds*20)*50).ToString(CultureInfo.InvariantCulture));
                    }
                }

                return builder?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string EncodeStatePayloadForWire(string? payload)
        {
            var safePayload = payload ?? string.Empty;
            return safePayload.Length == 0 ? ExplicitEmptyStatePayloadMarker : safePayload;
        }

        private static bool TryDecodeStatePayloadFromWire(string? wirePayload, out string payload)
        {
            var safePayload = wirePayload ?? string.Empty;
            if (safePayload.Length == 0)
            {
                payload = string.Empty;
                return false;
            }

            if (string.Equals(safePayload, ExplicitEmptyStatePayloadMarker, StringComparison.Ordinal))
            {
                payload = string.Empty;
                return true;
            }

            payload = safePayload;
            return true;
        }

        private void Hook_Mob_contactAttack(Hook_Mob.orig_contactAttack orig, Mob self, Entity pow)
        {
            var net = LobbySession.NetRef;
            if (MayPublishAttack(net,self) && IsInvalidPlayerTargetEntity(pow))
                return;

            orig(self, pow);

            if (!MayPublishAttack(net,self) || !IsPreservablePlayerCombatTargetForMob(self, pow))
                return;

            if (ShouldSendHostContactPacket(self, pow))
                TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, pow);
        }

        private void Hook_Mob_onTouch(Hook_Mob.orig_onTouch orig, Mob self, Entity atk)
        {
            var net = LobbySession.NetRef;
            if (MayPublishAttack(net,self) && IsInvalidPlayerTargetEntity(atk))
                return;

            orig(self, atk);

            if (!MayPublishAttack(net,self) || !IsSyncMob(self) || !IsPreservablePlayerCombatTargetForMob(self, atk))
                return;

            EnsureMobTracked(self);
            if (ShouldSendHostContactPacket(self, atk))
                TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, atk);
        }

        // An old native Boss skill can prepare against the guest and then fall back
        // to the host before execution when vanilla reassigns the local Hero. Carry the
        // target of that already-started skill only; never change the nemesis or acquire
        // an out-of-range/downed player just for the packet.
        private sealed record BossOldSkillFocus(Entity Player,double Until);
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob,BossOldSkillFocus> hostBossActionFocus=new();

        private static bool TryGetCommittedHostBossActor(Mob? m,out Entity actor)
        {
            actor=null!;
            if(!IsHost(LobbySession.NetRef) || m is not {destroyed:false} || !BossSyncHelpers.IsBossMob(m) ||
               !hostBossActionFocus.TryGetValue(m,out var focus) || GetCurrentFrame(m)>focus.Until ||
               !HostTargetPressure.PreserveAttackAim(true,IsPreservablePlayerCombatTargetForMob(m,focus.Player),
                    SameThreatRoom(m,focus.Player)))return false;
            actor=focus.Player;
            return true;
        }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OldMobSkill,BossOldSkillFocus> bossOldSkillFocus=new();

        private static Entity? ConsumeHostBossOldSkillFocus(OldMobSkill? skill,Mob? boss)
        {
            if(skill==null || boss==null || !BossSyncHelpers.IsBossMob(boss) ||
               !bossOldSkillFocus.TryGetValue(skill,out var focus))return null;
            bossOldSkillFocus.Remove(skill);
            if(GetCurrentFrame(boss)>focus.Until || !SameNativeMobLevel(focus.Player._level,boss._level) ||
               !IsPreservablePlayerCombatTargetForMob(boss,focus.Player))return null;
            return focus.Player;
        }

#if TOGETHER_QA
        private static void Qa660MamaGate(Mob? mob,OldSkill? skill,string gate)
        {
            if(Environment.GetEnvironmentVariable("QA660_MAMA_TRACE")!="1" || mob is not dc.en.mob.boss.MamaTick m)return;
            Log.Information("[QA660-Mama] gate={Gate} id={Id} skill={Skill} commit={Committed} named={Target}",
                gate,ApiTryGetSyncId(m),skill?.id?.ToString(),skill!=null && IsHostCommittedFinish(skill),Qa6411ActualAttackTarget(m));
        }
#endif
        private void Hook_OldMobSkill_execute(Hook_OldMobSkill.orig_execute orig, OldMobSkill self, double? a)
        {
            if(self?.owner is dc.en.mob.boss.Queen selecting && CancelUnboundQueenObject(selecting,self))return;
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (net is {IsAlive:true} && IsDeathUltimate(ownerMob,self))
            {
                ExecuteDeathUltimate((dc.en.mob.boss.death.Death)ownerMob!,()=>orig(self!,a));
                return;
            }
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob) ||
                (ownerMob is dc.en.mob.boss.giant.HandBase && IsClient(net) &&
                 MissingHandPattern(ownerMob,self?.id?.ToString()??"")))
            {
#if TOGETHER_QA
                Qa660MamaGate(ownerMob,self,"autonomous");
#endif
                return;
            }

            DookuStep? step=null;
            int? fixedGripPeer=null;
            Entity? committed = IsHost(net) ? ConsumeHostBossOldSkillFocus(self, ownerMob) : null;
            // @29341 increments targetIndex inside the original execute.
            int? beastCue=ownerMob is dc.en.mob.boss.DookuBeast beast && IsHost(net)
                ? CaptureBeastCue(beast,self?.id?.ToString()??""):null;
            if(IsHost(net) && ownerMob is dc.en.mob.boss.DookuBeast throwing && self?.id?.ToString()=="wallRocks")
                CaptureBeastHand(throwing);
            if(IsHost(net) && ownerMob is dc.en.mob.boss.Queen device &&
               self?.id?.ToString() is "disableGrenade" or "killPet" or "destroyTurret")
                beastCue=QueenDeviceCenter(device,self.id.ToString());
            if(ownerMob is dc.en.mob.boss.giant.HandBase shoulder && self?.id?.ToString()=="chargeSuper" &&
               IsHost(net) && net is {HasRemote:true,DrivesCombat:true,LeadsResidentMotion:false})
                beastCue=TakeGiantCharge(shoulder);
            if(ownerMob is dc.en.mob.boss.MamaTick tick && IsHost(net) && self!=null &&
               TickBladeCue.Slash(self.id?.ToString()) && EarlyArenaLive(tick,net) &&
               self.areas is {length:1} areas && areas.getDyn(0) is dc.tool.Area rectangle)
            {
                if(self.chargeArea==null)beastCue=TickBladeCue.Miss;
                else if(ModEntry.SameNativeProxy(self.chargeArea,rectangle))beastCue=TickBladeCue.Strike;
            }
            if(ownerMob is dc.en.mob.boss.GardenerBoss garden)
            {
                if(IsHost(net))beastCue=GardenFinish(garden,self,net);
                else if(self!=null && IsHostCommittedFinish(self) && !BindGardenArea(garden,self))return;
            }
            if (IsClient(net) && ownerMob != null && IsSyncMob(ownerMob))
            {
                bool emptyGrip=self!=null && IsHostCommittedFinish(self) &&
                    ReplicaEmptyGrab(ownerMob,self.id?.ToString()??"");
                if (!emptyGrip && !EnsureClientMobSkillTargetOrAbort(ownerMob, self, requireTarget: true))
                {
#if TOGETHER_QA
                    Qa660MamaGate(ownerMob,self,"target");
#endif
                    return;
                }

                if(ownerMob is dc.en.mob.Archer && self!=null && HasReplicaVolley(ownerMob,self.id?.ToString()??""))
                {
                    self.chargeF=0;
                    return;
                }
                if(TryGetReplicaCompletion(ownerMob,self?.id?.ToString()??"",out var action) &&
                   !action.TryExecute(self!=null && IsHostCommittedFinish(self)))
                {
#if TOGETHER_QA
                    Qa660MamaGate(ownerMob,self,action.HasExecuted?"already-finished":"outside-commit");
#endif
                    return;
                }

                try
                {
                    if(ownerMob is dc.en.mob.boss.Dooku dooku && self!.id?.ToString()=="grab")
                        ExecuteGrip(net!,dooku,null,()=>orig(self,a));
                    else if(ownerMob is dc.en.mob.boss.Queen queen && self!.id?.ToString()=="grabHero")
                        ExecuteQueenGrab(net!,queen,null,()=>orig(self,a));
                    else orig(self, a);
#if TOGETHER_QA
                    Qa660MamaGate(ownerMob,self,"original-returned");
#endif
                }
                catch (Exception ex)
                {
#if TOGETHER_QA
                    Qa660MamaGate(ownerMob,self,"native-exception:"+ex.GetType().Name);
#endif
                    HandleClientSkillReplayException(ownerMob, self, "OldMobSkill.execute", ex);
                    return;
                }
            }
            else
            {
                // Use the automatic native prepare target, without calling setAttackTarget
                // (which would interrupt this queued swing) or touching the Hero-only nemesis.
                if(ownerMob!=null && IsHost(net))
                {
                    if(ownerMob is dc.en.mob.boss.Dooku dooku && self!.id?.ToString()=="grab")
                    {
                        fixedGripPeer=FinishGrab(net!,ownerMob,self!,out committed);
                        if(committed!=null)ownerMob.aTarget=committed;
                        RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,
                            ()=>ExecuteGrip(net!,dooku,committed,()=>orig(self,a)),includeHeroClassList:true));
                    }
                    else if(ownerMob is dc.en.mob.boss.Dooku combo && self!.id?.ToString()=="cc1" &&
                            net is {HasRemote:true,DrivesCombat:true,LeadsResidentMotion:false} &&
                            combo.started && combo._level?.map?.id?.ToString()=="DookuArena")
                    {
                        if(committed!=null)combo.aTarget=committed;
                        beastCue=CaptureDookuSlash(combo,()=>RunNativeHostDecision(combo,()=>
                            WithScopedBossHeroProbe(combo,()=>orig(self,a),includeHeroClassList:true)));
                    }
                    else if(ownerMob is dc.en.mob.boss.Queen queen && self!.id?.ToString()=="grabHero")
                    {
                        fixedGripPeer=FinishGrab(net!,ownerMob,self!,out committed);
                        if(committed!=null)ownerMob.aTarget=committed;
                        RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,
                            ()=>ExecuteQueenGrab(net!,queen,committed,()=>orig(self,a)),includeHeroClassList:true));
                    }
                    else if(ownerMob is dc.en.mob.boss.Queen keeper && self!.id?.ToString()=="killPet" &&
                            ModEntry.Instance?.QueenReplySeat(net!,keeper)!=null)
                    {
                        if(committed!=null)keeper.aTarget=committed;
                        RunNativeHostDecision(keeper,()=>FinishQueenPet(keeper,()=>orig(self,a)));
                    }
                    else if(ownerMob is dc.en.mob.boss.Queen falling && self!.id?.ToString()=="fallTp" &&
                            SameOriginalSkill(falling.fallTpSkill,self) &&
                            ModEntry.Instance?.QueenReplySeat(net!,falling)!=null)
                    {
                        if(committed!=null)falling.aTarget=committed;
                        beastCue=CaptureQueenReturn(falling,()=>RunNativeHostDecision(falling,()=>orig(self,a)));
                    }
                    else
                    {
                        if(committed!=null)ownerMob.aTarget=committed;
                        if(ownerMob is dc.en.mob.boss.Dooku mover && self?.id?.ToString()=="shadowStep")
                        {
                            step=new(mover);
                            var prior=steppingDooku;
                            steppingDooku=step;
                            try { RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,()=>orig(self,a),includeHeroClassList:true)); }
                            finally { steppingDooku=prior; }
                        }
                        else if(ownerMob is dc.en.mob.AmazonTactic bow && self?.id?.ToString()=="airShoot" &&
                                ModEntry.Instance is {} volley)
                            volley.ScheduleAirVolley(bow,0,()=>RunNativeHostDecision(bow,()=>
                                WithScopedBossHeroProbe(bow,()=>orig(self,a),includeHeroClassList:true)));
                        else if(ownerMob is dc.en.mob.boss.KingsHand banner && self?.id?.ToString()=="castMegaBomb" &&
                                ModEntry.Instance is {} entry && net is {HasRemote:true,DrivesCombat:true,LeadsResidentMotion:false})
                            beastCue=entry.CaptureStandards(banner,()=>RunNativeHostDecision(banner,()=>
                                WithScopedBossHeroProbe(banner,()=>orig(self,a),includeHeroClassList:true)));
                        else if(ownerMob is dc.en.mob.boss.KingsHand bomber && self?.id?.ToString()=="grenade" &&
                                IsThroneGrenade(bomber,self))
                            beastCue=CaptureThroneGrenades(bomber,()=>RunNativeHostDecision(bomber,()=>
                                WithScopedBossHeroProbe(bomber,()=>orig(self,a),includeHeroClassList:true)));
                        else if(ownerMob is dc.en.mob.boss.death.Death reaper && self?.id?.ToString()=="scytheThrow" &&
                                SameOriginalSkill(self,reaper.scytheThrow) && reaper._level?.map?.id?.ToString()=="DeathArena" &&
                                net is {HasRemote:true,DrivesCombat:true,LeadsResidentMotion:false})
                            beastCue=WithScythe(reaper,null,()=>RunNativeHostDecision(reaper,()=>
                                WithScopedBossHeroProbe(reaper,()=>orig(self,a),includeHeroClassList:true)));
                        else if((ownerMob is dc.en.mob.HauntedArmor && self?.id?.ToString()=="throw" ||
                                 ownerMob is dc.en.mob.BoneThrower && self?.id?.ToString()=="ThrowBone") &&
                                BeastArenaAdd(ownerMob) && net is {HasRemote:true,DrivesCombat:true,LeadsResidentMotion:false})
                            beastCue=WithAddLaunch(ownerMob,null,()=>RunNativeHostDecision(ownerMob,()=>
                                WithScopedBossHeroProbe(ownerMob,()=>orig(self,a),includeHeroClassList:true)));
                        else RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,()=>orig(self,a),includeHeroClassList:true));
                    }
                }
                else orig(self,a);
            }

            var skillId = self?.id?.ToString() ?? string.Empty;
#if TOGETHER_QA
            if(ownerMob!=null)TowerExecuted(ownerMob,skillId,self!=null && IsHostCommittedFinish(self));
            if(ownerMob is dc.en.mob.Medusa snake && MedusaStage.IsSkill(skillId))
                ModEntry.Instance?.QaMedusaCast(snake,skillId,IsHost(net) || self!=null && IsHostCommittedFinish(self));
            if(ownerMob is dc.en.mob.boss.Behemoth bridge)QaBridgeExecuted(bridge,skillId);
            if(ownerMob is dc.en.mob.boss.MamaTick claw)QaTickExecuted(claw,skillId);
            if(ownerMob!=null)ModEntry.Qa651NativeExecuted(ownerMob,skillId);
#endif

            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            if (IsClient(net) && !MayPublishAttack(net,ownerMob))
            {
                RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                return;
            }

            if (!MayPublishAttack(net,ownerMob))
                return;

            if(ownerMob is dc.en.mob.boss.DookuBeast grabbing && skillId=="grab")
            {
                beastCue=CaptureBeastGrabLanding(grabbing);
                if(beastCue is not >0)return;
#if TOGETHER_QA
                Log.Information("[BeastPadQA] offer id={Id} at={At} data={Data}",
                    ApiTryGetSyncId(grabbing),Environment.TickCount64,beastCue.Value);
#endif
            }
            if(IsHost(net) && ownerMob is (dc.en.mob.boss.MamaTick or dc.en.mob.boss.BeholderTtcl))
                beastCue??=CaptureEarlyChargeKey(ownerMob,self,skillId);
            if(IsHost(net) && ownerMob is dc.en.mob.boss.Queen reflecting && skillId=="repelBullets")
                beastCue=ModEntry.Instance?.EndQueenCounters(reflecting);
            if(IsHost(net) && ownerMob is dc.en.mob.boss.Queen activeQueen)
                FinishQueenObject(activeQueen,self);
            TrySendHostMobAttack(ownerMob, OldSkillChargeCompletePacketPrefix + skillId, false, beastCue, committed, fixedGripPeer);
            if(step!=null)
                foreach(var send in step.FollowUps)send();
        }

        private void Hook_OldMobSkill_update(Hook_OldMobSkill.orig_update orig, OldMobSkill self)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (IsClient(net) && IsDeathUltimate(ownerMob,self))
            {
                UpdateReplicaDeathCharge(orig,self!);
                return;
            }
            if (IsClient(net) && ownerMob != null && IsSyncMob(ownerMob))
            {
                bool activeOrCharging = false;
                try { activeOrCharging = self!.chargeF > 0.0 || self.isCharging(); } catch { }
                if(activeOrCharging && ownerMob is dc.en.mob.Pitcher pitcher && TickHardy(pitcher,self!,orig))return;
                if(activeOrCharging && ownerMob is dc.en.mob.boss.Queen reacting &&
                   TickQueenDevice(reacting,self!,orig))return;
                // Shield.hx starts movement in the charge callback, before execute.
                // Wait for the host finish, otherwise a faster local timer can hit twice.
                if (activeOrCharging && ownerMob is dc.en.mob.Shield && self!.id?.ToString()=="dash" &&
                    !HasResidentBranchPresentation(ownerMob) && clientCommittedSwing.TryGetValue(ownerMob,out var dash) &&
                    dash.Skill=="dash" && !dash.Completion.HasExecuted)
                {
                    if(!ownerMob.destroyed && ownerMob.life>0 && RecentSwing(clientCommittedSwing,ownerMob,out _)) return;
                    self.chargeF=0;
                }
                if (activeOrCharging && !EnsureClientMobSkillTargetOrAbort(ownerMob, self, requireTarget: true))
                    return;

                try
                {
                    if(activeOrCharging && WaitForAuthoritativeCharge(ownerMob,self!.id?.ToString()??""))
                    {
                        if(ownerMob is dc.en.mob.AmazonTactic aiming && self.id?.ToString()=="shoot" &&
                           (!HasServantReticle(aiming) || aiming.curTargetEntity is not {destroyed:false} tracked ||
                            !SameNativeMobLevel(aiming._level,tracked._level)))
                        {
                            CancelServantShot(aiming,self);
                            return;
                        }
                        var prior=tickingReplicaDrain;
                        tickingReplicaDrain=self.id?.ToString()=="soulEater" ? ownerMob as dc.en.mob.boss.Dooku : null;
                        try { UpdateReplicaCharge(self,orig,ClientAreaCompletion(ownerMob,self.id!.ToString()!,false)); }
                        finally { tickingReplicaDrain=prior; }
                    }
                    else orig(self!);
                }
                catch (Exception ex)
                {
                    HandleClientSkillReplayException(ownerMob, self, "OldMobSkill.update", ex);
                }
                return;
            }
            if(IsHost(net) && ownerMob!=null && self!=null)
            {
                // OldMobSkill ticks independently from Mob.pre/fixedUpdate. Keep the
                // read-only remote actor eligible in the actual charge/completion callback,
                // not just in the target selector. Never invoke the callback ourselves.
                bool charging=self.chargeF>0 || self.isCharging();
                if(charging && bossOldSkillFocus.TryGetValue(self,out var focus) &&
                   GetCurrentFrame(ownerMob)<=focus.Until &&
                   IsPreservablePlayerCombatTargetForMob(ownerMob,focus.Player) &&
                   SameThreatRoom(ownerMob,focus.Player))
                    ownerMob.aTarget=focus.Player;
                if(charging && ownerMob is dc.en.mob.AmazonTactic archer && self.id?.ToString()=="teleport")
                    RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,
                        ()=>TickArcherTravel(archer,()=>orig(self)),includeHeroClassList:true));
                else if(charging && ownerMob is dc.en.mob.boss.Dooku dooku && self.id?.ToString()=="soulEater")
                    RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,
                        ()=>UpdateRemoteDrain(dooku,()=>orig(self)),includeHeroClassList:true));
                else RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,()=>orig(self),includeHeroClassList:true));
                return;
            }
            orig(self!);
        }

        private void Hook_OldMobSkill_executeOnArea(Hook_OldMobSkill.orig_executeOnArea orig, OldMobSkill self, dc.tool.Area a)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (IsClient(net) && ownerMob != null && IsSyncMob(ownerMob))
            {
                if (!EnsureClientMobSkillTargetOrAbort(ownerMob, self, requireTarget: true))
                    return;

                try
                {
                    orig(self!, a);
                }
                catch (Exception ex)
                {
                    HandleClientSkillReplayException(ownerMob, self, "OldMobSkill.executeOnArea", ex);
                }
                return;
            }

            // Delayed area execution does not always run under Mob.fixedUpdate.
            // Keep its exact owner visible to the native presentation hooks, never
            // infer an unrelated ground/fire effect from a boss merely in this map.
            if(ownerMob!=null && IsHost(net))RunNativeHostDecision(ownerMob,()=>WithScopedBossHeroProbe(ownerMob,()=>orig(self,a),includeHeroClassList:true));
            else orig(self,a);
        }

        private bool Hook_OldSkill_prepare(Hook_OldSkill.orig_prepare orig, OldSkill self, int? data)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if(ownerMob is dc.en.mob.AmazonBrutal && self is not null and not OldMobSkill &&
               self.id?.ToString()=="teleport" && HeldServantTravel(self))return false;
            // @30048 and @30061 prepare the next attack inside execute.
            // The matching ordered host windup will replay that call once.
            if(IsClient(net) && ownerMob is dc.en.mob.boss.Beholder stage &&
               ReplayingEyePhase(stage) && ModEntry.SameNativeProxy(stage.tentaclesAtk,self))return false;
            if(IsClient(net) && ownerMob is dc.en.mob.boss.TimeKeeper replica && self!=null &&
               IsHostCommittedFinish(self) && self.id?.ToString() is ("front" or "shuriken") &&
               EarlyBossLive(replica,net))return false;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob) ||
                (ownerMob is dc.en.mob.boss.giant.HandBase && IsClient(net) &&
                 MissingHandPattern(ownerMob,self?.id?.ToString()??"")))
                return false;

            var prepared = false;
            int? preview=null;
            try
            {
                if(IsHost(net) && ownerMob is dc.en.mob.boss.Beholder eye && self is not OldMobSkill &&
                   self?.id?.ToString()=="dash" && EarlyArenaLive(eye,net) && ModEntry.SameNativeProxy(eye.dashAtk,self))
                    WithScopedBossHeroProbe(eye,()=>
                    {
                        preview=EyePreview(eye);
                        prepared=orig(self,data);
                    },includeHeroClassList:true);
                else if(ownerMob is dc.en.mob.boss.MamaTick tick && self is OldMobSkill impale && impale.id?.ToString()=="impale")
                {
                    if(IsHost(net))WithScopedBossHeroProbe(tick,()=>
                        prepared=PrepareTick(tick,impale,()=>orig(impale,data)),includeHeroClassList:true);
                    else prepared=PrepareTick(tick,impale,()=>orig(impale,data));
                }
                else if(ownerMob is dc.en.mob.boss.Queen speaker && self is OldMobSkill taunt &&
                        SameOriginalSkill(speaker.tauntAtk,taunt) && net!=null &&
                        ModEntry.Instance?.QueenReplySeat(net,speaker)!=null)
                    prepared=PrepareQueenTaunt(speaker,()=>orig(taunt,data));
                else if (IsHost(net) && ownerMob != null && BossSyncHelpers.IsBossEncounterCombatant(ownerMob))
                    WithScopedBossHeroProbe(ownerMob, () => prepared = orig(self, data), includeHeroClassList: true);
                else
                    prepared = orig(self, data);
            }
            catch (Exception ex)
            {
                if (ownerMob != null && BossSyncHelpers.IsBossEncounterCombatant(ownerMob))
                    Log.Warning(ex, "[MobSync] OldSkill.prepare threw for boss={Boss} skill={Skill}",
                        ownerMob.GetType().Name, self?.id?.ToString() ?? string.Empty);
                return false;
            }

            if(prepared && self is OldMobSkill {chargeF:>0} active && IsHost(net) &&
               ownerMob is dc.en.mob.boss.Queen queen && active.id?.ToString() is "disableGrenade" or "repelBullets")
                PublishQueenThreat(queen,active,net!);
            if (!prepared || self is OldMobSkill)
                return prepared;

            if (!MayPublishAttack(net,ownerMob))
                return true;

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return true;

            Entity? explicitTarget = null;
            try { explicitTarget = ownerMob.aTarget; } catch { }
            if(ownerMob is dc.en.mob.boss.TimeKeeper clock && skillId is ("front" or "shuriken") &&
               IsHost(net) && EarlyBossLive(clock,net))
            {
                data=KeeperChainKey(clock,skillId,true);
                if(executingKeeperChain is {} chain && chain.Owns(clock,skillId))
                {
                    chain.FollowUp=()=>TrySendHostMobAttack(clock,OldSkillPreparePacketPrefix+skillId,
                        false,data,explicitTarget);
                    return true;
                }
            }
            if(ownerMob is dc.en.mob.boss.Collector lift && IsCollectorRoomSkill(lift,self) && IsHost(net))
                data=new CollectorRoomCue(lift.phase,lift.drinkPhase).Encode();
            else if(ownerMob is dc.en.mob.boss.Collector caster && IsHost(net) &&
                    CollectorCastOf(caster,self) is {} windup)
            {
                data=windup.Encode();
                if(caster.nemesisTarget!=null)explicitTarget=caster.nemesisTarget;
            }
            if(IsHost(net) && ownerMob is dc.en.mob.boss.Beholder parent && skillId=="tentacles" &&
               ModEntry.SameNativeProxy(parent.tentaclesAtk,self) && EarlyArenaLive(parent,net))
                data=HostEyeWave(parent,data);
            TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + NativeCollectorSlot(ownerMob,self,skillId),
                false, preview??data, explicitTarget);
            return true;
        }

        private void Hook_OldSkill_execute(Hook_OldSkill.orig_execute orig, OldSkill self, double? ratio)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (net is {IsAlive:true} && IsDeathUltimate(ownerMob,self))
            {
                if(PermittedDeathExecute(ownerMob!))orig(self!,ratio);
                return;
            }
            // #27415/17 read swap.data or dodge.data (a signed direction,
            // independent of facing). Save it before #1505 resets charge.
            int? nativeFinishData = IsHost(net) && ownerMob is dc.en.mob.Merman swimmer &&
                self?.id?.ToString() is "swap" or "dodge" && BeastArenaAdd(swimmer) &&
                self.data is (1 or -1) ? self.data : null;
            // Capture the departure point. @27415 moves by three whole
            // cells before execute returns and the next state is sampled.
            (double X,double Y)? swapOrigin=nativeFinishData!=null && ownerMob is dc.en.mob.Merman swimmerAt &&
                self?.id?.ToString()=="swap" ? (GetWorldX(swimmerAt),GetWorldY(swimmerAt)) : null;
            KeeperChain? keeperChain=null;
            bool lifting=ownerMob is dc.en.mob.boss.Collector moving && IsCollectorRoomSkill(moving,self);
#if TOGETHER_QA
            int priorRoom=lifting?((dc.en.mob.boss.Collector)ownerMob!).phase:0;
#endif
            if(IsClient(net) && ownerMob is dc.en.mob.boss.Collector waiting &&
               HasCollectorCast(waiting,self) && !IsHostCommittedFinish(self!))return;
            if(lifting && IsClient(net) && !IsHostCommittedFinish(self!) &&
               HasCollectorWindup((dc.en.mob.boss.Collector)ownerMob!))return;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob) ||
                (ownerMob is dc.en.mob.boss.giant.HandBase && IsClient(net) &&
                 MissingHandPattern(ownerMob,self?.id?.ToString()??"")))
                return;

            if (IsClient(net) && ownerMob != null && IsSyncMob(ownerMob))
            {
                // Audited plain Boss skills have one authenticated @oldexec per real
                // strike/throw. They cannot finish from the replica's native timer.
                if(self is not OldMobSkill && self!=null && HoldPlainReplicaFinish(net,ownerMob,self) &&
                   !IsHostCommittedFinish(self))return;

                if (!(lifting && IsHostCommittedFinish(self!)) &&
                    !ReplayingEyeWave(ownerMob,self) && !EnsureClientMobSkillTargetOrAbort(ownerMob, self, requireTarget: true))
                    return;

                try
                {
                    orig(self, ratio);
                }
                catch (Exception ex)
                {
                    HandleClientSkillReplayException(ownerMob, self, "OldSkill.execute", ex);
                    return;
                }
            }
            else
            {
                if(lifting && IsHost(net) && ownerMob is dc.en.mob.boss.Collector lift)
                {
                    nativeFinishData=new CollectorRoomCue(lift.phase,lift.drinkPhase).Encode();
                    orig(self!,ratio);
                }
                else if(IsHost(net) && ownerMob is dc.en.mob.boss.DookuBeast wall &&
                        self is not OldMobSkill && self?.id?.ToString()=="grabWall")
                    nativeFinishData=RecordWallRelease(wall,
                        ()=>WithScopedBossHeroProbe(wall,()=>orig(self,ratio),includeHeroClassList:true));
                else if(IsHost(net) && ownerMob is dc.en.mob.boss.Collector caster &&
                        CollectorCastOf(caster,self) is {} cue)
                    nativeFinishData=CaptureCollectorCast(caster,cue,()=>orig(self!,ratio));
                else if(IsHost(net) && ownerMob is dc.en.mob.boss.Beholder eye && self is not OldMobSkill &&
                    self?.id?.ToString()=="dash")
                    nativeFinishData=RunPreparedHostEyeDash(eye,()=>WithScopedBossHeroProbe(ownerMob,()=>orig(self,ratio),includeHeroClassList:true));
                else if(IsHost(net) && ownerMob is dc.en.mob.boss.Collector collector && self is not OldMobSkill &&
                        NativeCollectorSlot(ownerMob,self,self?.id?.ToString()??"")==MobSyncPlainSkillPolicy.CollectorLob)
                    nativeFinishData=CaptureCollectorThrow(collector,()=>WithScopedBossHeroProbe(ownerMob,()=>orig(self,ratio),includeHeroClassList:true));
                else if(IsHost(net) && ownerMob is dc.en.mob.boss.TimeKeeper keeper && self is not OldMobSkill &&
                        self?.id?.ToString() is ("dash" or "smokeBomb"))
                    nativeFinishData=CaptureKeeperMove(keeper,OldSkillExecutePacketPrefix+self.id.ToString(),
                        ()=>WithScopedBossHeroProbe(keeper,()=>orig(self,ratio),includeHeroClassList:true));
                else if(IsHost(net) && ownerMob is dc.en.mob.boss.TimeKeeper comboKeeper && self is not OldMobSkill &&
                        self?.id?.ToString() is ("front" or "shuriken") && EarlyBossLive(comboKeeper,net))
                    nativeFinishData=CaptureKeeperChain(comboKeeper,self.id.ToString(),
                        ()=>WithScopedBossHeroProbe(comboKeeper,()=>orig(self,ratio),includeHeroClassList:true),out keeperChain);
                else if(IsHost(net) && ownerMob is dc.en.mob.boss.Queen petOwner && self?.id?.ToString()=="killPet" &&
                        ModEntry.Instance?.QueenReplySeat(net!,petOwner)!=null)
                    FinishQueenPet(petOwner,()=>orig(self,ratio));
                else if(IsHost(net) && ownerMob != null && BossSyncHelpers.IsBossEncounterCombatant(ownerMob))
                    WithScopedBossHeroProbe(ownerMob,()=>orig(self,ratio),includeHeroClassList:true);
                else orig(self, ratio);
            }

            if (self is OldMobSkill)
                return;

            var skillId = self?.id?.ToString() ?? string.Empty;
#if TOGETHER_QA
            if(ownerMob is dc.en.mob.AmazonBrutal && skillId=="teleport")
                TowerExecuted(ownerMob,skillId,self!=null && IsHostCommittedFinish(self));
            if(lifting && ownerMob is dc.en.mob.boss.Collector lifted)
                ModEntry.Instance?.QaCollectorMoved(lifted,priorRoom,IsHost(net) || IsHostCommittedFinish(self!));
            if(ownerMob is dc.en.mob.boss.Beholder pulse && skillId=="shock")QaEyeShock(pulse);
            if(ownerMob is dc.en.mob.boss.Collector slot && self!=null)
                ModEntry.Instance?.QaCollectorSlot(slot,NativeCollectorSlot(slot,self,skillId),
                    IsHost(net) || IsHostCommittedFinish(self));
            if(ownerMob!=null)ModEntry.Qa651NativeExecuted(ownerMob,skillId);
            if(ModEntry.Qa660CollectorTrace && ownerMob is dc.en.mob.boss.Collector original && skillId=="throwBomb")
                Log.Information("[QA660-Col] gate=native-slot id={Id} slot={Slot} fromHost={FromHost}",
                    ApiTryGetSyncId(original),NativeCollectorSlot(original,self,skillId),IsHost(net) || self!=null && IsHostCommittedFinish(self));
#endif

            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            if (IsClient(net) && !MayPublishAttack(net,ownerMob))
            {
                RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                return;
            }

            if (!MayPublishAttack(net,ownerMob))
                return;

            if(IsHost(net) && ownerMob is dc.en.mob.boss.DookuBeast summoner && skillId=="spawnMobs")
                nativeFinishData=ReadBeastDraw(summoner);
            TrySendHostMobAttack(ownerMob, OldSkillExecutePacketPrefix + NativeCollectorSlot(ownerMob,self,skillId), false,
                nativeFinishData,ownerMob is dc.en.mob.boss.Collector ranged && CollectorCastOf(ranged,self)!=null
                    ? ranged.nemesisTarget:null,swapOrigin:swapOrigin);
            keeperChain?.FollowUp?.Invoke();
        }

        private bool Hook_OldMobSkill_prepareOnOwnerTarget(Hook_OldMobSkill.orig_prepareOnOwnerTarget orig, OldMobSkill self, bool? data, int? e)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if(IsClient(net) && ownerMob is dc.en.mob.boss.Queen guarding &&
               VisitorCounterContact(guarding,self))return false;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob) ||
                (ownerMob is dc.en.mob.boss.giant.HandBase && IsClient(net) &&
                 MissingHandPattern(ownerMob,self?.id?.ToString()??"")))
                return false;

            Entity? prior=null, intended=null;
            if(IsHost(net) && ownerMob is dc.en.mob.boss.Queen returning &&
               SameOriginalSkill(self,returning.parryCounterAtk) && visitorCounterTarget is {} striker &&
               IsPreservablePlayerCombatTargetForMob(returning,striker) && SameThreatRoom(returning,striker))
            {
                prior=returning.aTarget;
                returning.aTarget=intended=striker;
            }
            else if(IsHost(net) && ownerMob is dc.en.mob.boss.Dooku dooku && self?.id?.ToString()=="soulEater" &&
               (dooku.grabbedHero as Entity ?? ModEntry.Instance?.DrainTarget(dooku)) is {} victim)
            {
                prior=ownerMob.aTarget;
                ownerMob.aTarget=intended=victim;
            }
            // #29902 and #29302 use nemesisTarget, not the scored focus.
            // Pin a live, same-room native selection at prepare, including a
            // Hero dodging the box. A late rescore made the telegraph aim
            // at one player while the hit belonged to someone else.
            else if(IsHost(net) && (ownerMob is dc.en.mob.boss.Queen && self?.id?.ToString()=="grabHero" ||
                    ownerMob is dc.en.mob.boss.Dooku && self?.id?.ToString()=="grab") &&
                ownerMob.nemesisTarget is {} selected &&
                IsPreservablePlayerCombatTargetForMob(ownerMob,selected) && SameThreatRoom(ownerMob,selected))
            {
                prior=ownerMob.aTarget;
                ownerMob.aTarget=intended=selected;
            }
            // #7260 has already selected the reticle. Never replace the
            // player tracked by @27275 with a later threat-score winner.
            else if(IsHost(net) && ownerMob is dc.en.mob.AmazonTactic {curTargetIsHero:true} archer &&
                    self?.id?.ToString()=="shoot")
            {
                var reticleActor=archer.curTargetEntity;
                if(TryGetHybridHeroProbeGhost(reticleActor,out var tracked))reticleActor=tracked;
                if(reticleActor==null || !IsPreservablePlayerCombatTargetForMob(archer,reticleActor) ||
                    !SameThreatRoom(archer,reticleActor))return false;
                prior=ownerMob.aTarget;
                ownerMob.aTarget=intended=reticleActor;
            }
            else if(IsHost(net) && ownerMob!=null && self!=null && BossSyncHelpers.IsBossMob(ownerMob) &&
                !IsDeathUltimate(ownerMob,self) && !bossOldSkillFocus.TryGetValue(self,out _) && !ShouldSuppressHostRetarget(ownerMob))
            {
                prior=ownerMob.aTarget;
                if(TryGetScoredNativeFocus(ownerMob,prior,out var winner))ownerMob.aTarget=intended=winner;
            }

            var prepared = false;
            try
            {
                if (IsHost(net) && ownerMob != null && BossSyncHelpers.IsBossEncounterCombatant(ownerMob))
                    WithScopedBossHeroProbe(ownerMob, () => prepared = orig(self, data, e), includeHeroClassList: true);
                else
                    prepared = orig(self, data, e);
            }
            catch (Exception ex)
            {
                if (ownerMob != null && BossSyncHelpers.IsBossEncounterCombatant(ownerMob))
                    Log.Warning(ex, "[MobSync] OldMobSkill.prepareOnOwnerTarget threw for boss={Boss} skill={Skill}",
                        ownerMob.GetType().Name, self?.id?.ToString() ?? string.Empty);
                return false;
            }
            finally
            {
                if(!prepared && intended!=null && ownerMob!=null && ownerMob.aTarget==intended)
                    ownerMob.aTarget=prior;
            }

            if (!prepared)
                return false;

            // #4959 can turn a replica towards its local hero even before
            // the first charge update. Keep the authored warning facing.
            if(ownerMob is dc.en.mob.boss.MamaTick && self!=null)FaceTickSwipe(self);

            if (!MayPublishAttack(net,ownerMob))
                return true;

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return true;

            Entity? explicitTarget = null;
            try { explicitTarget = ownerMob.aTarget; } catch { }
            if(self!=null && BossSyncHelpers.IsBossMob(ownerMob))
            {
                // #4959 already published the instantaneous #4962. There
                // is no subsequent windup or outstanding target lease.
                if(ownerMob is dc.en.mob.boss.GardenerBoss gardener && GardenerCue.Immediate(skillId) &&
                   self.chargeMaxF<=0 && IsHost(net) && EarlyBossLive(gardener,net))return true;
                bossOldSkillFocus.Remove(self);
                explicitTarget=ResolveMobAttackTargetEntity(ownerMob,explicitTarget);
                if(explicitTarget!=null && IsPreservablePlayerCombatTargetForMob(ownerMob,explicitTarget) &&
                   SameThreatRoom(ownerMob,explicitTarget))
                {
                    var focus=new BossOldSkillFocus(explicitTarget,GetCurrentFrame(ownerMob)+210.0);
                    bossOldSkillFocus.Add(self,focus);
                    hostBossActionFocus.Remove(ownerMob);
                    hostBossActionFocus.Add(ownerMob,focus);
                }
            }
            int? fixedPeer=self!=null && TargetedGrab(ownerMob,skillId)
                ? BeginGrab(net!,ownerMob,self,explicitTarget):null;
            if(IsHost(net) && ownerMob is dc.en.mob.boss.MamaTick mt && skillId=="impale" &&
               EarlyArenaLive(mt,net))
            {
                e=CaptureEarlyChargeKey(mt,self,skillId);
                if((e.GetValueOrDefault()&0xff000000)==EarlyArenaCue.Rush)return true;
            }
            if(IsHost(net) && ownerMob is dc.en.mob.boss.Queen reacting && QueenReply.Device(skillId))
            {
                if(skillId is "disableGrenade" or "repelBullets")return true;
                e=QueenDeviceCenter(reacting,skillId,true);
            }
            if(IsHost(net) && ownerMob is dc.en.mob.boss.Queen speaker && skillId=="taunt")
                e=TakeQueenLine(speaker);
            TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, e, explicitTarget,fixedPeer);
            return true;
        }

        private void Hook_Mob_queueAttack(Hook_Mob.orig_queueAttack orig, Mob self, OldMobSkill a, bool requiresTargetInArea, int? data)
        {
            var net = LobbySession.NetRef;
            if (IsClient(net) && IsSyncMob(self) && !IsClientNetworkQueuedAttackAllowed(self) && !HasResidentBranchPresentation(self))
                return;

            orig(self, a, requiresTargetInArea, data);

            if(dookuChoice is {} choice && IsSameNativeEntity(self,choice.Boss) && a?.id?.ToString()=="cc2")
                choice.HasFinisher=true;
            if (self == null || a == null)
                return;

            if (!MayPublishAttack(net,self))
                return;

            var skillId = a.id?.ToString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(skillId))
                return;

            EnsureMobTracked(self);
            TrySendHostMobAttack(self, skillId, requiresTargetInArea, data);
        }

        private static bool IsClientNetworkQueuedAttackAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkQueuedAttackDepth > 0 &&
                   clientNetworkQueuedAttackMob != null &&
                   ReferenceEquals(clientNetworkQueuedAttackMob, mob);
        }

        private static void WithClientNetworkQueuedAttackContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkQueuedAttackMob;
            clientNetworkQueuedAttackMob = mob;
            clientNetworkQueuedAttackDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkQueuedAttackDepth--;
                clientNetworkQueuedAttackMob = previousMob;
            }
        }

        private static bool IsClientNetworkAttackReplayAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkAttackReplayDepth > 0 &&
                   clientNetworkAttackReplayMob != null &&
                   ReferenceEquals(clientNetworkAttackReplayMob, mob);
        }

        private static void WithClientNetworkAttackReplayContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkAttackReplayMob;
            clientNetworkAttackReplayMob = mob;
            clientNetworkAttackReplayDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkAttackReplayDepth--;
                clientNetworkAttackReplayMob = previousMob;
            }
        }

        private static bool ShouldBlockAutonomousClientBossSkill(NetNode? net, Mob? ownerMob)
        {
            if (!IsClient(net) || ownerMob == null || !IsSyncMob(ownerMob) ||
                !BossSyncHelpers.IsBossMob(ownerMob))
            {
                return false;
            }

            // Network replay opens the attack directly.  A host-cued presentation lease then lets
            // delayed vanilla callbacks, projectiles, phase scripts and landing cleanup finish on
            // the client.  Outside either context the replica stays locked and cannot choose a new
            // boss attack independently.
            return !IsClientNetworkAttackReplayAllowed(ownerMob) &&
                   !IsClientBossSkillCallbackLeaseActive(ownerMob);
        }

        private void Hook_MobSkill_execute(Hook_MobSkill.orig_execute orig, MobSkill self, double? ratio)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return;

            if (IsClient(net) && ownerMob != null && IsSyncMob(ownerMob))
            {
                if (!EnsureClientMobSkillTargetOrAbort(ownerMob, null, requireTarget: true))
                    return;

                try
                {
                    orig(self, ratio);
                }
                catch (Exception ex)
                {
                    HandleClientSkillReplayException(ownerMob, null, "MobSkill.execute", ex);
                    return;
                }
            }
            else
            {
                orig(self, ratio);
            }

            var skillId = self?.id?.ToString() ?? string.Empty;
#if TOGETHER_QA
            if(ownerMob!=null)ModEntry.Qa651NativeExecuted(ownerMob,skillId);
#endif
            if (MayPublishAttack(net,ownerMob) && ownerMob != null && !string.IsNullOrWhiteSpace(skillId))
                TrySendHostMobAttack(ownerMob, NewSkillExecutePacketPrefix + skillId, false, null);
        }

    }
}
