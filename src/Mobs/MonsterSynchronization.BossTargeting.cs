using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.en.mob.boss.dooku;
using dc.en.mob.boss.gardener;
using dc.en.mob.boss.giant;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static bool s_bossTargetingHooksInstalled;
    private const double HostBossRemoteProbeRangeXPx = 24.0 * 120.0;
    private const double HostBossRemoteProbeRangeYPx = 24.0 * 180.0;

    internal static bool TryResolveHostBossRemoteGhost(Entity? bossOrHelper, out GhostKing ghost)
    {
        ghost = null!;
        if (bossOrHelper == null || bossOrHelper.destroyed || !IsHost(LobbySession.NetRef))
            return false;

        var level = bossOrHelper._level;
        if (level == null || level.destroyed)
            return false;

        if (bossOrHelper is Mob mob)
        {
            if (mob.aTarget is GhostKing at && !at.destroyed && at.life > 0 && at._targetable &&
                !ModEntry.IsEntityDownedForCombat(at) && SameNativeMobLevel(at._level, level))
            {
                ghost = at;
                return true;
            }
            if (mob.nemesisTarget is GhostKing nt && !nt.destroyed && nt.life > 0 && nt._targetable &&
                !ModEntry.IsEntityDownedForCombat(nt) && SameNativeMobLevel(nt._level, level))
            {
                ghost = nt;
                return true;
            }
        }

        if (!TryFindClosestLivingRemoteGhost(bossOrHelper, HostBossRemoteProbeRangeXPx, HostBossRemoteProbeRangeYPx, out var nearest))
            return false;

        var host = ModEntry.me;
        bool hostInvalid = host == null || host.destroyed || host.life <= 0 || !host._targetable ||
            ModEntry.IsEntityDownedForCombat(host) || !SameNativeMobLevel(host._level, level);
        if (hostInvalid)
        {
            ghost = nearest;
            return true;
        }

        return false;
    }

    internal static void WithScopedBossHeroProbe(Mob? boss, Action action, bool includeHeroClassList = false)
    {
        if (boss == null || boss.destroyed || !IsHost(LobbySession.NetRef) ||
            !BossSyncHelpers.IsBossEncounterCombatant(boss) ||
            !TryResolveHostBossRemoteGhost(boss, out var ghost))
        {
            action();
            return;
        }

        var level = boss._level;
        try
        {
            if (includeHeroClassList)
            {
                WithScopedHeroClassProbe(level, ghost, () =>
                    WithScopedGameHeroProbe(level, ghost, action));
            }
            else
            {
                WithScopedGameHeroProbe(level, ghost, action);
            }
        }
        finally
        {
            ScrubBossHeroProbeCaptures(boss, ghost);
        }
    }

    private static void ScrubBossHeroProbeCaptures(Mob boss, GhostKing ghost)
    {
        try
        {
            if (boss.destroyed)
                return;
            if (IsHybridHeroProbe(boss.aTarget))
                boss.aTarget = ghost;
            if (IsHybridHeroProbe(boss.nemesisTarget))
                boss.nemesisTarget = ghost;
            if (boss is Queen queen && IsHybridHeroProbe(queen.grabbedHero))
                queen.grabbedHero = null;
            if (boss is Dooku dooku && IsHybridHeroProbe(dooku.grabbedHero))
                dooku.grabbedHero = null;
            var threats = boss.threatList;
            if (threats != null)
            {
                for (int i = 0; i < threats.length; i++)
                {
                    if (threats.getDyn(i) is MobThreat t && IsHybridHeroProbe(t.e))
                        t.e = ghost;
                }
            }
        }
        catch
        {
        }
    }

    private static void InstallBossTargetingHooks()
    {
        if (s_bossTargetingHooksInstalled)
            return;
        s_bossTargetingHooksInstalled = true;

        // Boss.checkForLevelUp (u4438:381) gates ALL boss phase-ups on
        // `nemesisTarget != null && nemesisTarget.life > 0`. When Host is downed,
        // substitute the living remote player's spatial Hero probe so phase-ups execute.
        Hook_Boss.checkForLevelUp += (orig, self) =>
        {
            if (!IsHost(LobbySession.NetRef) || self == null || self.destroyed)
            {
                orig(self);
                return;
            }

            Entity? priorNemesis = null;
            bool swappedNemesis = false;
            GhostKing? ghost = null;
            try
            {
                priorNemesis = self.nemesisTarget;
                bool nemesisDeadOrMissing = priorNemesis == null || priorNemesis.destroyed || priorNemesis.life <= 0 ||
                    ModEntry.IsEntityDownedForCombat(priorNemesis);
                if (nemesisDeadOrMissing && TryResolveHostBossRemoteGhost(self, out ghost))
                {
                    self.nemesisTarget = ghost;
                    swappedNemesis = true;
                }
            }
            catch { }

            try
            {
                if (ghost != null)
                    WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                else
                    orig(self);
            }
            finally
            {
                if (swappedNemesis && !self.destroyed)
                {
                    try
                    {
                        if (IsSameNativeEntity(self.nemesisTarget, ghost) || IsHybridHeroProbe(self.nemesisTarget))
                            self.nemesisTarget = priorNemesis;
                    }
                    catch { }
                }
            }
        };

        // Death + helpers (DeathChain, DeathSickle, SoulOrb): all hardcode game.hero.
        Hook_Death.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out _))
            {
                WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
            }
            else
            {
                orig(self);
            }
            // Prevent Death from stalling against the solid floor if a remote hero's snapshot
            // briefly dipped below groundY when chooseNextAction computed moveDest.y.
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                self.moveDest is { } dst && self.groundY > 0 && self.hei > 0)
            {
                double maxCenterY = self.groundY - self.hei * 0.5 - 5.0;
                if (dst.y > maxCenterY)
                    dst.y = maxCenterY;
            }
        };
        Hook_DeathChain.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                try
                {
                    if (self.target == null || self.target.destroyed || self.target.life <= 0 ||
                        ModEntry.IsEntityDownedForCombat(self.target))
                        self.target = probe;
                }
                catch { }
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };
        Hook_DeathSickle.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                try
                {
                    if (self.target == null || self.target.destroyed || self.target.life <= 0 ||
                        ModEntry.IsEntityDownedForCombat(self.target))
                        self.target = probe;
                }
                catch { }
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };
        Hook_SoulOrb.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };

        // Queen: behaviourAi, fixedUpdate, splitScreenTest cut aiming, and combo target checks.
        Hook_Queen.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
        Hook_Queen.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // Lighthouse Servants (AmazonManager caches this.hero; AmazonSurvival queries 60929 for chain).
        Hook_AmazonManager.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var priorHero = self.hero;
                self.hero = probe;
                try
                {
                    WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                }
                finally
                {
                    if (!self.destroyed)
                        self.hero = priorHero;
                }
                return;
            }
            orig(self);
        };
        Hook_AmazonBase.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_AmazonSurvival.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
        Hook_AmazonBrutal.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_AmazonTactic.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // MamaTick: fixedUpdate, postUpdate, behaviourAi read game.hero for claw/impale aiming.
        Hook_MamaTick.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_MamaTick.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_MamaTick.postUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // Beholder: behaviourAi + onScream (60929 shock/knockback scan).
        Hook_Beholder.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
        Hook_Beholder.onScream += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);

        // Giant + HandBase: laser, stomp, preUpdate/postUpdate, and onCooldownEnd (60929).
        Hook_Giant.preUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Giant.onCooldownEnd += (orig, self, k, idx) =>
            WithScopedBossHeroProbe(self, () => orig(self, k, idx), includeHeroClassList: true);
        Hook_Giant.applyLaser += (orig, self, fromX, fromY, toX, dir) =>
            WithScopedBossHeroProbe(self, () => orig(self, fromX, fromY, toX, dir), includeHeroClassList: true);
        Hook_HandBase.preUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_HandBase.postUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_HandBase.updateStomp += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // TimeKeeper + HookChainTimeKeeper (60929 hook target scan).
        Hook_TimeKeeper.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
        Hook_TimeKeeper.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
        dc.tool.Hook_HookChainTimeKeeper.update += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null &&
                ModEntry.me?._level is { destroyed: false, boss: TimeKeeper tk } &&
                TryResolveHostBossRemoteGhost(tk, out var ghost))
            {
                WithScopedHeroClassProbe(tk._level, ghost, () =>
                    WithScopedGameHeroProbe(tk._level, ghost, () => orig(self)));
                return;
            }
            orig(self);
        };

        // Scarecrow (GardenerBoss) + Mushroom: behaviourAi checks hero.life <= 0 directly!
        Hook_GardenerBoss.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_GardenerBoss.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Mushroom.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };

        // Hand of the King (KingsHand): preUpdate + behaviourAi + closed-barrier safety backstop.
        Hook_KingsHand.preUpdate += (orig, self) =>
        {
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed && self.life > 0 &&
                self._level is { destroyed: false } lvl &&
                string.Equals(lvl.map?.id?.ToString(), "Throne", StringComparison.Ordinal) &&
                lvl.game?.hasCinematic() != true)
            {
                ModEntry.EnsureKingsHandInsideClosedBarriers(lvl);
            }
        };
        Hook_KingsHand.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // Dracula (Dooku), DookuBeast, DookuHead, DookuManager.
        Hook_Dooku.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Dooku.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_DookuBeast.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_DookuBeast.createFirePillar += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_DookuHead.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var prior = self.hero;
                self.hero = probe;
                try { WithScopedGameHeroProbe(self._level, ghost, () => orig(self)); }
                finally { if (!self.destroyed) self.hero = prior; }
                return;
            }
            orig(self);
        };
        Hook_DookuManager.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var prior = self.hero;
                self.hero = probe;
                try { WithScopedGameHeroProbe(self._level, ghost, () => orig(self)); }
                finally { if (!self.destroyed) self.hero = prior; }
                return;
            }
            orig(self);
        };

        // Collector: behaviourAi, fixedUpdate, prepareDrink.
        Hook_Collector.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Collector.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Collector.prepareDrink += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // Behemoth: onCooldownEnd (60929 roar/knockback scan).
        Hook_Behemoth.onCooldownEnd += (orig, self, k, idx) =>
            WithScopedBossHeroProbe(self, () => orig(self, k, idx), includeHeroClassList: true);
    }
}
