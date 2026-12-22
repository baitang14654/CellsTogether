using System.Diagnostics;
using System.Globalization;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.h2d;
using dc.pr;
using dc.ui;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;

public class LevelExitSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    private sealed class DoorVisual
    {
        public Entity? Door;
        public string DoorKey = string.Empty;
        public Graphics? Circle;
        public bool? LastActive;
    }

    private sealed class PlayerExitState
    {
        public int UserId;
        public string DoorKey = string.Empty;
        public int DoorCx;
        public int DoorCy;
        public bool Pressed;
        public bool InsideCircle;
        public bool IsOutOfGame;
        public bool IsOnScreen;
        public long LastTick;
        /// <summary>Level this readiness was reported for; empty means unknown/legacy.</summary>
        public string LevelId = string.Empty;
    }

    private const double ExitCircleRadiusPx = 84.0;
    private const double ExitStateResendSeconds = 0.20;
    private const int MarkerColor = 0x68AD3D;
    private const int CircleColor = 0x59D5FF;
    private const double CircleAlphaIdle = 0.10;
    private const double CircleAlphaActive = 0.22;
    private const int PointerFxSuppressionKey = 188743680;

    private readonly ILogger _log;

    private readonly Dictionary<string, DoorVisual> _doorVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<int, PlayerExitState> _playerStates = new();
    private readonly HashSet<int> _activePlayerIds = new();
    private readonly HashSet<int> _activePlayerScratchIds = new();
    private readonly Dictionary<string, int> _readyPlayerCounts = new(StringComparer.Ordinal);
    private readonly List<int> _stalePlayerIds = new();
    private readonly List<string> _staleDoorVisualKeys = new();
    private readonly Dictionary<string, List<Entity>> _exitTargetsByDoorKey = new(StringComparer.Ordinal);
    private readonly List<string> _emptyExitDoorKeys = new();

    private static bool SameNativeProxy(HaxeProxyBase? a, HaxeProxyBase? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        nint pa = a.HashlinkPointer, pb = b.HashlinkPointer;
        return pa != 0 && pa == pb;
    }
    private Pointer? _exitPointer;
    private string _exitPointerDoorKey = string.Empty;

    private Level? _lastLevel;
    private string _localDoorKey = string.Empty;
    private int _localDoorCx;
    private int _localDoorCy;
    private bool _localPressed;
    // These exits are activated by a detached head or a walk-in trigger,
    // not by the body's nearest interactive door. Keep their ready state
    // across the host's two-frame rendezvous and a network round trip.
    private (Entity Door, Entity Actor, long Until)? _pendingSpecialExit;
    private bool _localInsideCircle;
    private bool _localDoorOutOfGame;
    private bool _localDoorOnScreen;
    private bool _hasLastSentState;
    private int _lastSentDoorCx;
    private int _lastSentDoorCy;
    private byte _lastSentStateFlags;
    private long _lastLocalStateSendTick;
    private bool _suppressDoorActivateHook;
    private string _transitionDoorKey = string.Empty;
    private bool _timerPausedByExit;
    private string _downedExitFollowDoorKey = string.Empty;
    private long _downedExitFollowStartedTicks;
    private const double DownedExitFollowDelaySeconds = 0.0;

    // Protocol 17 Boss Rush launch barrier (non-blocking, polled per frame by the door coordinator).
    private string _bossRushGateDoorKey = string.Empty;
    private long _bossRushGateStartTicks;
    private const double BossRushLaunchGateTimeoutSeconds = 15.0;

    /// <summary>
    /// Diagnostics for a rendezvous that never completes. The exit is a mutual "everyone at the
    /// same door" gate with no timeout by design (leaving alone would strand the other player), so
    /// when it does not resolve the game simply appears frozen at the doorway with the run timer
    /// paused. The overwhelmingly common cause is a WORLD DESYNC: the peers generated different
    /// layouts, so their exits sit at different grid coordinates and the door keys can never match.
    /// Naming that out loud is the difference between an unexplained hang and an actionable report.
    /// </summary>
    private string _exitStallDoorKey = string.Empty;
    private long _exitStallStartedTicks;
    private long _nextExitStallLogTicks;
    private const double ExitStallReportAfterSeconds = 12.0;
    private const double ExitStallReportIntervalSeconds = 10.0;

    /// <summary>Host-side monotonic id for transition decisions; 0 = none issued this session.</summary>
    private long _nextExitTransitionSequence;

    /// <summary>Highest transition sequence this peer has acted on. Rejects duplicates and replays.</summary>
    private long _lastAppliedExitTransitionSequence;
    private NetNode? _nativeExitSession;
    private (NetNode Net,NetNode.ExitTransitionCommit Commit,long Until,long Next)? _pendingNativeSeedExit;

    /// <summary>
    /// Client fallback deadline. The host owns the decision, but a client that has satisfied the
    /// rendezvous and never receives a commit must not be stranded at the door forever, so after
    /// this long it proceeds on its own and says so. This is a recovery path, not the normal one.
    /// </summary>
    private long _clientAwaitingCommitSinceTicks;
    private const double ClientTransitionCommitFallbackSeconds = 6.0;

    /// <summary>Exit/portal/boss-door entities only — avoids scanning <c>level.entities</c> every hero frame.</summary>
    private readonly List<Entity?> _exitTargetCandidates = new();

    private Level? _exitCandidatesLevel;
    private int _exitTargetCandidatesVersion;
    private Level? _nearestExitCacheLevel;
    private bool _nearestExitCacheHasValue;
    private double _nearestExitCacheHeroX = double.NaN;
    private double _nearestExitCacheHeroY = double.NaN;
    private bool _nearestExitCacheInsideCircle;
    private int _nearestExitCacheCandidatesVersion = -1;
    private Entity? _nearestExitCacheTarget;
    private bool _readyStateCacheDirty = true;
    private bool _watchedDoorCacheDirty = true;
    private bool _doorVisualRefreshDirty = true;
    private bool _exitPointerDirty = true;
    private int _cachedExpectedPlayerCount = 1;
    private string _cachedWatchedDoorKey = string.Empty;
    private int _cachedDownedSignature;
    private bool _hasCachedDownedSignature;

    private const double NearestExitCacheReuseDistancePx = 18.0;
    private const double NearestExitCacheReuseDistanceSq = NearestExitCacheReuseDistancePx * NearestExitCacheReuseDistancePx;

    internal static LevelExitSync? Active { get; private set; }
    internal bool IsTransitionInProgress => !string.IsNullOrEmpty(_transitionDoorKey);
    internal bool IsWaitingOnNativePassage(NetNode n,string map)=>
        _pendingNativeSeedExit is {} pending && pending.Net==n && pending.Commit.DestinationLevelId==map &&
        Environment.TickCount64<pending.Until;

    internal bool TryFollowPortal(Hero hero,string destination)
    {
        var list=hero._level?.entities;
        if(list==null) return false;
        for(int i=0;i<list.length;i++)
        {
            if(list.getDyn(i) is not Portal portal || portal.destroyed || ResolveExitDestinationLevelId(portal)!=destination) continue;
            TriggerExitTransition(portal,hero,null);
            return true;
        }
        return false;
    }

    public LevelExitSync(ModEntry entry)
    {
        Active=this;
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        entry.Logger.Information("\x1b[32m[[ModEntry.LevelExitSync] Initializing LevelExitSync...]\x1b[0m ");
        Hook_Exit.postUpdate += Hook_Exit_postUpdate;
        Hook_Exit.onActivate += Hook_Exit_onActivate;
        dc.en.inter.exit.Hook_FisherBarqueExit.trulyStartExitCinematic += Hook_FisherBarqueExit_trulyStartExitCinematic;
        Hook_Portal.onActivate += Hook_Portal_onActivate;
        Hook_BossRushDoor.onActivate += Hook_BossRushDoor_onActivate;
        Hook_BankEntrance.onActivate += Hook_BankEntrance_onActivate;
        Hook_ExitToRichterCastle.onActivate += Hook_ExitToRichterCastle_onActivate;
        Hook_FallToLevelTrigger.trigger += Hook_FallToLevelTrigger_trigger;
        Hook_ExitToDookuTrigger.trigger += Hook_ExitToDookuTrigger_trigger;
        Hook_ExitToDeathTrigger.trigger += Hook_ExitToDeathTrigger_trigger;
        Hook_ExitToQueenTrigger.trigger += Hook_ExitToQueenTrigger_trigger;
        Hook_TopLighthouseGetAway.onActivateHomunculus += Hook_TopLighthouseGetAway_onActivateHomunculus;
        Hook_HomonFountain.onActivateHomunculus += Hook_HomonFountain_onActivateHomunculus;
        Hook_Level.registerEntity += Hook_Level_registerEntity;
        Hook_Level.unregisterEntity += Hook_Level_unregisterEntity;
        Hook_Level.onDispose += Hook_Level_onDispose;
    }

    private void Hook_Exit_postUpdate(Hook_Exit.orig_postUpdate orig, Exit self)
    {
        orig(self);
        if (IsInteractiveDoorCircleTarget(self))
            EnsureDoorVisual(self);
    }

    private void Hook_Exit_onActivate(Hook_Exit.orig_onActivate orig, Exit self, Hero by, bool inf)
    {
        if(ModEntry.me is {} controlledHero && SameNativeProxy(by, controlledHero) && ModEntry.RecoveryBlocksManualGameplay)return;
        if (self is dc.en.inter.exit.JumpDoor ||
            self is dc.en.inter.exit.SideDoor ||
            self is dc.en.inter.exit.FisherBarqueExit)
        {
            // JumpDoor/SideDoor are non-exits; FisherBarqueExit opens a confirmation dialog first
            // and commits in Hook_FisherBarqueExit_trulyStartExitCinematic only if confirmed.
            orig(self, by, inf);
            return;
        }

        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, inf),
            target => !SafeRead(() => target.locked, false) &&
                      (target is dc.en.inter.exit.RichterCastleExit ||
                       !string.IsNullOrWhiteSpace(ResolveExitDestinationLevelId(target))));
    }

    private void Hook_FisherBarqueExit_trulyStartExitCinematic(
        dc.en.inter.exit.Hook_FisherBarqueExit.orig_trulyStartExitCinematic orig,
        dc.en.inter.exit.FisherBarqueExit self,
        Hero hero)
    {
        HandleExitTargetActivate(
            self,
            hero,
            () => orig(self, hero),
            target => !string.IsNullOrWhiteSpace(ResolveExitDestinationLevelId(target)));
    }

    private void Hook_BankEntrance_onActivate(Hook_BankEntrance.orig_onActivate orig, BankEntrance self, Hero by, bool lp)
    {
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, lp),
            target => !SafeRead(() => target.isLock, true));
    }

    private void Hook_ExitToRichterCastle_onActivate(Hook_ExitToRichterCastle.orig_onActivate orig, ExitToRichterCastle self, Hero by, bool lp)
    {
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, lp),
            target => SafeRead(() => target.canBeActivated(by), true));
    }

    private void Hook_FallToLevelTrigger_trigger(Hook_FallToLevelTrigger.orig_trigger orig, FallToLevelTrigger self, Entity by)
    {
        HandleTriggerExitActivate(self, by, () => orig(self, by));
    }

    private void Hook_ExitToDookuTrigger_trigger(Hook_ExitToDookuTrigger.orig_trigger orig, ExitToDookuTrigger self, Entity by)
    {
        HandleTriggerExitActivate(self, by, () => orig(self, by));
    }

    private void Hook_ExitToDeathTrigger_trigger(Hook_ExitToDeathTrigger.orig_trigger orig, ExitToDeathTrigger self, Entity by)
    {
        HandleTriggerExitActivate(self, by, () => orig(self, by));
    }

    private void Hook_ExitToQueenTrigger_trigger(Hook_ExitToQueenTrigger.orig_trigger orig, ExitToQueenTrigger self, Entity by)
    {
        HandleTriggerExitActivate(self, by, () => orig(self, by));
    }

    private void Hook_TopLighthouseGetAway_onActivateHomunculus(
        Hook_TopLighthouseGetAway.orig_onActivateHomunculus orig,
        TopLighthouseGetAway self,
        dc.en.Homunculus by)
    {
        HandleHomunculusExitActivate(self, by, () => orig(self, by));
    }

    private void Hook_HomonFountain_onActivateHomunculus(
        Hook_HomonFountain.orig_onActivateHomunculus orig,
        HomonFountain self,
        dc.en.Homunculus by)
    {
        HandleHomunculusExitActivate(self, by, () => orig(self, by));
    }

    private void HandleTriggerExitActivate(Entity target, Entity by, Action origTrigger)
    {
        if (_suppressDoorActivateHook || target == null)
        {
            origTrigger();
            return;
        }

        var localHero = ModEntry.me;
        if (by is not Hero hero || localHero == null || !SameNativeProxy(hero, localHero))
        {
            origTrigger();
            return;
        }

        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive || net.id <= 0)
        {
            origTrigger();
            return;
        }

        if (SafeRead(() => hero._level?.game?.hasCinematic() ?? false, false))
            return;

        if (ModEntry.Instance?.AwaitingScroll == true)
            return;

        if (!net.IsHost && IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        var targetDoorKey = BuildDoorKey(target.cx, target.cy);
        if (string.Equals(_transitionDoorKey, targetDoorKey, StringComparison.Ordinal))
            return;

        var wasReadyHere = _localPressed &&
                           string.Equals(_localDoorKey, targetDoorKey, StringComparison.Ordinal) &&
                           _localInsideCircle;
        _localDoorKey = targetDoorKey;
        _localDoorCx = target.cx;
        _localDoorCy = target.cy;
        _localDoorOutOfGame = false;
        _localDoorOnScreen = true;
        _localInsideCircle = true;
        _localPressed = true;

        UpdateLocalPlayerState(net, forceSend: true);
        if (!wasReadyHere)
            PushReachedExitMessage(net.id, target, net);

        if ((net.IsHost || AreAllPlayersReadyForDoor(_localDoorKey, net)) &&
            TryBeginCoordinatedTransition(net, target, localHero))
        {
            ApplyLocalTimerPause(false);
            TriggerExitTransition(target, localHero, origTrigger);
            return;
        }

        if (!net.IsHost)
            _pendingSpecialExit = (target, localHero, Environment.TickCount64 + 5000);

        // Hold the local client hero safely at the trigger boundary while waiting for the host's
        // EXITCOMMIT (FollowTeamExit) so pit-fall triggers cannot drop the client out of bounds.
        try
        {
            localHero.cancelVelocities();
            localHero.setPosCase(target.cx, target.cy, null, null);
        }
        catch
        {
        }
        ApplyLocalTimerPause(true);
    }

    private void HandleHomunculusExitActivate(Entity target, dc.en.Homunculus by, Action origActivate)
    {
        if (_suppressDoorActivateHook || target == null)
        {
            origActivate();
            return;
        }

        var localHero = ModEntry.me;
        var net = LobbySession.NetRef;
        if (localHero == null || net == null || !net.IsAlive || net.id <= 0)
        {
            origActivate();
            return;
        }

        if (by != null && SafeRead(() => by.attachedToHero, false))
        {
            // Homunculus still attached to hero — let vanilla play its hint line.
            origActivate();
            return;
        }

        if (ModEntry.Instance?.AwaitingScroll == true)
            return;

        if (!net.IsHost && IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        var targetDoorKey = BuildDoorKey(target.cx, target.cy);
        var wasReadyHere = _localPressed &&
                           string.Equals(_localDoorKey, targetDoorKey, StringComparison.Ordinal) &&
                           _localInsideCircle;
        _localDoorKey = targetDoorKey;
        _localDoorCx = target.cx;
        _localDoorCy = target.cy;
        _localDoorOutOfGame = false;
        _localDoorOnScreen = true;
        _localInsideCircle = true;
        _localPressed = true;

        UpdateLocalPlayerState(net, forceSend: true);
        if (!wasReadyHere)
            PushReachedExitMessage(net.id, target, net);

        if ((net.IsHost || AreAllPlayersReadyForDoor(_localDoorKey, net)) &&
            TryBeginCoordinatedTransition(net, target, localHero))
        {
            ApplyLocalTimerPause(false);
            TriggerExitTransition(target, localHero, origActivate);
            return;
        }

        if (!net.IsHost && by != null)
            _pendingSpecialExit = (target, by, Environment.TickCount64 + 5000);
        ApplyLocalTimerPause(true);
    }

    private void Hook_Portal_onActivate(Hook_Portal.orig_onActivate orig, Portal self, Hero by, bool lp)
    {
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, lp),
            target => SafeRead(() => target.visible, false));
    }

    private void Hook_BossRushDoor_onActivate(Hook_BossRushDoor.orig_onActivate orig, BossRushDoor self, Hero by, bool cine)
    {
        TryPrecommitBossRushEntranceSeed(self, by);
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, cine),
            target => !SafeRead(() => target.locked, true));
    }

    private void TryPrecommitBossRushEntranceSeed(BossRushDoor door, Hero by)
    {
        if (_suppressDoorActivateHook || door == null || by == null)
            return;

        var localHero = ModEntry.me;
        var net = LobbySession.NetRef;
        if (localHero == null || !SameNativeProxy(by, localHero) ||
            net == null || !net.IsAlive || !net.IsHost)
        {
            return;
        }

        if (SafeRead(() => door.locked, true) || !IsEntityInsideExitCircle(localHero, door))
            return;

        // Only stage a new run when entering Boss Rush from the normal world. BossRushDoor is also
        // used inside the mode for arena progression; those transitions must continue using the
        // already-running Boss Rush state instead of generating a new run seed.
        var alreadyInBossRush = SafeRead(() => localHero._level?.game?.isBossRush() ?? false, false);
        if (alreadyInBossRush)
            return;

        var bossRushType = SafeRead(() => door.bossRushType?.ToString() ?? string.Empty, string.Empty);
        if (LobbySession.PrecommitHostBossRushRunSeed(
                bossRushType,
                door.cx,
                door.cy,
                out var seed,
                out var sequence))
        {
            _log.Information(
                "[ExitSync][BossRushSeed] Host armed Boss Rush door seq={Sequence} seed={Seed} type={BossRushType} door={DoorCx}:{DoorCy}",
                sequence,
                seed,
                string.IsNullOrWhiteSpace(bossRushType) ? "unknown" : bossRushType,
                door.cx,
                door.cy);
        }
    }

    private void Hook_Level_registerEntity(Hook_Level.orig_registerEntity orig, Level self, Entity clid)
    {
        orig(self, clid);
        TryTrackExitTargetCandidate(self, clid);
    }

    private void Hook_Level_unregisterEntity(Hook_Level.orig_unregisterEntity orig, Level self, Entity clid)
    {
        orig(self, clid);
        TryUntrackExitTargetCandidate(self, clid);
    }

    private void Hook_Level_onDispose(Hook_Level.orig_onDispose orig, Level self)
    {
        var localLevel = ModEntry.me?._level;
        if (localLevel != null && SameNativeProxy(localLevel, self))
            ModEntry.PrepareRemoteKingsForLevelTransition("level-onDispose-current");

        if (_exitCandidatesLevel != null && SameNativeProxy(_exitCandidatesLevel, self))
        {
            _exitCandidatesLevel = null;
            _exitTargetCandidates.Clear();
            _exitTargetsByDoorKey.Clear();
            InvalidateExitCandidates();
        }

        orig(self);
    }

    private void HandleExitTargetActivate<T>(T target, Hero by, Action origActivate, Func<T, bool>? canCoordinate)
        where T : Entity
    {
        if(by!=null && SameNativeProxy(by, ModEntry.me) && ModEntry.RecoveryBlocksManualGameplay && !_suppressDoorActivateHook)return;
        if (_suppressDoorActivateHook)
        {
            origActivate();
            return;
        }

        if (target == null)
        {
            origActivate();
            return;
        }

        if (canCoordinate != null && !canCoordinate(target))
        {
            origActivate();
            return;
        }

        var localHero = ModEntry.me;
        if (by == null || localHero == null || !SameNativeProxy(by, localHero))
        {
            origActivate();
            return;
        }

        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive || net.id <= 0)
        {
            origActivate();
            return;
        }

        // Do not announce readiness or run the native fallback with a live reward UI.
        if (ModEntry.Instance?.AwaitingScroll==true) return;

        if (!IsEntityInsideExitCircle(localHero, target))
        {
            origActivate();
            return;
        }

        // Prevent boss arena doors from opening for clients during active boss fights.
        // Block the activation outright: falling through to origActivate() here let the
        // client transition natively and ALONE while the host kept coordinating at the door.
        if (net != null && !net.IsHost && IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        var targetDoorKey = BuildDoorKey(target.cx, target.cy);
        _localDoorKey = targetDoorKey;
        _localDoorCx = target.cx;
        _localDoorCy = target.cy;
        _localDoorOutOfGame = SafeRead(() => target.isOutOfGame, false);
        _localDoorOnScreen = SafeRead(() => target.isOnScreen, false);
        _localInsideCircle = true;
        var wasReadyHere = _localPressed &&
                           string.Equals(_localDoorKey, targetDoorKey, StringComparison.Ordinal) &&
                           _localInsideCircle;
        _localPressed = true;

        UpdateLocalPlayerState(net!, forceSend: true);
        if (!wasReadyHere)
            PushReachedExitMessage(net!.id, target, net!);

        if ((net!.IsHost || AreAllPlayersReadyForDoor(_localDoorKey, net!)) &&
            TryBeginCoordinatedTransition(net!, target, localHero))
        {
            ApplyLocalTimerPause(false);
            TriggerExitTransition(target, localHero, origActivate);
            return;
        }

        // Either a teammate is not here yet, or (on a client) the host has not committed the
        // transition. Deliberately do NOT call origActivate: letting the native activation run
        // would take this player through alone. The hero-update coordinator retries every frame
        // and performs the transition as soon as the commit lands.
        ApplyLocalTimerPause(true);
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        ModEntry.MarkPassageStage("hero:exitsync-enter");
        var hero = ModEntry.me;
        var net = LobbySession.NetRef;
        if (hero == null || net == null || !net.IsAlive || net.id <= 0)
        {
            if (_lastLevel != null || _doorVisuals.Count > 0 || _playerStates.Count > 0 || _exitPointer != null)
                ResetLevelState(null);
            ApplyLocalTimerPause(false);
            return;
        }

        var currentLevel = hero._level;
        if (!SameNativeProxy(_lastLevel, currentLevel))
            ResetLevelState(currentLevel);

        if (ConsumeIncomingExitReadyStates(net))
            MarkExitUiStateDirty();

        if (RefreshActivePlayers(net))
            MarkExitUiStateDirty();

        if (PrunePlayerStates(net.id))
            MarkExitUiStateDirty();

        PruneDoorVisuals(currentLevel);

        if (RefreshDownedSignature(net.id))
            MarkExitUiStateDirty();

        Entity? nearestTarget;
        bool insideCircle;
        if (_pendingSpecialExit is {} special && !net.IsHost && _localPressed &&
            Environment.TickCount64 <= special.Until && currentLevel != null &&
            IsTrackedExitTargetCandidate(currentLevel, special.Door) &&
            _localDoorKey == BuildDoorKey(special.Door.cx, special.Door.cy) &&
            SafeRead(() => !special.Actor.destroyed && SameNativeProxy(special.Actor._level, currentLevel) &&
                special.Actor is not dc.en.Homunculus { attachedToHero:true } &&
                IsEntityInsideExitCircle(special.Actor, special.Door), false))
        {
            nearestTarget = special.Door;
            insideCircle = true;
        }
        else
        {
            _pendingSpecialExit = null;
            nearestTarget = FindNearestExitTarget(hero, currentLevel, out insideCircle);
        }
        if (ApplyNearestExitSelection(nearestTarget, insideCircle))
            MarkExitUiStateDirty();
        if (nearestTarget != null && IsInteractiveDoorCircleTarget(nearestTarget))
            EnsureDoorVisual(nearestTarget);

        if (_localPressed && (!_localInsideCircle || string.IsNullOrEmpty(_localDoorKey)))
        {
            _localPressed = false;
            _transitionDoorKey = string.Empty;
            MarkExitUiStateDirty();
        }

        UpdateLocalPlayerState(net, forceSend: false);
        ApplyLocalTimerPause(_localPressed && _localInsideCircle);
        RefreshDoorVisuals(net);
        FollowTeamExit(hero, currentLevel, net);

        // A host-issued commit always wins over the local rendezvous evaluation.
        ConsumeExitTransitionCommits(net, hero, currentLevel);

        if (_localPressed &&
            _localInsideCircle &&
            nearestTarget != null &&
            !string.IsNullOrEmpty(_localDoorKey) &&
            !string.Equals(_transitionDoorKey, _localDoorKey, StringComparison.Ordinal) &&
            (net.IsHost || AreAllPlayersReadyForDoor(_localDoorKey, net)))
        {
            if (TryBeginCoordinatedTransition(net, nearestTarget, hero))
                TriggerExitTransition(nearestTarget, hero, null);
        }
        else
        {
            _clientAwaitingCommitSinceTicks = 0;
        }

        ReportStalledExitRendezvous(net);
        UpdateExitPointer(net);
    }

    /// <summary>
    /// Gate between "the rendezvous is satisfied" and "actually go through the door".
    /// </summary>
    /// <remarks>
    /// The host decides and publishes; the client waits for that decision. This is what makes the
    /// transition a transaction with an identity instead of two peers independently reacting to the
    /// same readiness state — which is what allowed a duplicated or replayed readiness burst to
    /// start a second transition. A connected client never falls back to an independent local
    /// transition; it re-announces readiness and waits for the authoritative host commit.
    /// </remarks>
    private bool TryBeginCoordinatedTransition(NetNode net, Entity target, Hero hero)
    {
        if (!net.IsAlive)
            return true;

        RefreshNativeExitSession(net);
        var levelId = SafeRead(() => hero._level?.map?.id?.ToString() ?? string.Empty, string.Empty);

        if (ModEntry.Instance?.HasAnyScrollActivity()==true) return false;
        if (net.IsHost)
        {
            if (ModEntry.Instance?.WaitingForPanels(net) == true || ModEntry.Instance?.WaitingForLocalPerks(net) == true) return false;
            // Only commit to something we are actually going to do. TriggerExitTransition refuses a
            // fresh Boss Rush entry until its launch gate is synchronized, and that refusal can last
            // seconds. Minting the commit first meant two failures at once: EXITCOMMIT was
            // re-published every frame for the whole hold, and the client — which has no such gate —
            // would act on it and walk through the door alone while the host stayed behind.
            if (target is BossRushDoor && !TryPassBossRushLaunchGate(target))
                return false;

            var sequence = ++_nextExitTransitionSequence;
            _lastAppliedExitTransitionSequence = sequence;
            _clientAwaitingCommitSinceTicks = 0;
            try
            {
                var destination=ResolveExitDestinationLevelId(target);
                if (target is not BossRushDoor && !string.IsNullOrEmpty(destination))
                    ModEntry.Instance?.WatchCrossing(levelId,destination);
                var source=ModEntry.CurrentNativeWorld(hero._level);
                if(!source.IsValid)return false;
                var existing=(target as Portal)?.destMap;
                var existingLayout=ModEntry.NativeLayoutFingerprint(existing);
                var fresh=existing==null && destination.Length>0 &&
                    target is not BossRushDoor;
                net.SendExitTransitionCommit(sequence,target.cx,target.cy,levelId,destination,
                    source,fresh?net.NativeWorldRecipeHighWater:-1,
                    existingLayout>0?existing?.seed:null,existingLayout);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[ExitSync] Failed to publish transition commit");
            }
            return true;
        }

        // Client: hold for the host's decision.
        if (_clientAwaitingCommitSinceTicks == 0)
        {
            _clientAwaitingCommitSinceTicks = Stopwatch.GetTimestamp();
            return false;
        }

        if (Stopwatch.GetElapsedTime(_clientAwaitingCommitSinceTicks).TotalSeconds < ClientTransitionCommitFallbackSeconds)
            return false;

        // Never let a connected client independently cross a passage just because a commit packet
        // is late. That fallback created exactly the reported "both used the passage, then ended up
        // desynced" failure: the host and client could invoke two independent native transitions.
        // Keep waiting, refresh our ready state, and let the host's transaction remain authoritative.
        _clientAwaitingCommitSinceTicks = Stopwatch.GetTimestamp();
        try { UpdateLocalPlayerState(net, forceSend: true); } catch { }
        _log.Warning(
            "[ExitSync] Still waiting for host transition commit after {Seconds:F0}s at door={DoorKey}; re-sent ready state and will not transition locally",
            ClientTransitionCommitFallbackSeconds,
            _localDoorKey);
        return false;
    }

    private void RefreshNativeExitSession(NetNode net)
    {
        if(_nativeExitSession==net)return;
        _nativeExitSession=net;
        _lastAppliedExitTransitionSequence=_nextExitTransitionSequence=0;
        _pendingNativeSeedExit=null;
    }

    /// <summary>Client: apply the host's authoritative transition decision.</summary>
    private void ConsumeExitTransitionCommits(NetNode net,Hero hero,Level? currentLevel)
    {
        if(net.IsHost || currentLevel==null)return;
        RefreshNativeExitSession(net);
        var entry=ModEntry.Instance;
        if(ModEntry.RecoveryBlocksManualGameplay || entry is { } pendingPanel && (pendingPanel.ChoosingPerk || pendingPanel.UsingCollector || pendingPanel.AwaitingScroll))return;
        long now=Environment.TickCount64;
        if(_pendingNativeSeedExit is {} stale && stale.Net!=net)_pendingNativeSeedExit=null;
        if(net.TryConsumeExitTransitionCommits(out var commits))
        {
            try
            {
                long after=System.Math.Max(_lastAppliedExitTransitionSequence,_pendingNativeSeedExit?.Commit.Sequence??0);
                foreach(var candidate in commits)
                    if(candidate.Sequence>after)
                    {
                        after=candidate.Sequence;
                        _pendingNativeSeedExit=(net,candidate,now+23500,0);
                    }
            }
            finally{NetNode.ReleaseConsumedList(commits);}
        }
        if(_pendingNativeSeedExit is not {} wait)return;
        var commit=wait.Commit;
        void Consume()
        {
            _pendingNativeSeedExit=null;
            _lastAppliedExitTransitionSequence=System.Math.Max(_lastAppliedExitTransitionSequence,commit.Sequence);
            _clientAwaitingCommitSinceTicks=0;
        }

        var local=ModEntry.CurrentNativeWorld(currentLevel);
        if(!local.IsValid)
        {
            if(now>=wait.Until){Consume();entry?.WithholdDivergentDoor(net,"source map never became ready for the door");}
            return;
        }
        if(!local.SameGrid(commit.Source))
        {
            // A catchup/observer may already have loaded the committed destination.
            // Accept only identical, freshly witnessed geometry. A matching map name
            // on its own cannot turn a delayed source packet into permission to merge.
            if(local.Map==commit.DestinationLevelId)
            {
                if(entry?.RecognizesAlreadyArrivedExit(net,local,commit.DestinationLevelId,commit.Source.Run,
                    commit.AfterRecipe,commit.ExistingDestinationSeed,commit.ExistingDestinationLayout)==true)
                {Consume();return;}
                if(now<wait.Until)return;
            }
            Consume();
            _log.Warning("[WorldSeed] Door source mismatch seq={Seq} guest={Guest} host={Host} to={Dest}",
                commit.Sequence,local.Summary(),commit.Source.Summary(),commit.DestinationLevelId);
            // A legitimate ZDoor branch separation is handled by catchup, never by
            // pretending its same biome id identifies the host's exit.
            entry?.WithholdDivergentDoor(net,"door source did not match the host");
            return;
        }

#if TOGETHER_QA
        if(ModEntry.Qa6412DeferNormalDoor(net,commit.Source.Map,commit.DestinationLevelId))
        {
            Consume();
            return;
        }
        if(Environment.GetEnvironmentVariable("QA_MAPS") is "lag" or "manual" && commit.DestinationLevelId=="StiltVillage")
        {
            _log.Information("[QA6] Simulate missed commit");
            Consume();
            return;
        }
#endif
        var target=FindExitTargetByCoordinates(currentLevel,commit.DoorCx,commit.DoorCy,
            commit.DestinationLevelId.Length>0?commit.DestinationLevelId:null,
            commit.ExistingDestinationSeed,commit.ExistingDestinationLayout);
        if(target==null || (commit.DestinationLevelId.Length>0 && ResolveExitDestinationLevelId(target)!=commit.DestinationLevelId))
        {
            Consume();
            _log.Warning("[WorldSeed] Matching host map cannot resolve its committed exit {X},{Y} to {Dest}",
                commit.DoorCx,commit.DoorCy,commit.DestinationLevelId);
            entry?.WithholdDivergentDoor(net,"the exact host exit is missing on the client");
            return;
        }

        if(commit.ExistingDestinationSeed is int expected)
        {
            if(target is not Portal p || p.destMap?.seed!=expected ||
                ModEntry.NativeLayoutFingerprint(p.destMap)!=commit.ExistingDestinationLayout)
            {
                Consume();
                entry?.WithholdDivergentDoor(net,"prebuilt portal destination map differs");
                return;
            }
        }
        else if(target is HomonFountain or TopLighthouseGetAway)
        {
            // Credits still belong to the old run. Carry the serial fence through
            // User.newGame and wait there under the new run id.
            entry?.ReserveVictoryDoor(net,commit.AfterRecipe);
        }
        else if(commit.AfterRecipe>=0 && entry?.TryReserveNativeDoorRecipe(net,commit.Source.Run,commit.DestinationLevelId,commit.AfterRecipe)!=true)
        {
            if(now>=wait.Until)
            {
                Consume();
                entry?.WithholdDivergentDoor(net,$"authoritative destination {commit.DestinationLevelId} did not arrive");
                return;
            }
            if(now>=wait.Next)
            {
                if(wait.Next==0)
                {
                    _log.Information("[WorldSeed] Door {Map} verified; waiting for fresh host recipe to {Dest} after={After}",
                        local.Summary(),commit.DestinationLevelId,commit.AfterRecipe);
                    MultiplayerUI.PushSystemMessage("正在校验房主下一关地图…",3.0,1.0);
                }
                _pendingNativeSeedExit=(net,commit,wait.Until,now+1000);
                net.RequestNativeWorldRecipe(commit.DestinationLevelId);
            }
            return;
        }

        Consume();
        _log.Information("[ExitSync] Applying host transition commit seq={Sequence} door={DoorCx}:{DoorCy} to={Dest}",
            commit.Sequence,commit.DoorCx,commit.DoorCy,commit.DestinationLevelId);
        if(target is not (Portal or HomonFountain or TopLighthouseGetAway) && commit.DestinationLevelId.Length>0)
        {
            net.RequestLevelSeed(commit.DestinationLevelId);
            net.RequestLevelGraph(commit.DestinationLevelId);
        }
        TriggerExitTransition(target,hero,null);
    }

    /// <summary>Destination level id of an exit, for cross-peer validation. Empty when unknown.</summary>
    internal static string ResolveExitDestinationLevelId(Entity? target)
    {
        if (target is Portal portal)
            return SafeRead(() => portal.destMap?.id?.ToString() ?? string.Empty, string.Empty);
        if (target is BankEntrance)
            return "Bank";
        if (target is ExitToRichterCastle)
            return "RichterCastle";
        if (target is FallToLevelTrigger fallTrigger)
            return SafeRead(() => fallTrigger.levelId?.ToString() ?? string.Empty, string.Empty);
        if (target is ExitToDookuTrigger)
            return "DookuArena";
        if (target is ExitToDeathTrigger)
            return "DeathArena";
        if (target is ExitToQueenTrigger queenTrigger)
            return SafeRead(() => queenTrigger.levelId?.ToString() ?? string.Empty, string.Empty);
        if (target is TopLighthouseGetAway)
            return "PrisonStart";
        if (target is HomonFountain)
            return "PrisonStart";
        if (target is dc.en.inter.exit.RichterCastleExit richterExit)
        {
            var explicitDest = SafeRead(() => richterExit.destLevel?.ToString() ?? string.Empty, string.Empty);
            return string.IsNullOrWhiteSpace(explicitDest) ? "DookuCastle" : explicitDest;
        }
        if (target is Exit exit)
            return SafeRead(() => exit.destLevel?.ToString() ?? string.Empty, string.Empty);

        return string.Empty;
    }

    /// <summary>
    /// Emits a rate-limited explanation when the local player has been waiting at an exit far
    /// longer than a teammate could plausibly take to walk over. Reports every peer's door key so a
    /// coordinate mismatch (i.e. divergent world generation) is immediately visible in the log.
    /// </summary>
    private void ReportStalledExitRendezvous(NetNode net)
    {
        var waiting = _localPressed &&
                      _localInsideCircle &&
                      !string.IsNullOrEmpty(_localDoorKey) &&
                      !string.Equals(_transitionDoorKey, _localDoorKey, StringComparison.Ordinal);

        if (!waiting)
        {
            _exitStallDoorKey = string.Empty;
            _exitStallStartedTicks = 0;
            _nextExitStallLogTicks = 0;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (!string.Equals(_exitStallDoorKey, _localDoorKey, StringComparison.Ordinal))
        {
            _exitStallDoorKey = _localDoorKey;
            _exitStallStartedTicks = now;
            _nextExitStallLogTicks = 0;
            return;
        }

        if (Stopwatch.GetElapsedTime(_exitStallStartedTicks).TotalSeconds < ExitStallReportAfterSeconds)
            return;
        if (_nextExitStallLogTicks != 0 && now < _nextExitStallLogTicks)
            return;

        _nextExitStallLogTicks = now + (long)(Stopwatch.Frequency * ExitStallReportIntervalSeconds);

        var builder = new System.Text.StringBuilder();
        foreach (var state in _playerStates.Values)
        {
            if (state == null || state.UserId <= 0)
                continue;
            if (builder.Length > 0)
                builder.Append(", ");
            builder.Append(CultureInfo.InvariantCulture, $"#{state.UserId}");
            builder.Append(state.Pressed && state.InsideCircle ? "@" : "~");
            builder.Append(string.IsNullOrEmpty(state.DoorKey) ? "none" : state.DoorKey);
            if (!string.IsNullOrEmpty(state.LevelId))
                builder.Append(CultureInfo.InvariantCulture, $"[{state.LevelId}]");
        }

        _log.Warning(
            "[ExitSync] Exit rendezvous stalled for {Seconds:F0}s at door={DoorKey} level={LevelId} expected={Expected} peers=[{Peers}]. " +
            "Door keys that never match usually mean the players generated different worlds.",
            Stopwatch.GetElapsedTime(_exitStallStartedTicks).TotalSeconds,
            _localDoorKey,
            SafeRead(() => ModEntry.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty),
            _cachedExpectedPlayerCount,
            builder.ToString());

        MultiplayerUI.PushSystemMessage(
            Localize("Still waiting for your friend at this exit."),
            5.0,
            1.0);
    }


    private void FollowTeamExit(Hero hero, Level? level, NetNode net)
    {
        if (hero == null || level == null || net == null || !net.IsAlive)
            return;
        if (!net.IsHost || IsInBossFight() || !string.IsNullOrEmpty(_transitionDoorKey) || (_localPressed && _localInsideCircle))
        {
            _downedExitFollowDoorKey = string.Empty;
            _downedExitFollowStartedTicks = 0;
            return;
        }

        string candidateKey = string.Empty;
        foreach (var state in _playerStates.Values)
        {
            if (state == null || state.UserId <= 0)
                continue;
            if (!state.Pressed || !state.InsideCircle || string.IsNullOrWhiteSpace(state.DoorKey))
                continue;
            if (IsPlayerDownedForExit(state.UserId, net.id))
                continue;
            if (state.UserId == net.id || ModEntry.Instance?.IsKnownPeerWorldDivergent(net,state.UserId)==true) continue;
            candidateKey = state.DoorKey;
            break;
        }

        if (string.IsNullOrWhiteSpace(candidateKey))
        {
            _downedExitFollowDoorKey = string.Empty;
            _downedExitFollowStartedTicks = 0;
            return;
        }

        var target = FindExitTargetByDoorKey(level, candidateKey);
        if (target == null)
            return;

        if (!string.Equals(_downedExitFollowDoorKey, candidateKey, StringComparison.Ordinal))
        {
            _downedExitFollowDoorKey = candidateKey;
            _downedExitFollowStartedTicks = Stopwatch.GetTimestamp();
            MultiplayerUI.PushSystemMessage(
                "队友已进入出口，全队传送中…",
                6.0,
                1.0);
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(_downedExitFollowStartedTicks).TotalSeconds;
        if (elapsed < DownedExitFollowDelaySeconds)
            return;

        try
        {
            // Downed follow still belongs to the same host-authored EXITCOMMIT transaction. The
            // previous timer path invoked the native door directly on every peer and could send a
            // downed client into an independently generated destination. Clients now wait; only
            // the host can authorize and activate this transition.
            if (TryBeginCoordinatedTransition(net, target, hero))
            {
                TriggerExitTransition(target, hero, null);
                _downedExitFollowStartedTicks = 0;
            }
        }
        catch (Exception ex)
        {
            _log.Warning("[ExitSync] Delayed downed-player exit follow failed: {Message}", ex.Message);
        }
    }

    private void TriggerExitTransition(Entity target, Hero hero, Action? origActivate)
    {
        if (target == null || hero == null)
            return;

        // Protocol 17 Boss Rush barrier: never begin a fresh Boss Rush native load until the launch
        // is synchronized (client holds the authoritative host seed; host has the client's RUNQUEUED).
        // Returning here without setting _transitionDoorKey lets the door coordinator re-poll on the
        // next hero frame, so no game/main thread is ever blocked while waiting.
        if (target is BossRushDoor && !TryPassBossRushLaunchGate(target))
            return;



        _transitionDoorKey = BuildDoorKey(target.cx, target.cy);
        if (target is HomonFountain or TopLighthouseGetAway)
            GameDataSync.NoteGuestVictoryExit(LobbySession.NetRef, hero._level?.game?.user);

        // Arm the level-boundary fence for the whole transition: from this activation until the new
        // level's registry commit, mob sync applies nothing and sends nothing. Every consumer of
        // this fence was already implemented and checked, but nothing ever armed it, so in-flight
        // packets for the level being torn down kept mutating mobs during the load — the source of
        // stale old-level state bleeding into the next biome. The commit
        // (ClearSyncQuiesceAfterRebuild) reopens it, and it also self-expires so a transition that
        // never completes cannot leave sync disabled forever.
        DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();

        ModEntry.Instance?.PrepareDownedExit(hero);
        ModEntry.PrepareRemoteKingsForLevelTransition(
            string.Create(
                CultureInfo.InvariantCulture,
                $"exit-activate:{target.GetType().Name}:{_transitionDoorKey}"));
        _suppressDoorActivateHook = true;
        try
        {
            if (origActivate != null)
                origActivate();
            else
                InvokeExitTargetActivate(target, hero);
        }
        catch (Exception ex)
        {
            ModEntry.FinishRemoteKingLevelTransition();
            ModEntry.Instance?.CancelDownedExit();
            _log.Warning("[ExitSync] Failed to trigger level exit transition: {Message}", ex.Message);
            _transitionDoorKey = string.Empty;
        }
        finally
        {
            _suppressDoorActivateHook = false;
        }
    }

    private static void InvokeExitTargetActivate(Entity target, Hero hero)
    {
        // A peer following a committed team exit (or host following a teammate via FollowTeamExit)
        // may be across the biome, mid-air, or facing a client-side locked gate. Teleport cleanly
        // to the exit cell first so ExitLevelStairs / ExitLevelWalk / ExitLevelBarque never gets
        // stuck trying to heroWalkUntil across walls/pits or failing grounded activation checks.
        try
        {
            hero.cancelMainSkills(null);
            hero.cancelVelocities();
            if (!IsEntityInsideExitCircle(hero, target) || target is Portal || target is Exit || target is BankEntrance || target is ExitToRichterCastle || target is BossRushDoor)
            {
                hero.setPosCase(target.cx, target.cy, null, null);
                hero.yr = 1.0;
            }
        }
        catch
        {
        }

        if (target is Portal portal && (portal.destMap?.id?.ToString()=="Challenge" ||
            hero._level?.map?.id?.ToString()=="Challenge"))
        {
            if(!portal.visible) portal.show();
            portal.onActivate(hero,false);
            return;
        }
        if (target is FallToLevelTrigger fallTrigger)
        {
            fallTrigger.used = false;
            fallTrigger.trigger(hero);
            return;
        }
        if (target is ExitToDookuTrigger dookuTrigger)
        {
            dookuTrigger.used = false;
            dookuTrigger.trigger(hero);
            return;
        }
        if (target is ExitToDeathTrigger deathTrigger)
        {
            deathTrigger.used = false;
            deathTrigger.trigger(hero);
            return;
        }
        if (target is ExitToQueenTrigger queenTrigger)
        {
            queenTrigger.used = false;
            queenTrigger.trigger(hero);
            return;
        }
        if (target is TopLighthouseGetAway)
        {
            EnsureDetachedHomunculusForExit(hero, target);
            _ = new dc.cine.LighthousePipeExit();
            return;
        }
        if (target is HomonFountain)
        {
            EnsureDetachedHomunculusForExit(hero, target);
            _ = new dc.cine.HomunculusFountainExit();
            return;
        }
        if (target is dc.en.inter.exit.FisherBarqueExit barque)
        {
            if (SafeRead(() => barque.locked, false))
                try { barque.locked = false; } catch { }
            barque.trulyStartExitCinematic(hero);
            return;
        }
        if (target is dc.en.inter.exit.RockDoorWithCultistStatues cultistDoor)
        {
            if (SafeRead(() => cultistDoor.locked, false))
            {
                try { cultistDoor.openWithoutCine(); } catch { }
                try { cultistDoor.locked = false; } catch { }
            }
            cultistDoor.onActivate(hero, false);
            return;
        }
        if (target is Exit exit)
        {
            if (SafeRead(() => exit.locked, false))
                try { exit.locked = false; } catch { }
            exit.onActivate(hero, false);
            if (SafeRead(() => hero._level?.game?.curCine == null, false))
            {
                try { exit.startExitCinematic(hero); } catch { }
            }
            return;
        }
        if (target is BankEntrance bank)
        {
            if (SafeRead(() => bank.isLock, false))
                try { bank.isLock = false; } catch { }
            bank.onActivate(hero, false);
            return;
        }
        if (target is dc.en.Interactive interactive)
            interactive.onActivate(hero, false);
    }

    private static void EnsureDetachedHomunculusForExit(Hero hero, Entity target)
    {
        var level = hero?._level;
        if (level == null)
            return;

        dc.en.Homunculus? head = null;
        try
        {
            var ents = level.entities;
            for (var i = 0; ents != null && i < ents.length; i++)
            {
                if (ents.getDyn(i) is dc.en.Homunculus existing && !existing.destroyed)
                {
                    head = existing;
                    break;
                }
            }
        }
        catch
        {
        }

        if (head == null)
        {
            try
            {
                var cx = target?.cx ?? hero!.cx;
                var cy = target?.cy ?? hero!.cy;
                var spawned = new dc.en.Homunculus(level, cx, cy, false, false, null);
                spawned.init();
                head = spawned;
            }
            catch
            {
            }
        }

        if (head != null)
        {
            try
            {
                if (head.attachedToHero)
                    head.detachFromHero();
            }
            catch
            {
            }

            try
            {
                if (target != null)
                    head.setPosCase(target.cx, target.cy, null, null);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Non-blocking gate for a fresh Boss Rush entry. Returns true when the authoritative launch is
    /// synchronized and this peer may invoke the native loader. While it returns false the door
    /// coordinator simply retries next frame; after a bounded timeout it cancels the launch cleanly
    /// (never falling back to a locally generated Boss Rush).
    /// </summary>
    private bool TryPassBossRushLaunchGate(Entity target)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return true;

        // Internal Boss Rush arena progression reuses the running run; only a fresh entry from the
        // normal world is gated (mirrors TryPrecommitBossRushEntranceSeed).
        var alreadyInBossRush = SafeRead(() => ModEntry.me?._level?.game?.isBossRush() ?? false, false);
        if (alreadyInBossRush)
        {
            ClearBossRushGate();
            return true;
        }

        if (LobbySession.TryBeginLocalBossRushLoad(out var reason))
        {
            // Validate the real, runtime-sourced Boss Rush variant (this door's bossRushType) against
            // the authoritative host Route before the client invokes the native loader. A mismatch is
            // a genuine divergence (different Boss Rush entry) and is surfaced in the logs.
            if (!net.IsHost)
            {
                var localVariant = SafeRead(() => (target as BossRushDoor)?.bossRushType?.ToString() ?? string.Empty, string.Empty);
                LobbySession.ValidateClientBossRushVariant(localVariant);
            }
            if (!string.IsNullOrEmpty(_bossRushGateDoorKey))
                BossSyncDiag.Trace("launch gate cleared role={Role} door={Door}", BossSyncDiag.Role(net), _bossRushGateDoorKey);
            ClearBossRushGate();
            return true;
        }

        var key = BuildDoorKey(target.cx, target.cy);
        if (!string.Equals(_bossRushGateDoorKey, key, StringComparison.Ordinal))
        {
            _bossRushGateDoorKey = key;
            _bossRushGateStartTicks = Stopwatch.GetTimestamp();
            BossSyncDiag.Trace(
                "launch gate hold role={Role} door={Door} reason={Reason}",
                BossSyncDiag.Role(net),
                key,
                reason);
            return false;
        }

        if (Stopwatch.GetElapsedTime(_bossRushGateStartTicks).TotalSeconds >= BossRushLaunchGateTimeoutSeconds)
        {
            ClearBossRushGate();
            _localPressed = false;
            _transitionDoorKey = string.Empty;
            BossSyncDiag.Warn(
                "launch gate TIMEOUT role={Role} door={Door} reason={Reason}",
                BossSyncDiag.Role(net),
                key,
                reason);
            LobbySession.CancelBossRushLaunchGate($"boss rush launch sync timed out ({reason})");
            MultiplayerUI.PushSystemMessage(
                Localize("Boss Rush could not synchronize with your friend. Approach the door again to retry."),
                7.0,
                1.0);
        }

        return false;
    }

    private void ClearBossRushGate()
    {
        _bossRushGateDoorKey = string.Empty;
        _bossRushGateStartTicks = 0;
    }

    private bool ConsumeIncomingExitReadyStates(NetNode net)
    {
        if (!net.TryConsumeExitReadyStates(out var states))
            return false;

        try
        {
            var currentLevel = ModEntry.me?._level ?? _lastLevel;
            var localId = net.id;
            var anyChanged = false;
            for (int i = 0; i < states.Count; i++)
            {
                var state = states[i];
                if (state.UserId <= 0 || state.UserId == localId)
                    continue;

                var wasReady = _playerStates.TryGetValue(state.UserId, out var prev) &&
                               prev.Pressed &&
                               prev.InsideCircle &&
                               prev.DoorCx == state.DoorCx &&
                               prev.DoorCy == state.DoorCy;
                var isReady = state.Pressed && state.InsideCircle;

                // Level boundary: a door key is only meaningful inside the level it came from.
                // A peer that has already moved on (or has not arrived yet) must not be counted as
                // "ready at this door" just because the grid coordinates happen to collide.
                var reportedLevelId = state.LevelId ?? string.Empty;
                var localLevelId = SafeRead(() => currentLevel?.map?.id?.ToString() ?? string.Empty, string.Empty);
                if (reportedLevelId.Length > 0 &&
                    localLevelId.Length > 0 &&
                    !string.Equals(reportedLevelId, localLevelId, StringComparison.Ordinal))
                {
                    // Record presence (so the player still counts as connected) but never as ready.
                    var otherLevelState = GetOrCreatePlayerState(state.UserId);
                    anyChanged |= ApplyPlayerState(
                        otherLevelState,
                        string.Empty,
                        0,
                        0,
                        pressed: false,
                        insideCircle: false,
                        state.IsOutOfGame,
                        state.IsOnScreen);
                    otherLevelState.LevelId = reportedLevelId;
                    otherLevelState.LastTick = Stopwatch.GetTimestamp();
                    continue;
                }

                var trackedState = GetOrCreatePlayerState(state.UserId);
                anyChanged |= ApplyPlayerState(
                    trackedState,
                    BuildDoorKey(state.DoorCx, state.DoorCy),
                    state.DoorCx,
                    state.DoorCy,
                    state.Pressed,
                    state.InsideCircle,
                    state.IsOutOfGame,
                    state.IsOnScreen);
                trackedState.LevelId = reportedLevelId;
                trackedState.LastTick = Stopwatch.GetTimestamp();

                if (!wasReady && isReady)
                {
                    var target = FindExitTargetByCoordinates(currentLevel, state.DoorCx, state.DoorCy);
                    PushReachedExitMessage(state.UserId, target, net);
                }
            }

            return anyChanged;
        }
        finally
        {
            NetNode.ReleaseConsumedList(states);
        }
    }

    private bool RefreshActivePlayers(NetNode net)
    {
        _activePlayerScratchIds.Clear();
        if (net.id > 0)
            _activePlayerScratchIds.Add(net.id);

        net.CopyRemoteUserIdsTo(_activePlayerScratchIds);

        for (int i = 0; i < ModEntry.clientIds.Length; i++)
        {
            var id = ModEntry.clientIds[i];
            if (id > 0)
                _activePlayerScratchIds.Add(id);
        }

        if (_activePlayerIds.SetEquals(_activePlayerScratchIds))
            return false;

        _activePlayerIds.Clear();
        _activePlayerIds.UnionWith(_activePlayerScratchIds);
        return true;
    }

    private bool PrunePlayerStates(int localId)
    {
        if (_playerStates.Count == 0)
            return false;

        _stalePlayerIds.Clear();
        foreach (var pair in _playerStates)
        {
            if (pair.Key == localId)
                continue;
            if (_activePlayerIds.Contains(pair.Key))
                continue;
            _stalePlayerIds.Add(pair.Key);
        }

        if (_stalePlayerIds.Count == 0)
            return false;

        for (int i = 0; i < _stalePlayerIds.Count; i++)
            _playerStates.Remove(_stalePlayerIds[i]);

        return true;
    }

    private void UpdateLocalPlayerState(NetNode net, bool forceSend)
    {
        var localId = net.id;
        if (localId <= 0)
            return;

        var trackedState = GetOrCreatePlayerState(localId);
        var localStateChanged = ApplyPlayerState(
            trackedState,
            _localDoorKey,
            _localDoorCx,
            _localDoorCy,
            _localPressed,
            _localInsideCircle,
            _localDoorOutOfGame,
            _localDoorOnScreen);
        trackedState.LastTick = Stopwatch.GetTimestamp();
        if (localStateChanged)
            MarkExitUiStateDirty();

        var now = Stopwatch.GetTimestamp();
        var resendTicks = (long)(Stopwatch.Frequency * ExitStateResendSeconds);
        var stateFlags = BuildLocalStateFlags();
        var changed = !_hasLastSentState ||
                      _lastSentDoorCx != _localDoorCx ||
                      _lastSentDoorCy != _localDoorCy ||
                      _lastSentStateFlags != stateFlags;
        var timedOut = _lastLocalStateSendTick == 0 || now - _lastLocalStateSendTick >= resendTicks;
        if (!forceSend && !changed && !timedOut)
            return;

        net.SendExitReady(
            _localDoorCx,
            _localDoorCy,
            _localPressed,
            _localInsideCircle,
            _localDoorOutOfGame,
            _localDoorOnScreen,
            SafeRead(() => ModEntry.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty));
        _hasLastSentState = true;
        _lastSentDoorCx = _localDoorCx;
        _lastSentDoorCy = _localDoorCy;
        _lastSentStateFlags = stateFlags;
        _lastLocalStateSendTick = now;
    }

    private bool AreAllPlayersReadyForDoor(string doorKey, NetNode net)
    {
        if (string.IsNullOrWhiteSpace(doorKey))
            return false;

        EnsureReadyStateCache(net);
        var expected = _cachedExpectedPlayerCount;
        if (expected <= 1)
            return true;

        _readyPlayerCounts.TryGetValue(doorKey, out var ready);
        return ready >= expected;
    }

    private int ComputeExpectedPlayerCount(NetNode net)
    {
        var localId = net.id;
        var expected = 0;

        foreach (var userId in _activePlayerIds)
        {
            if (userId <= 0)
                continue;
            if (IsPlayerDownedForExit(userId, localId))
                continue;
            expected++;
        }

        var aliveStates = 0;
        foreach (var state in _playerStates.Values)
        {
            if (state.UserId <= 0)
                continue;
            if (IsPlayerDownedForExit(state.UserId, localId))
                continue;
            aliveStates++;
        }
        if (aliveStates > expected)
            expected = aliveStates;

        if (net.IsHost)
        {
            var hostExpected = 1 + NetNode.ConnectedClientCount;
            if (localId > 0 && IsPlayerDownedForExit(localId, localId))
                hostExpected--;

            foreach (var userId in _activePlayerIds)
            {
                if (userId <= 0 || userId == localId)
                    continue;
                if (IsPlayerDownedForExit(userId, localId))
                    hostExpected--;
            }

            if (hostExpected < 0)
                hostExpected = 0;
            if (hostExpected > expected)
                expected = hostExpected;
        }

        if (expected <= 0 && localId > 0 && !IsPlayerDownedForExit(localId, localId))
            expected = 1;

        return System.Math.Max(1, expected);
    }

    private static bool IsPlayerDownedForExit(int userId, int localId)
    {
        if (userId <= 0)
            return false;

        if (localId > 0 && userId == localId)
            return ModEntry.IsLocalPlayerDowned();

        return ModEntry.IsRemotePlayerDowned(userId);
    }

    private void PushReachedExitMessage(int userId, Entity? target, NetNode net)
    {
        var playerName = ResolveUserDisplayName(userId, net);
        var destination = ResolveExitDestinationName(target);
        MultiplayerUI.PushSystemMessage(FormatLocalized("{0} reached the exit to {1}", playerName, destination));
    }

    private static string ResolveExitDestinationName(Entity? target)
    {
        if (target == null)
            return Localize("next area");

        if (target is Exit exit)
        {
            var byFunc = SafeRead(() => exit.getDestName()?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byFunc))
                return byFunc.Trim();

            var byField = SafeRead(() => exit.destName?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byField))
                return byField.Trim();

            var byLevel = SafeRead(() => exit.destLevel?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byLevel))
                return byLevel.Trim();
        }

        if (target is Portal portal)
        {
            var mapId = SafeRead(() => portal.destMap?.id?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(mapId))
                return mapId.Trim();
        }

        if (target is BankEntrance)
            return Localize("Bank");
        if (target is ExitToRichterCastle)
            return Localize("RichterCastle");
        if (target is FallToLevelTrigger or ExitToDookuTrigger or ExitToDeathTrigger or ExitToQueenTrigger or TopLighthouseGetAway or HomonFountain)
        {
            var dest = ResolveExitDestinationLevelId(target);
            if (!string.IsNullOrWhiteSpace(dest))
                return dest;
        }

        if (target is BossRushDoor bossDoor)
        {
            var type = SafeRead(() => bossDoor.bossRushType?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(type))
                return type.Trim();
            return Localize("Boss Rush");
        }

        return Localize("next area");
    }

    private static string ResolveUserDisplayName(int userId, NetNode net)
    {
        if (userId <= 0)
            return Localize("Guest");

        if (net.id > 0 && userId == net.id)
            return string.IsNullOrWhiteSpace(LobbySession.Username) ? Localize("Guest") : LobbySession.Username.Trim();

        if (net.TryGetRemoteUsername(userId, out var username))
        {
            var name = username?.Trim();
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }

        if (userId == 1 && !string.IsNullOrWhiteSpace(LobbySession.RemoteUsername))
            return LobbySession.RemoteUsername.Trim();

        return FormatLocalized("Player {0}", userId);
    }

    private static string Localize(string value)
    {
        try
        {
            var localized = Lang.Class.t.get(value.AsHaxeString(), null)?.ToString();
            if (!string.IsNullOrWhiteSpace(localized))
                return localized;
        }
        catch
        {
        }

        return value;
    }

    private static string FormatLocalized(string format, params object[] args)
    {
        var localizedFormat = Localize(format);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, localizedFormat, args);
        }
        catch
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }
    }

    private static string BuildDoorKey(int cx, int cy)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{cx}:{cy}");
    }

    private static bool TryParseDoorKey(string key, out int cx, out int cy)
    {
        cx = 0;
        cy = 0;
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var sep = key.IndexOf(':');
        if (sep <= 0 || sep >= key.Length - 1)
            return false;

        return int.TryParse(key.AsSpan(0, sep), NumberStyles.Integer, CultureInfo.InvariantCulture, out cx) &&
               int.TryParse(key.AsSpan(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out cy);
    }

    private Entity? FindExitTargetByDoorKey(Level? level, string key)
    {
        if (level == null || string.IsNullOrWhiteSpace(key))
            return null;

        if (!TryParseDoorKey(key, out var cx, out var cy))
            return null;
        return FindExitTargetByCoordinates(level, cx, cy);
    }

    private Entity? FindExitTargetByCoordinates(
        Level? level,
        int cx,
        int cy,
        string? requiredDestination = null,
        int? expectedPortalSeed = null,
        ulong expectedPortalLayout = 0)
    {
        if (level == null)
            return null;

        EnsureExitTargetCandidates(level);
        var key = BuildDoorKey(cx, cy);
        var matched = new List<Entity>();

        void ConsiderCandidate(Entity entity)
        {
            for (int m = 0; m < matched.Count; m++)
                if (SameNativeProxy(matched[m], entity))
                    return;
            matched.Add(entity);
        }

        if (_exitTargetsByDoorKey.TryGetValue(key, out var bucket))
        {
            for (int i = bucket.Count - 1; i >= 0; i--)
            {
                var direct = bucket[i];
                if (IsTrackedExitTargetCandidate(level, direct) && direct.cx == cx && direct.cy == cy)
                {
                    ConsiderCandidate(direct);
                    continue;
                }

                bucket.RemoveAt(i);
            }

            if (bucket.Count == 0)
                _exitTargetsByDoorKey.Remove(key);
        }

        var removedCandidates = 0;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            var entity = _exitTargetCandidates[i];
            if (!IsTrackedExitTargetCandidate(level, entity))
            {
                UnindexExitTargetCandidate(entity);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            if (entity!.cx == cx && entity.cy == cy)
            {
                IndexExitTargetCandidate(entity);
                ConsiderCandidate(entity);
            }
        }

        if (removedCandidates > 0)
            InvalidateExitCandidates();

        if (matched.Count == 0)
            return null;

        if (matched.Count == 1 && string.IsNullOrEmpty(requiredDestination) && !expectedPortalSeed.HasValue)
            return matched[0];

        var infos = new List<ExitCandidateInfo>(matched.Count);
        for (int i = 0; i < matched.Count; i++)
        {
            var e = matched[i];
            var portal = e as Portal;
            var destMap = portal != null ? SafeRead(() => portal.destMap, null) : null;
            infos.Add(new ExitCandidateInfo(
                i,
                ResolveExitDestinationLevelId(e),
                IsAvailableExitTarget(e),
                IsInteractiveDoorCircleTarget(e),
                portal != null,
                destMap != null ? SafeRead(() => (int?)destMap.seed, null) : null,
                destMap != null ? ModEntry.NativeLayoutFingerprint(destMap) : 0UL));
        }

        var chosen = ExitCandidateSelection.SelectIndex(infos, requiredDestination, expectedPortalSeed, expectedPortalLayout);
        if (chosen >= 0)
            return matched[chosen];

        // When no candidate satisfies an optional destination/portal filter, return the best
        // unfiltered candidate at (cx, cy) so callers preserve their explicit mismatch diagnostics.
        if (!string.IsNullOrEmpty(requiredDestination) || expectedPortalSeed.HasValue)
        {
            var fallback = ExitCandidateSelection.SelectIndex(infos);
            if (fallback >= 0)
                return matched[fallback];
        }

        return null;
    }

    private static bool IsInteractiveDoorCircleTarget(Entity? entity)
    {
        if (entity == null)
            return false;
        if (entity is dc.en.inter.exit.JumpDoor || entity is dc.en.inter.exit.SideDoor)
            return false;
        if (entity is Exit exit)
            return exit is dc.en.inter.exit.RichterCastleExit ||
                   !string.IsNullOrWhiteSpace(ResolveExitDestinationLevelId(exit));
        return entity is Portal || entity is BossRushDoor || entity is BankEntrance || entity is ExitToRichterCastle;
    }

    private static bool IsSupportedExitTarget(Entity? entity)
    {
        if (entity == null)
            return false;
        if (entity is dc.en.inter.exit.JumpDoor || entity is dc.en.inter.exit.SideDoor)
            return false;
        if (entity is Exit exit)
            return exit is dc.en.inter.exit.RichterCastleExit ||
                   !string.IsNullOrWhiteSpace(ResolveExitDestinationLevelId(exit));

        return entity is Portal ||
               entity is BossRushDoor ||
               entity is BankEntrance ||
               entity is ExitToRichterCastle ||
               entity is FallToLevelTrigger ||
               entity is ExitToDookuTrigger ||
               entity is ExitToDeathTrigger ||
               entity is ExitToQueenTrigger ||
               entity is TopLighthouseGetAway ||
               entity is HomonFountain;
    }

    private static bool IsAvailableExitTarget(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return false;

        // Walk-in trigger zones and homunculus exits are indexed for commit/follow lookup,
        // but must not steal the interactive door circle / proximity selection from real doors.
        if (entity is FallToLevelTrigger ||
            entity is ExitToDookuTrigger ||
            entity is ExitToDeathTrigger ||
            entity is ExitToQueenTrigger ||
            entity is TopLighthouseGetAway ||
            entity is HomonFountain)
        {
            return false;
        }

        if (!SafeRead(() => entity!.visible, true))
            return false;
        if (entity is BossRushDoor bossDoor && SafeRead(() => bossDoor.locked, false))
            return false;
        if (entity is BankEntrance bank && SafeRead(() => bank.isLock, false))
            return false;
        if (entity is Exit exit && SafeRead(() => exit.locked, false))
            return false;
        
        // Prevent boss arena doors from being available for clients during active boss fights
        var net = LobbySession.NetRef;
        if (net != null && !net.IsHost && IsInBossFight())
            return false;
            
        return true;
    }

    private static bool IsInBossFight()
    {
        try
        {
            var hero = ModEntry.me;
            if (hero == null || hero._level == null)
                return false;
            
            var level = hero._level;
            var boss = level.boss;
            if (boss != null && !boss.destroyed && boss.life > 0)
                return true;
            
            // The old level-id fallback kept this true for the whole boss level — including
            // after the kill — which permanently disabled the client's exit door and made the
            // activate hook fall through to an uncoordinated native transition (one player
            // forwards, one stuck). Use the live tracked boss registry instead: it goes false
            // the moment the encounter actually ends and also covers Boss Rush duo clones.
            return DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
        }
        catch
        {
        }
        return false;
    }

    private DoorVisual EnsureDoorVisual(Entity target)
    {
        var key = BuildDoorKey(target.cx, target.cy);
        if (_doorVisuals.TryGetValue(key, out var existing))
        {
            existing.Door = target;
            existing.DoorKey = key;
            return existing;
        }

        var visual = new DoorVisual
        {
            Door = target,
            DoorKey = key
        };

        var parent = target.spr;
        if (parent != null)
        {
            try
            {
                visual.Circle = new Graphics(parent);
                DrawDoorCircle(visual.Circle, false);
                visual.Circle.visible = true;
            }
            catch
            {
                visual.Circle = null;
            }

        }

        _doorVisuals[key] = visual;
        _doorVisualRefreshDirty = true;
        return visual;
    }

    private void UpdateDoorVisual(DoorVisual visual)
    {
        if (visual.Door == null)
            return;

        if (visual.Circle != null)
        {
            var isActive = !string.IsNullOrEmpty(_localDoorKey) &&
                           string.Equals(_localDoorKey, visual.DoorKey, StringComparison.Ordinal) &&
                           _localInsideCircle;
            if (!visual.LastActive.HasValue || visual.LastActive.Value != isActive)
            {
                DrawDoorCircle(visual.Circle, isActive);
                visual.LastActive = isActive;
            }
            visual.Circle.visible = true;
        }
    }

    private void RefreshDoorVisuals(NetNode? net)
    {
        if (_doorVisuals.Count == 0)
        {
            _doorVisualRefreshDirty = false;
            return;
        }

        if (!_doorVisualRefreshDirty)
            return;

        if (net != null && net.IsAlive)
            EnsureReadyStateCache(net);

        foreach (var visual in _doorVisuals.Values)
        {
            UpdateDoorVisual(visual);
        }

        _doorVisualRefreshDirty = false;
    }

    private static void DrawDoorCircle(Graphics circle, bool active)
    {
        if (circle == null)
            return;

        try
        {
            Graphics g = circle;
            g.clear();
            int color = CircleColor;
            double alpha = active ? CircleAlphaActive : CircleAlphaIdle;
            g.beginFill(Ref<int>.From(ref color), Ref<double>.From(ref alpha));
            g.drawCircle(0.0, 0.0, ExitCircleRadiusPx, Ref<int>.Null);
            g.endFill();
        }
        catch
        {
        }
    }

    private void EnsureExitTargetCandidates(Level? level)
    {
        if (level == null || level.entities == null)
        {
            _exitTargetCandidates.Clear();
            _exitTargetsByDoorKey.Clear();
            _exitCandidatesLevel = null;
            InvalidateNearestExitCache();
            return;
        }

        if (_exitCandidatesLevel != null && SameNativeProxy(_exitCandidatesLevel, level))
            return;

        _exitCandidatesLevel = level;
        _exitTargetCandidates.Clear();
        _exitTargetsByDoorKey.Clear();
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            var e = entities.getDyn(i) as Entity;
            if (IsSupportedExitTarget(e))
            {
                _exitTargetCandidates.Add(e);
                IndexExitTargetCandidate(e);
            }
        }
        InvalidateExitCandidates();
    }

    private void TryTrackExitTargetCandidate(Level? level, Entity? entity)
    {
        if (_exitCandidatesLevel == null || !SameNativeProxy(_exitCandidatesLevel, level) || !IsSupportedExitTarget(entity))
            return;

        for (int i = 0; i < _exitTargetCandidates.Count; i++)
            if (SameNativeProxy(_exitTargetCandidates[i], entity))
                return;

        _exitTargetCandidates.Add(entity);
        IndexExitTargetCandidate(entity);
        InvalidateExitCandidates();
    }

    private void TryUntrackExitTargetCandidate(Level? level, Entity? entity)
    {
        if (_exitCandidatesLevel == null || !SameNativeProxy(_exitCandidatesLevel, level) || entity == null)
            return;

        var removed = false;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            if (SameNativeProxy(_exitTargetCandidates[i], entity))
            {
                UnindexExitTargetCandidate(entity);
                _exitTargetCandidates.RemoveAt(i);
                removed = true;
            }
        }

        if (removed) InvalidateExitCandidates();
    }

    private static bool IsTrackedExitTargetCandidate(Level level, Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return false;
        if (!SameNativeProxy(entity!._level, level))
            return false;
        if (SafeRead(() => entity.destroyed, false))
            return false;
        return true;
    }

    private Entity? FindNearestExitTarget(Hero hero, Level? level, out bool insideCircle)
    {
        insideCircle = false;
        if (hero == null || level == null)
            return null;

        EnsureExitTargetCandidates(level);
        if (TryGetCachedNearestExitTarget(hero, level, out var cachedTarget, out insideCircle))
            return cachedTarget;

        var heroX = GetEntityX(hero);
        var heroY = GetEntityY(hero);

        Entity? best = null;
        var bestDistSq = double.MaxValue;
        var removedCandidates = 0;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            var target = _exitTargetCandidates[i];
            if (!IsTrackedExitTargetCandidate(level, target))
            {
                UnindexExitTargetCandidate(target);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            if (!IsAvailableExitTarget(target))
                continue;

            var dx = GetEntityX(target!) - heroX;
            var dy = GetEntityY(target!) - heroY;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = target;
            }
        }

        if (best == null)
        {
            if (removedCandidates > 0)
                InvalidateExitCandidates();
            CacheNearestExitTarget(level, hero, null, false);
            return null;
        }

        if (removedCandidates > 0)
            InvalidateExitCandidates();
        insideCircle = bestDistSq <= ExitCircleRadiusPx * ExitCircleRadiusPx;
        CacheNearestExitTarget(level, hero, best, insideCircle);
        return best;
    }

    private static bool IsEntityInsideExitCircle(Entity entity, Entity target)
    {
        if (entity == null || target == null)
            return false;

        var dx = GetEntityX(entity) - GetEntityX(target);
        var dy = GetEntityY(entity) - GetEntityY(target);
        var distSq = dx * dx + dy * dy;
        return distSq <= ExitCircleRadiusPx * ExitCircleRadiusPx;
    }

    private void UpdateExitPointer(NetNode net)
    {
        if (_exitPointer != null && SafeRead(() => _exitPointer.destroyed, true))
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
            _exitPointerDirty = true;
        }

        if (!_exitPointerDirty && _exitPointer != null)
            return;

        var watchedDoor = ResolveWatchedDoorKey(net);
        if (string.IsNullOrWhiteSpace(watchedDoor))
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (net == null || !net.IsAlive || AreAllPlayersReadyForDoor(watchedDoor, net))
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (_exitPointer != null &&
            !SafeRead(() => _exitPointer.destroyed, true) &&
            string.Equals(_exitPointerDoorKey, watchedDoor, StringComparison.Ordinal))
        {
            _exitPointerDirty = false;
            return;
        }

        var level = ModEntry.me?._level ?? _lastLevel;
        var door = FindExitTargetByDoorKey(level, watchedDoor);
        if (door == null)
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (_exitPointer != null && !SafeRead(() => _exitPointer.destroyed, true))
        {
            _exitPointer.e = door;
            _exitPointerDoorKey = watchedDoor;
            _exitPointerDirty = false;
            return;
        }

        try
        {
            _exitPointer = new Pointer(door, "".AsHaxeString(), 99999.0, MarkerColor);
            _exitPointerDoorKey = watchedDoor;
            PointerFxHelper.SuppressPointerFx(_exitPointer, PointerFxSuppressionKey);
        }
        catch
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
        }
        finally
        {
            _exitPointerDirty = false;
        }
    }

    private string ResolveWatchedDoorKey(NetNode? net)
    {
        if (!_watchedDoorCacheDirty)
            return _cachedWatchedDoorKey;

        if (net != null && net.IsAlive)
            EnsureReadyStateCache(net);

        var watchedDoor = string.Empty;
        if (_localPressed && _localInsideCircle && !string.IsNullOrWhiteSpace(_localDoorKey))
        {
            watchedDoor = _localDoorKey;
        }
        else
        {
            var localId = net?.id ?? 0;
            foreach (var pair in _playerStates)
            {
                var state = pair.Value;
                if (!state.Pressed || !state.InsideCircle)
                    continue;
                if (string.IsNullOrWhiteSpace(state.DoorKey))
                    continue;
                if (state.UserId > 0 && IsPlayerDownedForExit(state.UserId, localId))
                    continue;

                watchedDoor = state.DoorKey;
                break;
            }
        }

        _cachedWatchedDoorKey = watchedDoor;
        _watchedDoorCacheDirty = false;
        return watchedDoor;
    }

    private void ClearExitPointer()
    {
        if (_exitPointer == null)
            return;

        try
        {
            _exitPointer.destroy();
        }
        catch
        {
        }
        finally
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
        }
    }

    private void PruneDoorVisuals(Level? currentLevel)
    {
        if (_doorVisuals.Count == 0)
            return;

        _staleDoorVisualKeys.Clear();
        foreach (var pair in _doorVisuals)
        {
            var door = pair.Value.Door;
            var remove = door == null || currentLevel == null;
            if (!remove && door != null)
            {
                remove = !SameNativeProxy(door._level, currentLevel) || SafeRead(() => door.destroyed, true);
            }

            if (!remove)
                continue;

            _staleDoorVisualKeys.Add(pair.Key);
        }

        if (_staleDoorVisualKeys.Count == 0)
            return;

        for (int i = 0; i < _staleDoorVisualKeys.Count; i++)
            RemoveDoorVisual(_staleDoorVisualKeys[i]);

        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

    private void RemoveDoorVisual(string key)
    {
        if (!_doorVisuals.TryGetValue(key, out var visual))
            return;

        try { visual.Circle?.remove(); } catch { }
        _doorVisuals.Remove(key);
        _doorVisualRefreshDirty = true;
    }

    private void ResetLevelState(Level? newLevel)
    {
        _lastLevel = newLevel;
        _pendingSpecialExit = null;
        _exitCandidatesLevel = null;
        _exitTargetCandidates.Clear();
        _exitTargetsByDoorKey.Clear();
        _exitTargetCandidatesVersion = 0;
        InvalidateNearestExitCache();
        _localDoorKey = string.Empty;
        _localDoorCx = 0;
        _localDoorCy = 0;
        _localPressed = false;
        _localInsideCircle = false;
        _localDoorOutOfGame = true;
        _localDoorOnScreen = false;
        _lastLocalStateSendTick = 0;
        _hasLastSentState = false;
        _lastSentDoorCx = 0;
        _lastSentDoorCy = 0;
        _lastSentStateFlags = 0;
        _transitionDoorKey = string.Empty;
        // Must reset per level. A stale non-zero value carried into the next biome would already be
        // older than the fallback window, so the client's very first rendezvous there would skip
        // waiting for the host commit entirely and transition on its own.
        _clientAwaitingCommitSinceTicks = 0;
        _exitStallDoorKey = string.Empty;
        _exitStallStartedTicks = 0;
        _nextExitStallLogTicks = 0;
        // NOTE: _nextExitTransitionSequence / _lastAppliedExitTransitionSequence are deliberately
        // NOT reset here. They are session-monotonic: resetting them per level would let a stale
        // commit from the previous level pass the "newer than last applied" test.
        _downedExitFollowDoorKey = string.Empty;
        _downedExitFollowStartedTicks = 0;
        ClearBossRushGate();
        _readyStateCacheDirty = true;
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
        _cachedExpectedPlayerCount = 1;
        _cachedWatchedDoorKey = string.Empty;
        _hasCachedDownedSignature = false;
        _cachedDownedSignature = 0;
        _exitPointerDoorKey = string.Empty;

        _staleDoorVisualKeys.Clear();
        foreach (var key in _doorVisuals.Keys)
            _staleDoorVisualKeys.Add(key);
        for (int i = 0; i < _staleDoorVisualKeys.Count; i++)
            RemoveDoorVisual(_staleDoorVisualKeys[i]);

        _playerStates.Clear();
        _activePlayerIds.Clear();
        _activePlayerScratchIds.Clear();
        _readyPlayerCounts.Clear();
        ClearExitPointer();
        ApplyLocalTimerPause(false);
    }

    private void InvalidateNearestExitCache()
    {
        _nearestExitCacheLevel = null;
        _nearestExitCacheHasValue = false;
        _nearestExitCacheHeroX = double.NaN;
        _nearestExitCacheHeroY = double.NaN;
        _nearestExitCacheInsideCircle = false;
        _nearestExitCacheCandidatesVersion = -1;
        _nearestExitCacheTarget = null;
    }

    private bool TryGetCachedNearestExitTarget(Hero hero, Level level, out Entity? target, out bool insideCircle)
    {
        target = null;
        insideCircle = false;
        if (!_nearestExitCacheHasValue ||
            !SameNativeProxy(_nearestExitCacheLevel, level) ||
            _nearestExitCacheCandidatesVersion != _exitTargetCandidatesVersion)
        {
            return false;
        }

        var heroX = GetEntityX(hero);
        var heroY = GetEntityY(hero);
        var dx = heroX - _nearestExitCacheHeroX;
        var dy = heroY - _nearestExitCacheHeroY;
        if (dx * dx + dy * dy > NearestExitCacheReuseDistanceSq)
            return false;

        target = _nearestExitCacheTarget;
        if (target == null)
        {
            insideCircle = _nearestExitCacheInsideCircle;
            return true;
        }
        if (!IsTrackedExitTargetCandidate(level, target) || !IsAvailableExitTarget(target))
        {
            InvalidateNearestExitCache();
            target = null;
            return false;
        }

        insideCircle = IsEntityInsideExitCircle(hero, target);
        _nearestExitCacheInsideCircle = insideCircle;
        return true;
    }

    private void CacheNearestExitTarget(Level level, Hero hero, Entity? target, bool insideCircle)
    {
        _nearestExitCacheLevel = level;
        _nearestExitCacheHasValue = true;
        _nearestExitCacheHeroX = GetEntityX(hero);
        _nearestExitCacheHeroY = GetEntityY(hero);
        _nearestExitCacheInsideCircle = insideCircle;
        _nearestExitCacheCandidatesVersion = _exitTargetCandidatesVersion;
        _nearestExitCacheTarget = target;
    }

    private void ApplyLocalTimerPause(bool paused)
    {
        if (_timerPausedByExit == paused)
            return;

        var game = ModEntry.Instance?.game;
        if (game?.data == null)
            return;

        try
        {
            game.data.stopGameTime = paused;
            _timerPausedByExit = paused;
        }
        catch
        {
        }
    }

    private static double GetEntityX(Entity e)
    {
        if (e == null)
            return 0.0;
        if (e.spr != null)
            return e.spr.x;
        return e.cx * 24.0;
    }

    private static double GetEntityY(Entity e)
    {
        if (e == null)
            return 0.0;
        if (e.spr != null)
            return e.spr.y;
        return e.cy * 24.0;
    }

    private static T SafeRead<T>(Func<T> getter, T fallback)
    {
        try { return getter(); } catch { return fallback; }
    }

    private void MarkExitUiStateDirty()
    {
        _readyStateCacheDirty = true;
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

    private bool RefreshDownedSignature(int localId)
    {
        unchecked
        {
            var signature = 17;
            foreach (var userId in _activePlayerIds)
            {
                var downed = IsPlayerDownedForExit(userId, localId) ? 1 : 0;
                var combined = (userId * 397) ^ downed;
                signature += combined;
                signature ^= combined;
            }

            if (_hasCachedDownedSignature && signature == _cachedDownedSignature)
                return false;

            _cachedDownedSignature = signature;
            _hasCachedDownedSignature = true;
            return true;
        }
    }

    private void EnsureReadyStateCache(NetNode net)
    {
        if (!_readyStateCacheDirty)
            return;

        _readyPlayerCounts.Clear();
        foreach (var state in _playerStates.Values)
        {
            if (state.UserId <= 0)
                continue;
            if (IsPlayerDownedForExit(state.UserId, net.id))
                continue;
            if (!state.Pressed || !state.InsideCircle)
                continue;
            if (string.IsNullOrWhiteSpace(state.DoorKey))
                continue;

            if (_readyPlayerCounts.TryGetValue(state.DoorKey, out var count))
                _readyPlayerCounts[state.DoorKey] = count + 1;
            else
                _readyPlayerCounts[state.DoorKey] = 1;
        }

        _cachedExpectedPlayerCount = ComputeExpectedPlayerCount(net);
        _readyStateCacheDirty = false;
    }

    private bool ApplyNearestExitSelection(Entity? nearestTarget, bool insideCircle)
    {
        var newDoorKey = nearestTarget != null ? BuildDoorKey(nearestTarget.cx, nearestTarget.cy) : string.Empty;
        var newDoorCx = nearestTarget?.cx ?? 0;
        var newDoorCy = nearestTarget?.cy ?? 0;
        var newDoorOutOfGame = nearestTarget == null || SafeRead(() => nearestTarget.isOutOfGame, false);
        var newDoorOnScreen = nearestTarget != null && SafeRead(() => nearestTarget.isOnScreen, false);
        var newInsideCircle = nearestTarget != null && insideCircle;

        if (string.Equals(_localDoorKey, newDoorKey, StringComparison.Ordinal) &&
            _localDoorCx == newDoorCx &&
            _localDoorCy == newDoorCy &&
            _localDoorOutOfGame == newDoorOutOfGame &&
            _localDoorOnScreen == newDoorOnScreen &&
            _localInsideCircle == newInsideCircle)
        {
            return false;
        }

        _localDoorKey = newDoorKey;
        _localDoorCx = newDoorCx;
        _localDoorCy = newDoorCy;
        _localDoorOutOfGame = newDoorOutOfGame;
        _localDoorOnScreen = newDoorOnScreen;
        _localInsideCircle = newInsideCircle;
        return true;
    }

    private static bool ApplyPlayerState(
        PlayerExitState trackedState,
        string doorKey,
        int doorCx,
        int doorCy,
        bool pressed,
        bool insideCircle,
        bool isOutOfGame,
        bool isOnScreen)
    {
        if (trackedState == null)
            return false;

        var changed =
            !string.Equals(trackedState.DoorKey, doorKey, StringComparison.Ordinal) ||
            trackedState.DoorCx != doorCx ||
            trackedState.DoorCy != doorCy ||
            trackedState.Pressed != pressed ||
            trackedState.InsideCircle != insideCircle ||
            trackedState.IsOutOfGame != isOutOfGame ||
            trackedState.IsOnScreen != isOnScreen;

        trackedState.DoorKey = doorKey;
        trackedState.DoorCx = doorCx;
        trackedState.DoorCy = doorCy;
        trackedState.Pressed = pressed;
        trackedState.InsideCircle = insideCircle;
        trackedState.IsOutOfGame = isOutOfGame;
        trackedState.IsOnScreen = isOnScreen;
        return changed;
    }

    private PlayerExitState GetOrCreatePlayerState(int userId)
    {
        if (!_playerStates.TryGetValue(userId, out var state))
        {
            state = new PlayerExitState
            {
                UserId = userId
            };
            _playerStates[userId] = state;
        }

        return state;
    }

    private byte BuildLocalStateFlags()
    {
        byte flags = 0;
        if (_localPressed)
            flags |= 1;
        if (_localInsideCircle)
            flags |= 2;
        if (_localDoorOutOfGame)
            flags |= 4;
        if (_localDoorOnScreen)
            flags |= 8;
        return flags;
    }

    private void IndexExitTargetCandidate(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return;

        var key = BuildDoorKey(entity!.cx, entity.cy);
        if (!_exitTargetsByDoorKey.TryGetValue(key, out var bucket))
        {
            bucket = new List<Entity>(2);
            _exitTargetsByDoorKey[key] = bucket;
        }
        for (int i = 0; i < bucket.Count; i++)
            if (SameNativeProxy(bucket[i], entity))
                return;
        bucket.Add(entity);
    }

    private void UnindexExitTargetCandidate(Entity? entity)
    {
        // Destination and coordinates can change before native unregistration.
        // Remove every key for this exact native entity, leaving same-cell peers intact.
        if (entity == null || _exitTargetsByDoorKey.Count == 0) return;
        _emptyExitDoorKeys.Clear();
        foreach (var pair in _exitTargetsByDoorKey)
        {
            var bucket = pair.Value;
            for (int i = bucket.Count - 1; i >= 0; i--)
                if (SameNativeProxy(bucket[i], entity))
                    bucket.RemoveAt(i);
            if (bucket.Count == 0)
                _emptyExitDoorKeys.Add(pair.Key);
        }
        for (int i = 0; i < _emptyExitDoorKeys.Count; i++)
            _exitTargetsByDoorKey.Remove(_emptyExitDoorKeys[i]);
        _emptyExitDoorKeys.Clear();
    }

    private void InvalidateExitCandidates()
    {
        _exitTargetCandidatesVersion++;
        InvalidateNearestExitCache();
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

}
