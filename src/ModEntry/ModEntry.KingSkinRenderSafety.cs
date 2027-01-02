using System;
using System.Diagnostics;
using dc;
using dc.en;
using dc.hl.types;
using dc.libs.heaps.slib;
using dc.pr;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private static bool s_remoteKingRenderDetachedForTransition;
        private static long s_remoteKingRenderDetachedStartedTicks;
        private static bool s_subLevelRenderGuardArmed;
        private static int s_activateSubLevelRuntimeHookDepth;
        private static long s_subLevelRenderGuardStartedTicks;
        private static string s_subLevelRenderGuardReason = string.Empty;
        private static long s_lastKingSkinGuardLogTicks;
        private static long s_remoteKingCreationBlockedUntilTicks;
        private const double KingSkinGuardLogIntervalSeconds = 1.0;
        private const double SubLevelRenderGuardTimeoutSeconds = 8.0;
        private const double PostNativeRemoteKingCreationDelaySeconds = 0.35;

        internal static bool IsRemoteKingTransitionActive => s_remoteKingRenderDetachedForTransition;
        internal static bool IsRemoteKingTransitionGuardArmed => s_subLevelRenderGuardArmed;
        internal static bool IsRemoteKingSubLevelTransitionGuardArmed => s_subLevelRenderGuardArmed;
        internal static bool IsRemoteKingCreationBlocked =>
            s_remoteKingCreationBlockedUntilTicks != 0 &&
            Stopwatch.GetTimestamp() < s_remoteKingCreationBlockedUntilTicks;

        private void Hook_Game_activateSubLevel(
            Hook_Game.orig_activateSubLevel orig,
            Game self,
            dc.level.LevelMap levelMap,
            int? linkId,
            HaxeProxy.Runtime.Ref<bool> shouldSave,
            HaxeProxy.Runtime.Ref<bool> outAnim)
        {
            var outermost = ++s_activateSubLevelRuntimeHookDepth == 1;
#if TOGETHER_QA
            long qaEnter=Environment.TickCount64,qaNative=0;
#endif
            var guardActiveForCall = false;
            var callFailed = false;
            if (outermost)
                MarkPassageStage("native:activateSubLevel-enter");

            try
            {
                // Prune any already-destroyed remote GhostKing references left over after
                // main-level disposal before deciding whether SubLevelGuard needs teardown.
                if (outermost)
                {
                    for (var slot = 0; slot < clients.Length; slot++)
                    {
                        var existing = clients[slot];
                        if (existing == null)
                            continue;
                        bool destroyed;
                        try { destroyed = existing.destroyed; } catch { destroyed = true; }
                        if (destroyed)
                            clients[slot] = null!;
                    }
                }

                if (outermost &&
                    _netRole != NetRole.None &&
                    _net != null &&
                    _net.IsAlive &&
                    (HasAnyRemoteKingRenderShell() || s_subLevelRenderGuardArmed))
                {
                    PrepareRemoteKingsForSubLevelTransition(
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"activateSubLevel-native:link={linkId?.ToString() ?? "null"}"));
                    guardActiveForCall = true;

                    Logger.Information(
                        "[NetMod][ActivateSubLevelGuard] pre-native hard teardown linkId={LinkId} depth={Depth}",
                        linkId,
                        s_activateSubLevelRuntimeHookDepth);
                }

#if TOGETHER_QA
                qaNative=Environment.TickCount64;
#endif
                orig(self, levelMap, linkId, shouldSave, outAnim);
#if TOGETHER_QA
                if(outermost && sideDoorStage is 3 or 5)
                {
                    sideActivations++;
                    sideNativeMs=Environment.TickCount64-qaNative;
                }
#endif
            }
            catch
            {
                callFailed = true;
                if (outermost && s_subLevelRenderGuardArmed)
                    CancelRemoteKingSubLevelTransition("activateSubLevel-native-threw");
                throw;
            }
            finally
            {
                s_activateSubLevelRuntimeHookDepth =
                    global::System.Math.Max(0, s_activateSubLevelRuntimeHookDepth - 1);

                if (outermost && !callFailed)
                    OnLocalLevelActivatedForCoop(self?.curLevel);

                if (outermost &&
                    !callFailed &&
                    guardActiveForCall &&
                    s_subLevelRenderGuardArmed)
                {
                    CompleteRemoteKingSubLevelTransitionGuard(
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"activateSubLevel-native-returned:link={linkId?.ToString() ?? "null"}"));
                }

                if (outermost)
                    MarkPassageStage("native:post-activateSubLevel");
