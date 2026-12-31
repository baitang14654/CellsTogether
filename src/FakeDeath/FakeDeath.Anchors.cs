using System;
using System.Diagnostics;
using dc.en;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using ModCore.Modules;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        // Keep enough grounded history to recover a corpse even after a long pit fall or a
        // several-second trap sequence. The old 18-sample buffer only covered about two seconds,
        // which was too short for many off-map deaths.
        private const int SafeReviveAnchorHistorySize = 96;
        private const double SafeReviveAnchorSampleSeconds = 0.12;
        private const double EnvironmentalDamageContextSeconds = 2.5;
        // A sample recorded immediately before or during contact with spikes/lava is not safe.
        // Quarantine new samples briefly after environmental damage and remove the recent tail.
        private const double SafeAnchorEnvironmentalQuarantineSeconds = 2.5;
        private const double SafeAnchorEnvironmentalPurgeSeconds = 2.25;
        // Keep no native Level alive. The same pointer can be recycled and a
        // second level can deliberately have the same map, seed and layout.
        private ReviveAnchorScope _safeReviveScope;
        private WeakReference<NetNode>? _safeReviveNet;

        private bool BindReviveAnchorScope(Hero hero)
        {
            try
            {
                if (_net is {IsAlive:true} net &&
                    hero._level is {destroyed:false,map:{} map} level &&
                    SameNativeProxy(level.game?.curLevel,level))
                {
                    var current = new ReviveAnchorScope(((HaxeProxy.Runtime.HaxeProxyBase)level).HashlinkPointer,
                        level.__uid,CurrentNativeWorld(level),map.wid,map.hei);
                    if (current.Valid)
                    {
                        if (_safeReviveNet==null || !_safeReviveNet.TryGetTarget(out var old) ||
                            !ReferenceEquals(old,net) || !_safeReviveScope.Matches(current))
                        {
                            ResetSafeReviveAnchorHistory(current.World.Map);
                            _safeReviveScope=current;
                            _safeReviveNet=new(net);
                        }
                        return true;
                    }
                }
            }
            catch { } // A native proxy can expire between a load and its final hero callback.
            if (_safeReviveNet!=null)ResetSafeReviveAnchorHistory(string.Empty);
            return false;
        }

        private readonly SafeReviveAnchorSample[] _safeReviveAnchors = new SafeReviveAnchorSample[SafeReviveAnchorHistorySize];
        private int _safeReviveAnchorCount;
        private int _safeReviveAnchorWriteIndex;
        private long _nextSafeReviveAnchorSampleTicks;
        private bool _hasSafeAnchorMotionProbe;
        private double _lastSafeAnchorMotionProbeY;
        private string _safeAnchorMotionProbeLevelId = string.Empty;
        private bool _localDownedUsesRecoveryAnchor;
        private bool _lastLocalDamageWasEnvironmental;
        private long _lastLocalDamageContextTicks;


        private void RecordLocalDamageContext(AttackData? attack)
        {
            var now = Stopwatch.GetTimestamp();
            _lastLocalDamageContextTicks = now;
            _lastLocalDamageWasEnvironmental = IsEnvironmentalDamageSource(attack);
            if (_lastLocalDamageWasEnvironmental)
                InvalidateRecentSafeReviveAnchors(now, SafeAnchorEnvironmentalPurgeSeconds);
        }

        private void InvalidateRecentSafeReviveAnchors(long now, double seconds)
        {
            if (_safeReviveAnchorCount <= 0 || seconds <= 0.0)
                return;

            var cutoffTicks = now - (long)(Stopwatch.Frequency * seconds);
            for (var i = 0; i < _safeReviveAnchors.Length; i++)
            {
                var sample = _safeReviveAnchors[i];
                if (sample.Ticks > 0 && sample.Ticks >= cutoffTicks)
                    _safeReviveAnchors[i] = default;
            }
        }

        private static bool IsEnvironmentalDamageSource(AttackData? attack)
        {
            if (attack == null)
                return true;

            dc.Entity? source = null;
            try { source = attack.source; } catch { }
            if (source == null)
                return true;
            if (source is Mob || source is Hero || source is GhostKing)
                return false;

            try
            {
                var name = source.GetType().Name ?? string.Empty;
                if (name.IndexOf("Bullet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Projectile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Arrow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Shot", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }
            catch
            {
            }

            return true;
        }

        private void UpdateLocalSafeReviveAnchor(Hero? hero)
        {
            if (hero == null || _localFakeDead || _localDeathConversionInProgress)
                return;

            try
            {
                if (hero.destroyed || hero.life <= 0 || hero._level == null || hero.spr == null)
                    return;
                if (hero.isOutOfGame)
                    return;
            }
            catch
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (_nextSafeReviveAnchorSampleTicks != 0 && now < _nextSafeReviveAnchorSampleTicks)
                return;
            bool bound=BindReviveAnchorScope(hero);
            _nextSafeReviveAnchorSampleTicks = now +
                (long)(Stopwatch.Frequency * SafeReviveAnchorSampleSeconds);
            if (!bound || _net is not {} net || !LobbySession._inActualRun || !MayMergeNativeWorld(net) ||
                IsRecoveryBarrierBlocking(net) || IsJoinPlacementPending(net) || ResumingLevel || passageFrames>0 ||
                following!=0 || !net.IsHost && net.LocalSeat is {} seat && !seat.World.SameGrid(_safeReviveScope.World))
                return;
            var level = _safeReviveScope.World.Map;
            if (_lastLocalDamageWasEnvironmental && _lastLocalDamageContextTicks > 0 &&
                now - _lastLocalDamageContextTicks <
                (long)(Stopwatch.Frequency * SafeAnchorEnvironmentalQuarantineSeconds))
            {
                return;
            }

            try
            {
                var verticalMotion = Math.Abs(hero.dy) + Math.Abs(hero.bdy);
                if (!double.IsFinite(verticalMotion) || verticalMotion > 0.45)
                    return;
            }
            catch
            {
            }

            // A sprite can still be at its initialization pivot. Only logical
            // feet within this native map can become a historical anchor.
            if (!TryGetHeroLogicalPixelPosition(hero, out var x, out var y) ||
                !TryProjectHeroPositionToSafeGround(hero, x, y, out var safeX, out var safeY))
            {
                _hasSafeAnchorMotionProbe=false;
                return;
            }

            // Do not certify positions while a platform/elevator is carrying the hero vertically.
            // Hero.dy can remain near zero on moving platforms, so compare logical floor Y across
            // samples as a second independent stability check. The first stable probe after any
            // vertical movement is only observed; the following stable probe becomes an anchor.
            if (!_hasSafeAnchorMotionProbe ||
                !string.Equals(_safeAnchorMotionProbeLevelId, level, StringComparison.Ordinal))
            {
                _hasSafeAnchorMotionProbe = true;
                _lastSafeAnchorMotionProbeY = safeY;
                _safeAnchorMotionProbeLevelId = level;
                return;
            }

            var floorDeltaY = Math.Abs(safeY - _lastSafeAnchorMotionProbeY);
            _lastSafeAnchorMotionProbeY = safeY;
            if (!double.IsFinite(floorDeltaY) || floorDeltaY > 2.0)
                return;

            _safeReviveAnchors[_safeReviveAnchorWriteIndex] =
                new SafeReviveAnchorSample(safeX, safeY, now, _safeReviveScope);
            _safeReviveAnchorWriteIndex = (_safeReviveAnchorWriteIndex + 1) % SafeReviveAnchorHistorySize;
            if (_safeReviveAnchorCount < SafeReviveAnchorHistorySize)
                _safeReviveAnchorCount++;
        }

        private void ResetSafeReviveAnchorHistory(string levelId)
        {
            Array.Clear(_safeReviveAnchors, 0, _safeReviveAnchors.Length);
            _safeReviveAnchorCount = 0;
            _safeReviveAnchorWriteIndex = 0;
            _nextSafeReviveAnchorSampleTicks = 0;
            _safeReviveScope = default;
            _safeReviveNet = null;
            _hasSafeAnchorMotionProbe = false;
            _lastSafeAnchorMotionProbeY = 0.0;
            _safeAnchorMotionProbeLevelId = levelId ?? string.Empty;
        }

        private bool TryGetLivingTeammateSafeAnchor(Hero hero, Func<double,double,bool> canStand, out double x, out double y)
        {
            x = 0.0;
            y = 0.0;
            if (hero == null)
                return false;

            var net = _net;
            var localId = net?.id ?? 0;
            for (var i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client == null)
                    continue;

                int width,height;
                try
                {
                    if (client.destroyed || client._level == null || client.spr == null ||
                        hero._level is not {destroyed:false,map:{} map} active ||
                        !SameNativeProxy(active,client._level))
                        continue;
                    width=map.wid;
                    height=map.hei;
                    if (!TeammateTravelPolicy.InInterior(client.cx,client.cy,width,height))continue;
                }
                catch
                {
                    continue;
                }

                var remoteId = clientIds[i];
                if (remoteId <= 0 || (localId > 0 && remoteId == localId) || IsRemotePlayerDowned(remoteId))
                    continue;

                if (FreeRoutes && arenaView is {Done:false} arena &&
                    (localArenaGate!=null ? !arena.Fighting(remoteId) : arena.Includes(remoteId)))
                    continue;

                double remoteX;
                double remoteY;
                if (!TryGetGhostLogicalPixelPosition(client, out remoteX, out remoteY))
                {
                    try
                    {
                        remoteX = client.get_targetSprPosX();
                        remoteY = client.get_targetSprPosY();
                    }
                    catch
                    {
                        try
                        {
                            remoteX = client.spr?.x ?? 0.0;
                            remoteY = client.spr?.y ?? 0.0;
                        }
                        catch
                        {
                            continue;
                        }
                    }
                }

                if (ReviveAnchorScope.Inside(remoteX,remoteY,width,height) && canStand(remoteX,remoteY))
                {
                    x = remoteX;
                    y = Math.Round(remoteY/24.0)*24.0;
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetHeroLogicalPixelPosition(Hero hero, out double x, out double y)
        {
            x = 0.0;
            y = 0.0;
            if (hero == null)
                return false;

            try
            {
                x = (hero.cx + hero.xr) * 24.0;
                y = (hero.cy + hero.yr) * 24.0;
                return double.IsFinite(x) && double.IsFinite(y);
            }
            catch
            {
                x = 0.0;
                y = 0.0;
                return false;
            }
        }

        private static bool TryGetGhostLogicalPixelPosition(GhostKing king, out double x, out double y)
        {
            x = 0.0;
            y = 0.0;
            if (king == null)
                return false;

            try
            {
                x = (king.cx + king.xr) * 24.0;
                y = (king.cy + king.yr) * 24.0;
                return double.IsFinite(x) && double.IsFinite(y);
            }
            catch
            {
                x = 0.0;
                y = 0.0;
                return false;
            }
        }

        // Never call getGroundYr via DCCM. #3183 uses integer foot cells.
        private static bool HasStableReviveFloor(dc.level.LevelMap map,int x,int y)
        {
            int index=x+(y+1)*map.wid;
            var collisions=map.collisions;
            if(collisions==null || (uint)index>=(uint)collisions.length)return false;
            if(collisions.getDyn(index) is int flags)return ReviveAnchorScope.PermanentGround(flags);
            // Bindings with a non-int boxed value still have the integer ground
            // query. The entity snapshot also excludes lifts on final selection.
            return map.getGroundY(x,y)==y;
        }

        private static bool TryProjectHeroPositionToSafeGround(Hero hero, double x, double y, out double safeX, out double safeY)
        {
            safeX = x;
            safeY = y;
            if (hero == null || !double.IsFinite(x) || !double.IsFinite(y))
                return false;

            try
            {
                if (hero.destroyed || hero._level is not {destroyed:false,map:{} map} || hero.spr == null ||
                    hero.isOutOfGame || !TeammateTravelPolicy.InInterior(hero.cx,hero.cy,map.wid,map.hei) ||
                    !ReviveAnchorScope.TryFloorCell(x,y,map.wid,map.hei,out int cx,out int cy) ||
                    !HasStableReviveFloor(map,cx,cy))return false;
                safeY=(cy+1)*24.0;

                var verticalMotion = Math.Abs(hero.dy) + Math.Abs(hero.bdy);
                if (!double.IsFinite(verticalMotion) || verticalMotion > 0.45)
                    return false;
            }
            catch
            {
                return false;
            }

            return true;
        }

        private bool IsUnsafeLocalDeathPosition(Hero hero, double x, double y)
        {
            if (hero == null || !double.IsFinite(x) || !double.IsFinite(y))
                return true;

            try
            {
                if (hero.isOutOfGame)
                    return true;
            }
            catch
            {
            }

            try
            {
                var verticalMotion = Math.Abs(hero.dy) + Math.Abs(hero.bdy);
                if (double.IsFinite(verticalMotion) && verticalMotion > 0.65)
                    return true;
            }
            catch
            {
            }

            // Finite, in-game positions with low vertical motion are usable. Environmental
            // damage still selects an older history sample in ResolveLocalDownedAnchor.
            return false;
        }

        private void ResolveLocalDownedAnchor(Hero hero, double deathX, double deathY, out double downedX, out double downedY)
        {
            downedX = deathX;
            downedY = deathY;
            _localDownedUsesRecoveryAnchor = false;

            var now = Stopwatch.GetTimestamp();
            // A death can arrive before the first regular sample after a reload.
            BindReviveAnchorScope(hero);
            StandBlock[]? blocks=null;
            bool CanStand(double x,double y)
            {
                try
                {
                    if(hero._level is not {destroyed:false,map:{} map} level ||
                       !ReviveAnchorScope.TryFloorCell(x,y,map.wid,map.hei,out int cx,out int cy) ||
                       !HasStableReviveFloor(map,cx,cy))return false;
                    blocks??=StandBlocks(level).ToArray();
                    return IsNativeTeammateStand(level,cx,cy,null,blocks) && ArenaReviveFloor(level,cx,cy);
                }
                catch { return false; }
            }
            var recentEnvironmentalDamage = _lastLocalDamageWasEnvironmental &&
                _lastLocalDamageContextTicks > 0 &&
                now - _lastLocalDamageContextTicks <=
                (long)(Stopwatch.Frequency * EnvironmentalDamageContextSeconds);
            var unsafePosition = IsUnsafeLocalDeathPosition(hero, deathX, deathY);

            // A stationary ordinary fall has a confirmed local floor. A distant
            // sample can be from the far side of the most recent teleport.
            // Keep the older separated fallback for hazards, gaps, and kill
            // callbacks that bypassed onDamage without a stable landing.
            if (!recentEnvironmentalDamage && !unsafePosition &&
                (FreeRoutes && localArenaGate!=null && arenaView is {Done:false,Health:not null} ||
                 SafeReviveAnchorSample.HeldFloor(_safeReviveAnchors, _safeReviveAnchorWriteIndex,
                    _safeReviveAnchorCount, _safeReviveScope, now, deathX, deathY)) &&
                TryProjectHeroPositionToSafeGround(hero, deathX, deathY, out var hereX, out var hereY) &&
                CanStand(hereX, hereY))
            {
                downedX = hereX;
                downedY = hereY;
                _localDownedUsesRecoveryAnchor = true;
#if TOGETHER_QA
                Logger.Information(
                    "[NetMod][ReviveAnchor] selected local safe downed anchor environmental={Environmental} unsafe={Unsafe} deathX={DeathX:0.0} deathY={DeathY:0.0} safeX={SafeX:0.0} safeY={SafeY:0.0}",
                    recentEnvironmentalDamage, unsafePosition, deathX, deathY, downedX, downedY);
#endif
            }
            else if (SafeReviveAnchorSample.TryRecover(_safeReviveAnchors,_safeReviveAnchorWriteIndex,
                _safeReviveAnchorCount,_safeReviveScope,now,deathX,deathY,out var safeX,out var safeY,CanStand))
            {
                downedX = safeX;
                downedY = safeY;
                _localDownedUsesRecoveryAnchor = true;
                Logger.Information(
                    "[NetMod][ReviveAnchor] selected prior safe downed anchor environmental={Environmental} unsafe={Unsafe} deathX={DeathX:0.0} deathY={DeathY:0.0} safeX={SafeX:0.0} safeY={SafeY:0.0}",
                    recentEnvironmentalDamage,
                    unsafePosition,
                    deathX,
                    deathY,
                    downedX,
                    downedY);
            }
            else if (TryGetLivingTeammateSafeAnchor(hero, CanStand, out safeX, out safeY))
            {
                // Very early room deaths can occur before the local history contains a sample.
                // A living teammate is then the only known reachable in-room location.
                downedX = safeX;
                downedY = safeY;
                _localDownedUsesRecoveryAnchor = true;
                Logger.Information(
                    "[NetMod][ReviveAnchor] used living teammate fallback safeX={SafeX:0.0} safeY={SafeY:0.0}",
                    downedX,
                    downedY);
            }
            else if (!recentEnvironmentalDamage &&
                     !unsafePosition &&
                     TryProjectHeroPositionToSafeGround(hero, deathX, deathY, out var groundX, out var groundY) &&
                     CanStand(groundX,groundY))
            {
                // Last-resort only: no history and no living teammate. Keep a normal non-hazard
                // death where it occurred rather than manufacturing an unverified coordinate.
                downedX = groundX;
                downedY = groundY;
            }
            else if (hero.lastStablePt is {} pt && Math.Abs((pt.cx+0.5)*24-deathX)<=240 &&
                     Math.Abs((pt.cy+1.0)*24-deathY)<=240 && CanStand((pt.cx+0.5)*24,(pt.cy+1.0)*24))
            {
                downedX = (pt.cx+0.5)*24;
                downedY = (pt.cy+1.0)*24;
                _localDownedUsesRecoveryAnchor = true;
            }

            _lastLocalDamageWasEnvironmental = false;
            _lastLocalDamageContextTicks = 0;
        }
    }
}
