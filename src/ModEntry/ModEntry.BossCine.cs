using System.Diagnostics;
using dc.en;
using dc.en.inter;
using dc.pr;
using ModCore.Utilities;
using dc;
using HaxeProxy.Runtime;
using Math=System.Math;
using dc.cine;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.cine.kf;
using dc.cine.queen;
using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private string introMap="",introReplay="",authorizedOutroMap="",runningBossScene="",runningBossArea="";
        private long introDeadline,nextIntroRetry,outroUntil;
        private readonly HashSet<int> introSeen=new();
        private string _hostActiveBossArenaMap = "";
        private string _hostActiveBossArenaEventId = "";
        private double _hostActiveBossEntryX;
        private double _hostActiveBossEntryY;
        private int _hostActiveBossEntryDir = 1;
        private long _nextBossPullBroadcastMs;
        private readonly HashSet<string> _guestEnteredBossArenaLevels = new(StringComparer.OrdinalIgnoreCase);
        private (string LevelId, double X, double Y, int Dir, string EventId, int Generation,long UntilMs)? _pendingBossPull;
        private sealed record QueenLandingAttempt(NetNode Session,Level Arena,int Generation,int Attempts,long CheckAt,bool Complete);
        private QueenLandingAttempt? queenLandingAttempt;
        private dc.GameCinematic? _watchedAnonymousBossCine;
        private long _watchedAnonymousBossCineStartTick;
        private const double AnonymousPostBossCineCapSeconds = 0.75;

        internal void AuthorizeBossOutro()
        {
            authorizedOutroMap=Area;
            outroUntil=Environment.TickCount64+90000;
        }

        internal static bool IsBossOutroAuthorizedForArea(string? authorizedMap, string? currentArea)
        {
            return !string.IsNullOrEmpty(authorizedMap) &&
                   string.Equals(authorizedMap, currentArea, StringComparison.Ordinal);
        }

        internal bool IsBossOutroAuthorizedForCurrentArea()
        {
            return IsBossOutroAuthorizedForArea(authorizedOutroMap, Area);
        }

        private void ClearBossRelay()
        {
            introReplay=authorizedOutroMap=runningBossScene=runningBossArea="";
            introSeen.Clear();
            introDeadline=outroUntil=0;
            _hostActiveBossArenaMap = "";
            _hostActiveBossArenaEventId = "";
            _hostActiveBossEntryX = 0;
            _hostActiveBossEntryY = 0;
            _hostActiveBossEntryDir = 1;
            _nextBossPullBroadcastMs = 0;
            _guestEnteredBossArenaLevels.Clear();
            _pendingBossPull = null;
            queenLandingAttempt=null;
            _watchedAnonymousBossCine = null;
            _watchedAnonymousBossCineStartTick = 0;
        }

        private void RecordAndBroadcastHostBossArenaEntry(
            NetNode net,
            string targetLevelId,
            string? genericEventId,
            double x,
            double y,
            int dir)
        {
            if (net == null || !net.IsAlive || !net.IsHost || string.IsNullOrWhiteSpace(targetLevelId))
                return;
            if (!double.IsFinite(x) || !double.IsFinite(y) || x <= 0 || y <= 0)
                return;

            _hostActiveBossArenaMap = targetLevelId.Trim();
            _hostActiveBossArenaEventId = genericEventId?.Trim() ?? string.Empty;
            _hostActiveBossEntryX = x;
            _hostActiveBossEntryY = y;
            _hostActiveBossEntryDir = dir == 0 ? 1 : dir;
            _nextBossPullBroadcastMs = Environment.TickCount64 + 1200;
            BroadcastHostBossPull(net);
            Logger.Information(
                "[Together] Host recorded boss arena entry map={Map} event={EventId} pos=({X:F1},{Y:F1})",
                _hostActiveBossArenaMap,
                _hostActiveBossArenaEventId,
                _hostActiveBossEntryX,
                _hostActiveBossEntryY);
        }

        private void BroadcastHostBossPull(NetNode net)
        {
            if (string.IsNullOrEmpty(_hostActiveBossArenaMap) || !string.Equals(_hostActiveBossArenaMap, Area, StringComparison.OrdinalIgnoreCase))
                return;

            var x = _hostActiveBossEntryX;
            var y = _hostActiveBossEntryY;
            var dir = _hostActiveBossEntryDir;
            // Prefer host's live in-arena coordinates once the intro has moved host past the boss gate.
            if (me != null && !me.destroyed && !_localFakeDead)
            {
                TryCaptureBossCineHeroPosition(me, out var liveX, out var liveY, out var liveDir);
                if (liveX.HasValue && liveY.HasValue && liveX.Value > 0 && liveY.Value > 0)
                {
                    x = liveX.Value;
                    y = liveY.Value;
                    dir = liveDir ?? dir;
                }
            }

            var world=CurrentNativeWorld(me?._level);
            if(!world.IsValid || world.Branch!=0)return;
            var payload = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"bossPull|{_hostActiveBossArenaMap}|{x:F1}|{y:F1}|{dir}|{_hostActiveBossArenaEventId}|{world.Generation}");
            net.SendTogether(payload);
        }

        private bool ReceiveBossPull(NetNode n, int sender, string[] p)
        {
            if (p[0] != "bossPull")return false;
            if (n.IsHost || sender != 1 || p.Length!=7 ||
                !int.TryParse(p[6],out int generation) || generation<=0)
                return true;

            var targetMap = p[1].Trim();
            if (string.IsNullOrEmpty(targetMap))
                return true;
            if (!double.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) ||
                !double.TryParse(p[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y) ||
                !int.TryParse(p[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var dir))
                return true;

            var evId = p.Length >= 6 ? p[5].Trim() : string.Empty;
            if (!double.IsFinite(x) || !double.IsFinite(y) || x <= 0 || y <= 0 ||
                !IsBossLevel(targetMap) || targetMap!="QueenArena" && _guestEnteredBossArenaLevels.Contains(targetMap))
                return true;

            _pendingBossPull = (targetMap, x, y, dir<0?-1:1, evId,generation,Environment.TickCount64 + 30000);
            return true;
        }

        private void TickPendingBossPull(NetNode n)
        {
            if (n.IsHost || _pendingBossPull is not { } pull)
                return;

            var now = Environment.TickCount64;
            if (now > pull.UntilMs)
            {
                _pendingBossPull = null;
                return;
            }

            if (IsRemoteKingTransitionActive || _localFakeDead || me == null || me.destroyed || me._level == null)
                return;

            var currentArea = Area;
            if (string.IsNullOrEmpty(currentArea) || !string.Equals(currentArea, pull.LevelId, StringComparison.OrdinalIgnoreCase))
                return;
            var world=CurrentNativeWorld(me._level);
            if(!world.IsValid || world.Branch!=0 || world.Generation!=pull.Generation ||
               !MayMergeNativeWorld(n) || !IsHostConfirmedInSameLevelAndBranch())return;
            if(currentArea=="QueenArena")
            {
                TickQueenArenaLanding(n,me,me._level,pull.X,pull.Y,pull.Dir,world.Generation,now);
                return;
            }

            if (_guestEnteredBossArenaLevels.Contains(currentArea))
            {
                _pendingBossPull = null;
                return;
            }

            var game = me._level.game;
            if (game == null || game.paused)
                return;

            if (game.curCine != null && !game.curCine.destroyed)
            {
                if (IsBossIntroCinematic(game.curCine))
                {
                    _guestEnteredBossArenaLevels.Add(currentArea);
                    _pendingBossPull = null;
                }
                return;
            }

            TryCaptureBossCineHeroPosition(me, out var guestX, out var guestY, out _);
            var gx = guestX ?? 0;
            var gy = guestY ?? 0;

            if (!TogetherRules.ShouldPullGuestIntoBossArena(
                    pull.LevelId,
                    currentArea,
                    IsBossLevel(currentArea),
                    _guestEnteredBossArenaLevels.Contains(currentArea),
                    gx,
                    gy,
                    pull.X,
                    pull.Y))
            {
                _guestEnteredBossArenaLevels.Add(currentArea);
                _pendingBossPull = null;
                return;
            }

            _guestEnteredBossArenaLevels.Add(currentArea);
            _pendingBossPull = null;
            MarkBossHeroTeleportApplied(currentArea);
            SuppressBossCineSend(currentArea);
            _suppressBossTriggerNetSendUntilTick =
                Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossHeroTeleportEchoSuppressSeconds);

            var map = me._level.map;
            var targetX = pull.X;
            var targetY = pull.Y;
            if (map != null)
            {
                targetX = System.Math.Clamp(targetX, 48.0, System.Math.Max(48.0, (map.wid - 2) * 24.0));
                targetY = System.Math.Clamp(targetY, 48.0, System.Math.Max(48.0, (map.hei - 2) * 24.0));
            }

            try { me.cancelMainSkills(null); } catch { }
            try { me.cancelVelocities(); } catch { }
            if(pendingJoinLanding is {} pending)ClearJoinLanding(pending); // Native boss entry already placed the guest.
            SnapHeroToDownedPosition(me, targetX, TogetherRules.BossLandingY(targetY), clampToGround: false);
            try { me.dir = pull.Dir; } catch { }
            MarkDiveNetGuardAfterSpawnOrRoomChange();
            SendCurrentRoomTarget(force: true);

            // Also mark local boss room trigger as used if the intro already started, or trigger intro if fresh.
            if (!IsBossCineCompleted(currentArea) && !string.IsNullOrWhiteSpace(pull.EventId))
            {
                if (TryTriggerBossCinematic(currentArea, pull.EventId, targetX, targetY, pull.Dir, targetX, targetY, pull.Dir))
                {
                    MarkBossCineCompleted(currentArea);
                    n.SendTogether($"introAck|{currentArea}|1");
                }
                else
                {
                    MarkBossRoomHiddenTriggersUsed(me._level, pull.EventId);
                    MarkBossCineCompleted(currentArea);
                }
            }

            Logger.Information(
                "[Together] Auto-teleported guest into host boss arena map={Map} pos=({X:F1},{Y:F1})",
                currentArea,
                targetX,
                targetY);
            MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage("房主已进入Boss房，已自动传送至战场", 4.0, 1.0);
        }

        private void TickQueenArenaLanding(NetNode n,Hero hero,Level l,double hostX,double hostY,int direction,int generation,long now)
        {
            if(l.boss is not Queen {destroyed:false,life:>0} queen || l.map is not {} map ||
               l.game is not {} g || g.paused || g.curCine is {destroyed:false} ||
               Math.Abs(hostX)>map.wid*24.0 || Math.Abs(hostY)>map.hei*24.0)return;
            var a=queenLandingAttempt;
            if(a==null || a.Session!=n || a.Arena!=l || a.Generation!=generation)
                queenLandingAttempt=a=new(n,l,generation,0,0,false);
            if(a.Complete || now<a.CheckAt)return;

            var room=map.getRoomAt(queen.cx,queen.cy)??map.getRoomAt(queen.cx,queen.cy-1);
            if(room==null)return;
            int anchorY=(int)Math.Floor(TogetherRules.BossLandingY(hostY)/24.0);
            // Only rescue an entrance failure. A player who reached the arena
            // naturally can fight on either side, jump, and choose their own position.
            if(Math.Abs(hero.cy-anchorY)<=4 && map.getRoomAt(hero.cx,hero.cy)?.id==room.id)
            {
                if(hero.distToGroundCase()<=1 && Math.Abs(hero.dy)<0.32 &&
                   IsNativeTeammateStand(l,hero.cx,hero.cy,room.id))
                {
                    queenLandingAttempt=a with {Complete=true};
                    _pendingBossPull=null;
                    if(a.Attempts>0)Logger.Information("[BossArrival] Queen native floor confirmed after landing attempts={Attempts} tile={X},{Y}",a.Attempts,hero.cx,hero.cy);
                }
                return;
            }
            if(a.Attempts>=2)return;
            // Preserve the real scene if the host is airborne, the terrain is
            // unsafe or authoritative worlds do not agree. The next normal cue
            // may have a valid player location; do not make a forced fallback.
            int anchorX=(int)Math.Floor(hostX/24.0);
            if(!IsNativeTeammateStand(l,anchorX,anchorY,room.id) ||
               !TryChooseNativeTeammateArrival(l,new Location("QueenArena",0,anchorX,anchorY,true,now,Standing:true),out int x,out int y))return;
            if(pendingJoinLanding is {} pending)ClearJoinLanding(pending);
            hero.cancelVelocities();
            hero.setPosCase(x,y,null,null);
            hero.dir=direction;
            MarkDiveNetGuardAfterSpawnOrRoomChange();
            SendCurrentRoomTarget(force:true);
            queenLandingAttempt=a with {Attempts=a.Attempts+1,CheckAt=now+550};
            Logger.Information("[BossArrival] Queen entrance recovery attempt={Attempt}/2, tile={X},{Y}, generation={Generation}",a.Attempts+1,x,y,generation);
        }

        private static bool BossScene(GameCinematic cine)=>IsBossOwnedCinematic(cine) ||
            BossDeathCineTypeNames.Contains(cine.GetType().Name);

        private void TickBossRelay(NetNode n,GameCinematic? cine,long now)
        {
            if(!n.IsHost) return;
            if (!string.IsNullOrEmpty(_hostActiveBossArenaMap) &&
                !string.Equals(_hostActiveBossArenaMap, Area, StringComparison.OrdinalIgnoreCase))
            {
                _hostActiveBossArenaMap = "";
                _hostActiveBossArenaEventId = "";
            }
            if (!string.IsNullOrEmpty(_hostActiveBossArenaMap) &&
                string.Equals(_hostActiveBossArenaMap, Area, StringComparison.OrdinalIgnoreCase) &&
                now >= _nextBossPullBroadcastMs)
            {
                _nextBossPullBroadcastMs = now + 1200;
                if (Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss() ||
                    (cine != null && !cine.destroyed && IsBossIntroCinematic(cine)))
                {
                    BroadcastHostBossPull(n);
                }
            }
            if(introReplay.Length!=0)
            {
                if (now>introDeadline || introMap!=Area) introReplay="";
                else if(now>=nextIntroRetry)
                {
                    nextIntroRetry=now+1250;
                    travelers.Clear();
                    n.CopyConnectedClientIdsTo(travelers);
                    if(travelers.Count>0 && travelers.IsSubsetOf(introSeen)) introReplay="";
                    else if(travelers.Count>0) n.SendBossCine(introReplay);
                }
            }
            var current=cine!=null && !cine.destroyed && BossScene(cine) ? SkipKey(cine) : "";
            if (runningBossScene==current && runningBossArea==Area) return;
            if(runningBossScene.Length!=0 && runningBossArea==Area)
                n.SendTogether($"bossEnd|{Area}|{runningBossScene}");
            runningBossScene=current;
            runningBossArea=Area;
            if (current.Length>0)
            {
                n.SendTogether($"bossStart|{Area}|{current}");
                Logger.Information("[Together] Boss scene {Scene} map={Map}",current,Area);
            }
        }

        private void DetectAndSendBossCine()
        {
            if (_net?.IsHost != true || !_net.IsAlive)
                return;

            var currentLevelId = string.IsNullOrWhiteSpace(levelId) ? null : levelId.Trim();
            if (string.IsNullOrEmpty(currentLevelId) || !BossLevelIds.Contains(currentLevelId))
                return;
            if (IsBossCineCompleted(currentLevelId))
                return;

            var game = dc.pr.Game.Class.ME;
            var cine = game?.curCine;
            if (cine == null || cine.destroyed || !IsBossIntroCinematic(cine))
                return;

            if (cine is DeadBase || cine is RemoteDownedCorpse)
                return;

            if (cine is HeroDeath || cine is HeroDeathBase || cine is HeroDeathContinue ||
                cine is HeroDeathRespawn || cine is HeroDeathDLCP)
                return;
            var deathTypeName = cine.GetType().FullName ?? string.Empty;
            if (deathTypeName.IndexOf("HeroDeath", StringComparison.OrdinalIgnoreCase) >= 0)
                return;

            TryCaptureBossCineHeroPosition(me, out var detectedX, out var detectedY, out var detectedDir);
            if (detectedX.HasValue && detectedY.HasValue)
                RecordAndBroadcastHostBossArenaEntry(_net, currentLevelId, null, detectedX.Value, detectedY.Value, detectedDir ?? 1);

            if (TrySendBossCinePayload(BuildBossCinePayload(currentLevelId, null)))
                MarkBossCineCompleted(currentLevelId);
        }

        private bool TrySendBossCinePayload(string payload)
        {
            if (_netRole == NetRole.None || _net == null || !_net.IsAlive)
                return false;

            if (!TryParseBossCinePayload(payload, out var levelId, out var _, out var _, out var _, out var _, out var _, out var _, out var _))
                return false;

            if (IsBossCineCompleted(levelId))
                return false;

            if (IsBossCineSendSuppressed(levelId))
                return false;

            var now = Stopwatch.GetTimestamp();
            var cooldownTicks = (long)(Stopwatch.Frequency * BossCineSendCooldownSeconds);
            if (_lastBossCineSentLevelId == levelId && now - _lastBossCineSentTick < cooldownTicks)
                return false;

            _lastBossCineSentLevelId = levelId;
            _lastBossCineSentTick = now;
            if (_net.IsHost && levelId!="BossRushZone")
            {
                introReplay=payload;
                introMap=levelId;
                introDeadline=Environment.TickCount64+8500;
                nextIntroRetry=Environment.TickCount64+1000;
                introSeen.Clear();
            }
#if TOGETHER_QA
            if (Environment.GetEnvironmentVariable("QA_MAPS")=="missIntro"){
                Logger.Information("[QA6] Simulate missed intro");
                return true;
            }
#endif
            _net.SendBossCine(payload);
            return true;
        }

        private string BuildBossCinePayload(string levelId, string? genericEventId)
        {
            double? x = null;
            double? y = null;
            int? dir = null;
            if (me != null)
            {
                TryCaptureBossCineHeroPosition(me, out x, out y, out dir);
            }

            return BuildBossCinePayload(levelId, genericEventId, x, y, dir, null, null, null);
        }

        private string BuildBossCinePayload(string levelId, string? genericEventId, double? x, double? y, int? dir)
        {
            return BuildBossCinePayload(levelId, genericEventId, x, y, dir, null, null, null);
        }

        private string BuildBossCinePayload(
            string levelId,
            string? genericEventId,
            double? x,
            double? y,
            int? dir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            var safeLevelId = string.IsNullOrWhiteSpace(levelId)
                ? string.Empty
                : levelId.Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Trim();
            if (string.IsNullOrEmpty(safeLevelId))
                return string.Empty;

            var safeEventId = string.IsNullOrWhiteSpace(genericEventId)
                ? string.Empty
                : genericEventId.Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Trim();

            if (!x.HasValue || !y.HasValue)
                return string.IsNullOrEmpty(safeEventId) ? safeLevelId : $"{safeLevelId}|{safeEventId}";

            var resolvedFinalX = finalX ?? x.Value;
            var resolvedFinalY = finalY ?? y.Value;
            var resolvedFinalDir = finalDir ?? dir ?? 0;

            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{safeLevelId}|{safeEventId}|{x.Value}|{y.Value}|{dir ?? 0}|{resolvedFinalX}|{resolvedFinalY}|{resolvedFinalDir}");
        }

        private static bool TryParseBossCinePayload(
            string? payload,
            out string levelId,
            out string? genericEventId,
            out double? snapX,
            out double? snapY,
            out int? snapDir,
            out double? finalX,
            out double? finalY,
            out int? finalDir)
        {
            levelId = string.Empty;
            genericEventId = null;
            snapX = null;
            snapY = null;
            snapDir = null;
            finalX = null;
            finalY = null;
            finalDir = null;

            if (string.IsNullOrWhiteSpace(payload))
                return false;

            var normalized = payload
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal)
                .Trim();
            if (normalized.Length == 0)
                return false;

            var parts = normalized.Split('|');
            if (parts.Length == 0)
                return false;

            levelId = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            if (parts.Length >= 2)
            {
                var eventId = parts[1].Trim();
                if (eventId.Length > 0)
                    genericEventId = eventId;
            }

            if (parts.Length >= 4)
            {
                if (double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedX))
                    snapX = parsedX;
                if (double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedY))
                    snapY = parsedY;
            }

            if (parts.Length >= 5 &&
                int.TryParse(parts[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedDir))
            {
                snapDir = parsedDir;
            }

            if (parts.Length >= 7)
            {
                if (double.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalX))
                    finalX = parsedFinalX;
                if (double.TryParse(parts[6], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalY))
                    finalY = parsedFinalY;
            }

            if (parts.Length >= 8 &&
                int.TryParse(parts[7], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalDir))
            {
                finalDir = parsedFinalDir;
            }

            return true;
        }

        private static void TryCaptureBossCineHeroPosition(Hero? hero, out double? x, out double? y, out int? dir)
        {
            x = null;
            y = null;
            dir = null;

            if (hero == null)
                return;

            // Sprite coordinates lag one render frame behind setPosCase when a
            // guest requests the encounter or a level script moves the host.
            x = (hero.cx+hero.xr)*24.0;
            y = (hero.cy+hero.yr)*24.0;

            dir = hero.dir;
        }

        private void ApplyReceivedBossCine()
        {
            var net = _net;
            if (net == null || !net.IsAlive)
            {
                _pendingBossCineApplyByLevel.Clear();
                _suppressBossCineEchoByLevel.Clear();
                _completedBossCineLevels.Clear();
                _appliedBossHeroTeleportLevels.Clear();
                return;
            }

            if (net.TryConsumeBossCineLevelIds(out var levelIds) && levelIds.Count > 0)
            {
                try
                {
                    var defaultExpiry = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossCineApplyPendingTtlSeconds);
                    for (int i = 0; i < levelIds.Count; i++)
                    {
                        var receivedPayload = levelIds[i];
                        if (!TryParseBossCinePayload(receivedPayload, out var receivedLevelId, out var receivedGenericEventId, out var receivedSnapX, out var receivedSnapY, out var _, out var _, out var _, out var _))
                            continue;

                        if (receivedLevelId!="BossRushZone" && IsBossCineCompleted(receivedLevelId))
                        {
                            if (!net.IsHost) net.SendTogether($"introAck|{receivedLevelId}|1");
                            continue;
                        }
                        ClearBossCineCompleted(receivedLevelId);
                        if (!string.IsNullOrWhiteSpace(receivedGenericEventId) && receivedSnapX.HasValue && receivedSnapY.HasValue)
                            SuppressBossCineSend(receivedLevelId);

                        var normalized = receivedPayload
                            .Replace("\r", string.Empty, StringComparison.Ordinal)
                            .Replace("\n", string.Empty, StringComparison.Ordinal)
                            .Trim();

                        var expiry = defaultExpiry;
                        if (_pendingBossCineApplyByLevel.TryGetValue(normalized, out var oldExpiry) && oldExpiry > expiry)
                            expiry = oldExpiry;

                        _pendingBossCineApplyByLevel[normalized] = expiry;
                    }
                }
                finally
                {
                    NetNode.ReleaseConsumedList(levelIds);
                }
            }

            if (_pendingBossCineApplyByLevel.Count == 0)
                return;

            var now = Stopwatch.GetTimestamp();
            var currentLevelId = string.IsNullOrWhiteSpace(levelId) ? string.Empty : levelId.Trim();
            List<string>? remove = null;
            foreach (var kv in _pendingBossCineApplyByLevel)
            {
                var pendingPayload = kv.Key;
                var expiryTicks = kv.Value;
                if (now >= expiryTicks)
                {
                    (remove ??= new List<string>()).Add(pendingPayload);
                    continue;
                }

                if (!TryParseBossCinePayload(pendingPayload, out var pendingLevelId, out var genericEventId, out var snapX, out var snapY, out var snapDir, out var finalX, out var finalY, out var finalDir))
                {
                    (remove ??= new List<string>()).Add(pendingPayload);
                    continue;
                }

                if (string.IsNullOrEmpty(currentLevelId) ||
                    !string.Equals(pendingLevelId, currentLevelId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var triggered =
                    !string.IsNullOrWhiteSpace(genericEventId) &&
                    snapX.HasValue &&
                    snapY.HasValue &&
                    TrySyncBossCinematicFromLocalTrigger(pendingLevelId, genericEventId)
                    || TryTriggerBossCinematic(pendingLevelId, genericEventId, snapX, snapY, snapDir, finalX, finalY, finalDir);

                if (triggered)
                {
                    MarkBossCineCompleted(pendingLevelId);
                    if (!net.IsHost) net.SendTogether($"introAck|{pendingLevelId}|1");
                    SuppressBossCineSend(pendingLevelId);
                    (remove ??= new List<string>()).Add(pendingPayload);
                }
            }

            if (remove == null || remove.Count == 0)
                return;

            for (int i = 0; i < remove.Count; i++)
                _pendingBossCineApplyByLevel.Remove(remove[i]);
        }

        private void ApplyReceivedBossHeroTeleport()
        {
            var net = _net;
            if (net == null || !net.IsAlive)
                return;

            if (!net.TryConsumeBossHeroTeleportEvents(out var teleports) || teleports.Count == 0)
                return;

            try
            {
                var localHero = me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                if (localHero == null)
                    return;

                var localId = net.id;
                var currentLevelId = GetCurrentLevelId();
                // Never consume or burn BossHeroTeleport on a non-boss transition map (e.g. T_Bridge);
                // BossArena auto-pull via bossPull handles cross-map arrival cleanly.
                if (!IsBossLevel(currentLevelId) || !net.IsHost && currentLevelId=="QueenArena")
                    return; // Queen uses generation-scoped, floor-verified BossPull instead.
                foreach (var teleport in teleports)
                {
                    if (teleport.UserId > 0 && teleport.UserId == localId)
                        continue;
                    if (HasAppliedBossHeroTeleport(currentLevelId))
                        continue;

                    MarkBossHeroTeleportApplied(currentLevelId);
                    _guestEnteredBossArenaLevels.Add(currentLevelId);
                    SuppressBossCineSend(currentLevelId);
                    _suppressBossTriggerNetSendUntilTick =
                        Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossHeroTeleportEchoSuppressSeconds);
                    localHero.cancelVelocities();
                    localHero.setPosPixel(teleport.X, teleport.Y - BossHeroTeleportYOffsetPx);
                    localHero.dir = teleport.Dir;
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(teleports);
            }
        }

        private bool TrySyncBossCinematicFromLocalTrigger(
            string levelId,
            string? genericEventId)
        {
            if (string.IsNullOrWhiteSpace(levelId) || !BossLevelIds.Contains(levelId))
                return false;

            var game = dc.pr.Game.Class.ME;
            var hero = game?.hero ?? me;
            var level = hero?._level;
            if (game == null || hero == null || level == null)
                return false;

            var currentCine = game.curCine;
            if (currentCine != null && !currentCine.destroyed)
                return IsBossIntroCinematic(currentCine);

            if (GameHasAnyCinematic(game))
                return false;

            if (!DidBossHiddenTriggerStart(level, genericEventId))
                return false;

            _lastBossCineSentLevelId = levelId;
            _lastBossCineSentTick = Stopwatch.GetTimestamp();
            return true;
        }

        private static bool DidBossHiddenTriggerStart(Level level, string? genericEventId)
        {
            if (level == null || string.IsNullOrWhiteSpace(genericEventId))
                return false;

            var entitiesByClass = level.entitiesByClass;
            var triggerClid = HiddenTrigger.Class.__clid;
            var entries = entitiesByClass?.get(triggerClid) as dc.hl.types.ArrayObj;
            if (entries == null)
                return false;

            for (var i = 0; i < entries.length; i++)
            {
                if (entries.getDyn(i) is not HiddenTrigger ht)
                    continue;

                var evId = ht.genericEventId?.ToString();
                if (!string.Equals(evId, genericEventId, StringComparison.Ordinal))
                    continue;

                if (ht.used)
                    return true;
            }

            return false;
        }

        private bool TryTriggerBossCinematic(
            string levelId,
            string? genericEventId,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(levelId))
                    return false;

                if (!BossLevelIds.Contains(levelId))
                    return false;

                var game = dc.pr.Game.Class.ME;
                var hero = game?.hero ?? me;
                var level = hero?._level;
                if (game == null || level == null || hero == null)
                    return false;

                var currentCine = game.curCine;
                if (currentCine != null && !currentCine.destroyed)
                    return IsBossIntroCinematic(currentCine);

                var entitiesByClass = level.entitiesByClass;
                if (entitiesByClass != null)
                {
                    var triggerClid = HiddenTrigger.Class.__clid;
                    var entries = entitiesByClass.get(triggerClid) as dc.hl.types.ArrayObj;
                    if (entries != null)
                    {
                        HiddenTrigger? usedReplayCandidate = null;
                        for (var i = 0; i < entries.length; i++)
                        {
                            if (entries.getDyn(i) is not HiddenTrigger ht)
                                continue;

                            var evId = ht.genericEventId?.ToString();
                            if (string.IsNullOrEmpty(evId))
                                continue;
                            if (!string.IsNullOrWhiteSpace(genericEventId))
                            {
                                if (!string.Equals(evId, genericEventId, StringComparison.Ordinal))
                                    continue;
                            }
                            else if (!BossRoomGenericEventIds.Contains(evId))
                            {
                                continue;
                            }

                            if (ht.used)
                            {
                                usedReplayCandidate ??= ht;
                                continue;
                            }

                            if (GameHasAnyCinematic(game))
                                return false;

                            TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                            RunWithSuppressedBossCineSend(() => ht.trigger(hero));
                            if (DidBossTriggerStart(game, ht))
                            {
                                TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                                _lastBossCineSentLevelId = levelId;
                                _lastBossCineSentTick = Stopwatch.GetTimestamp();
                                return true;
                            }

                            return false;
                        }

                        if (usedReplayCandidate != null && TryReplayBossHiddenTrigger(usedReplayCandidate, hero, snapX, snapY, snapDir, finalX, finalY, finalDir))
                        {
                            _lastBossCineSentLevelId = levelId;
                            _lastBossCineSentTick = Stopwatch.GetTimestamp();
                            return true;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(genericEventId) &&
                    TryCreateBossCinematicDirectly(level, hero, genericEventId, snapX, snapY, snapDir, finalX, finalY, finalDir))
                {
                    MarkBossRoomHiddenTriggersUsed(level, genericEventId);
                    _lastBossCineSentLevelId = levelId;
                    _lastBossCineSentTick = Stopwatch.GetTimestamp();
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private bool TryReplayBossHiddenTrigger(
            HiddenTrigger trigger,
            Hero hero,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            if (trigger == null || hero == null)
                return false;

            try
            {
                var wasUsed = trigger.used;
                var game = dc.pr.Game.Class.ME;
                if (GameHasAnyCinematic(game))
                    return false;

                trigger.used = false;
                TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                RunWithSuppressedBossCineSend(() => trigger.trigger(hero));

                if (DidBossTriggerStart(game, trigger))
                {
                    TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                    return true;
                }

                trigger.used = wasUsed;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool DidBossTriggerStart(dc.pr.Game? game, HiddenTrigger trigger)
        {
            if (trigger != null)
            {
                try
                {
                    if (trigger.used)
                        return true;
                }
                catch
                {
                }
            }

            var currentCine = game?.curCine;
            return currentCine != null && !currentCine.destroyed && IsBossIntroCinematic(currentCine);
        }

        private static bool GameHasAnyCinematic(dc.pr.Game? game)
        {
            if (game == null)
                return false;

            try
            {
                return game.hasCinematic();
            }
            catch
            {
                var currentCine = game.curCine;
                return currentCine != null && !currentCine.destroyed;
            }
        }

        private void TrySnapHeroToBossCinePosition(Hero hero, double? snapX, double? snapY, int? snapDir)
        {
            if (hero == null || !snapX.HasValue || !snapY.HasValue)
                return;

            try { hero.cancelVelocities(); } catch { }
            SnapHeroToDownedPosition(hero, snapX.Value, TogetherRules.BossLandingY(snapY.Value), clampToGround: false);
            if (snapDir.HasValue)
            {
                try { hero.dir = snapDir.Value; } catch { }
            }
        }

        private static bool IsBossIntroCinematic(dc.GameCinematic? cine)
        {
            if (cine == null)
                return false;

            try
            {
                var typeName = cine.GetType().Name ?? string.Empty;
                return cine is EnterDookuBRCineBase || BossIntroCineTypeNames.Contains(typeName);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsBossPhaseTransitionCinematic(dc.GameCinematic? cine)
        {
            if (cine == null)
                return false;

            try
            {
                return BossPhaseTransitionCineTypeNames.Contains(cine.GetType().Name ?? string.Empty);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Intro OR mid-fight transformation: cines during which the local cine script owns the boss.</summary>
        private static bool IsBossOwnedCinematic(dc.GameCinematic? cine)
            => IsBossIntroCinematic(cine) || IsBossPhaseTransitionCinematic(cine);

        private bool TryCreateBossCinematicDirectly(
            Level level,
            Hero hero,
            string genericEventId,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            if (level == null || hero == null || string.IsNullOrWhiteSpace(genericEventId))
                return false;

            try
            {
                TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                switch (genericEventId.Trim())
                {
                    case "roomDeath":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomDeathBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomBeholder":
                    case "roomBerserk":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomCollectorBoss":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            var story = level.game?.user?.story;
                            var counters = story?.counters;
                            var key = "collectorMet".AsHaxeString();
                            var collectorMet = 0;
                            if (counters != null && counters.exists(key))
                            {
                                var rawValue = counters.get(key)?.ToString();
                                int.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out collectorMet);
                            }
                            if (collectorMet == 1)
                                _ = new StartCollectorFightAlt(hero);
                            else
                                _ = new MeetCollectorEnd(null);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomDooku":
                        RunWithSuppressedBossCineSend(() => _ = new EnterDookuBossRoom(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomGardenerBoss":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomGardenerBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomGiant":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.boss is Giant giant)
                            {
                                var modifiers = giant.bossRushModifiers;
                                if (modifiers != null && modifiers.enabled)
                                {
                                    _ = new EnterModifiedGiantRoom(hero);
                                    return;
                                }
                            }

                            _ = new EnterGiantRoom(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomKingsHand":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.game.isBossRush())
                            {
                                _ = new EnterThroneBossRush(hero);
                                return;
                            }

                            if (hero.hasSkin("king".AsHaxeString(), null))
                                return;

                            _ = new EnterThroneRoom(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomKingsHandAsKing":
                        if (!hero.hasSkin("king".AsHaxeString(), null))
                            return false;

                        RunWithSuppressedBossCineSend(() => _ = new EnterThroneRoomAsKing(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomMamaTick":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            var storyProgress = 0;
                            try
                            {
                                var ug = level.game?.user;
                                if (ug != null)
                                {
                                    var sp = ug.story.getNpcProgress(new NpcId.TickPriest());
                                    storyProgress = sp ?? 0;
                                }
                            }
                            catch { }

                            if (storyProgress > 0 && level.boss is MamaTick mamaTick)
                            {
                                mamaTick.publicEmerge();
                                return;
                            }

                            _ = new EnterRoomBoss(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomQueen":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomQueenBoss());
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomBehemoth":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.boss is Behemoth behemoth)
                            {
                                var modifiers = behemoth.bossRushModifiers;
                                if (modifiers != null && modifiers.bossRushClone != null)
                                {
                                    _ = new EnterDualBehemoth(hero);
                                    return;
                                }
                            }

                            _ = new EnterRoomBoss(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static void MarkBossRoomHiddenTriggersUsed(Level level, string genericEventId)
        {
            if (level == null || string.IsNullOrWhiteSpace(genericEventId))
                return;

            try
            {
                var entries = level.entitiesByClass?.get(HiddenTrigger.Class.__clid) as dc.hl.types.ArrayObj;
                if (entries == null)
                    return;

                for (var i = 0; i < entries.length; i++)
                {
                    if (entries.getDyn(i) is not HiddenTrigger ht)
                        continue;

                    var eventId = ht.genericEventId?.ToString();
                    if (!string.Equals(eventId, genericEventId, StringComparison.Ordinal))
                        continue;

                    ht.used = true;
                }
            }
            catch
            {
            }
        }

        private bool IsBossCineSendSuppressed(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            var normalized = levelId.Trim();
            if (normalized.Length == 0)
                return false;

            if (!_suppressBossCineEchoByLevel.TryGetValue(normalized, out var expiry))
                return false;

            var now = Stopwatch.GetTimestamp();
            if (now < expiry)
                return true;

            _suppressBossCineEchoByLevel.Remove(normalized);
            return false;
        }

        private void SuppressBossCineSend(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            var normalized = levelId.Trim();
            if (normalized.Length == 0)
                return;

            _suppressBossCineEchoByLevel[normalized] =
                Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossCineEchoSuppressSeconds);
        }

        private bool IsBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            return _completedBossCineLevels.Contains(levelId.Trim());
        }

        private void MarkBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _completedBossCineLevels.Add(levelId.Trim());
        }

        private void ClearBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _completedBossCineLevels.Remove(levelId.Trim());
        }

        private void RunWithSuppressedBossCineSend(Action action)
        {
            if (action == null)
                return;

            _suppressBossCineSendDepth++;
            try
            {
                action();
            }
            finally
            {
                _suppressBossCineSendDepth--;
            }
        }

        private bool HasAppliedBossHeroTeleport(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            return _appliedBossHeroTeleportLevels.Contains(levelId.Trim());
        }

        private void MarkBossHeroTeleportApplied(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _appliedBossHeroTeleportLevels.Add(levelId.Trim());
        }

        private bool RetireThroneIntro(GameCinematic cine,KingsHand? boss)
        {
            if (_net?.IsAlive!=true || Area!="Throne") return false;
            if (cine.destroyed) return true;
            if (boss!=null && !boss.destroyed && boss.life>0) return false;
            if (me?._level?.game?.curCine==cine && boss==null && !IsBossCineCompleted(Area)) return false;
            Logger.Information("[Together] Retiring obsolete throne intro before sprite update");
            cine.destroy();
            return true;
        }

        private void SuppressRemoteBossDeathCineIfNeeded()
        {
            if (_netRole != NetRole.Client || _net == null || !_net.IsAlive)
                return;

            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                if (cine == null || cine.destroyed)
                    return;

                // The king's ending owns the victory callback on each peer.
                if (cine is DeadBase || cine is RemoteDownedCorpse || (Area=="Throne" && cine is KillKingCinem))
                    return;

                var typeName = cine.GetType().Name ?? string.Empty;
                if (!BossDeathCineTypeNames.Contains(typeName) || !ShouldSuppressRemoteBossDeathCineConstruction())
                    return;

                SuppressRemoteBossDeathCineState(cine);
            }
            catch
            {
            }
        }

        private bool ShouldSuppressRemoteBossDeathCineConstruction()
        {
            return _netRole == NetRole.Client && _net != null && _net.IsAlive &&
                !IsBossOutroAuthorizedForCurrentArea();
        }

        private void SuppressRemoteBossDeathCineState(dc.GameCinematic? cine)
        {
            // Disarm the cinematic's queued closures BEFORE destroying it so delayed callbacks
            // (such as TimeKeeper/Behemoth/DookuBeast tryToPreventDeath closures accessing
            // this.spr.get_anim()) can never execute against a destroyed boss sprite.
            try { cine?.cm?.destroy(); } catch { }
            try
            {
                var game = dc.pr.Game.Class.ME;
                if (game != null && cine != null && (ReferenceEquals(game.curCine, cine) || game.curCine == cine))
                    game.curCine = null;
            }
            catch
            {
            }

            try { cine?.destroy(); } catch { }
            try { cine?.disposeImmediately(); } catch { }
            try { me?.cancelSkillControlLock(); } catch { }
            try { me?.unlockControls(); } catch { }
            EnsureHeroVisibilityAfterRoomChange(me);
        }

        private static bool IsAnonymousBossDeathGameCinematic(dc.GameCinematic? cine)
        {
            if (cine == null)
                return false;
            try
            {
                if (cine.destroyed)
                    return false;
                if (cine is DeadBase || cine is RemoteDownedCorpse || cine is LevelTransition)
                    return false;
                return string.Equals(cine.GetType().Name, "GameCinematic", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        internal void CleanupOrphanedBossDeathCinematicOnClient(string reason)
        {
            if (_netRole != NetRole.Client || _net == null || !_net.IsAlive)
                return;

            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                if (IsAnonymousBossDeathGameCinematic(cine))
                {
                    Logger.Information(
                        "[Together] Releasing orphaned anonymous boss death GameCinematic reason={Reason} map={Map}",
                        reason,
                        Area);
                    SuppressRemoteBossDeathCineState(cine);
                    RestoreViewportToLocalHero();
                }

                // Also make sure local controls are not left locked after a boss dies on client
                // when no real cutscene (such as KillKingCinem/Collector) is playing.
                if (!_localFakeDead && me != null && !me.destroyed &&
                    (game?.curCine == null || game.curCine.destroyed))
                {
                    try { me.cancelSkillControlLock(); } catch { }
                    try { me.unlockControls(); } catch { }
                    RestoreViewportToLocalHero();
                }
            }
            catch
            {
            }
        }

        internal void OnBossDefeatedPostCleanup(dc.en.Mob? boss, bool isClient)
        {
            try
            {
                if (isClient)
                    CleanupOrphanedBossDeathCinematicOnClient("boss-defeated:" + (boss?.GetType().Name ?? "Boss"));

                // When Hand of the King falls in Throne, automatically revive a downed teammate
                // so either player can shatter the King's shield and complete the ending together.
                if (boss is dc.en.mob.boss.KingsHand && Area == "Throne" && _localFakeDead && _net is { IsAlive: true } net)
                {
                    Logger.Information("[Together] Hand of the King defeated while downed; auto-reviving for Throne finale");
                    ReviveLocalPlayer(net);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// True while a boss-intro cinematic (letterbox room entrance) is running locally. The
        /// mob sync layer consults this to leave the boss alone while the cine script owns it.
        /// </summary>
        internal static bool IsLocalBossIntroCineActive()
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                return cine != null && !cine.destroyed && IsBossOwnedCinematic(cine);
            }
            catch
            {
                return false;
            }
        }

        private dc.GameCinematic? _watchedBossIntroCine;
        private long _watchedBossIntroCineStartTick;
        private const double BossIntroCineHardCapSeconds = 30.0;

        /// <summary>
        /// Control-unlock guarantee: no boss-intro cinematic may hold the letterbox and the
        /// hero's controls past a hard cap. If one stalls (any reason — desynced boss state,
        /// broken script condition), it is force-released with the same routine used for
        /// suppressed remote death cines, so the player is never permanently frozen.
        /// </summary>
        private void EnforceBossIntroCineControlUnlock()
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;

                // Client post-boss safety: if an anonymous GameCinematic (created by a boss's
                // tryToPreventDeath) stays active in a boss arena after all bosses have died,
                // disarm its queue and unlock controls promptly before any closure touches null spr.
                if (_netRole == NetRole.Client && _net != null && _net.IsAlive &&
                    IsBossLevel(Area) && IsAnonymousBossDeathGameCinematic(cine) &&
                    !Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss())
                {
                    if (_watchedAnonymousBossCine != cine)
                    {
                        _watchedAnonymousBossCine = cine;
                        _watchedAnonymousBossCineStartTick = Stopwatch.GetTimestamp();
                    }
                    else if (_watchedAnonymousBossCineStartTick != 0 &&
                             Stopwatch.GetElapsedTime(_watchedAnonymousBossCineStartTick).TotalSeconds >= AnonymousPostBossCineCapSeconds)
                    {
                        _watchedAnonymousBossCine = null;
                        _watchedAnonymousBossCineStartTick = 0;
                        CleanupOrphanedBossDeathCinematicOnClient("watchdog-post-boss");
                        return;
                    }
                }
                else
                {
                    _watchedAnonymousBossCine = null;
                    _watchedAnonymousBossCineStartTick = 0;
                }

                var isIntro = cine != null && !cine.destroyed && IsBossOwnedCinematic(cine);
                if (!isIntro)
                {
                    _watchedBossIntroCine = null;
                    _watchedBossIntroCineStartTick = 0;
                    return;
                }

                if (_watchedBossIntroCine != cine)
                {
                    _watchedBossIntroCine = cine;
                    _watchedBossIntroCineStartTick = Stopwatch.GetTimestamp();
                    return;
                }

                if (_watchedBossIntroCineStartTick == 0)
                    return;

                var elapsed = Stopwatch.GetElapsedTime(_watchedBossIntroCineStartTick).TotalSeconds;
                if (elapsed < BossIntroCineHardCapSeconds)
                    return;

                _watchedBossIntroCine = null;
                _watchedBossIntroCineStartTick = 0;
                SuppressRemoteBossDeathCineState(cine);
                RestoreViewportToLocalHero();
                DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
                    "Boss intro stalled — skipping cinematic.",
                    4.0,
                    1.0);
            }
            catch
            {
            }
        }

        private string _lastTracedCineTypeName = string.Empty;

        /// <summary>
        /// Diagnostic (boss-trace gated): logs every active-cinematic type change so cines the
        /// mod does not yet classify (e.g. the TimeKeeper phase transition) can be identified
        /// from a session log and then sorted into the intro/transition/death sets.
        /// </summary>
        private void TraceActiveCineTypeChange()
        {
            if (!BossSyncDiag.Enabled)
                return;

            try
            {
                var cine = dc.pr.Game.Class.ME?.curCine;
                var name = cine != null && !cine.destroyed ? (cine.GetType().Name ?? string.Empty) : string.Empty;
                if (string.Equals(name, _lastTracedCineTypeName, StringComparison.Ordinal))
                    return;

                _lastTracedCineTypeName = name;
                if (name.Length > 0)
                    BossSyncDiag.Trace("active cinematic type={Type}", name);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Re-target the level viewport at the local hero. A force-released cinematic can leave
        /// the camera parked on its cine focus for the rest of the fight otherwise.
        /// </summary>
        private void RestoreViewportToLocalHero()
        {
            try
            {
                var hero = me;
                if (hero == null || hero.destroyed)
                    return;

                var viewport = hero._level?.viewport;
                if (viewport != null && !ReferenceEquals(viewport.tracked, hero))
                    viewport.track(hero, true);
            }
            catch
            {
            }
        }

        private void Hook__BeholderDeath__constructor__(Hook__BeholderDeath.orig___constructor__ orig, BeholderDeath e, Beholder boss)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, boss);
        }

        private void Hook__GiantDeath__constructor__(Hook__GiantDeath.orig___constructor__ orig, GiantDeath e, Hero heroTarget)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, heroTarget);
        }

        private void Hook__GiantDeath4__constructor__(Hook__GiantDeath4.orig___constructor__ orig, GiantDeath4 e, Hero heroTarget)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, heroTarget);
        }

        private void Hook__KillKingCinem__constructor__(Hook__KillKingCinem.orig___constructor__ orig, KillKingCinem e, HlAction tween)
        {
            if (Area!="Throne" && ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, tween);
        }

        private void Hook__KillQueenCinem__constructor__(Hook__KillQueenCinem.orig___constructor__ orig, KillQueenCinem e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
        }

        private void Hook__QueenDefeated__constructor__(Hook__QueenDefeated.orig___constructor__ orig, QueenDefeated e, Queen queen, HlAction dialogEnd)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, queen, dialogEnd);
        }

        private void Hook__KillDookuBeastCinem__constructor__(Hook__KillDookuBeastCinem.orig___constructor__ orig, KillDookuBeastCinem e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
        }

        private void Hook__RichterDeath__constructor__(Hook__RichterDeath.orig___constructor__ orig, RichterDeath e, Hero lostBody, bool titleLib)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, lostBody, titleLib);
        }

        private void Hook__EndCollectorPreSmash__constructor__(Hook__EndCollectorPreSmash.orig___constructor__ orig, EndCollectorPreSmash e, dc.en.mob.Boss boss, HlAction lt)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, boss, lt);
        }

        private void Hook__SmashCinem__constructor__(Hook__SmashCinem.orig___constructor__ orig, SmashCinem e, bool hasKingSkin, HlAction endCb)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, hasKingSkin, endCb);
        }

        private void Hook__EndCollectorPostSmash__constructor__(Hook__EndCollectorPostSmash.orig___constructor__ orig, EndCollectorPostSmash e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
        }

        private void Hook__EndCollectorPostSmashKS__constructor__(Hook__EndCollectorPostSmashKS.orig___constructor__ orig, EndCollectorPostSmashKS e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
        }
    }
}
