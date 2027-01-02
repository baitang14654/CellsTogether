using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HaxeProxy.Runtime;
using HaxeProxy.Runtime.Internals;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

internal enum HybridMode { Off, Compare, Apply }
internal enum OutsideCone { Miss, CheckSight, Retain }

internal readonly record struct HybridPosition(int Player, long Lease, nint Level, long At,
    int Cx, int Cy, double Xr, double Yr, double Height)
{
    internal bool Matches(int player, long lease, nint level, long now, CombatSeat? arena=null) =>
        (Player is >= 2 and <= PartyLimits.MaxPlayers || Player==1 && arena is {HostedArena:true} && arena.Epoch==lease) &&
        Player == player && Lease != 0 && Lease == lease &&
        Level != 0 && Level == level && now - At is >= 0 and <= 1000 &&
        Cx >= 0 && Cy >= 0 && Xr is >= 0 and <= 1 && Yr is >= 0 and <= 1 &&
        double.IsFinite(Height) && Height > 0;
}

internal static class HybridDetection
{
    internal static OutsideCone AfterConeMiss(double dx, double dy, bool keep)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return OutsideCone.Miss;
        dx = System.Math.Abs(dx);
        dy = System.Math.Abs(dy);
        if (keep)
            return dx <= MobsSynchronization.PlayerTargetRetentionRangeXPx &&
                   dy <= MobsSynchronization.PlayerTargetRetentionRangeYPx ? OutsideCone.Retain : OutsideCone.Miss;
        return dx <= MobsSynchronization.RemotePlayerProximityAggroRangeXPx &&
               dy <= MobsSynchronization.RemotePlayerProximityAggroRangeYPx ? OutsideCone.CheckSight : OutsideCone.Miss;
    }

    internal static HybridMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "apply" => HybridMode.Apply,
        "compare" => HybridMode.Compare,
        _ => HybridMode.Off
    };

    internal static bool Select(HybridMode mode, bool original, bool? experiment) =>
        mode == HybridMode.Apply ? experiment ?? original : original;

    // v35 #1125, #19508, #19601 and #13249 only read spatial fields from the argument.
    // Other overrides may pass it to skills, platform checks or boss scripts.
    internal static bool Supports(System.Type type)
    {
        if (type.Assembly != typeof(Mob).Assembly || !typeof(Mob).IsAssignableFrom(type)) return false;
        var owner = type.GetMethod(nameof(Mob.inDetectArea), [typeof(Entity)])?.DeclaringType;
        return owner == typeof(Mob) || owner == typeof(Archer) || owner == typeof(Bat) || owner == typeof(Fly);
    }
}

public partial class MobsSynchronization
{
    private static readonly HybridMode hybridMode =
        HybridDetection.ParseMode(Environment.GetEnvironmentVariable("CELLS_HYBRID_HERO"));
    private static readonly ConcurrentDictionary<System.Type, bool> hybridSupport = new();
    private static readonly ConditionalWeakTable<GhostKing, SpatialProbe> hybridProbes = new();
    private static readonly HashSet<nint> s_hybridHeroProbePtrs = new();
    private static readonly Dictionary<nint, GhostKing> s_hybridHeroProbeToGhost = new();
    private static bool s_hybridHeroProbeGuardsInstalled;
    private static int heroTypeIndex;
    private static long nextSnapshotWarning;

    private sealed class Comparison
    {
        internal long NextLog;
        internal int Samples, Differences, ConeDifferences;
    }

    private sealed class SpatialProbe
    {
        internal NetNode? Session;
        internal HybridPosition Position;
        internal Hero? Body;
        internal long RetryAt;
        internal readonly Comparison Acquire = new(), Retain = new();
        internal bool Busy;
        internal bool ShapeAligned;
        internal double PriorHeight, PriorRadius;
        internal long NextTargetLog;
    }

