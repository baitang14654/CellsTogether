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
        private string authorizedOutroMap="", runningBossScene="";
        private long outroUntil;
        private Level? authorizedOutroLevel;
        private dc.GameCinematic? _watchedAnonymousBossCine;
        private long _watchedAnonymousBossCineStartTick;
        private const double AnonymousPostBossCineCapSeconds = 0.75;
        private Level? recentlyDefeatedLevel;
        private long corpseCheckUntil;
        private (int Queues,int Events,int X,int Y) bossSceneStep;

        internal void AuthorizeBossOutro()
        {
            authorizedOutroMap=Area;
            authorizedOutroLevel=me?._level;
            outroUntil=Environment.TickCount64+90000;
        }

        internal static bool IsBossOutroAuthorizedForArea(string? authorizedMap, string? currentArea)
        {
            return !string.IsNullOrEmpty(authorizedMap) &&
                   string.Equals(authorizedMap, currentArea, StringComparison.Ordinal);
        }

        internal bool IsBossOutroAuthorizedForCurrentArea()
        {
            return Environment.TickCount64 < outroUntil && authorizedOutroLevel is {destroyed:false} level &&
                SameNativeProxy(level,me?._level) && IsBossOutroAuthorizedForArea(authorizedOutroMap,Area);
        }

        private void ClearBossRelay()
        {
            authorizedOutroMap=runningBossScene="";
            authorizedOutroLevel=recentlyDefeatedLevel=null;
            corpseCheckUntil=0;
            _watchedBossIntroCine=null;
            _watchedBossIntroCineStartTick=0;
            outroUntil=0;
            ResetGathering();
            _watchedAnonymousBossCine = null;
            _watchedAnonymousBossCineStartTick = 0;
        }

        // The native trigger on this machine owns its cinematic and position.
        // A peer can announce a verified victory, never a spawn position.
        private void ObserveBossCine(NetNode net,GameCinematic? cine)
        {
            string name=cine is {destroyed:false}?SkipKey(cine):"";
            if(name==runningBossScene)return;
            runningBossScene=name;
            if(name.Length==0)return;
            if(IsBossIntroCinematic(cine))MarkBossCineCompleted(Area);
            if(net.DrivesCombat && BossDeathCineTypeNames.Contains(name) && IsBossCineCompleted(Area))
            {
                SendArenaProgress(net,"outro",name);
                // #7880 starts the Giant's script from the eye, but only
                // the parent body is killed at the end of the cinematic.
                if(name is "GiantDeath" or "GiantDeath4" && Area=="Giant" &&
                   me?._level?.boss is Giant body)
                    AnnounceDefeat(net,body,new DefeatCue(name,
                        Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(body)));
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
            if(RoomEndingActive && finale is {Playing:true})return false;
            // The live simulation of an independently generated arena can start
            // its native outro before onDie. Replicas still need a confirmed death.
            if(_net is {IsAlive:true,DrivesCombat:true,LocalSeat:{Delegated:true} seat} room &&
               seat.Owner==room.id && seat.Contains(room.id) && actorEpoch>0 && LobbySession._inActualRun &&
               !IsRemoteKingTransitionActive && Environment.TickCount64-lastSeatAt<=3200 &&
               seat.World.SameGrid(CurrentNativeWorld(me?._level)))return false;
            return _net is {IsAlive:true,DrivesCombat:false} &&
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
                // Ordinary Knight and lore conversations also use the base
                // type. The stale boss closures have no native skip action.
                return cine.onSkip==null && string.Equals(cine.GetType().Name, "GameCinematic", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        // v35 also builds untyped GameCinematic instances. A queue or
        // player prompt still in progress belongs to the native scene.
        private static bool HasLiveDeathScript(GameCinematic? cine)=>
            cine?.cm?.queues?.length>0 || cine?.cm?.curQueue?.length>0 ||
            dc.ui.Saying.Class.ALL?.length>0 || dc.ui.Answering.Class.CURRENT!=null;

        internal void CleanupOrphanedBossDeathCinematicOnClient(string reason)
        {
            if (_netRole != NetRole.Client || _net == null || !_net.IsAlive)
                return;

            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                if (IsAnonymousBossDeathGameCinematic(cine) && !HasLiveDeathScript(cine))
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

        internal void OnBossDefeatedPostCleanup(dc.en.Mob? boss, bool isClient, dc.pr.Level? defeatLevel=null, bool verifiedDeath=false)
        {
            try
            {
                if (!isClient || verifiedDeath) ArenaDefeated(boss,defeatLevel,isClient);
                if (isClient && me?._level is {destroyed:false} local &&
                    (boss?._level==null || SameNativeProxy(local,boss._level)))
                {
                    recentlyDefeatedLevel=local;
                    corpseCheckUntil=Environment.TickCount64+4000;
                    CleanupOrphanedBossDeathCinematicOnClient("boss-defeated:" + (boss?.GetType().Name ?? "Boss"));
                }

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
        private const double BossIntroIdleSeconds = 30.0;

        // Count only time without native queue or position progress. A player
        // reading a line or choosing a response has no time limit.
        private void EnforceBossIntroCineControlUnlock()
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;

                // Client post-boss safety: if an anonymous GameCinematic (created by a boss's
                // tryToPreventDeath) stays active in a boss arena after all bosses have died,
                // disarm its queue and unlock controls promptly before any closure touches null spr.
                if(_net?.IsAlive!=true || !LobbySession._inActualRun)return;
                if(corpseCheckUntil>0 && Environment.TickCount64>=corpseCheckUntil)
                {recentlyDefeatedLevel=null;corpseCheckUntil=0;}
                if (_netRole == NetRole.Client && recentlyDefeatedLevel!=null &&
                    SameNativeProxy(me?._level,recentlyDefeatedLevel) &&
                    IsBossLevel(Area) && IsAnonymousBossDeathGameCinematic(cine) && !HasLiveDeathScript(cine) &&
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

                var isIntro = cine != null && !cine.destroyed && (IsBossOwnedCinematic(cine) ||
                    Mobs.MobsSynchronization.MobsSynchronization.OwnsDefeatScene(cine));
                if (!isIntro)
                {
                    _watchedBossIntroCine = null;
                    _watchedBossIntroCineStartTick = 0;
                    return;
                }

                var step=(cine!.cm?.queues?.length??0,cine.cm?.curQueue?.length??0,
                    me?.cx??0,me?.cy??0);
                if (!SameNativeProxy(_watchedBossIntroCine,cine) || bossSceneStep!=step ||
                    game?.paused==true || dc.ui.Saying.Class.ALL?.length>0 || dc.ui.Answering.Class.CURRENT!=null)
                {
                    bossSceneStep=step;
                    _watchedBossIntroCine = cine;
                    _watchedBossIntroCineStartTick = Stopwatch.GetTimestamp();
                    return;
                }

                if (_watchedBossIntroCineStartTick == 0)
                    return;

                var elapsed = Stopwatch.GetElapsedTime(_watchedBossIntroCineStartTick).TotalSeconds;
                if (elapsed < BossIntroIdleSeconds)
                    return;

                _watchedBossIntroCine = null;
                _watchedBossIntroCineStartTick = 0;
                SuppressRemoteBossDeathCineState(cine);
                RestoreViewportToLocalHero();
                DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
                    "首领演出长时间没有进展，已恢复操作。",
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

            bool activatedHere=!RoomEndingActive;
            orig(e, tween);
            ObserveEnding(RoomEnding.King);
            if(activatedHere&&RoomEndingActive&&finale?.Kind==RoomEnding.King&&Area=="Throne")finale.AfterKing=true;
        }

        private void Hook__KillQueenCinem__constructor__(Hook__KillQueenCinem.orig___constructor__ orig, KillQueenCinem e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
            ObserveEnding(RoomEnding.Queen);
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
            ObserveEnding(RoomEnding.Dracula);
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
            ObserveEnding(hasKingSkin?RoomEnding.KingCollector:RoomEnding.Collector);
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
