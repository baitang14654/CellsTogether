using System.Globalization;
using dc;
using dc.en;
using dc.hl.types;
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
    public partial class MobsSynchronization
    {
        private static void ConsumeIncomingMobHits(NetNode net)
        {
#if TOGETHER_QA
            if(net.QaHoldHitBatch())return;
#endif
            s_mobHitMergeScratch.Clear();
            if (net.TryConsumeMobHits(out var incoming) && incoming != null && incoming.Count > 0)
            {
                try
                {
                    s_mobHitMergeScratch.AddRange(incoming);
                }
                finally
                {
                    NetNode.ReleaseConsumedList(incoming);
                }
            }

            if (s_mobHitMergeScratch.Count == 0)
                return;

            MobSyncTrace.LogRecvHits(net.DrivesCombat ? "hitsOnHost" : "hitsOnClient", s_mobHitMergeScratch);

            if (IsSyncQuiescedForTransition())
            {
                s_mobHitMergeScratch.Clear();
                return;
            }

            ApplyIncomingMobHits(s_mobHitMergeScratch, 0, s_mobHitMergeScratch.Count, false);
        }

        private static void ConsumeIncomingMobDies(NetNode net)
        {
            // Check quiesce BEFORE dequeuing: TryConsume removes packets from the pending queue, so
            // draining during a level transition silently discarded reliable MOBDIE packets — a mob
            // then stayed alive for one player only (no watchdog for non-bosses). Leaving them queued
            // is safe: after the transition the generation check rejects stale-level packets, and
            // current-level packets apply normally.
            if (IsSyncQuiescedForTransition())
                return;

            if (!net.TryConsumeMobDies(out var dies))
                return;

            try
            {
                MobSyncTrace.LogRecvDies(net.DrivesCombat ? "diesOnHost" : "diesOnClient", dies);

                // Host is authoritative for mob death. Ignore remote client die packets.
                if (net.DrivesCombat)
                    return;

                HoldFlyingHardyDeaths(net,dies);
                ApplyIncomingMobDies(dies);
            }
            finally
            {
                NetNode.ReleaseConsumedList(dies);
            }
        }

        private static void ApplyIncomingMobDies(IReadOnlyList<NetNode.MobDie> dies)
        {
            if (dies == null || dies.Count == 0)
                return;

            s_dieVictimsScratch.Clear();
            s_dieVictimDedupScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = 0; i < dies.Count; i++)
                {
                    var die = dies[i];
                    if (!ShouldAcceptPacketGenerationLocked(die.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    // A reorderable absence/roster fence must not mask an
                    // actual authoritative death event for an extant replica.
                    if (IsConfirmedDeath(die.Generation,die.MobIndex)) continue;
                    // A host-confirmed death always wins over a dormant client tombstone: the
                    // identity is dead, never resurrected. Clear the tombstone so no later state/hit
                    // can recreate a replica for a mob the host has confirmed dead.
                    if (IsClient(LobbySession.NetRef) && HasClientMobTombstoneLocked(die.MobIndex))
                        RemoveClientMobTombstoneLocked(die.MobIndex, "authoritative_mobdie");

                    var mob = ResolveMobFromDieLocked(die);
                    if (mob==null && !string.IsNullOrEmpty(die.Type) && !BossSyncHelpers.IsBossTypeSignature(die.Type))
                    {
                        // Death can arrive before the first registry chunk on a slow join.
                        // Only consume an unbound, unambiguous, matching local near the death.
                        TryBindUnboundMobByTypeAndSpawnLocked(die.MobIndex,die.Type,die.X,die.Y,null,out mob);
                    }
                    if (!BossSyncHelpers.IsBossTypeSignature(die.Type) && (mob==null || !BossSyncHelpers.IsBossMob(mob)))
                        confirmedDead.Add(die.MobIndex);
                    if (mob == null)
                    {
                        // A dropped boss death is what strands the client boss at 0/1 HP with a
                        // locked camera and no rewards. Buffer boss-typed packets for retry and
                        // bounded escalation instead of losing them.
                        RememberUnresolvedBossDieLocked(die);
                        Tools.GameTrace.Event("mob", "client MOBDIE unresolved syncId={SyncId} gen={Gen} type={Type} (boss-buffered={Boss})",
                            die.MobIndex, die.Generation, die.Type ?? string.Empty, BossSyncHelpers.IsBossTypeSignature(die.Type));
                        continue;
                    }

                    var isBoss = BossSyncHelpers.IsBossMob(mob);
                    if (isBoss && clientCompletedAuthoritativeBossDeaths.Contains(mob))
                        continue;
                    var life = 0;
                    try
                    {
                        life = mob.life;
                        if (mob.destroyed)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    // Hardening: do not ignore dead-but-not-destroyed mobs. This was a common
                    // source of client-side ghost elites: life already reached 0, HP bar disappeared,
                    // but onDie/despawn never ran locally. Let the authoritative MOBDIE packet finish cleanup.
                    if (!isBoss && life <= 0 && mob.destroyed)
                        continue;

                    clientAwaitingKillOwner.Remove(mob);
                    clientDeathKiller.GetOrCreateValue(mob).Value=die.KillerId;
                    if (s_dieVictimDedupScratch.Add(mob))
                        s_dieVictimsScratch.Add(mob);
                }
            }

            LogRejectedPacketGeneration("mobDie", rejectedCount, rejectedGeneration);

            s_dieVictimDedupScratch.Clear();

            for (int i = 0; i < s_dieVictimsScratch.Count; i++)
            {
                var mob = s_dieVictimsScratch[i];
                if (mob == null)
                    continue;

                // Non-boss (client): DEFER to the mob's own update cycle instead of re-running
                // onDie synchronously. The hardening that processed dead-but-not-destroyed mobs
                // here re-killed mobs that had already died cleanly (host MOBDIE arriving after a
                // local kill), corrupting their death state - the source of the level-transition
                // render fatal. The deferred flush skips mobs that finish destroying themselves
                // and only completes genuinely stuck ghosts.
                if (!IsHost(LobbySession.NetRef) && !BossSyncHelpers.IsBossMob(mob) && TryDeferCulledClientMobDeath(mob))
                    continue;

                TryWakeMobForForcedSimulation(mob);
                try
                {
                    RunWithAuthoritativeClientMobDie(mob, () =>
                    {
                        RunWithSuppressedMobDieSend(() =>
                        {
                            mob.life = 0;
                            mob.onDie();
                        });
                    });

                    Tools.GameTrace.Event("mob", "client applied authoritative death type={Type}", mob.GetType().Name);

                    if (BossSyncHelpers.IsBossMob(mob) && IsCompletedAuthoritativeBossDeath(mob))
                    {
                        lock (Sync)
                        {
                            clientCompletedAuthoritativeBossDeaths.Add(mob);
                            s_clientBossAuthoritativeZeroLifeFrame.Remove(mob);
                        }
                    }

                }
                catch
                {
                }

            }

            s_dieVictimsScratch.Clear();
        }

        private static bool IsCompletedAuthoritativeBossDeath(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return mob.destroyed || mob.life <= 0;
            }
            catch
            {
                return true;
            }
        }

        private static void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || hits.Count == 0)
                return;
            ApplyIncomingMobHits(hits, 0, hits.Count, reResolveMobBySyncIdOnApply);
        }

        private static void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, int start, int count, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || count <= 0)
                return;

            var end = start + count;
            if (start < 0 || end > hits.Count)
                return;

            var net = LobbySession.NetRef;
            var isHost = IsHost(net);
            HashSet<int>? routed=null;
            if(isHost && net!=null)
                for(int i=start;i<end;i++)
                {
                    var remote=hits[i];
                    if(remote.Generation==s_levelIdentityToken || ModEntry.Instance is not {} mod ||
                       !mod.TryGetHostResidentCombatBranch(net,remote.UserId,out _,out var grid,out _,out _,requireReady:false) ||
                       remote.Generation!=grid.Generation)continue;
                    ApplyHostResidentBranchHit(net,remote);
                    (routed??=[]).Add(i);
                }
            s_pendingMobHitAppliesScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;

            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = start; i < end; i++)
                {
                    if(routed?.Contains(i)==true)continue;
                    var hit = hits[i];
                    if (!ShouldAcceptPacketGenerationLocked(hit.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    // Legacy MOBHIT has no serial. Current MOBEVENT swings
                    // are individual requests even when delivered as a batch.
                    if (isHost && (!IsKnownRemoteHitSenderOnHost(net, hit.UserId) ||
                        hit.HitSerial > 0 && !AcceptNewHit(net!, hit)))
                        continue;

                    var mob = ResolveMobFromHitLocked(hit);
                    if (mob == null)
                    {
                        // This is where a client's damage is lost. The host already publishes an
                        // immediate reliable keyframe after every hit it DOES apply (below), so a
                        // client needing many times more hits than the host is this drop, not a
                        // missing HP broadcast. Count it so the rate is visible without per-packet spam.
                        MobSyncTrace.LogDamageDropped(isHost, hit.MobIndex, hit.UserId, hit.DamageHint);
                        if(isHost && ResolveMobBySyncIdLocked(hit.MobIndex) is {} real)
                            SendMobHitReceipt(net,hit.Generation,hit.UserId,hit.MobIndex,hit.HitSerial,GetMobLifeOrFallback(real,0),GetCurrentFrame(real));
                        continue;
                    }

                    if (!TryGetMobLifeAndMaxSafe(mob, out var prevLife, out var maxLife))
                        continue;

                    if (isHost && (ModEntry.Instance?.ArenaCanDamage(mob,hit.UserId)==false ||
                        IsNativeMobDamageBlockedByConcealment(mob) || !double.IsFinite(hit.DamageHint) || hit.DamageHint<=0))
                    {
                        // A guest's absolute HP is never an input to host combat.
                        SendMobHitReceipt(net,hit.Generation,hit.UserId,hit.MobIndex,hit.HitSerial,prevLife,GetCurrentFrame(mob));
                        continue;
                    }
                    if(!isHost && (hit.Hp>0 || BossSyncHelpers.IsBossMob(mob)) &&
                        !AcceptHostHpTime(hit.MobIndex,hit.HostFrame)) continue;
                    var targetLife=isHost?prevLife:System.Math.Clamp(hit.Hp,0,maxLife);
                    var isBoss = BossSyncHelpers.IsBossMob(mob);
                    // A remote player's hit is an INPUT/intent, never authoritative HP. Replaying the
                    // reported damage through the host's native hit path preserves elite invulnerability,
                    // phase transitions, onDamage hooks and final death logic. The absolute HP field is
                    // retained only as a compatibility fallback for packets that carry no damage hint.
                    var replaySpecialHit = isHost && hit.DamageHint > 0.0;
                    if (isHost && mob is dc.en.mob.Shield)
                    {
                        if (!double.IsFinite(hit.DamageHint) || hit.DamageHint < 1) continue;
                        replaySpecialHit = false;
                        targetLife = TogetherCombat.ApplyShieldDamage(prevLife,hit.DamageHint);
                    }
                    else if (replaySpecialHit)
                        targetLife = prevLife;

                    // On a client, every hit in this queue came from the authoritative host, so its
                    // absolute result is applied even when it raises a speculative local value. On the
                    // host, an old/no-hint client packet can only lower HP and can never heal a mob.
                    if (isHost && !replaySpecialHit && targetLife >= prevLife)
                    {
                        replaySpecialHit = hit.DamageHint > 0.0 || ShouldReplayIncomingHitWithoutLifeDelta(mob);
                        if (!replaySpecialHit)
                            continue;

                        targetLife = prevLife;
                    }

                    var forceDie = targetLife <= 0 && prevLife > 0;
                    var syncId = -1;
                    TryGetMobSyncId(mob, out syncId);
                    MobSyncTrace.LogIncomingHitApply(syncId, hit.Hp, hit.UserId, replaySpecialHit, forceDie);
                    MobSyncTrace.LogDamageApplied(isHost, syncId, prevLife, targetLife, hit.DamageHint, replaySpecialHit);
                    s_pendingMobHitAppliesScratch.Add(new PendingMobHitApply(
                        mob,
                        hit.UserId,
                        prevLife,
                        targetLife,
                        maxLife,
                        forceDie,
                        syncId,
                        isBoss,
                        replaySpecialHit,
                        hit.DamageHint,hit.HitSerial,hit.Generation,
                        hit.MobIndex==syncId && mob is dc.en.mob.boss.Queen?hit.QueenTag:null));
                }
            }

            LogRejectedPacketGeneration(isHost ? "mobHitOnHost" : "mobHitOnClient", rejectedCount, rejectedGeneration);

            FlushGhostDespawnEchoes(net, isHost);

            for (int i = 0; i < s_pendingMobHitAppliesScratch.Count; i++)
            {
                var update = s_pendingMobHitAppliesScratch[i];
                Mob? mob;
                if (reResolveMobBySyncIdOnApply && update.SyncId >= 0)
                {
                    lock (Sync)
                    {
                        mob = ResolveMobBySyncIdLocked(update.SyncId);
                    }
                }
                else
                {
                    mob = update.Mob;
                }

                if (mob == null)
                    continue;

                // The batch was resolved before any native hit ran. An earlier
                // guest can already have killed or disposed this ordinary mob.
                // Do not wake it or synthesize a one-point strike on the corpse.
                if (isHost && !update.IsBoss && (GetMobLifeOrFallback(mob, 0) <= 0 || mob.destroyed))
                    continue;

                if (isHost)
                    TryWakeMobForForcedSimulation(mob);

                // A batch can hold hits from several clients against the same shield.
                // Apply each delta to the result of the previous hit, never to the batch baseline.
                if (isHost && mob is dc.en.mob.Shield && !update.ReplaySpecialHit)
                {
                    if (!TryGetMobLifeAndMaxSafe(mob,out int before,out int max) || before<=0) continue;
                    int remaining=TogetherCombat.ApplyShieldDamage(before,update.DamageHint);
                    update=new PendingMobHitApply(mob,update.SourceUserId,before,remaining,max,remaining==0,
                        update.SyncId,update.IsBoss,false,update.DamageHint,update.HitSerial,update.Generation);
                }
                // The batch was decoded before any of its hits were applied. Only
                // this immediate baseline can attribute the loss to the right player.
                // Keep vanilla replay, target HP and all damage parameters unchanged.
                int receiptBefore = isHost ? GetMobLifeOrFallback(mob, 0) : update.PreviousLife;
                int teamTarget = isHost && receiptBefore > 0 && update.HitSerial > 0 &&
                    IsMobHostileToPlayers(mob) ? mob.__uid : -1;
                var appliedLife = update.TargetLife;
                var claim=isHost && receiptBefore>0 && update.SourceUserId>0
                    ? remoteHitter.Begin(update.SyncId,update.SourceUserId) : default;
                bool resolved=false;
                try
                {
                    if (isHost && mob is dc.en.mob.boss.Beholder eye && !eye.destroyed &&
                        (eye.isDying || eye.bHidden || !eye.canBeHitBy(ModEntry.me)))
                    {
                        // A hit can have left the other computer just before the
                        // tentacle shield closed. Return the current HP receipt,
                        // even if the boss is in a queued skill or finishing hit.
                        appliedLife=eye.life;
                    }
                    else if (update.ReplaySpecialHit)
                    {
                        // Boss phase scripts remain the one conservative exception: replaying a
                        // reconstructed hit in the middle of a queued boss skill can strand that script.
                        // Normal mobs and elites always use native host damage, even while attacking, so
                        // their armor/invulnerability/elite callbacks stay vanilla-authoritative.
                        if (isHost && update.IsBoss && HasLocalQueuedOrChargingSkill(mob))
                        {
                            // A second intent in this batch may already have
                            // changed HP. A blocked hit must never restore the
                            // pre-batch value captured when decoding.
                            appliedLife=receiptBefore;
                        }
                        else
                        {
                            TryWakeMobForForcedSimulation(mob);
#if TOGETHER_QA
                            if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="relay")
                                Log.Information("[RelayQA] replay id={Id} x={X} y={Y} dmg={Damage} canHit={Can} inv={Inv} hidden={Hidden} out={Out} byHero={By} affects={Affects}",
                                    update.SyncId,mob.cx,mob.cy,update.DamageHint,mob.canBeHit(),mob.hasAffect(5),mob.hidden,mob.isOutOfGame,mob.canBeHitBy(ModEntry.me),string.Join(',',Enumerable.Range(0,45).Where(i=>mob.hasAffect(i))));
#endif
#if TOGETHER_QA
                            int qaBefore=net?.QaHitTogether==true ? mob.life : -1;
#endif
                            if(isHost && mob is dc.en.mob.boss.Queen queen && update.QueenTag!=null &&
                               IsSameNativeEntity(update.Mob,queen))
                                ReplayQueenVisitor(queen,update);
                            else TryReplayIncomingSpecialHitReaction(mob, update.DamageHint);
#if TOGETHER_QA
                            if(qaBefore>=0)ModEntry.Instance?.QaHitReplay(update.Generation,update.SyncId,update.SourceUserId,update.HitSerial,qaBefore,mob.life);
#endif
                            appliedLife = GetMobLifeOrFallback(mob, update.TargetLife);
                        }
                    }
                    else if (update.ForceDie)
                    {
                        TryWakeMobForForcedSimulation(mob);
                        if (isHost)
                        {
                            if (update.IsBoss)
                            {
                                TryApplyHostBossFinishingHit(mob, update.TargetMaxLife);
                            }
                            else
                            {
                                try
                                {
                                    if (!mob.destroyed)
                                    {
                                        mob.life = 0;
                                        mob.onDie();
                                    }
                                    else
                                    {
                                        mob.life = 0;
                                    }
                                }
                                catch
                                {
                                }
                            }

                            appliedLife = GetMobLifeOrFallback(mob, 0);
                        }
                        else
                        {
                            ApplyAuthoritativeLifeState(mob, 0, update.TargetMaxLife);
                            appliedLife = 0;
                        }
                    }
                    else
                    {
                        ApplyAuthoritativeLifeState(mob, update.TargetLife, update.TargetMaxLife);
                        appliedLife = GetMobLifeOrFallback(mob, update.TargetLife);
                    }
                    resolved=true;
                }
                finally
                {
                    if(claim.Id>0)remoteHitter.Finish(claim,resolved && appliedLife<receiptBefore);
                }

                if (isHost)
                {
                    #if TOGETHER_QA
                    Log.Information("[QA6] damage id={Id} owner={Owner} from={Life} to={After}",update.SyncId,update.SourceUserId,receiptBefore,appliedLife);
#endif
                    SendMobHitReceipt(net,update.Generation,update.SourceUserId,update.SyncId,update.HitSerial,appliedLife,GetCurrentFrame(mob),receiptBefore);
                    if (teamTarget >= 0 && net != null)
                        ModEntry.Instance?.RecordTeamHit(net,update.SourceUserId,update.SyncId,teamTarget,
                            receiptBefore,appliedLife,update.HitSerial);
                    TryApplyHostMobHitCombatRefresh(mob, update.SourceUserId, receiptBefore, appliedLife, update.ReplaySpecialHit);
                }

                if (isHost)
                {
                    var mobStillPresent = false;
                    try { mobStillPresent = !mob.destroyed; } catch { }
                    if (mobStillPresent)
                    {
                        // Publish a reliable fully-typed keyframe immediately after any remote hit.
                        // Besides HP, this carries authoritative affects/elite phase metadata and
                        // repairs a stale binding without waiting for the periodic recovery pass.
                        QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    }
                }

                if (isHost && net != null && update.SyncId >= 0)
                {
                    var destroyed = false;
                    try { destroyed = mob.destroyed; } catch { }
                    // A lethal native replay already emitted the authoritative death/tombstone.
                    // Do not read coordinates from a disposed proxy just to send a redundant HP=0.
                    if (!destroyed && TryGetCurrentLevelIdentityToken(out var identityToken))
                    {
                        var sx = GetWorldX(mob);
                        var sy = GetWorldY(mob);
                        var dir = NormalizeDir(mob.dir);
                        var hitEv = $"hit|{appliedLife.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                        var mobType = BuildMobStateTypeSignature(mob);
                        var evUpdate = new NetNode.MobEventUpdate(update.SyncId, sx, sy, dir, SingleEvent(hitEv), mobType, identityToken);
                        MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(evUpdate));
                        net.SendMobEvents(SingleUpdate(evUpdate));
                    }
                }
            }

            s_pendingMobHitAppliesScratch.Clear();
        }

        private static void TryApplyHostBossFinishingHit(Mob mob, int targetMaxLife)
        {
            if (mob == null)
                return;

            var replayAttempted = false;
            try
            {
                RunWithRemotePlayerHitReplay(() =>
                {
                    var damage = System.Math.Max(1.0, targetMaxLife * 8.0);
                    Hero? sourceHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                    try
                    {
                        if (sourceHero != null && sourceHero.destroyed)
                            sourceHero = null;
                    }
                    catch
                    {
                        sourceHero = null;
                    }

                    var attackUtils = AttackUtils.Class;
                    var createFromHero = attackUtils?.createFromHero;
                    var hit = attackUtils?.hit;
                    if (createFromHero != null && hit != null)
                    {
                        var attack = createFromHero(sourceHero, damage, null);
                        if (attack != null)
                        {
                            try { attack.useHeroScaling = false; } catch { }
                            replayAttempted = true;
                            hit(attack, mob);
                            if (TryFinalizeHostMobDeath(mob))
                                return;

                            // A boss that is alive after one valid finishing hit may have entered its next
                            // phase or a temporary invulnerability window. Never immediately hit it again
                            // or force life to zero; that skipped multi-phase vanilla boss logic.
                            if (GetMobLifeOrFallback(mob, 1) > 0)
                                return;
                        }
                    }

                    var createFromHeroAndHit = attackUtils?.createFromHeroAndHit;
                    if (!replayAttempted && createFromHeroAndHit != null)
                    {
                        replayAttempted = true;
                        _ = createFromHeroAndHit(sourceHero, damage, null, mob);
                        if (TryFinalizeHostMobDeath(mob))
                            return;

                        if (GetMobLifeOrFallback(mob, 1) > 0)
                            return;
                    }

                    if (replayAttempted || TryFinalizeHostMobDeath(mob))
                        return;

                    // Last resort only when this game/proxy revision exposes no valid attack helper.
                    mob.life = 0;
                    TryFinalizeHostMobDeath(mob);
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Host boss finishing hit replay failed");
            }
        }

    }
}
