using dc;
using dc.pr;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private sealed record RunningWorld(string World,int Seed,bool Custom,bool CanBootstrap);
    private static volatile RunningWorld? advertisedRunningWorld;
    private static volatile RunningWorld? remoteRunningWorld;
    private static (int Slot,string Root,string World,int Seed)? pendingLocalJoinSeed;

    internal static void ObserveHostRunningWorld(User? user,string level)
    {
        if (_role!=NetRole.Host || !_inActualRun || user?.mainGameData is not {gameSeed:>0} run ||
            NetRef is not {IsAlive:true,IsHost:true} host || MUser.GetCurrentCoopId() is not {} world) return;
        bool resourcesChanged=CaptureRoomResources(user,run.gameSeed,ModEntry.me);
        var ready=!run.isCustom && level!="Challenge" && !level.StartsWith("BossRush",StringComparison.Ordinal) &&
            (ModEntry.EnsureHostBlueprint(host,ResolveSaveSlotNumber(null),world,run.gameSeed,level) ||
             ModEntry.CanOfferLegacyNativeMap(host,level,run.gameSeed));
        var latest=new RunningWorld(world,run.gameSeed,run.isCustom,ready);
        bool contextChanged=advertisedRunningWorld!=latest;
        if (!contextChanged && !resourcesChanged) return;
        advertisedRunningWorld=latest;
        if (contextChanged) GameDataSync.SendBossRune(user,host);
        SendCachedGeneratePayload();
    }

    private static int AdvertisedRunningSeed(string world) =>
        _inActualRun && advertisedRunningWorld is {} running && running.World==world?running.Seed:0;

    private static void ReceiveRunningWorld(string? world,int seed,bool custom,bool canBootstrap)
    {
        if (_role!=NetRole.Client || _inActualRun || seed<=0 || MUser.NormalizeCoopId(world) is not {} id ||
            !_remoteCoopStates.TryGetValue(1,out var host) || host.CoopId!=id) return;
        remoteRunningWorld=new(id,seed,custom,canBootstrap);
        _midRunJoinSpawnPending=true;
    }

    private static RunningWorld? MatchingRunningWorld() =>
        _role==NetRole.Client && !_inActualRun && remoteRunningWorld is {} running &&
        GetGuestWorld(ResolveSaveSlotNumber(null))==running.World ? running:null;

    private static void ClearLateJoinContext()
    {
        ClearRoomResources();
        advertisedRunningWorld=null;
        remoteRunningWorld=null;
        pendingLocalJoinSeed=null;
        _midRunJoinSpawnPending=false;
    }

    internal static bool TryConsumeLocalJoinSeed(out int seed)
    {
        seed=0;
        if (_role!=NetRole.Client || pendingLocalJoinSeed is not {} join ||
            join.Slot!=ResolveSaveSlotNumber(null) || join.World!=MUser.GetCurrentCoopId() ||
            !string.Equals(join.Root,GetSaveRootPath(),StringComparison.OrdinalIgnoreCase)) return false;
        pendingLocalJoinSeed=null;
        seed=join.Seed;
        return true;
    }

    private static bool TryLaunchAsLateJoin(TitleScreen? screen)
    {
        if (MatchingRunningWorld() is not {} run || NetRef is not {IsAlive:true,IsHost:false} connection) return false;
        if (!run.CanBootstrap || MatchingRoomResources(run.Seed)==null) return false;
        pendingLocalJoinSeed=(ResolveSaveSlotNumber(null),GetSaveRootPath(),run.World,run.Seed);
        ModEntry.Instance?.ArmHostRoomCatchup(connection,run.World,run.Seed);
        _log?.Information("[Together][Join] Opening live host room in memory, guest slot untouched; seed={Seed}",run.Seed);
        SetAuthoritativePendingNewGameLaunch(custom:run.Custom,streamEnabled:false);
        if (_structuredLaunchExecuteSequence>0) NotifyClientLaunchQueued(_structuredLaunchExecuteSequence);
        Main.Class.ME?.launchGame(new LaunchMode.NewGame(run.Custom,false),null,0.8);
        return true;
    }
}