    internal static bool IsHybridHeroProbe(Entity? entity)
    {
        if (entity == null) return false;
        nint ptr = TryGetNativeEntityPointer(entity);
        if (ptr == 0) return false;
        lock (s_hybridHeroProbePtrs)
        {
            if (!s_hybridHeroProbePtrs.Contains(ptr)) return false;
            // Native callbacks may outlive a retired proxy. Keep guarding the
            // unconstructed Hero, but never mask a live character allocated
            // later at the same native address.
            if (s_hybridHeroProbeToGhost.ContainsKey(ptr)) return true;
            if (entity.GetType()==typeof(Hero) && !IsSameNativeEntity(entity,ModEntry.me)) return true;
            s_hybridHeroProbePtrs.Remove(ptr);
            return false;
        }
    }

    internal static bool TryGetHybridHeroProbeGhost(Entity? entity, out GhostKing ghost)
    {
        ghost = null!;
        if (entity == null) return false;
        nint ptr = TryGetNativeEntityPointer(entity);
        if (ptr == 0) return false;
        lock (s_hybridHeroProbePtrs)
        {
            if (s_hybridHeroProbeToGhost.TryGetValue(ptr, out var found) && found != null)
            {
                ghost = found;
                return true;
            }
        }
        return false;
    }

    private static void InstallHybridHeroProbeSafetyGuards()
    {
        if (s_hybridHeroProbeGuardsInstalled)
            return;
        s_hybridHeroProbeGuardsInstalled = true;

        // Mutating Hero/Entity hooks are no-ops when invoked on our unconstructed spatial
        // Hero probe during scoped host AI/reveal calls. Actual effects run on the guest's
        // own native Hero; host's real Hero is never touched.
        // AttackUtils.hitInit dereferences inventory before Hero.onDamage.
        // A spatial probe must never enter this pipeline (Death #30208).
        dc.tool.atk.Hook__AttackUtils.hit += (orig, attack, victim) =>
        {
            if (!IsHybridHeroProbe(victim)) orig(attack,victim);
        };
        // #29309 calls Hero.setDepth on a temporary remote victim. Its
        // separate head is not constructed. The real guest owns its depth.
        Hook_Hero.setDepth += (orig, self, z) => { if (!IsHybridHeroProbe(self)) orig(self,z); };
        Hook_Hero.lockControlsS += (orig, self, t) => { if (IsHybridHeroProbe(self)) return; orig(self, t); };
        Hook_Hero.unlockControls += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.bump += (orig, self, x, y, ignoreResist) => { if (IsHybridHeroProbe(self)) return; orig(self, x, y, ignoreResist); };
        Hook_Hero.stopClimbing += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.cancelMainSkills += (orig, self, type) => { if (IsHybridHeroProbe(self)) return; orig(self, type); };
        Hook_Hero.isChargingSkill += (orig, self) => IsHybridHeroProbe(self) ? false : orig(self);
        Hook_Hero.interruptHeroSkills += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.cancelSkillControlLock += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.pickItem += (orig, self, source, item, cb) => { if (IsHybridHeroProbe(self)) return; orig(self, source, item, cb); };
        Hook_Hero.startCooldownForItem += (orig, self, item, overrideTime) => { if (IsHybridHeroProbe(self)) return; orig(self, item, overrideTime); };
        Hook_Hero.setAffectS += (orig, self, x, sec, val, ignoreResist) => { if (IsHybridHeroProbe(self)) return; orig(self, x, sec, val, ignoreResist); };
        Hook_Hero.setPosPixel += (orig, self, x, y) => { if (IsHybridHeroProbe(self)) return; orig(self, x, y); };
        Hook_Hero.setPosCase += (orig, self, x, y, xr, yr) => { if (IsHybridHeroProbe(self)) return; orig(self, x, y, xr, yr); };
        Hook_Hero.setLifeAndRally += (orig, self, life, rally) => { if (IsHybridHeroProbe(self)) return; orig(self, life, rally); };
        Hook_Hero.setHeadMode += (orig, self, m, durationS, id) => { if (IsHybridHeroProbe(self)) return; orig(self, m, durationS, id); };
        Hook_Hero.resetHeadMode += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.resetTpItems += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.onFatalFallStart += (orig, self, delay) => { if (IsHybridHeroProbe(self)) return; orig(self, delay); };
        Hook_Hero.onDamage += (orig, self, atk) => { if (IsHybridHeroProbe(self)) return; orig(self, atk); };
        Hook_Hero.onDie += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.kill += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        Hook_Hero.curse += (orig, self, nb, reason, bypass, isFromMalaise) =>
        {
            if (IsHybridHeroProbe(self) || IsReplayingRemotePlayerHit || IsOtherPlayersKill())
                return;
            orig(self, nb, reason, bypass, isFromMalaise);
        };
        Hook_Entity.setPosPixel += (orig, self, x, y) => { if (IsHybridHeroProbe(self)) return; orig(self, x, y); };
        Hook_Entity.setPosCase += (orig, self, x, y, xr, yr) => { if (IsHybridHeroProbe(self)) return; orig(self, x, y, xr, yr); };
        Hook_Entity.setAffectS += (orig, self, a, duration, value, bypass) => { if (IsHybridHeroProbe(self)) return; orig(self, a, duration, value, bypass); };
        Hook_Entity.addTimeToAffect += (orig, self, a, duration) => { if (IsHybridHeroProbe(self)) return; orig(self, a, duration); };
        Hook_Entity.removeAllAffects += (orig, self, x) => { if (IsHybridHeroProbe(self)) return; orig(self, x); };
        Hook_Entity.set_sprAlpha += (orig, self, v) => IsHybridHeroProbe(self) ? v : orig(self, v);
        Hook_Entity.cancelVelocities += (orig, self) => { if (IsHybridHeroProbe(self)) return; orig(self); };
        // Never allow an unconstructed spatial probe to persist in Mob.threatList or nemesisTarget;
        // remap back to its backing GhostKing network actor.
        Hook_Mob.addThreat += (orig, self, source, v, max) =>
        {
            if (TryGetHybridHeroProbeGhost(source, out var backing))
                source = backing;
            orig(self, source, v, max);
        };
        Hook_Mob.setNemesisTarget += (orig, self, e) =>
        {
            if (TryGetHybridHeroProbeGhost(e, out var backing))
                e = backing;
            orig(self, e);
        };
        dc.Hook_Viewport.track += (orig, self, e, immediate) =>
        {
            if (IsHybridHeroProbe(e)) return;
            orig(self, e, immediate);
        };
    }

