using System;
using System.Collections.Generic;
using dc.cine;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.level;
using dc.pr;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod
{
    internal partial class GameDataSync
    {
        private static readonly object _levelReloadLock = new();
        private static readonly object _pendingBossRuneReloadLock = new();
        private static readonly HashSet<string> PendingCellReloads = new(StringComparer.Ordinal);

        private static string? _pendingBossRuneReloadLevelId;
        private static int _pendingBossRuneReloadValue;
        private static long _pendingBossRuneReloadTick;
        private static bool _hasPendingBossRuneReload;

        private const int PendingBossRuneReloadTtlMs = 15000;

        private static long nextBossRecipePoll;
        private static NetNode? cellReloadFenceNet;
        private static long cellReloadRecipeSerial;
        internal static bool ShouldApplyCellRecipe(bool sameSession,long applied,long incoming) =>
            incoming>0 && (!sameSession || incoming>applied);

        private static bool TryFindBossRuneRecipe(string map,int cells,out NativeWorldRecipe? recipe)
        {
            recipe=null;
            if(ShouldSuppressClientLevelReload() || LobbySession.NetRef is not {IsHost:false,IsAlive:true} n ||
               MUser.GetCurrentCoopId() is not {} room || ModEntry.me?._level is not {destroyed:false,isSubLevel:false,map:{} levelMap} level ||
               levelMap.id?.ToString()!=map || level.game is not {curCine:null,data:{gameSeed:>0} run} ||
               ModEntry.Instance is not {} entry || !entry.CanAdoptCellRecipe(n,map,run.gameSeed,cells))return false;
            var found=n.GetNativeWorldRecipe(room,run.gameSeed,map);
            if(found is {BossCells:var expected} && expected==cells && HasNativeRecipeGraphs(found) &&
               entry.MatchesCellReload(n,found))
            {recipe=found;return true;}
            long now=Environment.TickCount64;
            if(now>=nextBossRecipePoll){nextBossRecipePoll=now+300;n.RequestNativeWorldRecipe(map);n.RequestLevelGraph(map);}
            return false;
        }

        internal static void NotifyCellMaterial(NetNode net)
        {
            MainThreadPump.EnqueueMainThreadCoalesced("level:boss-material",()=>
            {
                if(net==LobbySession.NetRef && !net.IsHost && net.IsAlive && LobbySession._inActualRun)
                    ModEntry.Instance?.CheckCellReload(net);
            });
        }

        internal static void TryScheduleBossRuneReloadForCurrentLevel()
        {
            var map=TryGetCurrentLevelId();
            if(string.IsNullOrWhiteSpace(map) || !HasPendingBossRuneReloadForLevel(map) ||
               !TryGetRemoteBossRune(out var cells) || !TryFindBossRuneRecipe(map,cells,out _))return;
            ScheduleLevelReload(map);
        }

        internal static void MarkPendingBossRuneReload(int bossRune)
        {
            nextBossRecipePoll=0;
            var levelId = TryGetCurrentLevelId();
            lock (_pendingBossRuneReloadLock)
            {
                _pendingBossRuneReloadValue = bossRune;
                _pendingBossRuneReloadLevelId = levelId;
                _pendingBossRuneReloadTick = Environment.TickCount64;
                _hasPendingBossRuneReload = true;
            }
        }

        internal static void ClearPendingBossRuneReloadState()
        {
            lock (_pendingBossRuneReloadLock)
            {
                _hasPendingBossRuneReload = false;
                _pendingBossRuneReloadLevelId = null;
            }
        }

        internal static bool HasPendingBossRuneReloadForLevel(string levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            lock (_pendingBossRuneReloadLock)
            {
                if (!_hasPendingBossRuneReload)
                    return false;

                if (Environment.TickCount64 - _pendingBossRuneReloadTick > PendingBossRuneReloadTtlMs)
                {
                    _hasPendingBossRuneReload = false;
                    _pendingBossRuneReloadLevelId = null;
                    return false;
                }

                if (string.IsNullOrWhiteSpace(_pendingBossRuneReloadLevelId))
                    return true;

                return string.Equals(_pendingBossRuneReloadLevelId, levelId, StringComparison.Ordinal);
            }
        }

        private static void ScheduleLevelReload(string levelId)
        {
            if (LobbySession.NetRef is not {IsAlive:true,IsHost:false} net) return;
            lock (_levelReloadLock) PendingCellReloads.Add(levelId);

            MainThreadPump.EnqueueMainThreadCoalesced("level:reload:" + levelId, () =>
            {
                try
                {
                    if (ReferenceEquals(net,LobbySession.NetRef)) TryTriggerLevelReload(levelId);
                }
                catch (Exception ex)
                {
                    _log?.Warning("[NetMod] Failed to process level reload for {LevelId}: {Message}", levelId, ex.Message);
                }
            });
        }

        /// <summary>
        /// In-place reloadAfterBossRuneModif keeps the current hero and only regenerates the level. It must be
        /// suppressed while the local player is downed/Game Over or a full-run restart is pending, otherwise the
        /// host's restart-level graph reloads the old downed run in place (no heal, Game Over stuck) or crashes
        /// with a Null access .curCine — instead of letting the queued launchGame restart take over.
        /// </summary>
        internal static bool ShouldAllowClientLevelReloadCore(
            bool isNetAlive,
            bool isHost,
            bool inActualRun,
            bool onTitleScreen,
            bool isDowned,
            bool isRestartPending,
            bool heroAlive,
            bool levelAlive,
            bool gameAlive,
            bool matchesActiveGame)
        {
            return isNetAlive &&
                   !isHost &&
                   inActualRun &&
                   !onTitleScreen &&
                   !isDowned &&
                   !isRestartPending &&
                   heroAlive &&
                   levelAlive &&
                   gameAlive &&
                   matchesActiveGame;
        }

        private static bool IsTitleScreenActive()
        {
            try
            {
                var title = TitleScreen.Class.ME;
                return title != null && !title.destroyed;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldSuppressClientLevelReload()
        {
            try
            {
                if (!LobbySession._inActualRun)
                    return true;
                if (IsTitleScreenActive())
                    return true;
                if (ModEntry.IsLocalPlayerDowned())
                    return true;
                if (LobbySession.IsClientRestartPending())
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private static void TryTriggerLevelReload(string graphLevelId)
        {
            if (string.IsNullOrWhiteSpace(graphLevelId))
                return;

            lock (_levelReloadLock)
            {
                if (!PendingCellReloads.Remove(graphLevelId)) return;
            }

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || net.IsHost)
                return;

            if (ShouldSuppressClientLevelReload())
            {
                _log?.Information("[NetMod] Skipping level reload for {LevelId}: client on title/downed/restart pending", graphLevelId);
                return;
            }

            var hero = ModEntry.me;
            var level = hero?._level;
            if (hero == null || level == null || level.map == null)
                return;

            bool heroAlive;
            bool levelAlive;
            dc.pr.Game? levelGame;
            bool gameAlive;
            bool matchesActiveGame;
            try
            {
                heroAlive = !hero.destroyed;
                levelAlive = !level.destroyed;
                levelGame = level.game;
                gameAlive = levelGame != null && !levelGame.destroyed;
                matchesActiveGame = gameAlive && ReferenceEquals(dc.pr.Game.Class.ME, levelGame);
            }
            catch
            {
                return;
            }

            if (!ShouldAllowClientLevelReloadCore(
                    isNetAlive: true,
                    isHost: false,
                    inActualRun: LobbySession._inActualRun,
                    onTitleScreen: IsTitleScreenActive(),
                    isDowned: false,
                    isRestartPending: false,
                    heroAlive: heroAlive,
                    levelAlive: levelAlive,
                    gameAlive: gameAlive,
                    matchesActiveGame: matchesActiveGame))
            {
                _log?.Information("[NetMod] Skipping level reload for {LevelId}: stale or disposed hero/level/game", graphLevelId);
                return;
            }

            var currentLevelId = level.map.id?.ToString();
            if (!string.Equals(currentLevelId, graphLevelId, StringComparison.Ordinal))
                return;

            if(level.game?.curCine is {destroyed:false} ||
               (dc.Main.Class.ME?.user ?? level.game?.user) is not {} user ||
               !TryGetRemoteBossRune(out int cells) || !TryFindBossRuneRecipe(graphLevelId,cells,out var recipe) || recipe==null ||
               !ShouldApplyCellRecipe(cellReloadFenceNet==net,cellReloadRecipeSerial,recipe.Serial) ||
               ModEntry.Instance is not {} mod)return;

            if(mod.HasAppliedCellRecipe(net,recipe))
            {
                ConsumePendingBossRuneReloadIfMatch(graphLevelId,cells);
                return;
            }
            if(!mod.TryReserveNativeDoorRecipe(net,recipe.Run,recipe.Map,recipe.Serial-1))return;
            var reload=LevelTransition.Class.reloadAfterBossRuneModif;
            if(reload==null)return;

            var target=ResolveReloadTargetLevelId(level,graphLevelId);
            var (x,y)=ComputeBossRuneReloadOffsets(hero,level);
            ApplyRemoteBossRune(user,cells);
            mod.BeginCellReload(net,recipe);
            ModEntry.PrepareAndDisposeRemoteKingsForBossCellReload("client-boss-rune-reload:"+target);
            _ = reload(target.AsHaxeString(),x,y);
            cellReloadFenceNet=net;cellReloadRecipeSerial=recipe.Serial;
            ConsumePendingBossRuneReloadIfMatch(graphLevelId,cells);
            _log?.Information("[NetMod] Verified boss-cell reload map={Map} cells={Cells} recipe={Recipe} graph={Graph}",
                target,cells,recipe.Serial,recipe.Graph);
        }

        private static (int OffsetCx, int OffsetCy) ComputeBossRuneReloadOffsets(Hero hero, Level level)
        {
            var heroCx = 0;
            var heroCy = 0;
            try { heroCx = hero.cx; } catch { }
            try { heroCy = hero.cy; } catch { }

            var anchorRoom = TryFindBossRuneAnchorRoom(level) ?? TryGetRoomAt(level, heroCx, heroCy);
            if (anchorRoom == null)
                return (0, 0);

            var roomX = 0;
            var roomY = 0;
            try { roomX = anchorRoom.x; } catch { }
            try { roomY = anchorRoom.y; } catch { }

            return (heroCx - roomX, heroCy - roomY);
        }

        private static (int OffsetCx, int OffsetCy) ComputeCurrentLevelReloadOffsets(Hero hero, Level level)
        {
            var heroCx = 0;
            var heroCy = 0;
            try { heroCx = hero.cx; } catch { }
            try { heroCy = hero.cy; } catch { }

            var room = TryGetRoomAt(level, heroCx, heroCy);
            if (room == null)
                return (0, 0);

            var roomX = 0;
            var roomY = 0;
            try { roomX = room.x; } catch { }
            try { roomY = room.y; } catch { }

            return (heroCx - roomX, heroCy - roomY);
        }

        private static Room? TryFindBossRuneAnchorRoom(Level level)
        {
            try
            {
                var entitiesByClass = level.entitiesByClass;
                if (entitiesByClass == null)
                    return null;

                var switchClassId = SwitchBossRune.Class.__eclids.getDyn(0);
                var entries = entitiesByClass.get(switchClassId) as ArrayObj;
                if (entries == null)
                    return null;

                for (int i = 0; i < entries.length; i++)
                {
                    if (entries.getDyn(i) is not SwitchBossRune altar)
                        continue;

                    var room = TryGetRoomAt(level, altar.cx, altar.cy);
                    if (room != null)
                        return room;
                }
            }
            catch
            {
            }

            return null;
        }

        private static Room? TryGetRoomAt(Level level, int cx, int cy)
        {
            try
            {
                return level.map?.getRoomAt(cx, cy);
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveReloadTargetLevelId(Level level, string fallbackLevelId)
        {
            try
            {
                var levelId = level.map?.id?.ToString();
                if (!string.IsNullOrWhiteSpace(levelId))
                    return levelId;
            }
            catch
            {
            }

            return string.IsNullOrWhiteSpace(fallbackLevelId) ? "PrisonStart" : fallbackLevelId;
        }

        private static string? TryGetCurrentLevelId()
        {
            try
            {
                var levelId = ModEntry.me?._level?.map?.id?.ToString();
                if (!string.IsNullOrWhiteSpace(levelId))
                    return levelId;
            }
            catch
            {
            }

            return null;
        }

        private static bool ConsumePendingBossRuneReloadIfMatch(string graphLevelId, int remoteBossRune)
        {
            lock (_pendingBossRuneReloadLock)
            {
                if (!_hasPendingBossRuneReload)
                    return false;

                if (Environment.TickCount64 - _pendingBossRuneReloadTick > PendingBossRuneReloadTtlMs)
                {
                    _hasPendingBossRuneReload = false;
                    _pendingBossRuneReloadLevelId = null;
                    return false;
                }

                if (_pendingBossRuneReloadValue != remoteBossRune)
                    return false;

                if (!string.IsNullOrWhiteSpace(_pendingBossRuneReloadLevelId) &&
                    !string.Equals(_pendingBossRuneReloadLevelId, graphLevelId, StringComparison.Ordinal))
                {
                    return false;
                }

                _hasPendingBossRuneReload = false;
                _pendingBossRuneReloadLevelId = null;
                return true;
            }
        }

        internal static void ResetLevelReloadState()
        {
            lock (_levelReloadLock)
            {
                PendingCellReloads.Clear();
            }
        }
    }
}
