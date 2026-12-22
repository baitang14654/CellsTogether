using dc;
using dc.en;
using dc.en.inter;
using dc.en.mob;
using DeadCellsMultiplayerMod.Ghost.GhostBase;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static bool s_nonBossRemoteMobHooksInstalled;

    private static void InstallNonBossRemoteMobHooks()
    {
        if (s_nonBossRemoteMobHooksInstalled)
            return;
        s_nonBossRemoteMobHooksInstalled = true;

        dc.en.inter.zdoor.Hook_TumulusAntichamberZDoor.fixedUpdate+=(orig,door)=>
        {
            if(IsHost(LobbySession.NetRef) && TryPickHostRemoteGhostForEntity(door,24*14,24*9,out var ghost))
                WithScopedGameHeroProbe(door._level,ghost,()=>orig(door));
            else orig(door);
        };

        // Bull.onTouch (u19918:171) performs an unguarded SafeCast<Hero>(e_r1), which
        // throws a fatal HashLink cast crash if a charging Bull touches a GhostKing on Host.
        Hook_Bull.onTouch += (orig, self, e) =>
        {
            if (IsHost(LobbySession.NetRef) && e is GhostKing ghost)
            {
                if (TryGetSafeSpatialHeroProbe(ghost, self?._level, out var probe))
                    orig(self!, probe);
                return;
            }
            orig(self, e);
        };

        // Golem.setAttackTarget (u20221:464) unconditionally sets nemesisTarget = game.hero,
        // causing Golem to teleport the motionless Host across the entire map when fighting Guest.
        Hook_Golem.setAttackTarget += (orig, self, target) =>
        {
            if (IsHost(LobbySession.NetRef) && target is GhostKing ghost)
            {
                WithScopedGameHeroProbe(self?._level, ghost, () => orig(self!, target));
                try
                {
                    if (self != null && !self.destroyed && IsHybridHeroProbe(self.nemesisTarget))
                        self.nemesisTarget = ghost;
                }
                catch { }
                return;
            }
            orig(self, target);
        };

        // Screamer.onDamage (u13189:1317) forces nemesisTarget = game.hero on hit.
        Hook_Screamer.onDamage += (orig, self, ad) =>
        {
            orig(self, ad);
            if (!IsHost(LobbySession.NetRef) || self == null || self.destroyed)
                return;
            if (TryGetMobSyncId(self, out int id) && id > 0 &&
                remoteHitter.TryGetValue(id, out int hitter) && hitter >= 2 &&
                TryResolveHostRemoteGhostById(hitter, self._level, out var ghost))
            {
                try
                {
                    self.nemesisTarget = ghost;
                    self.aTarget = ghost;
                }
                catch { }
            }
        };

        // ShopMimic.preUpdate forces nemesisTarget = game.hero; fixedUpdate queries 60929 for hook.
        Hook_ShopMimic.preUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 32.0, 24.0 * 18.0, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                try
                {
                    if (!self.destroyed && IsHybridHeroProbe(self.nemesisTarget))
                        self.nemesisTarget = ghost;
                }
                catch { }
                return;
            }
            orig(self);
        };
        Hook_ShopMimic.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 32.0, 24.0 * 18.0, out var ghost))
            {
                WithScopedHeroClassProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };

        // Spawner.fixedUpdate (u21032:1031) queries entitiesByClass[60929] to spawn Spawnlings.
        Hook_Spawner.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryFindClosestLivingRemoteGhost(self, 24.0 * 26.0, 24.0 * 18.0, out var ghost))
            {
                WithScopedHeroClassProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };

        // WallEgg.fixedUpdate & hatch (u25072:5728, 5221) query 60929 and set worm nemesisTarget = game.hero.
        Hook_WallEgg.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryFindClosestLivingRemoteGhost(self, 24.0 * 18.0, 24.0 * 14.0, out var ghost))
            {
                WithScopedHeroClassProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };
        Hook_WallEgg.hatch += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 18.0, 24.0 * 14.0, out var ghost))
            {
                WithScopedHeroClassProbe(self._level, ghost, () =>
                    WithScopedGameHeroProbe(self._level, ghost, () => orig(self)));
                return;
            }
            orig(self);
        };

        // Hooker.fixedUpdate (u20314:365) queries 60929 for hook chain targets.
        Hook_Hooker.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 24.0, 24.0 * 14.0, out var ghost))
            {
                WithScopedHeroClassProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };

        // CrowManager & FlyingCrow cache this.hero and destroy crows > 30 tiles from this.hero.
        Hook_CrowManager.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 32.0, 24.0 * 20.0, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var prior = self.hero;
                self.hero = probe;
                try { orig(self); }
                finally { self.hero = prior; }
                return;
            }
            orig(self);
        };
        Hook_FlyingCrow.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 32.0, 24.0 * 20.0, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var prior = self.hero;
                self.hero = probe;
                try { orig(self); }
                finally { self.hero = prior; }
                return;
            }
            orig(self);
        };

        // Medusa, Morpher, and Imp inspect game.hero directly during sight-cone/AI updates.
        Hook_Medusa.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 28.0, 24.0 * 16.0, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };
        Hook_Morpher.behaviourAi += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 28.0, 24.0 * 16.0, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };
        Hook_Imp.behaviourAi += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryPickHostRemoteGhostForEntity(self, 24.0 * 28.0, 24.0 * 16.0, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };
    }

    private static bool TryResolveHostRemoteGhostById(int peerId, dc.pr.Level? level, out GhostKing ghost)
    {
        ghost = null!;
        if (peerId < 2 || level == null)
            return false;
        var clients = ModEntry.clients;
        var clientIds = ModEntry.clientIds;
        if (clients == null || clientIds == null)
            return false;
        int count = System.Math.Min(clients.Length, clientIds.Length);
        for (int i = 0; i < count; i++)
        {
            if (clientIds[i] != peerId || clients[i] is not GhostKing candidate)
                continue;
            try
            {
                if (!candidate.destroyed && candidate.life > 0 && !ModEntry.IsEntityDownedForCombat(candidate) &&
                    SameNativeMobLevel(candidate._level, level))
                {
                    ghost = candidate;
                    return true;
                }
            }
            catch { }
        }
        return false;
    }
}