    // Snapshot the cell and its fraction immediately after setPosPixel, before physics can drift.
    // A downed body has a rendering offset and must never be used as a standing player.
    internal static void CaptureHybridPosition(NetNode net, GhostKing ghost, int player, bool downed)
    {
        if (hybridMode == HybridMode.Off || !net.LeadsEnemyActions) return;
        try
        {
            if (downed || ghost.destroyed || ghost._level == null || net.MobLease(player)==0)
            {
                ReleaseHybridPosition(ghost);
                return;
            }
            var probe = hybridProbes.GetOrCreateValue(ghost);
            probe.Session = net;

            // Globally normalize grounded feet out of solid floor tiles: #860 setPosPixel maps
            // exact tile boundaries (cy*24) into (cy, yr=0), which sits inside the solid ground cell
            // and breaks Entity.get_pf(), map.getRoomAt(), and inDetectArea for 47+ hostile mob classes.
            // (cy-1, yr=1) is mathematically identical in pixel space while keeping GhostKing in the
            // walkable air cell matching a native grounded Hero.
            if (ghost.yr == 0 && ghost.cy > 0 && ReplicaFloor(ghost._level, ghost.cx, ghost.cy, ghost.cy * PixelsPerCase))
            {
                ghost.cy--;
                ghost.yr = 1;
            }

            if (hybridMode == HybridMode.Apply &&
                ModEntry.me is { bodyHei: > 0 } local && ghost.affects != null)
            {
                var body = GetSpatialBody(probe, ghost);
                SyncSpatialBodyFromGhost(body, ghost, local);
                if (!probe.ShapeAligned)
                {
                    probe.PriorHeight = ghost.hei;
                    probe.PriorRadius = ghost.radius;
                    probe.ShapeAligned = true;
                    Log.Information("[HybridHero] Global shape aligned player={Player} height={H} radius={R} old={OldH}/{OldR}",
                        player, body.hei, body.radius, ghost.hei, ghost.radius);
                }
                ghost.hei = body.hei;
                ghost.radius = body.radius;
            }
            else RestoreGhostShape(ghost, probe);

            probe.Position = new(player, net.MobLease(player), ghost._level.HashlinkPointer,
                Environment.TickCount64, ghost.cx, ghost.cy, ghost.xr, ghost.yr, ghost.hei);
        }
        catch (Exception ex)
        {
            ReleaseHybridPosition(ghost);
            if (Environment.TickCount64 < nextSnapshotWarning) return;
            nextSnapshotWarning = Environment.TickCount64 + 5000;
            Log.Warning("[HybridHero] snapshot unavailable for {Player}: {Reason}", player, ex.Message);
        }
    }

