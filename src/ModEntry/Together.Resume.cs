using DeadCellsMultiplayerMod.Ghost.GhostBase;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal static bool ResumingLevel;
    internal static void CancelResume()
    {
        ResumingLevel=false;
        loadingHealth=null;
    }

    private static SavedHealth? loadingHealth;
    private sealed record RoomState(string World,int Party,int RunSeed=0,int TraversalMask=0,SavedHealth? Health=null);
    private static string RoomPath()=>LobbySession.GetAbsoluteSavePath($"MSave/room_{LobbySession.ResolveSaveSlotNumber(null)}.json");

    private static RoomState? ReadRoom()
    {
        try
        {
            var path=RoomPath();
            if (!File.Exists(path) || new FileInfo(path).Length>2097152) return null;
            var room=JsonSerializer.Deserialize<RoomState>(File.ReadAllBytes(path));
            if (room!=null && room.World==MUser.GetCurrentCoopId()) return room;
        }
        catch(Exception e){Serilog.Log.Warning("[Together] Room cache unavailable: {Reason}",e.Message);}
        return null;
    }

    internal static SavedHealth CaptureCurrentHealth(NetNode? n,int count)
    {
        var rules=n?.CombatRules??default;
        int members=Instance?.BossParty(me?._level,count)??count;
        return SavedHealth.Capture(rules,count) with {Boss=rules.Factor(LifeClass.Boss,members)};
    }

    internal static SavedHealth PriorHealth()
    {
        var n=LobbySession.NetRef;
        var live=CaptureCurrentHealth(n,n?.CombatPartySize??1);
        if(!ResumingLevel)return live;
        if(loadingHealth is {} cached)return cached;
        SavedHealth previous;
        if(ReadRoom() is {} room)
            previous=room.Health is {Valid:true} saved?saved:SavedHealth.Legacy(room.Party,
                MultiplayerSettingsStorage.MobsHpMultiplier,MultiplayerSettingsStorage.BossesHpMultiplier);
        else previous=MUser.GetCurrentCoopId()?.StartsWith("import_",StringComparison.Ordinal)==true
            ?SavedHealth.Capture(default,1):live;
        loadingHealth=previous;
        return previous;
    }

    private long _continueCatchupUntilMs;

    internal void MarkContinueSaveResumed()
    {
        if(pendingJoinLanding==null)_continueCatchupUntilMs = Environment.TickCount64 + 10000;
    }

    private void TickContinueCatchupAndCheckpoints(NetNode n, long now)
    {
        if (n.IsHost || IsJoinPlacementPending(n))
            return;

        // After a Continue-save load, if guest restored in a stale sublevel or previous biome
        // while host is already on a different map/branch, auto-follow host so combat syncs cleanly.
        if (_continueCatchupUntilMs != 0)
        {
            if (now > _continueCatchupUntilMs)
            {
                _continueCatchupUntilMs = 0;
            }
            else if (following == 0 && TravelReady &&
                     TryGetCurrentVisibilityContext(out var localMap, out var localBranch) &&
                     locations.TryGetValue(1, out var hostLoc) &&
                     now - hostLoc.Seen <= 3500 &&
                     hostLoc.Ready &&
                     !string.IsNullOrEmpty(hostLoc.Map))
            {
                if (!string.Equals(hostLoc.Map, localMap, StringComparison.Ordinal) ||
                    hostLoc.Branch != localBranch || NeedsHostSeedConvergence(hostLoc))
                {
                    _continueCatchupUntilMs = 0;
                    Logger.Information(
                        "[Together] Continue-save location mismatch local={LocalMap}#{LocalBranch} host={HostMap}#{HostBranch}; auto-converging to host",
                        localMap, localBranch, hostLoc.Map, hostLoc.Branch);
                    Follow(1, automatic: true);
                    return;
                }
                else
                {
                    _continueCatchupUntilMs = 0;
                }
            }
        }

    }

    private void RememberRoom(dc.User user,bool savedLevel=false)
    {
        try
        {
            if (MUser.GetCurrentCoopId() is not {} id || ResumingLevel) return;
            int seed=user.mainGameData?.gameSeed??0;
            var prior=ReadRoom();
            if(prior?.RunSeed!=seed)prior=null;
            int acquired=seed>0 && traversalSeed==seed && traversalWorld==id ? sharedTraversal : 0;
            if(acquired==0&&prior!=null)acquired=prior.TraversalMask&15;
            var health=savedLevel?Mobs.Bosses.BossHpScaling.WithSerializedBases(
                CaptureCurrentHealth(_net,_net?.CombatPartySize??1)):prior?.Health;
            var state=new RoomState(id,health?.Party??prior?.Party??1,seed,acquired,health);
            var path=RoomPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp=path+"."+Environment.ProcessId+".tmp";
            File.WriteAllBytes(tmp,JsonSerializer.SerializeToUtf8Bytes(state));
            File.Move(tmp,path,true);
            PersistRoomBlueprint(user,id);
            if(personalNet==_net && personalRoomSeed==seed && personalRoomWorld==id)FlushPersonalClocks();
            if (_net is { IsAlive: true, IsHost: true } hostNet && LobbySession._inActualRun)
                hostNet.SendTogether($"saveSync|{Area}|1");
        }
        catch(Exception e){Logger.Warning(e,"[Together] Room cache failed");}
    }

    private static int nativeGameLoadDepth,nativeCustomGameDepth;
    internal static bool IsReadingNativeCustomRun=>nativeCustomGameDepth>0;

    internal static string GuestFile(string world,int slot) => PersonalSaveBoundary.CheckpointPath(slot,world);