#if TOGETHER_QA
                if(outermost && sideDoorStage is 3 or 5)sideTotalMs=Environment.TickCount64-qaEnter;
#endif
            }
        }

        internal static void CheckRemoteKingRenderSafety(string reason)
        {
            if (s_remoteKingRenderDetachedForTransition)
                return;

            // The per-frame pass used to marshal groupName to a managed string for every sprite of
            // every remote king, every frame, purely to detect a broken anim group. A broken group
            // does not heal by itself, so a ~5Hz sweep detects it just as well; event-driven
            // callers (door preflight, transitions) still get an immediate check.
            if (string.Equals(reason, "frame", StringComparison.Ordinal))
            {
                var now = Stopwatch.GetTimestamp();
                if (now < s_nextFrameGuardTicks)
                    return;
                s_nextFrameGuardTicks = now + (long)(Stopwatch.Frequency * FrameGuardIntervalSeconds);
            }

            GuardRemoteKingSprites(reason, detachForTransition: false);
        }

        private const double FrameGuardIntervalSeconds = 0.2;
        private static long s_nextFrameGuardTicks;

        internal static void PrepareRemoteKingsForLevelTransition(string reason)
        {
            var instance = Instance;
            var retiredCombatRuntimes = 0;
            for (var slot = 0; slot < clients.Length; slot++)
            {
                var client = clients[slot];
                if (client == null)
                    continue;

                try
                {
                    client.PrepareForNetworkTransition();
                    retiredCombatRuntimes++;
                }
                catch
                {
                }
            }

            if (retiredCombatRuntimes > 0)
            {
                instance?.Logger.Information(
                    "[NetMod][RemoteCombatTeardown] retired={Count} reason={Reason}",
                    retiredCombatRuntimes,
                    reason);
            }

            if (s_remoteKingRenderDetachedForTransition)
                return;

            s_remoteKingRenderDetachedForTransition = true;
            s_remoteKingRenderDetachedStartedTicks = Stopwatch.GetTimestamp();
            GuardRemoteKingSprites(reason, detachForTransition: true);
        }

        internal static void FinishRemoteKingLevelTransition()
        {
            s_remoteKingRenderDetachedForTransition = false;
            s_remoteKingRenderDetachedStartedTicks = 0;
        }

        private static void DelayRemoteKingCreationAfterNativeRender()
        {
            s_remoteKingCreationBlockedUntilTicks = Stopwatch.GetTimestamp() +
                (long)(Stopwatch.Frequency * PostNativeRemoteKingCreationDelaySeconds);
        }

        /// <summary>
        /// Fully disposes remote render shells only for an actual boss-cell main-level reload.
        /// Generic level disposal and sublevel/exit paths deliberately do not call this helper,
        /// preserving the v0.8.68i Cavern Key, boss-cell-door and exit-teleporter lifecycle.
        /// </summary>
        internal static void PrepareAndDisposeRemoteKingsForBossCellReload(string reason)
        {
            PrepareRemoteKingsForLevelTransition(reason);

            var instance = Instance;
            if (instance == null)
                return;

            // Detaching an HSprite is not enough for main-level reloads such as boss-cell
            // changes. The old GhostKing process can still be visited by Boot.tryRender while
            // Game.loadMainLevel is replacing the display tree, causing Null access .groupName.
            // Fully dispose the old remote shells before native level disposal/reload begins.
            for (var slot = 0; slot < clients.Length; slot++)
                instance.DisposeClientSlot(slot, clearIdentity: false);

            instance.DrainRemoteCombatQueuesAfterLevelChange();
            instance.Logger.Information(
                "[NetMod][MainLevelRenderGuard] disposed remote shells reason={Reason}",
                reason);
        }

        internal static void PrepareRemoteKingsForSubLevelTransition(string reason)
        {
            var wasAlreadyArmed = s_subLevelRenderGuardArmed;
            s_subLevelRenderGuardArmed = true;

            if (!wasAlreadyArmed)
            {
                s_subLevelRenderGuardStartedTicks = Stopwatch.GetTimestamp();
                s_subLevelRenderGuardReason = string.IsNullOrWhiteSpace(reason)
                    ? "sublevel-resume"
                    : reason;
            }

            var instance = Instance;
            instance?.DrainRemoteCombatQueuesAfterLevelChange();
            instance?.MarkDiveNetGuardAfterSpawnOrRoomChange();
            PrepareRemoteKingsForLevelTransition(s_subLevelRenderGuardReason);

            // Remove each remote process through Process.disposeImmediately rather than
            // destroy()+dispose()+disposeGfx(). The old triple-dispose path could leave a
            // destroyed process in the level tree and later crash Game disposal/restart in
            // Process._dispose with a null controller.manualLock.
            if (instance != null)
            {
                for (var slot = 0; slot < clients.Length; slot++)
                    instance.DisposeClientSlotForSubLevelTransition(slot, clearIdentity: false);
            }

            instance?.Logger.Information(
                "[NetMod][SubLevelGuard] armed transition-window hard-dispose={HardDispose} reason={Reason}",
                instance != null,
                s_subLevelRenderGuardReason);
        }

        internal static void CancelRemoteKingSubLevelTransition(string reason)
        {
            var instance = Instance;
            s_subLevelRenderGuardArmed = false;
            s_subLevelRenderGuardStartedTicks = 0;
            s_subLevelRenderGuardReason = string.Empty;
            FinishRemoteKingLevelTransition();
            instance?.Logger.Warning(
                "[NetMod][SubLevelGuard] cancelled reason={Reason}",
                reason);
        }

        private void Hook_Level_onActivation_SubLevelRenderGuard(
            Hook_Level.orig_onActivation orig,
            Level self)
        {
            var targetLevelId = "<unknown>";
            var activationKind = "unknown";

            try
            {
                targetLevelId = self?.map?.id?.ToString() ?? "<unknown>";
                if (self != null)
                    activationKind = self.isSubLevel ? "sublevel" : "parent-or-main";
            }
            catch
            {
            }

            // The strongly typed Game.activateSubLevel hook owns the complete native
            // transition window. Never auto-arm here; doing so is too late and can leave
            // the remote shell attached during Level.resume/Boot.tryRender.
            if (!s_subLevelRenderGuardArmed)
            {
                orig(self);
                OnLocalLevelActivatedForCoop(self);
                return;
            }

            Logger.Information(
                "[NetMod][SubLevelGuard] activation inside native guard target={Target} kind={Kind} depth={Depth} reason={Reason}",
                targetLevelId,
                activationKind,
                s_activateSubLevelRuntimeHookDepth,
                s_subLevelRenderGuardReason);

            try
            {
                orig(self);
            }
            catch
            {
                CancelRemoteKingSubLevelTransition(
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"level-onActivation-orig-threw:{activationKind}:{targetLevelId}"));
                throw;
            }

            OnLocalLevelActivatedForCoop(self);

            if (s_activateSubLevelRuntimeHookDepth > 0)
                return;

            CompleteRemoteKingSubLevelTransitionGuard(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"level-onActivation-outside-native:{activationKind}:{targetLevelId}"));
        }

        private void OnLocalLevelActivatedForCoop(Level? activatedLevel)
        {
            // Level.resume can call onActivation before Game.activateSubLevel finishes
            // moving the hero. Only the outer successful call owns that notification.
            if (s_activateSubLevelRuntimeHookDepth > 0)
                return;
            try
            {
                if (activatedLevel == null || me == null)
                    return;
                var heroLevel = me._level ?? game?.curLevel;
                if (heroLevel != null && !SameNativeProxy(heroLevel, activatedLevel))
                    return;

                waitingDoor = null;
#if TOGETHER_QA
                if(sideDoorStage is 3 or 5)sideSyncs++;
#endif
                Mobs.MobsSynchronization.MobsSynchronization.OnLevelActivated(activatedLevel);
                FlushBranchWitnessAndLocationImmediate();
                SendCurrentRoomTarget(force: true);
                if (_net is { IsAlive: true, IsHost: false } && LobbySession._inActualRun)
                    saveTravelAt = Environment.TickCount64 + 900;
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[Together] Post-activation level sync notification skipped");
            }
        }

        private void TickRemoteKingSubLevelTransitionGuard()
        {
            // Safety net: if a level transition detached remote GhostKing sprites and aborted
            // without firing FinishRemoteKingLevelTransition (and no LevelTransition cine is active),
            // automatically clear the detached flag so remote players never remain invisible forever.
            if (s_remoteKingRenderDetachedForTransition &&
                !s_subLevelRenderGuardArmed &&
                s_remoteKingRenderDetachedStartedTicks != 0 &&
                Stopwatch.GetElapsedTime(s_remoteKingRenderDetachedStartedTicks).TotalSeconds >= SubLevelRenderGuardTimeoutSeconds)
            {
                var curCine = dc.pr.Game.Class.ME?.curCine;
                if (curCine == null || curCine.destroyed || curCine is not dc.cine.LevelTransition)
                {
                    Logger.Warning("[NetMod][GhostRender] Auto-clearing stuck detached transition state after timeout");
                    FinishRemoteKingLevelTransition();
                    MainThreadPump.EnqueueMainThreadCoalesced("ghost:receive-coords", ReceiveGhostCoords);
                }
            }

            if (!s_subLevelRenderGuardArmed || s_subLevelRenderGuardStartedTicks == 0)
                return;

            if (Stopwatch.GetElapsedTime(s_subLevelRenderGuardStartedTicks).TotalSeconds <
                SubLevelRenderGuardTimeoutSeconds)
            {
                return;
            }

            CompleteRemoteKingSubLevelTransitionGuard("timeout");
        }

        private void CompleteRemoteKingSubLevelTransitionGuard(string completionReason)
        {
            if (!s_subLevelRenderGuardArmed)
                return;

            var armedReason = s_subLevelRenderGuardReason;
            s_subLevelRenderGuardArmed = false;
            s_subLevelRenderGuardStartedTicks = 0;
            s_subLevelRenderGuardReason = string.Empty;

            // The shell was already removed before native activation. Do not dispose a
            // second time here. Clear the transition gate and rebuild from the latest
            // remote snapshot in the now-active level.
            FinishRemoteKingLevelTransition();
            DrainRemoteCombatQueuesAfterLevelChange();
            MarkDiveNetGuardAfterSpawnOrRoomChange();
            SendCurrentRoomTarget(force: true);
            MainThreadPump.EnqueueMainThreadCoalesced("ghost:receive-coords", ReceiveGhostCoords);

            Logger.Information(
                "[NetMod][SubLevelGuard] completed reason={CompletionReason} armedBy={ArmedReason}",
                completionReason,
                armedReason);
        }

        private static bool HasAnyRemoteKingRenderShell()
        {
            for (var slot = 0; slot < clients.Length; slot++)
            {
                if (clients[slot] != null)
                    return true;
            }

            return false;
        }

        internal static bool EnsureGhostKingRenderSafe(GhostKing? king, string reason, bool detachForTransition)
        {
            return GuardSingleKingSprite(king, -1, reason, detachForTransition);
        }

        private static void GuardRemoteKingSprites(string reason, bool detachForTransition)
        {
            for (var slot = 0; slot < clients.Length; slot++)
            {
                var king = clients[slot];
                if (king == null)
                    continue;

                GuardSingleKingSprite(king, slot, reason, detachForTransition);
            }
        }

        private static bool GuardSingleKingSprite(GhostKing? king, int slot, string reason, bool detachForTransition)
        {
            if (king == null)
                return true;

            var bodyOk = EnsureSpriteAnimationGroup(king.spr, "idle", out var bodyBefore, out var bodyAfter);
            var invalidCloneCount = 0;
            var repairedCloneCount = 0;

            var clones = king.spriteClones;
            if (clones != null)
            {
                for (var i = 0; i < clones.length; i++)
                {
                    virtual_e_followHead_notActualClone_offX_offY_scaleBonus_? cloneInfo = null;
                    try { cloneInfo = clones.array[i] as virtual_e_followHead_notActualClone_offX_offY_scaleBonus_; } catch { }
                    var clone = cloneInfo?.e;
                    if (clone == null)
                        continue;

                    if (!HasValidAnimationGroup(clone))
                        invalidCloneCount++;

                    if (EnsureSpriteAnimationGroup(clone, "idle", out _, out _))
                        repairedCloneCount++;
                    else
                        HideAndDetachSprite(clone, detach: true);
                }
            }

            var head = king.head;
            var headFrontOk = EnsureSpriteAnimationGroup(head?.customHeadSpr, "idle", out _, out _);
            var headBackOk = EnsureSpriteAnimationGroup(head?.customBackSpr, "idle", out _, out _);

            if (!bodyOk)
                HideAndDetachSprite(king.spr, detach: true);

            if (detachForTransition)
            {
                try { king.visible = false; } catch { }
                HideAndDetachSprite(king.spr, detach: true);
                HideAndDetachSprite(head?.customHeadSpr, detach: true);
                HideAndDetachSprite(head?.customBackSpr, detach: true);

                if (clones != null)
                {
                    for (var i = 0; i < clones.length; i++)
                    {
                        virtual_e_followHead_notActualClone_offX_offY_scaleBonus_? cloneInfo = null;
                        try { cloneInfo = clones.array[i] as virtual_e_followHead_notActualClone_offX_offY_scaleBonus_; } catch { }
                        HideAndDetachSprite(cloneInfo?.e, detach: true);
                    }
                }
            }

            if (!bodyOk || !headFrontOk || !headBackOk || invalidCloneCount > 0 || detachForTransition)
            {
                LogKingSkinGuard(
                    slot,
                    reason,
                    detachForTransition,
                    bodyOk,
                    bodyBefore,
                    bodyAfter,
                    invalidCloneCount,
                    repairedCloneCount,
                    headFrontOk,
                    headBackOk);
            }

            return bodyOk && headFrontOk && headBackOk && invalidCloneCount == 0;
        }

        private static bool EnsureSpriteAnimationGroup(HSprite? sprite, string fallbackGroup, out string before, out string after)
        {
            // Happy path must not allocate: before/after names are only consumed by the repair
            // log, so read them lazily once we know the group is actually broken.
            before = "<unknown>";
            after = "<unknown>";
            if (sprite == null)
                return true;

            if (HasValidAnimationGroup(sprite))
                return true;

            before = ReadGroupName(sprite);

            try
            {
                var anim = sprite._animManager;
                if (anim != null)
                    anim.play(fallbackGroup.AsHaxeString(), null, null).loop(null);
            }
            catch
            {
            }

            after = ReadGroupName(sprite);
            if (HasValidAnimationGroup(sprite))
                return true;

            try
            {
                var lib = sprite.lib;
                if (lib != null)
                {
                    var startFrame = 0;
                    var stopAllAnimations = true;
                    sprite.set(
                        lib,
                        fallbackGroup.AsHaxeString(),
                        Ref<int>.From(ref startFrame),
                        Ref<bool>.From(ref stopAllAnimations));
                }
            }
            catch
            {
            }

            after = ReadGroupName(sprite);
            return HasValidAnimationGroup(sprite);
        }

        private static bool HasValidAnimationGroup(HSprite? sprite)
        {
            if (sprite == null)
                return true;

            try
            {
                // dc.String.length is a cheap native read; ToString() would marshal + allocate a
                // managed string on every sprite check. A zero-length group is the broken state
                // this guard exists for; whitespace-only groups do not occur in game data.
                var group = sprite.groupName;
                return group != null && group.length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadGroupName(HSprite? sprite)
        {
            if (sprite == null)
                return "<no-sprite>";

            try
            {
                return sprite.groupName?.ToString() ?? "<null>";
            }
            catch
            {
                return "<read-failed>";
            }
        }

        private static void HideAndDetachSprite(HSprite? sprite, bool detach)
        {
            if (sprite == null)
                return;

            try { sprite.set_visible(false); } catch { }
            if (!detach)
                return;

            try
            {
                var parent = sprite.parent;
                if (parent != null)
                    parent.removeChild(sprite);
            }
            catch
            {
            }
        }

        private void Hook_SpriteLib_destroy(dc.libs.heaps.slib.Hook_SpriteLib.orig_destroy orig, dc.libs.heaps.slib.SpriteLib self)
        {
            // Defensive guard: vanilla SpriteLib.destroy() loops `while (children.length > 0) children[0].remove()`.
            // Any child already detached from its scene parent (`parent == null`) or with `lib == null` cannot
            // unlink itself via `remove()`, which would spin forever at 100% CPU (notably when entering
            // RichterCastle flushes the Beheaded SpriteLib). Prune any un-removable children up front.
            try
            {
                var children = self?.children;
                if (children != null && children.length > 0)
                {
                    int pruned = 0;
                    for (int i = children.length - 1; i >= 0; i--)
                    {
                        var entry = children.getDyn(i);
                        bool unremovable = entry == null;
                        if (!unremovable && entry is HSprite hs)
                        {
                            bool detached = false;
                            try { detached = hs.destroyed || hs.lib == null || hs.parent == null || hs.lib != self; }
                            catch { detached = true; }
                            unremovable = detached;
                        }
                        if (unremovable)
                        {
                            children.splice(i, 1);
                            pruned++;
                        }
                    }
                    if (pruned > 0)
                    {
                        Logger.Warning("[NetMod][SpriteLibGuard] Pruned {Count} orphaned SpriteLib child(ren) before destroy", pruned);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[NetMod][SpriteLibGuard] Pre-destroy child audit skipped");
            }

            orig(self);
        }

        private void Hook_Giant_updateSuperCharges(
            dc.en.mob.boss.Hook_Giant.orig_updateSuperCharges orig,
            dc.en.mob.boss.Giant self,
            bool isRight,
            int count,
            Ref<bool> animate)
        {
            // Giant only has shoulder-charge sprite frames 1..3 (leftShoulderCharge1..3 / rightShoulderCharge1..3).
            // In co-op, overlapping local/host hand cycles can push the counter to 4, crashing HashLink with
            // "Unknown frame: leftShoulderCharge4(0)". Clamp strictly to [0, 3].
            var clamped = global::System.Math.Clamp(count, 0, 3);
            if (clamped != count)
            {
                Logger.Warning("[NetMod][GiantGuard] Clamped Giant super-charge count {Raw} -> {Clamped} (isRight={Right})",
                    count, clamped, isRight);
            }
            orig(self, isRight, clamped, animate);
        }

        private void Hook_Giant_updateSlotsGfx(
            dc.en.mob.boss.Hook_Giant.orig_updateSlotsGfx orig,
            dc.en.mob.boss.Giant self,
            bool isRight,
            int count)
        {
            var clamped = global::System.Math.Clamp(count, 0, 3);
            orig(self, isRight, clamped);
        }

        internal static bool ShouldAllowActivateSwitchBossRune(bool hasSwitchBossRuneEntity) => hasSwitchBossRuneEntity;

        private static bool HasSwitchBossRuneEntity(dc.pr.Level? level)
        {
            var entities = level?.entities;
            if (entities == null)
                return false;

            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is dc.en.inter.SwitchBossRune sbr && !sbr.destroyed)
                    return true;
            }
            return false;
        }

        private void Hook_HomunculusAnal_activateSwitchBossRune(
            dc.cine.Hook_HomunculusAnal.orig_activateSwitchBossRune orig,
            dc.cine.HomunculusAnal self)
        {
            try
            {
                var level = dc.pr.Game.Class.ME?.curLevel;
                if (!ShouldAllowActivateSwitchBossRune(HasSwitchBossRuneEntity(level)))
                {
                    Logger.Warning("[NetMod][HomunculusAnalGuard] Skipping activateSwitchBossRune: no SwitchBossRune entity in {Level}",
                        level?.map?.id?.ToString() ?? "<null>");
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[NetMod][HomunculusAnalGuard] Pre-check failed");
            }

            orig(self);
        }

        private static void LogKingSkinGuard(
            int slot,
            string reason,
            bool detached,
            bool bodyOk,
            string bodyBefore,
            string bodyAfter,
            int invalidCloneCount,
            int repairedCloneCount,
            bool headFrontOk,
            bool headBackOk)
        {
            var instance = Instance;
            if (instance == null)
                return;

            var now = Stopwatch.GetTimestamp();
            if (!detached && s_lastKingSkinGuardLogTicks != 0 &&
                Stopwatch.GetElapsedTime(s_lastKingSkinGuardLogTicks, now).TotalSeconds < KingSkinGuardLogIntervalSeconds)
                return;

            s_lastKingSkinGuardLogTicks = now;
            instance.Logger.Warning(
                "[NetMod][KingSkinGuard] reason={Reason} slot={Slot} detached={Detached} bodyOk={BodyOk} bodyGroupBefore={Before} bodyGroupAfter={After} invalidClones={InvalidClones} repairedClones={RepairedClones} headFrontOk={HeadFrontOk} headBackOk={HeadBackOk}",
                reason,
                slot,
                detached,
                bodyOk,
                bodyBefore,
                bodyAfter,
                invalidCloneCount,
                repairedCloneCount,
                headFrontOk,
                headBackOk);
        }
    }
}