    private static void SyncSpatialBodyFromGhost(Hero body, GhostKing ghost, Hero? local)
    {
        body._level = ghost._level;
        body._team = ghost._team;
        body.affects = ghost.affects;
        body._targetable = ghost._targetable;
        body.__uid = ghost.__uid;
        body.initDone = true;
        body.life = System.Math.Max(1, ghost.life);
        body.maxLife = System.Math.Max(body.life, ghost.maxLife);
        body.dir = ghost.dir == 0 ? 1 : ghost.dir;
        body.cx = ghost.cx; body.cy = ghost.cy;
        body.xr = ghost.xr; body.yr = ghost.yr;
        body.dx = ghost.dx; body.dy = ghost.dy;
        body.bdx = ghost.bdx; body.bdy = ghost.bdy;
        body.destroyed = false;
        body.visible = true;
        body.isOutOfGame = false;
        body.isOnScreen = true;
        body.hasGravity = true;
        if (ghost.spr != null) body.spr = ghost.spr;
        if (ghost.animationTracks != null) body.animationTracks = ghost.animationTracks;
        if (local != null)
        {
            if (local.bodyHei > 0)
            {
                body.bodyHei = local.bodyHei;
                // Hero.hx:3593-94. Only the owning client simulates duck/roll and damage.
                body.hei = local.bodyHei * PixelsPerCase;
            }
            if (local.collisionMode is { } cm) body.collisionMode = cm;
            if (local._infos != null) body._infos = local._infos;
            if (local.type != null) body.type = local.type;
            if (local.heroHead != null) body.heroHead = local.heroHead;
            if (local.blueprints != null) body.blueprints = local.blueprints;
            body.brutalityTier = local.brutalityTier;
            body.tacticTier = local.tacticTier;
            body.survivalTier = local.survivalTier;
        }
        body.radius = 16.8;
    }

    private static Hero GetSpatialBody(SpatialProbe probe, GhostKing? ghost = null)
    {
        if (probe.Body != null)
        {
            if (ghost != null)
            {
                nint existingPtr = TryGetNativeEntityPointer(probe.Body);
                if (existingPtr != 0)
                {
                    lock (s_hybridHeroProbePtrs)
                        s_hybridHeroProbeToGhost[existingPtr] = ghost;
                }
            }
            return probe.Body;
        }
        var created = HaxeProxyHelper.CreateInstance(
            HaxeProxyHelper.GetTypeIndexFromType<Hero>(ref heroTypeIndex)).AsHaxe<Hero>();
        try { created.cd = new dc.tool.Cooldown(60, null); } catch { }
        // Entity.fixedUpdate unconditionally inspects game.hero.inventory (P_ColdDmg,
        // ASP_Superconductor); Queen inspects game.hero.weaponsManager.mainWeapons;
        // GardenerBoss/DookuBeast inspect game.hero.activeSkillsManager. Give the probe empty,
        // self-contained containers so vanilla reads never Null-access and never touch Host state.
        try { created.inventory = new dc.tool.Inventory(); } catch { }
        try
        {
            var wm = new dc.tool.hero.HeroWeaponsManager(created);
            if (wm.mainWeapons == null) wm.mainWeapons = (dc.hl.types.ArrayObj)ModCore.Utilities.ArrayUtils.CreateDyn().array;
            created.weaponsManager = wm;
        }
        catch { }
        try { created.activeSkillsManager = new dc.tool.hero.HeroActiveSkillsManager(created); } catch { }
        nint ptr = TryGetNativeEntityPointer(created);
        if (ptr != 0)
        {
            lock (s_hybridHeroProbePtrs)
            {
                s_hybridHeroProbePtrs.Add(ptr);
                if (ghost != null)
                    s_hybridHeroProbeToGhost[ptr] = ghost;
            }
        }
        probe.Body = created;
        return created;
    }

