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

public partial class LevelExitSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    private sealed class DoorVisual
    {
        public Entity? Door;
        public string DoorKey = string.Empty;
        public Graphics? Circle;
        public dc.libs.heaps.slib.HSprite? Parent;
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
        public DoorConsent Consent;
        public long Received;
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
    private readonly Dictionary<(int X, int Y, string Kind, string To), int> _readyPlayerCounts = new();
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
    private bool _timeStoppedBeforePress;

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

    private long _clientAwaitingCommitSinceTicks;
    private const double ClientTransitionCommitFallbackSeconds=6.0;

    /// <summary>Exit/portal/boss-door entities only — avoids scanning <c>level.entities</c> every hero frame.</summary>
    private readonly List<Entity?> _exitTargetCandidates = new();

    private Level? _exitCandidatesLevel;
#if TOGETHER_QA
    private Entity? _lastNearestExit;
#endif
    private bool _readyStateCacheDirty = true;
    private bool _doorVisualRefreshDirty = true;
    private bool _exitPointerDirty = true;
    private int _cachedExpectedPlayerCount = 1;
    private int _cachedDownedSignature;
    private bool _hasCachedDownedSignature;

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
            if(list.getDyn(i) is not Portal {destroyed:false,visible:true,destMap:not null} portal ||
               ResolveExitDestinationLevelId(portal)!=destination) continue;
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
        InstallRushSelector();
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
            () =>
            {
                orig(self, by, inf);
#if TOGETHER_QA
                ModEntry.Instance?.QaPassageNative(self,by,_suppressDoorActivateHook);
#endif
            },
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

    // During loading, callbacks for an old map can still refer to the new local
    // hero. Check both native objects before pausing the clock or issuing consent.
    private static bool OnCurrentFloor(Entity target, Entity actor, Hero local) =>
        local is {destroyed:false, _level:{destroyed:false} level} &&
        actor is {destroyed:false} && target is {destroyed:false} &&
        SameNativeProxy(actor._level, level) && SameNativeProxy(target._level, level);

    private void HandleTriggerExitActivate(Entity target, Entity by, Action origTrigger)
    {
        if (_suppressDoorActivateHook || target == null)
        {
            origTrigger();
            return;
        }

        var localHero = ModEntry.me;
        if(by is Ghost.GhostBase.GhostKing || by is Hero && localHero!=null && !SameNativeProxy(by,localHero))return;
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

        if (!OnCurrentFloor(target, hero, localHero) ||
            SafeRead(() => hero._level?.game?.hasCinematic() ?? false, false))
            return;

        if (ModEntry.Instance?.AwaitingScroll == true)
            return;

        if (IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        if (ModEntry.Instance?.BeginFreeExit(net,ResolveExitDestinationLevelId(target))==true)
        {
            ClearPress();
            TriggerExitTransition(target,localHero,origTrigger);
            return;
        }
        if(!RecordPress(net,target))return;
        if(TryBeginCoordinatedTransition(net,target,localHero))
        {
            TriggerExitTransition(target,localHero,origTrigger);
            return;
        }

        _pendingSpecialExit=(target,localHero,Environment.TickCount64+60000);

        // Keep a player who physically walked into the pit on its boundary.
        // A teammate elsewhere remains in control of their own hero.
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

        if (by == null || !OnCurrentFloor(target, by, localHero)) return;
        if (SafeRead(() => by.attachedToHero, false))
        {
            // Homunculus still attached to hero — let vanilla play its hint line.
            origActivate();
            return;
        }

        if (ModEntry.Instance?.AwaitingScroll == true)
            return;

        if (IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        // In free routes only this Homunculus needs to activate its native exit.
        // The real ending constructor, not a speculative door press, starts the room movie.
        if(ModEntry.Instance is {FreeRoutes:true} mod && mod.CanAnswerDoor(net) &&
           target is HomonFountain && localHero._level?.map?.id?.ToString()=="Throne" &&
           localHero._level?.game?.isBossRush()!=true)
        {
            ApplyLocalTimerPause(false);
            origActivate();
            return;
        }
        if(!RecordPress(net,target))return;
        if(TryBeginCoordinatedTransition(net,target,localHero))
        {
            TriggerExitTransition(target,localHero,origActivate);
            return;
        }
        _pendingSpecialExit=(target,by,Environment.TickCount64+60000);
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
#if TOGETHER_QA
            int priorCandidates=_exitTargetCandidates.Count,priorKeys=_exitTargetsByDoorKey.Count;
#endif
            _exitCandidatesLevel = null;
            _exitTargetCandidates.Clear();
            _exitTargetsByDoorKey.Clear();
            InvalidateExitCandidates();
#if TOGETHER_QA
            ModEntry.Instance?.QaPassageClear(self,priorCandidates,priorKeys,_exitTargetCandidates.Count,
                _exitTargetsByDoorKey.Count,_exitCandidatesLevel==null);
#endif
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

        var localHero = ModEntry.me;
        var net = LobbySession.NetRef;
        if (by == null || localHero == null || net == null || !net.IsAlive || net.id <= 0)
        {
            origActivate();
            return;
        }
        if (!SameNativeProxy(by, localHero) || !OnCurrentFloor(target, by, localHero)) return;

        if (canCoordinate != null && !canCoordinate(target))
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

        // gotoSub keeps the parent. In free exploration a guest can be the
        // only living participant here, with no host present to issue a commit.
        if (target is Portal {destroyed:false,visible:true,destMap:{} dest} portal &&
            ModEntry.Instance is {FreeRoutes:true} room &&
            SidePassage.IsRift(portal._level?.map?.id?.ToString(),dest.id?.ToString()))
        {
            if(!room.CanAnswerDoor(net) || IsTransitionInProgress || IsInBossFight() ||
               ModEntry.IsLocalPlayerDowned() || !ModEntry.MayMergeNativeWorld(net) ||
               !SameNativeProxy(portal._level,localHero._level))return;
            ClearPress();
            TriggerExitTransition(portal,localHero,origActivate);
            return;
        }

        if (target is Exit and not (dc.en.inter.exit.JumpDoor or dc.en.inter.exit.SideDoor or dc.en.inter.exit.FisherBarqueExit) &&
            !IsInBossFight() && ModEntry.Instance?.BeginFreeExit(net,ResolveExitDestinationLevelId(target)) == true)
        {
            ClearPress();
            ApplyLocalTimerPause(false);
            TriggerExitTransition(target, localHero, origActivate);
            return;
        }

        if (IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        if(!RecordPress(net,target))return;
        if(TryBeginCoordinatedTransition(net,target,localHero))
        {
            TriggerExitTransition(target,localHero,origActivate);
            return;
        }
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

        ExpireDoorRequests(net);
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
        if(KeepShortcut(net,hero,currentLevel,out nearestTarget))
            insideCircle=true;
        else if (_pendingSpecialExit is {} special && _localPressed &&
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
        MaintainPress(net,nearestTarget,insideCircle);
        if (ApplyNearestExitSelection(nearestTarget, insideCircle))
            MarkExitUiStateDirty();
        if (nearestTarget != null && IsInteractiveDoorCircleTarget(nearestTarget))
            EnsureDoorVisual(nearestTarget);

        UpdateLocalPlayerState(net, forceSend: false);
        ApplyLocalTimerPause(!IsTransitionInProgress && _localPressed && _localInsideCircle && _shortcut==null);
        RefreshDoorVisuals(net);
        if(ModEntry.IsLocalPlayerDowned())
        {
            FollowDownedHost(hero,currentLevel,net);
            if(!net.IsHost && _lastSharedGrid?.World.SameGrid(ModEntry.CurrentNativeWorld(currentLevel))==true)
                LobbySession.PrepareClientRushDoor(null,true);
        }
        ConsumeExitTransitionCommits(net,hero,currentLevel);

        if (_localPressed &&
            _localInsideCircle &&
            nearestTarget != null &&
            !string.IsNullOrEmpty(_localDoorKey) &&
            !IsTransitionInProgress)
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

        if (ModEntry.Instance is not {} mod || mod.HasAnyScrollActivity())return false;
        if (net.IsHost)
        {
            if(!CanCommit(net,target,out var receipt) || mod.WaitingForPanels(net) ||
                mod.WaitingForLocalPerks(net))return false;
            if(target is BossRushDoor rush)
            {
                if(_bossRushGateDoorKey.Length==0)TryPrecommitBossRushEntranceSeed(rush,hero);
                if(!TryPassBossRushLaunchGate(target,receipt))return false;
            }
            if(!net.HasRemote)return true;
            var sequence = ++_nextExitTransitionSequence;
            _lastAppliedExitTransitionSequence = sequence;
            _clientAwaitingCommitSinceTicks = 0;
            try
            {
                var destination=ResolveExitDestinationLevelId(target);
                var source=ModEntry.CurrentNativeWorld(hero._level);
                if(!source.IsValid)return false;
                var existing=(target as Portal)?.destMap;
                var existingLayout=ModEntry.NativeLayoutFingerprint(existing);
                var fresh=existing==null && destination.Length>0 &&
                    target is not BossRushDoor;
                var commit=new NetNode.ExitTransitionCommit(sequence,target.cx,target.cy,levelId,destination,
                    source,fresh?net.NativeWorldRecipeHighWater:-1,
                    existingLayout>0?existing?.seed:null,existingLayout,receipt);
                if(!mod.PublishPassage(net,commit,target is not BossRushDoor))return false;
                if(target is BossRushDoor door && door.bossRushType?.ToString()=="custom")
                    rushDoor=(net,receipt);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[ExitSync] Failed to publish transition commit");
                return false;
            }
            return true;
        }

        // The host waits for every prepared traveller before publishing
        // the passage. Only announce the exact pressed, local, live door.
        if(target is BossRushDoor {destroyed:false,locked:false} localDoor &&
           _localPressed && _localInsideCircle && SameNativeProxy(target,_pressedDoor) &&
           _pressToken>0 && _pressRoom==mod.PassageRoom && mod.DoorGroup(net)?.Epoch==_pressSeat &&
           mod.CanAnswerDoor(net) && hero._level?.game?.isBossRush()!=true)
            LobbySession.PrepareClientRushDoor(localDoor.bossRushType?.ToString(),false);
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
        _log.Debug("[ExitSync] Waiting for the party at {DoorKey}; refreshed agreement",_localDoorKey);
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

        if(!MatchesPress(net,commit))
        {
            Consume();
            _log.Debug("[ExitSync] Ignored an unsolicited, withdrawn or obsolete passage #{Sequence}",commit.Sequence);
            return;
        }
        // A spectator cannot withdraw a committed passage. Keep this exact
        // receipt while their menu closes, or while a confirmed shortcut has
        // a temporary input lock. Recheck eligibility and the source grid before applying.
        if(ModEntry.IsLocalPlayerDowned() && entry?.CanAnswerDoor(net)!=true || ShortcutLocked(hero))
        {
            if(now>=wait.Until)Consume();
            return;
        }
        var local=ModEntry.CurrentNativeWorld(currentLevel);
        if(!local.IsValid)
        {
            if(now>=wait.Until){Consume();entry?.WithholdDivergentDoor(net,"source map never became ready for the door");}
            return;
        }
        if(!local.SameGrid(commit.Source))
        {
            // The hero already moved independently. A late decision from the
            // previous floor must never trigger recovery or another transition.
            Consume();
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
        if(target==null || target.GetType().Name!=commit.Receipt.Kind ||
           !ModEntry.IsLocalPlayerDowned() && !SameNativeProxy(target,_pressedDoor) ||
           ResolveExitDestinationLevelId(target)!=commit.DestinationLevelId)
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

        _log.Debug(
            "[ExitSync] Waiting {Seconds:F0}s door={DoorKey} level={LevelId} expected={Expected} peers=[{Peers}]",
            Stopwatch.GetElapsedTime(_exitStallStartedTicks).TotalSeconds,
            _localDoorKey,
            SafeRead(() => ModEntry.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty),
            _cachedExpectedPlayerCount,
            builder.ToString());

        _readyPlayerCounts.TryGetValue(_pressSite,out var ready);
        MultiplayerUI.PushSystemMessage($"出口准备 {ready}/{_cachedExpectedPlayerCount}，等待队友确认。",4,1);
    }


    private void FollowDownedHost(Hero hero,Level? level,NetNode net)
    {
        if(!net.IsHost || level==null || !ModEntry.IsLocalPlayerDowned() || IsTransitionInProgress ||
           ModEntry.Instance is not {} entry || entry.DoorGroup(net) is not {} group)return;
        foreach(var state in _playerStates.Values)
        {
            if(state.Consent.Shortcut || !FreshRemotePress(state,net,group,entry))continue;
            var door=FindExitTargetByCoordinates(level,state.DoorCx,state.DoorCy,state.Consent.To);
            if(door!=null && TryBeginCoordinatedTransition(net,door,hero))
            {
                TriggerExitTransition(door,hero,null);
                return;
            }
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



        ApplyLocalTimerPause(false);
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
        // Only a personally confirmed crossing (including an explicit F5),
        // a downed follower or a manual portal action reaches this native step.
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

    internal static void EnsureDetachedHomunculusForExit(Hero hero, Entity target)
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
    private bool TryPassBossRushLaunchGate(Entity target,DoorReceipt receipt=default)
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

        if (LobbySession.TryBeginLocalBossRushLoad(out var reason,receipt))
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
            ClearPress();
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
            var entry=ModEntry.Instance;
            var group=entry?.DoorGroup(net);
            var currentLevel = ModEntry.me?._level ?? _lastLevel;
            var localId = net.id;
            var anyChanged = false;
            for (int i = 0; i < states.Count; i++)
            {
                var state = states[i];
                if (state.UserId <= 0 || state.UserId == localId)
                    continue;

                entry?.ObservePassageWait(net,state);
                if(entry==null || group==null || !group.Contains(state.UserId) ||
                   !state.Consent.Valid || state.Consent.Room!=entry.PassageRoom || state.Consent.Seat!=group.Epoch ||
                   _playerStates.TryGetValue(state.UserId,out var old) && !state.Consent.NewerThan(old.Consent))continue;
                var wasReady = _playerStates.TryGetValue(state.UserId, out var prev) &&
                               prev.Pressed &&
                               prev.InsideCircle &&
                               prev.DoorCx == state.DoorCx &&
                               prev.DoorCy == state.DoorCy &&
                               prev.Consent.Kind == state.Consent.Kind && prev.Consent.To == state.Consent.To;
                var isReady = state.Pressed && state.InsideCircle;

                if(state.LevelId!=group.World.Map)continue;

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
                trackedState.LevelId=state.LevelId;
                trackedState.Consent=state.Consent;
                trackedState.Received=Environment.TickCount64;
                // The local destination may have changed even on an identical resend.
                if (isReady) _exitPointerDirty = true;
                if (isReady != wasReady) anyChanged = true;
                trackedState.LastTick = Stopwatch.GetTimestamp();

                if(!wasReady && isReady && !state.Consent.Shortcut)
                {
                    var target=FindExitTargetByCoordinates(currentLevel,state.DoorCx,state.DoorCy,state.Consent.To);
                    if(target!=null && target.GetType().Name==state.Consent.Kind &&
                       ResolveExitDestinationLevelId(target)==state.Consent.To)PushReachedExitMessage(state.UserId,target,net);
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

        var consent=CurrentConsent(net);
        if(!consent.Valid)return;
        net.SendExitReady(
            _localDoorCx,
            _localDoorCy,
            _localPressed,
            _localInsideCircle,
            _localDoorOutOfGame,
            _localDoorOnScreen,
            SafeRead(() => ModEntry.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty),consent);
        _hasLastSentState = true;
        _lastSentDoorCx = _localDoorCx;
        _lastSentDoorCy = _localDoorCy;
        _lastSentStateFlags = stateFlags;
        _lastLocalStateSendTick = now;
    }

    private bool AreAllPlayersReadyForDoor(Entity door, NetNode net)
    {
        EnsureReadyStateCache(net);
        return _cachedExpectedPlayerCount <= 1 ||
            _readyPlayerCounts.TryGetValue(ExitSite(door), out var ready) && ready >= _cachedExpectedPlayerCount;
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
        if(ModEntry.IsLocalPlayerDowned())
        {
            MultiplayerUI.PushSystemMessage($"{playerName} 准备前往{destination}。队友过门时你会自动随行。",6,1);
            return;
        }
        string hint=SupportsShortcut(target) && ModEntry.Instance?.FreeRoutes==false ?
            "安全时按 F5 同意过门，或自行到门前确认。" : "请到入口自行确认。";
        MultiplayerUI.PushSystemMessage($"{playerName} 在等你前往{destination}。{hint}",6,1);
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
            return net.PartyLabel(userId,Localize("Guest"));

        if (net.TryGetRemoteUsername(userId, out var username))
        {
            var name = username?.Trim();
            if (!string.IsNullOrWhiteSpace(name))
                return net.PartyLabel(userId,name);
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
            if (!IsResidentExitCandidate(level, entity))
            {
                UnindexExitTargetCandidate(entity);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            if (entity!.cx == cx && entity.cy == cy && IsSupportedExitTarget(entity))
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
        if (entity is Portal portal && ModEntry.Instance is {FreeRoutes:true} &&
            SidePassage.IsRift(portal._level?.map?.id?.ToString(),portal.destMap?.id?.ToString()))
            return false; // this portal uses native interaction, no party-ready ring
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
        var parent = target.spr;
        if (_doorVisuals.TryGetValue(key, out var existing))
        {
            // Several exits can share a tile. Don't alternate between two live
            // sprites each frame. Rebind when the original sprite is replaced.
            if (!SameNativeProxy(existing.Door, target) && existing.Door is {destroyed:false} &&
                existing.Circle != null && existing.Door.spr != null) return existing;
            if (SameNativeProxy(existing.Parent, parent))
            {
                existing.Door = target;
                return existing;
            }
            RemoveDoorVisual(key);
        }

        var visual = new DoorVisual { Door = target, DoorKey = key, Parent = parent };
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
            InvalidateExitCandidates();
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
            if (CanIndexExit(e))
            {
                _exitTargetCandidates.Add(e);
                IndexExitTargetCandidate(e);
            }
        }
        InvalidateExitCandidates();
    }

    // #963 sets the coordinates and registers with Level (#790) while
    // #9963 has not assigned destLevel yet. Keep the potential exit by
    // identity and tile. Every lookup still requires a real destination
    // through IsTrackedExitTargetCandidate / IsSupportedExitTarget.
    private static bool CanIndexExit(Entity? entity) => entity is Exit
        ? entity is not (dc.en.inter.exit.JumpDoor or dc.en.inter.exit.SideDoor)
        : IsSupportedExitTarget(entity);

    private void TryTrackExitTargetCandidate(Level? level, Entity? entity)
    {
        if (_exitCandidatesLevel == null || !SameNativeProxy(_exitCandidatesLevel, level) || !CanIndexExit(entity))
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

    private static bool IsResidentExitCandidate(Level level, Entity? entity) =>
        CanIndexExit(entity) && SameNativeProxy(entity!._level, level) &&
        !SafeRead(() => entity.destroyed, false);

    private static bool IsTrackedExitTargetCandidate(Level level, Entity? entity) =>
        IsResidentExitCandidate(level, entity) && IsSupportedExitTarget(entity);

    private Entity? FindNearestExitTarget(Hero hero, Level? level, out bool insideCircle)
    {
        insideCircle = false;
        if (hero == null || level == null)
            return null;

        EnsureExitTargetCandidates(level);
        // Unlocking, revealing, or finishing a destination can change the winner
        // even if the hero has not moved. Only visit the indexed exits.

        var heroX = GetEntityX(hero);
        var heroY = GetEntityY(hero);

        Entity? best = null;
        var bestDistSq = double.MaxValue;
        var removedCandidates = 0;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            var target = _exitTargetCandidates[i];
            if (!IsResidentExitCandidate(level, target))
            {
                UnindexExitTargetCandidate(target);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            var dx = GetEntityX(target!) - heroX;
            var dy = GetEntityY(target!) - heroY;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq && IsAvailableExitTarget(target))
            {
                bestDistSq = distSq;
                best = target;
            }
        }

        if (removedCandidates > 0)
            InvalidateExitCandidates();
        insideCircle = bestDistSq <= ExitCircleRadiusPx * ExitCircleRadiusPx;
#if TOGETHER_QA
        _lastNearestExit = best;
#endif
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
            _exitPointerDirty = true;
        }
        if (!_exitPointerDirty) return;
        _exitPointerDirty = false;

        var door = net.IsAlive ? WatchedDoor(net) : null;
        if (door == null || AreAllPlayersReadyForDoor(door, net))
        {
            ClearExitPointer();
            return;
        }
        try
        {
            if (_exitPointer != null)
            {
                if (!SameNativeProxy(_exitPointer.e, door)) _exitPointer.e = door;
                return;
            }
            _exitPointer = new Pointer(door, "".AsHaxeString(), 99999.0, MarkerColor);
            PointerFxHelper.SuppressPointerFx(_exitPointer, PointerFxSuppressionKey);
        }
        catch
        {
            ClearExitPointer();
        }
    }

    private Entity? WatchedDoor(NetNode net)
    {
        if (_localPressed && _localInsideCircle && SameSelection(_pressedDoor)) return _pressedDoor;
        var level = ModEntry.me?._level ?? _lastLevel;
        foreach (var state in _playerStates.Values)
        {
            if (state.UserId == net.id || !state.Pressed || !state.InsideCircle ||
                IsPlayerDownedForExit(state.UserId, net.id)) continue;
            // A coordinate match alone can name a different exit after a reload.
            var target = FindExitTargetByCoordinates(level, state.DoorCx, state.DoorCy, state.Consent.To);
            if (target != null && target.GetType().Name == state.Consent.Kind &&
                ResolveExitDestinationLevelId(target) == state.Consent.To) return target;
        }
        return null;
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
        ClearPress();
        _lastSharedGrid=null;
        _pendingNativeSeedExit=null;
        _exitCandidatesLevel = null;
        _exitTargetCandidates.Clear();
        _exitTargetsByDoorKey.Clear();
        InvalidateExitCandidates();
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
        ClearBossRushGate();
        _readyStateCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
        _cachedExpectedPlayerCount = 1;
        _hasCachedDownedSignature = false;
        _cachedDownedSignature = 0;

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

    private void ApplyLocalTimerPause(bool paused)
    {
        if (_timerPausedByExit == paused)
            return;

        var game = ModEntry.Instance?.game;
        if (game?.data == null)
            return;

        try
        {
            if(paused)_timeStoppedBeforePress=game.data.stopGameTime;
            game.data.stopGameTime=paused || _timeStoppedBeforePress;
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

            var site = state.UserId == net.id ? _pressSite :
                (state.DoorCx, state.DoorCy, state.Consent.Kind, state.Consent.To);
            _readyPlayerCounts.TryGetValue(site, out var count);
            _readyPlayerCounts[site] = count + 1;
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
        if (!CanIndexExit(entity))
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
#if TOGETHER_QA
        _lastNearestExit = null;
#endif
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

}