#if TOGETHER_QA
    // Prior regression fixtures can inspect their own saved baselines. A production
    // client cannot deserialize, write, or return to a legacy independent guest save.
    internal static string? LoadingGuestFile => null;
    internal static string? GuestFile()=>MUser.GetCurrentCoopId() is {} world ? GuestFile(world,LobbySession.ResolveSaveSlotNumber(null)):null;
    internal static bool HasGuestFile(int? exactRunSeed=null)
    {
        int slot=LobbySession.ResolveSaveSlotNumber(null);
        if(MUser.GetCoopIdForSlot(slot) is not {} world) return false;
        var path=LobbySession.GetAbsoluteSavePath(GuestFile(world,slot));
        try
        {
            if(!File.Exists(path) || !File.Exists(path+".sha256")) return false;
            return PersonalSaveBoundary.IsCheckpoint(slot,world,File.ReadAllBytes(path),
                File.ReadAllText(path+".sha256"),exactRunSeed);
        }
        catch(IOException) { return false; }
    }
#endif

    private static (dc.User Room,dc.User? Previous)? borrowedGuestUser;
    internal static bool IsGuestNativeRoomUser(dc.User? user)=> user!=null &&
        LobbySession.CurrentRole==NetRole.Client &&
        ((nativeGameLoadDepth>0 && SameNativeProxy(user,blankNativeUser)) || (borrowedGuestUser is {} pair && SameNativeProxy(user,pair.Room)));

    internal static bool IsBorrowedGuestUser(dc.User? user)=>
        user!=null && borrowedGuestUser is {} pair && SameNativeProxy(user,pair.Room);

    internal static bool IsBorrowedGuestRunLive()=>
        borrowedGuestUser is {} pair && dc.pr.Game.Class.ME is {destroyed:false} activeGame &&
        SameNativeProxy(activeGame.user,pair.Room);

    internal static void RestoreNativeUserAfterGuest(bool enteringLocalGame=false)
    {
        if(borrowedGuestUser is not {} pair || LobbySession.CurrentRole==NetRole.Client) return;
        // The native hero/renderer continues to read Main.user during the host-disconnect
        // countdown. Never swap its owner out while that still-live run is rendering.
        if(!enteringLocalGame && dc.pr.Game.Class.ME is {destroyed:false}) return;
        var main=dc.Main.Class.ME;
        if(main!=null && SameNativeProxy(main.user,pair.Room)) main.user=pair.Previous??new dc.User();
        borrowedGuestUser=null;
    }

    private void InstallResume()
    {
        dc.Hook_Main.getGame += (orig,main,mode) =>
        {
            // v35 Main.getGame #5644 pc29..34 runs Save.tryLoad for a Rush
            // too. The previous room User was released by cleanUser at pc4.
            // Bind the same isolated slot and replacement before native world
            // generation, including the nested launch from a custom door.
            bool fresh=mode is dc.LaunchMode.NewGame or dc.LaunchMode.NewBossRushGame;
            bool coOp=LobbySession.CurrentRole!=NetRole.None &&
                (fresh || mode is dc.LaunchMode.LoadSave);
            if(!coOp) { RestoreNativeUserAfterGuest(enteringLocalGame:true);return orig(main,mode); }
            bool guest = LobbySession.CurrentRole==NetRole.Client;
            if(guest && mode is dc.LaunchMode.LoadSave) return null!; // Fail closed; guest auto-launch only uses an in-memory NewGame.
            var priorSlot=nativeSlot;
            var priorBlank=blankNativeUser;
            var pickedSlot=SelectedNativeSlot(LobbySession.CurrentRole);
            var options=main.options;
            int? outsideSlot=options?.curSlot;
            // Some vanilla LoadSave branches pass options.curSlot explicitly instead of
            // querying fileName(null). Pin just the synchronous native loader, never the
            // solo menu, and don't save the Options object while temporarily pinned.
            var oldUser=main.user??LobbySession.GetTitleScreen()?.user;
            bool success=false;
            bool custom=mode is dc.LaunchMode.NewGame {Param0:true} or dc.LaunchMode.NewBossRushGame {Param0:true};
            nativeSlot=pickedSlot;
            blankNativeUser=null;
            nativeGameLoadDepth++;
            if(custom) nativeCustomGameDepth++;
            try
            {
                if(options!=null) options.curSlot=pickedSlot.Number;
                if (fresh && (guest ||
                    !File.Exists(Path.Combine(pickedSlot.Root,NativeSlotName(pickedSlot.Number)))))
                {
                    // Even an empty slot can inherit Main.user from another slot.
                    // Construction and assignment are part of the loading scope.
                    blankNativeUser=new dc.User();
                    main.user=blankNativeUser;
                    Logger.Information("[Together][Save] Co-op UI slot={Number} index={Index}: fresh isolated User (guest={Guest})",
                        pickedSlot.Number+1,pickedSlot.Number,guest);
                }
                if(!guest && mode is dc.LaunchMode.LoadSave)LobbySession.ObserveHostContinueNativeLoad(null);
                var created=orig(main,mode);
                if(!guest && mode is dc.LaunchMode.LoadSave)LobbySession.ObserveHostContinueNativeLoad(created?.user!=null);
                if (created?.user is {} actual)
                {
                    liveSaveSlot=(actual,pickedSlot);
                    if(guest) borrowedGuestUser=(actual,borrowedGuestUser is {} prior && SameNativeProxy(oldUser,prior.Room) ? prior.Previous:oldUser);
                    success=true;
                }
                return created!;
            }
            finally
            {
                var temporary=blankNativeUser;
                nativeSlot=priorSlot;
                blankNativeUser=priorBlank;
                nativeGameLoadDepth--;
                if(custom) nativeCustomGameDepth--;
                try
                {
                    // Main.getGame clears Main.user before Save.tryLoad. An exception
                    // between the two calls must not detach a still-live guest.
                    if (!success && (main.user==null || (temporary!=null && SameNativeProxy(main.user,temporary))))
                        main.user=oldUser;
                }
                finally
                {
                    // An untouched title screen can legitimately have no slot yet.
                    if(options!=null) options.curSlot=outsideSlot;
                }
            }
        };
        dc.tool.Hook__Save.tryLoad += orig =>
        {
            if (blankNativeUser!=null && nativeGameLoadDepth>0) return blankNativeUser;
            if (LobbySession.ShouldUseMultiplayerSaveStore() &&
                !File.Exists(LobbySession.GetAbsoluteSavePath(LobbySession.GetMultiplayerSaveRelativeFilePath(null))))
                return null!;
            return orig();
        };
        dc.tool.Hook__File.exists+=(orig,k)=>
        {
            string? key=k?.ToString();
            if (LobbySession.TryReadScopedCustomRunRules(key)!=null) return true;
            return TryNativeSavePath(key,out var path,out _) ? File.Exists(path) : orig(k);
        };
        dc.tool.Hook__File.getBytes+=(orig,k)=>
        {
            if (LobbySession.TryReadScopedCustomRunRules(k?.ToString()) is {} custom)
            {
                var customBytes=dc.haxe.io.Bytes.Class.alloc(custom.Length);
                Marshal.Copy(custom,0,customBytes.b,custom.Length);
                return customBytes;
            }
            if (!TryNativeSavePath(k?.ToString(),out string path,out _)) return orig(k);
            try
            {
                var f=new FileInfo(path);
                return f.Exists && f.Length is >=0 and <=33554432?NativeSaveBytes(File.ReadAllBytes(path)):null!;
            }
            catch (IOException) { return null!; }
            catch (UnauthorizedAccessException) { return null!; }
        };
        InstallNativeSlotFiles();
    }

#if TOGETHER_QA
    // Kept for retained Alpha 6.4.6 test material; production has no guest save path.
    private void WriteGuestCheckpoint() { }
#endif
}