    internal static void ReleaseHybridPosition(GhostKing ghost)
    {
        if (!hybridProbes.TryGetValue(ghost,out var probe)) return;
        hybridProbes.Remove(ghost);
        RestoreGhostShape(ghost,probe);
    }

    private static void RestoreGhostShape(GhostKing ghost, SpatialProbe probe)
    {
        if (probe.Body != null)
        {
            nint ptr = TryGetNativeEntityPointer(probe.Body);
            if (ptr != 0)
            {
                lock (s_hybridHeroProbePtrs)
                    s_hybridHeroProbeToGhost.Remove(ptr);
            }
        }
        probe.Body = null;
        if (!probe.ShapeAligned) return;
        probe.ShapeAligned = false;
        if (ghost.destroyed) return;
        ghost.hei = probe.PriorHeight;
        ghost.radius = probe.PriorRadius;
    }

    internal static bool TryGetSafeSpatialHeroProbe(GhostKing? ghost, dc.pr.Level? level, out Hero body)
    {
        body = null!;
        if (ghost == null || ghost.destroyed || level == null ||
            hybridMode != HybridMode.Apply || !hybridProbes.TryGetValue(ghost, out var probe) ||
            !probe.ShapeAligned || probe.Body is not {} h || probe.Session is not { LeadsEnemyActions: true, IsAlive: true } n ||
            n != LobbySession.NetRef || !SameNativeMobLevel(h._level, level) ||
            ModEntry.IsEntityDownedForCombat(ghost) || ghost.life <= 0 || !ghost._targetable ||
            !probe.Position.Matches(ResolveHostTargetUserId(ghost, n.id), n.MobLease(probe.Position.Player),
                level.HashlinkPointer, Environment.TickCount64,n.LocalSeat))
            return false;
        // Keep probe spatial coordinates & read-only fields synchronized to the latest frame.
        SyncSpatialBodyFromGhost(h, ghost, ModEntry.me);
        body = h;
        return true;
    }

    private static bool TryBridgeBody(Behemoth b, GhostKing ghost, out Hero body) =>
        TryGetSafeSpatialHeroProbe(ghost, b._level, out body);

    internal static bool TryFindClosestLivingRemoteGhost(Entity origin, double maxRangeXPx, double maxRangeYPx, out GhostKing ghost)
    {
        ghost = null!;
        if (origin == null || origin.destroyed || origin._level is not { destroyed: false } level ||
            LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true})
            return false;
        var clients = ModEntry.clients;
        var clientIds = ModEntry.clientIds;
        if (clients == null || clientIds == null)
            return false;
        double ox = GetWorldX(origin), oy = GetWorldY(origin);
        double bestDistSq = double.MaxValue;
        int count = System.Math.Min(clients.Length, clientIds.Length);
        for (int i = 0; i < count; i++)
        {
            if (clientIds[i] <= 0 || clients[i] is not GhostKing candidate) continue;
            try
            {
                if (candidate.destroyed || candidate.life <= 0 || !candidate._targetable ||
                    ModEntry.IsEntityDownedForCombat(candidate) || !SameNativeMobLevel(candidate._level, level))
                    continue;
                double dx = System.Math.Abs(GetWorldX(candidate) - ox);
                double dy = System.Math.Abs(GetWorldY(candidate) - oy);
                if (dx > maxRangeXPx || dy > maxRangeYPx) continue;
                double dsq = dx * dx + dy * dy;
                if (dsq < bestDistSq)
                {
                    bestDistSq = dsq;
                    ghost = candidate;
                }
            }
            catch { }
        }
        return ghost != null;
    }

    internal static void WithScopedHeroClassProbe(dc.pr.Level? level, GhostKing? ghost, Action action)
    {
        if (level == null || ghost == null || !TryGetSafeSpatialHeroProbe(ghost, level, out var probe))
        {
            action();
            return;
        }
        dc.hl.types.ArrayObj? heroList = null;
        bool pushed = false;
        try
        {
            heroList = level.entitiesByClass?.get(Hero.Class.__eclids.getDyn(0)) as dc.hl.types.ArrayObj;
            if (heroList != null)
            {
                heroList.push(probe);
                pushed = true;
            }
            action();
        }
        finally
        {
            if (pushed && heroList != null)
            {
                try { heroList.remove(probe); } catch { }
            }
        }
    }

    [ThreadStatic] private static int s_scopedGameHeroDepth;
    internal static void WithScopedGameHeroProbe(dc.pr.Level? level, GhostKing? ghost, Action action)
    {
        if (level?.game is not {} game || ghost == null || s_scopedGameHeroDepth > 0 ||
            !TryGetSafeSpatialHeroProbe(ghost, level, out var probe))
        {
            action();
            return;
        }
        var realHero = game.hero;
        if (realHero == null || IsHybridHeroProbe(realHero))
        {
            action();
            return;
        }
        s_scopedGameHeroDepth++;
        game.hero = probe;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[HybridHero] Scoped game.hero probe exception in level={Map}",
                level.map?.id?.ToString() ?? string.Empty);
            throw;
        }
        finally
        {
            game.hero = realHero;
            s_scopedGameHeroDepth--;
        }
    }

    // Choose the living remote GhostKing that should be used for a mob's hardcoded Hero/60929
    // check on Host: prefer the mob's active GhostKing target, otherwise if host hero is downed
    // or farther than the remote ghost, pick the closest living remote ghost.
    internal static bool TryPickHostRemoteGhostForEntity(Entity entity, double maxRangeXPx, double maxRangeYPx, out GhostKing ghost)
    {
        ghost = null!;
        if (entity == null || entity.destroyed || LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true})
            return false;
        if (entity is Mob m)
        {
            if (m.aTarget is GhostKing at && !at.destroyed && at.life > 0 && !ModEntry.IsEntityDownedForCombat(at) &&
                SameNativeMobLevel(at._level, m._level))
            {
                ghost = at;
                return true;
            }
            if (m.nemesisTarget is GhostKing nt && !nt.destroyed && nt.life > 0 && !ModEntry.IsEntityDownedForCombat(nt) &&
                SameNativeMobLevel(nt._level, m._level))
            {
                ghost = nt;
                return true;
            }
        }
        if (!TryFindClosestLivingRemoteGhost(entity, maxRangeXPx, maxRangeYPx, out var nearest))
            return false;
        var host = ModEntry.me;
        bool hostDown = host == null || host.destroyed || host.life <= 0 || ModEntry.IsEntityDownedForCombat(host) ||
            !SameNativeMobLevel(host._level, entity._level);
        if (hostDown)
        {
            ghost = nearest;
            return true;
        }
        double ex = GetWorldX(entity), ey = GetWorldY(entity);
        double hostDistSq = (GetWorldX(host!) - ex) * (GetWorldX(host!) - ex) + (GetWorldY(host!) - ey) * (GetWorldY(host!) - ey);
        double guestDistSq = (GetWorldX(nearest) - ex) * (GetWorldX(nearest) - ex) + (GetWorldY(nearest) - ey) * (GetWorldY(nearest) - ey);
        if (guestDistSq < hostDistSq)
        {
            ghost = nearest;
            return true;
        }
        return false;
    }

    // #11641 reads the nemesis position, assigns aTarget and asks #11640 canWalkTo.
    // Limit native Hero identity to this synchronous decision. Long-lived leases,
    // threat entries and queued attacks continue to point to the network actor.
    private static void RunBridgeAi(Hook_Behemoth.orig_behaviourAi original, Behemoth b)
    {
        if (b.nemesisTarget is not GhostKing ghost || !IsSameNativeEntity(b.aTarget,ghost) ||
            !TryBridgeBody(b,ghost,out var h) || !CanHostMobChooseRemotePlayer(ghost,b))
        { original(b); return; }
        try
        {
            b.nemesisTarget = h;
            b.aTarget = h;
            original(b);
            if (hybridProbes.TryGetValue(ghost,out var probe) && Environment.TickCount64 >= probe.NextTargetLog)
            {
                probe.NextTargetLog = Environment.TickCount64 + 5000;
                Log.Information("[HybridHero] Bridge AI player={Id} target={Target} canHit={Hit} cell={X},{Y}",
                    probe.Position.Player,b.aTarget?.GetType().Name,h.canBeHitBy(b),h.cx,h.cy);
            }
        }
        finally
        {
            if (IsSameNativeEntity(b.aTarget,h)) b.aTarget=ghost;
            if (IsSameNativeEntity(b.nemesisTarget,h)) b.nemesisTarget=ghost;
        }
    }

    // Keep the original acquisition and retention fallbacks identical in both arms.
    private static bool DetectAt(Mob mob, Entity location, bool keep, out bool cone)
    {
        cone = false;
        try { cone = mob.inDetectArea(location); }
        catch when (location is not Hero)
        {
            if (keep) return true;
        }
        if (cone) return true;
        try
        {
            var step = HybridDetection.AfterConeMiss(GetWorldX(location) - GetWorldX(mob),
                GetWorldY(location) - GetWorldY(mob), keep);
            // A close player behind the mob still needs line of sight to the body cell.
            return step == OutsideCone.Retain || step == OutsideCone.CheckSight && HasNativeLineToPlayer(mob, location);
        }
        catch when (location is not Hero) { return false; }
    }

    private static bool DetectRemote(Mob mob, Entity target, bool keep)
    {
        bool original = DetectAt(mob, target, keep, out bool originalCone);
        if (hybridMode == HybridMode.Off || target is not GhostKing ghost ||
            !hybridProbes.TryGetValue(ghost, out var probe) || probe.Busy ||
            LobbySession.NetRef is not { LeadsEnemyActions: true, IsAlive: true } net || probe.Session != net)
            return original;

        long now = Environment.TickCount64;
        if (now < probe.RetryAt) return original;
        probe.Busy = true;
        try
        {
            var pos = probe.Position;
            if (!pos.Matches(ResolveHostTargetUserId(ghost, net.id), net.MobLease(pos.Player),
                    mob._level.HashlinkPointer, now,net.LocalSeat) || !CanHostMobChooseRemotePlayer(ghost, mob) ||
                !SameThreatRoom(mob, ghost) || BossSyncHelpers.IsBossEncounterCombatant(mob) ||
                IsBossOwnedTransientPart(mob) ||
                !hybridSupport.GetOrAdd(mob.GetType(), HybridDetection.Supports))
                return original;

            // Allocate the native en.Hero type without running #4901, init, wakeup or set_level.
            // Never register it, change Game.hero, or return it to a caller as an actual target.
            var body = GetSpatialBody(probe, ghost);
            body.cx = pos.Cx;
            body.cy = pos.Cy;
            body.xr = pos.Xr;
            body.yr = pos.Yr;
            body.hei = pos.Height;
            bool experiment = DetectAt(mob, body, keep, out bool heroCone);
            var stats = keep ? probe.Retain : probe.Acquire;
            stats.Samples++;
            if (originalCone != heroCone) stats.ConeDifferences++;
            if (original != experiment) stats.Differences++;
            if (now >= stats.NextLog)
            {
                Log.Information("[HybridHero] mode={Mode} player={Player} mob={Mob} keep={Keep} ageMs={Age} " +
                    "cell=({Cx},{Cy}) ghost={Ghost} hero={Hero} samples={Samples} coneDiff={ConeDiff} decisionDiff={Diff}",
                    hybridMode, pos.Player, mob.GetType().Name, keep, now-pos.At, pos.Cx, pos.Cy, original,
                    experiment, stats.Samples, stats.ConeDifferences, stats.Differences);
                stats.NextLog = now + 5000;
            }
            return HybridDetection.Select(hybridMode, original, experiment);
        }
        catch (Exception ex)
        {
            probe.Body = null;
            probe.RetryAt = now + 5000;
            Log.Warning("[HybridHero] using GhostKing for {Player}: {Reason}", probe.Position.Player, ex.Message);
            return original;
        }
        finally { probe.Busy = false; }
    }
}
