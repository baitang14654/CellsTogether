using dc.en.inter;
using dc.h2d;
using dc.ui.pause;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal readonly record struct DebugMapEntry(string Id, string Label);

    private readonly Dictionary<int, int> remoteCurseCounts = new();
    private int lastSentCurse = int.MinValue;
    private long nextCurseSyncAt;

    private dc.h2d.Object? pauseOverlayRoot;
    private bool debugPanelExpanded;
    private int debugActionTab;
    private string? debugConfirmMap;
    private (NetNode Session,string Map,long Until)? approvedHostDebugArrival;
    private string DebugArea=>me?._level?.map?.id?.ToString() ??
        dc.pr.Game.Class.ME?.hero?._level?.map?.id?.ToString() ?? "";
    private int debugCategoryIndex;
    private int debugPageIndex;
    private bool pauseUiRebuildRequested;
    private long lastPauseMenuRefreshAt;
    private string lastPauseMenuSignature = "";

    private static readonly (string Title, DebugMapEntry[] Maps)[] DebugMapCategories =
    [
        ("主线关卡",
        [
            new("PrisonStart", "被囚者的牢房"),
            new("PrisonCourtyard", "有罪者的大道"),
            new("SewerShort", "猛毒下水道"),
            new("PrisonDepths", "监狱深处"),
            new("PrisonCorrupt", "腐化牢房"),
            new("PrisonRoof", "壁垒"),
            new("Ossuary", "藏骨堂"),
            new("SewerDepths", "旧下水道"),
            new("StiltVillage", "雾萦港湾"),
            new("AncientTemple", "沉睡的庇护所"),
            new("Cemetery", "墓地"),
            new("ClockTower", "钟楼"),
            new("Crypt", "被遗忘的陵墓"),
            new("Cavern", "山洞"),
            new("Castle", "山巅城堡"),
            new("Distillery", "废弃酿酒厂"),
            new("Astrolab", "观星台"),
        ]),
        ("DLC关卡",
        [
            new("Greenhouse", "荒废植物园"),
            new("Swamp", "被放逐者的沼泽"),
            new("Tumulus", "崩坏神庙"),
            new("Cliff", "不死海滩"),
            new("BoatDock", "旧港码头"),
            new("Shipwreck", "感染船骸"),
            new("Lighthouse", "灯塔"),
            new("Bank", "银行"),
            new("PurpleGarden", "城堡外围"),
            new("DookuCastle", "德古拉城堡"),
            new("DookuCastleHard", "德古拉城堡·强化"),
            new("RichterCastle", "里希特模式"),
        ]),
        ("Boss关",
        [
            new("Bridge", "黑色大桥·看守者"),
            new("BeholderPit", "作呕地窖·肿胀眼魔"),
            new("SwampHeart", "巢穴·蜱虫之母"),
            new("TopClockTower", "时钟室·时光守护者"),
            new("Giant", "守护者的居所·巨人"),
            new("GardenerStage", "陵墓·稻草人"),
            new("Throne", "王座之间·王手"),
            new("QueenArena", "山巅王冠·女王"),
            new("DeathArena", "死神大墓地·死神"),
            new("DookuArena", "主堡·德古拉"),
            new("Observatory", "观星台·收藏家"),
        ]),
        ("过渡区",
        [
            new("T_Courtyard", "过渡·有罪者大道"),
            new("T_SewerShort", "过渡·猛毒下水道"),
            new("T_Greenhouse", "过渡·荒废植物园"),
            new("T_PrisonDepths", "过渡·监狱深处"),
            new("T_PrisonCorrupt", "过渡·腐化牢房"),
            new("T_Roof", "过渡·壁垒"),
            new("T_Ossuary", "过渡·藏骨堂"),
            new("T_SewerDepths", "过渡·旧下水道"),
            new("T_Swamp", "过渡·沼泽"),
            new("T_Bridge", "过渡·黑色大桥"),
            new("T_BeholderPit", "过渡·作呕地窖"),
            new("T_SwampHeart", "过渡·巢穴"),
            new("T_AfterBridge", "过渡·大桥后"),
            new("T_AfterSwamp", "过渡·沼泽后"),
            new("T_AfterDeathArena", "过渡·死神后"),
            new("T_AncientTemple", "过渡·庇护所"),
            new("T_Cemetery", "过渡·墓地"),
            new("T_Tumulus", "过渡·崩坏神庙"),
            new("T_AfterTumulus", "过渡·神庙后"),
            new("T_ClockTower", "过渡·钟楼"),
            new("T_Crypt", "过渡·陵墓"),
            new("T_Cavern", "过渡·山洞"),
            new("T_Cliff", "过渡·不死海滩"),
            new("T_TopClockTower", "过渡·时钟室"),
            new("T_Giant", "过渡·守护者居所"),
            new("T_GardenerStage", "过渡·稻草人"),
            new("T_Castle", "过渡·山巅城堡"),
            new("T_Distillery", "过渡·酿酒厂"),
            new("T_BoatDock", "过渡·旧港"),
            new("T_Lighthouse", "过渡·灯塔"),
            new("T_Queen", "过渡·女王"),
            new("T_Throne", "过渡·王座之间"),
            new("T_Astrolab", "过渡·观星台"),
            new("T_Observatory", "过渡·收藏家"),
            new("T_Bank", "过渡·银行"),
            new("T_PurpleGarden", "过渡·城堡外围"),
            new("T_DookuCastle", "过渡·德古拉城堡"),
            new("T_DookuCastleHard", "过渡·强化城堡"),
            new("T_DeathArena", "过渡·死神"),
            new("T_DookuArena", "过渡·德古拉"),
        ])
    ];

    private static readonly Dictionary<string, string> MapDisplayNames = BuildMapDisplayNameLookup();

    private static Dictionary<string, string> BuildMapDisplayNameLookup()
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Challenge"] = "挑战裂隙",
            ["T_RoofAfterPrison"] = "过渡·壁垒(监狱后)",
            ["T_OssuaryAfterPrison"] = "过渡·藏骨堂(监狱后)",
            ["T_SewerDepthsAfterPrison"] = "过渡·旧下水道(腐化后)",
            ["T_SwampAfterPrison"] = "过渡·沼泽(监狱后)",
            ["T_ThroneAfterDistillery"] = "过渡·王座(酿酒厂后)",
            ["T_ThroneAfterGiant"] = "过渡·王座(巨人后)",
            ["Promenade"] = "有罪者的大道",
            ["Ramparts"] = "壁垒",
        };
        foreach (var (_, maps) in DebugMapCategories)
            foreach (var entry in maps)
                dict[entry.Id] = entry.Label;
        return dict;
    }

    private static readonly Dictionary<string, string[]> FallbackNextLevelRoutes = new(StringComparer.Ordinal)
    {
        ["PrisonStart"] = ["T_Courtyard", "T_SewerShort", "T_Greenhouse"],
        ["T_Courtyard"] = ["PrisonCourtyard"],
        ["T_SewerShort"] = ["SewerShort"],
        ["T_Greenhouse"] = ["Greenhouse"],
        ["PrisonCourtyard"] = ["T_Roof", "T_Ossuary", "T_PrisonDepths"],
        ["SewerShort"] = ["T_SewerDepths", "T_Roof", "T_PrisonCorrupt"],
        ["Greenhouse"] = ["T_Swamp", "T_Roof", "T_PrisonDepths"],
        ["T_PrisonDepths"] = ["PrisonDepths"],
        ["T_PrisonCorrupt"] = ["PrisonCorrupt"],
        ["PrisonDepths"] = ["T_OssuaryAfterPrison", "T_RoofAfterPrison"],
        ["PrisonCorrupt"] = ["T_SewerDepthsAfterPrison", "T_RoofAfterPrison"],
        ["T_Roof"] = ["PrisonRoof"],
        ["T_RoofAfterPrison"] = ["PrisonRoof"],
        ["T_Ossuary"] = ["Ossuary"],
        ["T_OssuaryAfterPrison"] = ["Ossuary"],
        ["T_SewerDepths"] = ["SewerDepths"],
        ["T_SewerDepthsAfterPrison"] = ["SewerDepths"],
        ["T_Swamp"] = ["Swamp"],
        ["T_SwampAfterPrison"] = ["Swamp"],
        ["PrisonRoof"] = ["T_Bridge"],
        ["Ossuary"] = ["T_Bridge"],
        ["SewerDepths"] = ["T_BeholderPit"],
        ["Swamp"] = ["T_SwampHeart"],
        ["T_Bridge"] = ["Bridge"],
        ["T_BeholderPit"] = ["BeholderPit"],
        ["T_SwampHeart"] = ["SwampHeart"],
        ["Bridge"] = ["T_AfterBridge"],
        ["BeholderPit"] = ["T_Cemetery", "T_AncientTemple"],
        ["SwampHeart"] = ["T_AfterSwamp"],
        ["T_AfterBridge"] = ["StiltVillage", "AncientTemple", "Tumulus"],
        ["T_AfterSwamp"] = ["StiltVillage", "Cemetery", "Tumulus"],
        ["T_AfterDeathArena"] = ["StiltVillage", "Cemetery", "AncientTemple"],
        ["StiltVillage"] = ["T_ClockTower", "T_Crypt"],
        ["AncientTemple"] = ["T_ClockTower", "T_Crypt"],
        ["Cemetery"] = ["T_Cavern", "T_ClockTower"],
        ["Tumulus"] = ["T_AfterTumulus", "T_Cliff"],
        ["T_AfterTumulus"] = ["ClockTower", "Crypt"],
        ["T_ClockTower"] = ["ClockTower"],
        ["T_Crypt"] = ["Crypt"],
        ["T_Cavern"] = ["Cavern"],
        ["T_Cliff"] = ["Cliff"],
        ["ClockTower"] = ["T_TopClockTower"],
        ["Crypt"] = ["T_TopClockTower"],
        ["Cavern"] = ["T_Giant"],
        ["Cliff"] = ["T_GardenerStage"],
        ["T_TopClockTower"] = ["TopClockTower"],
        ["T_Giant"] = ["Giant"],
        ["T_GardenerStage"] = ["GardenerStage"],
        ["TopClockTower"] = ["T_Castle", "T_Distillery", "T_BoatDock"],
        ["Giant"] = ["T_Castle", "T_ThroneAfterGiant"],
        ["GardenerStage"] = ["T_Castle", "T_Distillery"],
        ["T_Castle"] = ["Castle", "Distillery", "Shipwreck", "DookuCastleHard"],
        ["T_Distillery"] = ["Distillery"],
        ["T_BoatDock"] = ["BoatDock"],
        ["Castle"] = ["T_Throne"],
        ["Distillery"] = ["T_ThroneAfterDistillery"],
        ["BoatDock"] = ["Shipwreck"],
        ["Shipwreck"] = ["T_Lighthouse"],
        ["T_Lighthouse"] = ["Lighthouse"],
        ["Lighthouse"] = ["T_Queen"],
        ["T_Queen"] = ["QueenArena"],
        ["T_Throne"] = ["Throne"],
        ["T_ThroneAfterDistillery"] = ["Throne"],
        ["T_ThroneAfterGiant"] = ["Throne"],
        ["Throne"] = ["T_Astrolab", "PrisonStart"],
        ["T_Astrolab"] = ["Astrolab"],
        ["Astrolab"] = ["T_Observatory"],
        ["T_Observatory"] = ["Observatory"],
        ["Observatory"] = ["PrisonStart"],
        ["QueenArena"] = ["PrisonStart"],
        ["T_PurpleGarden"] = ["PurpleGarden"],
        ["PurpleGarden"] = ["T_DookuCastle"],
        ["T_DookuCastle"] = ["DookuCastle"],
        ["DookuCastle"] = ["T_DeathArena"],
        ["T_DeathArena"] = ["DeathArena"],
        ["DeathArena"] = ["T_AfterDeathArena"],
        ["T_DookuCastleHard"] = ["DookuCastleHard"],
        ["DookuCastleHard"] = ["T_DookuArena"],
        ["T_DookuArena"] = ["DookuArena"],
        ["DookuArena"] = ["PrisonStart"],
        ["Bank"] = ["T_Bank"],
    };

    internal static string TravelName(string area)
    {
        if (string.IsNullOrWhiteSpace(area))
            return "未知区域";
        return MapDisplayNames.TryGetValue(area, out var label) ? label : area;
    }

    internal static int GetRemoteCurseCount(int userId)
    {
        var inst = Instance;
        if (inst == null || userId <= 0)
            return 0;
        return inst.remoteCurseCounts.TryGetValue(userId, out var c) && c > 0 ? c : 0;
    }

    internal static bool TryGetRemoteLocationSummary(int userId, out string mapId, out int branch, out bool ready)
    {
        mapId = string.Empty;
        branch = 0;
        ready = true;
        var inst = Instance;
        if (inst == null || userId <= 0)
            return false;
        if (!inst.locations.TryGetValue(userId, out var loc))
            return false;
        if (Environment.TickCount64 - loc.Seen > 12000)
            return false;
        mapId = loc.Map ?? string.Empty;
        branch = loc.Branch;
        ready = loc.Ready;
        return true;
    }

    internal static string GetLocalAreaId() => Instance?.Area ?? string.Empty;

    internal static int GetLocalBranchId()
    {
        var inst = Instance;
        if (inst != null && inst.TryGetCurrentVisibilityContext(out _, out var branch))
            return branch;
        return 0;
    }

    private void ResetCurseStatusSync()
    {
        remoteCurseCounts.Clear();
        lastSentCurse = int.MinValue;
        nextCurseSyncAt = 0;
    }

    private void TickCurseStatusSync(NetNode n)
    {
        var hero = me;
        if (hero == null || hero.destroyed)
            return;
        int curCurse = 0;
        try { curCurse = System.Math.Max(0, hero.curseCounter); } catch { return; }
        long now = Environment.TickCount64;
        if (curCurse == lastSentCurse && now < nextCurseSyncAt)
            return;
        lastSentCurse = curCurse;
        nextCurseSyncAt = now + 2500;
        n.SendTogether($"curse|{n.id}|{curCurse}");
    }

    private bool ReceiveCurseOrDebugMessage(NetNode n, int sender, string[] p)
    {
        if (p[0] == "curse")
        {
            if (p.Length != 3 || !int.TryParse(p[1], out int uid) || !int.TryParse(p[2], out int count) || uid <= 0)
                return true;
            if (n.IsHost && uid != sender)
                return true;
            if (!n.IsHost && sender != 1)
                return true;
            count = System.Math.Clamp(count, 0, 9999);
            if (uid != n.id)
                remoteCurseCounts[uid] = count;
            if (n.IsHost)
                n.SendTogether($"curse|{uid}|{count}");
            return true;
        }

        if (p[0] == "debugwarp")
        {
            if (p.Length < 2 || string.IsNullOrWhiteSpace(p[1]))
                return true;
            var targetMap = p[1].Trim();
            if (!IsValidDebugWarpTarget(targetMap))
                return true;
            // Only the room owner may change the team's Debug destination.
            // The announcement is not the authoritative map; wait for normal
            // host readiness, native seed and graph before the follower loads.
            if(!n.IsHost && sender==1 && p.Length==2 && targetMap!=Area)
            {
                approvedHostDebugArrival=(n,targetMap,Environment.TickCount64+24000);
                MultiplayerUI.PushSystemMessage($"房主选择开发传送：{TravelName(targetMap)}。等房主载入后再跟随。",5,1);
            }
            return true;
        }

        return false;
    }

    internal static bool IsValidDebugWarpTarget(string? mapId)
    {
        // A data-table id does not always support a bare LevelTransition.
        // PrisonRoofCorrupt needs its parent context; BossRushHUB must be
        // entered through the game's own Boss Rush launcher, not a debug warp.
        if (string.IsNullOrWhiteSpace(mapId) ||
            mapId.Equals("PrisonRoofCorrupt",StringComparison.OrdinalIgnoreCase) ||
            mapId.Equals("BossRushHUB",StringComparison.OrdinalIgnoreCase))
            return false;
        if (MapDisplayNames.ContainsKey(mapId))
            return true;
        try
        {
            var byId = dc.Data.Class.level?.byId;
            return byId != null && byId.exists(mapId.AsHaxeString());
        }
        catch
        {
            return false;
        }
    }

    internal List<string> ResolveCurrentLevelNextTargets()
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var level = (me??dc.pr.Game.Class.ME?.hero)?._level;
        var currentMap = DebugArea;

        void TryAdd(string? dest)
        {
            if (string.IsNullOrWhiteSpace(dest))
                return;
            if (string.Equals(dest, currentMap, StringComparison.Ordinal))
                return;
            if (string.Equals(dest, "Challenge", StringComparison.Ordinal))
                return;
            if (IsValidDebugWarpTarget(dest) && seen.Add(dest))
                results.Add(dest);
        }

        try
        {
            var list = level?.entities;
            if (list != null)
            {
                for (int i = 0; i < list.length; i++)
                {
                    if (list.getDyn(i) is not dc.Entity ent || ent.destroyed)
                        continue;
                    if (ent is dc.en.inter.exit.JumpDoor || ent is dc.en.inter.exit.SideDoor)
                        continue;
                    var dest = LevelExitSync.ResolveExitDestinationLevelId(ent);
                    TryAdd(dest);
                }
            }
        }
        catch
        {
        }

        if (results.Count == 0 && !string.IsNullOrEmpty(currentMap) &&
            FallbackNextLevelRoutes.TryGetValue(currentMap, out var fallback))
        {
            foreach (var dest in fallback)
                TryAdd(dest);
        }

        return results;
    }

    private bool CanOpenDebugControls(NetNode? n)=>n is not {IsAlive:true} ||
        n.IsHost && LobbySession._inActualRun;

    private bool CanExecuteDebugWarp(NetNode? n) => CanOpenDebugControls(n) &&
        !IsRemoteKingTransitionActive && !RecoveryBlocksManualGameplay && !ManualRecoveryInProgress(n) &&
        following==0 && !_localFakeDead &&
        (me??dc.pr.Game.Class.ME?.hero)?._level?.game is {} g && g.curCine is not {destroyed:false};

    private void SelectDebugDestination(DefaultPause ui,string target)
    {
        if(ui!=travelMenu || ui.shouldClose || !CanExecuteDebugWarp(_net) || !IsValidDebugWarpTarget(target) || target==DebugArea)return;
        debugConfirmMap=target;
        pauseUiRebuildRequested=true;
    }

    private void ConfirmDebugDestination(DefaultPause ui)
    {
        if(ui!=travelMenu || ui.shouldClose || debugConfirmMap is not {} target || !CanExecuteDebugWarp(_net))return;
        debugConfirmMap=null;
        ui.shouldClose=true;
        ExecuteDebugWarp(target);
    }

    private void TickApprovedDebugFollow(NetNode n,long now)
    {
        if(approvedHostDebugArrival is not {} a)return;
        if(a.Session!=n || n.IsHost || now>a.Until || a.Map==Area)
        {approvedHostDebugArrival=null;return;}
        if(RecoveryBlocksManualGameplay || !MayMergeNativeWorld(n) ||
           following!=0 || !locations.TryGetValue(1,out var host) || host.Map!=a.Map || !host.Ready ||
           !TeammateTravelPolicy.PositionFresh(now-host.Seen))return;
        approvedHostDebugArrival=null;
        Follow(1,automatic:true);
    }

    internal void ExecuteDebugWarp(string targetMap)
    {
        var local=me??dc.pr.Game.Class.ME?.hero;
        if (string.IsNullOrWhiteSpace(targetMap) || local?._level == null || local.destroyed || !CanExecuteDebugWarp(_net))
            return;

        if (!IsValidDebugWarpTarget(targetMap))
        {
            MultiplayerUI.PushSystemMessage($"目标地图不可用: {targetMap}", 4.0, 1.0);
            return;
        }

        var n = _net;
        if (n is { IsAlive: true } && LobbySession._inActualRun)
        {
            if (string.Equals(targetMap, Area, StringComparison.Ordinal))
            {
                MultiplayerUI.PushSystemMessage($"已在 {TravelName(targetMap)}，无需重复传送", 3.0, 0.8);
                return;
            }
            if(!n.IsHost)return;

            if (IsRemoteKingTransitionActive)
                return;

            var fromMap = Area;
            Logger.Information("[DebugWarp] Host warping {From} -> {To}", fromMap, targetMap);
            MultiplayerUI.PushSystemMessage($"Debug 传送：{TravelName(fromMap)} → {TravelName(targetMap)}", 4.5, 1.0);
            WatchCrossing(fromMap, targetMap);
            n.SendTogether($"debugwarp|{targetMap}");
            Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
            PrepareRemoteKingsForLevelTransition($"debug-warp:{targetMap}");
            try
            {
                _ = new dc.cine.LevelTransition(targetMap.AsHaxeString(), null, null, null, Ref<bool>.Null);
            }
            catch (Exception ex)
            {
                FinishRemoteKingLevelTransition();
                Logger.Warning(ex, "[DebugWarp] Host LevelTransition failed for {Map}", targetMap);
                MultiplayerUI.PushSystemMessage($"传送 {TravelName(targetMap)} 失败", 5.0, 1.0);
            }
            return;
        }

        // Solo debug warp
        Logger.Information("[DebugWarp] Solo warping {From} -> {To}", DebugArea, targetMap);
        MultiplayerUI.PushSystemMessage($"Debug 传送 → {TravelName(targetMap)}", 3.5, 1.0);
        try
        {
            _ = new dc.cine.LevelTransition(targetMap.AsHaxeString(), null, null, null, Ref<bool>.Null);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "[DebugWarp] Solo LevelTransition failed for {Map}", targetMap);
            MultiplayerUI.PushSystemMessage($"传送 {TravelName(targetMap)} 失败", 5.0, 1.0);
        }
    }

    private long nextDownedPauseAt;
    private bool ReadDownedEsc()
    {
#if TOGETHER_QA
        if(Qa645Scenario=="guest652" && qa654EscPending){qa654EscPending=false;return true;}
#endif
        return SafeKeyPressed(27);
    }
    private void TickDownedPause(NetNode n)
    {
        if(!n.IsAlive || !_localFakeDead || typing || IsRemoteKingTransitionActive ||
           me?._level is not {destroyed:false} || travelMenu is {destroyed:false} ||
           Environment.TickCount64<nextDownedPauseAt || !ReadDownedEsc())return;
        nextDownedPauseAt=Environment.TickCount64+350;
        try{travelMenu=new DefaultPause();pauseUiRebuildRequested=true;}
        catch(Exception e){Logger.Debug(e,"[Together] Downed ESC menu was unavailable during a native scene");}
    }

    private void InstallPauseMenuUi()
    {
        Hook_DefaultPause.onDispose += (orig, ui) =>
        {
            if (ui == travelMenu)
            {
                ClearPauseOverlay();
                travelMenu = null;
                CloseTradePanel();
                debugPanelExpanded=false;debugConfirmMap=null;
            }
            orig(ui);
        };

        Hook_DefaultPause.update += (orig, ui) =>
        {
            orig(ui);
            var actor=me??dc.pr.Game.Class.ME?.hero;
            if (ui.destroyed || ui.shouldClose || ui.root == null || actor?._level == null || actor.destroyed)
                return;
            try
            {
                var n = _net;
                bool inCoop = n is { IsAlive: true } && LobbySession._inActualRun;
                long now = Environment.TickCount64;

                // F9 quick toggle for Debug drawer while ESC is open
                if (travelMenu == ui && !typing && CanOpenDebugControls(n) && SafeKeyPressed(120)) // F9 opens the drawer, not a warp.
                {
                    debugPanelExpanded = !debugPanelExpanded;
                    debugConfirmMap=null;
                    pauseUiRebuildRequested = true;
                }

                string sig = BuildPauseUiSignature(n, inCoop, now);
                bool needBuild = travelMenu != ui || pauseUiRebuildRequested ||
                    (now - lastPauseMenuRefreshAt >= 450 && !string.Equals(sig, lastPauseMenuSignature, StringComparison.Ordinal));

                if (needBuild)
                {
                    bool firstOpen = travelMenu != ui;
                    travelMenu = ui;
                    if (firstOpen)
                        menuOpened = now;
                    pauseUiRebuildRequested = false;
                    lastPauseMenuRefreshAt = now;
                    lastPauseMenuSignature = sig;
                    BuildBeautifiedPauseOverlay(ui, n, inCoop, now);
                    if (firstOpen)
                        Logger.Information("[Travel] ESC menu rows={Rows} debug={Debug}", menuPlayers.Count, debugPanelExpanded);
                }

                if (inCoop)
                {
                    if(!typing && SafeKeyPressed(71))SendRallySignal(); // G in the pause menu only.
#if TOGETHER_QA
                    Qa6412RallyPanel(ui);
#endif
                    if(!typing && !debugPanelExpanded)
                        for (int i = 0; i < menuPlayers.Count && i < 4; i++)
                            if (SafeKeyPressed(49 + i))
                                SelectTraveler(ui, menuPlayers[i]);
#if TOGETHER_QA
                    if (menuPlayers.Count > 0 &&
                        (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") == "travel" ||
                         Environment.GetEnvironmentVariable("QA_MAPS")?.StartsWith("slot7") == true) &&
                        now - menuOpened > 700)
                    {
                        SelectTraveler(ui, menuPlayers[0]);
                    }
#endif
                }
            }
            catch (Exception e)
            {
                Logger.Warning(e, "[Travel] Pause panel unavailable");
            }
        };
    }

    private static bool SafeKeyPressed(int keyCode)
    {
        try { return dc.hxd.Key.Class.isPressed(keyCode); }
        catch { return false; }
    }

    private void ClearPauseOverlay()
    {
        if (pauseOverlayRoot != null)
        {
            try { pauseOverlayRoot.remove(); } catch { }
            pauseOverlayRoot = null;
        }
        lastPauseMenuSignature = "";
    }

    private string BuildPauseUiSignature(NetNode? n, bool inCoop, long now)
    {
        var sb = new System.Text.StringBuilder(128);
        sb.Append(DebugArea).Append('|').Append(ManualRecoveryInProgress(n)?'R':'-').Append('|').Append(travelMenu?.root?.getScene()?.width??0).Append('|').Append(debugPanelExpanded ? '1' : '0')
          .Append('|').Append(debugCategoryIndex).Append('|').Append(debugPageIndex).Append('|').Append(debugConfirmMap)
          .Append('|').Append(CanExecuteDebugWarp(n)).Append('|').Append(debugActionTab)
          .Append('|').Append(tradeDrawerOpen).Append('|').Append(tradeUi).Append('|').Append(tradeTarget).Append('|').Append(tradeSelected);
        if (inCoop && n != null)
        {
            foreach (var (id, loc) in locations.OrderBy(e => e.Key))
            {
                if (id == n.id || now - loc.Seen >= TeammateTravelPolicy.MaxVisualRosterAgeMs) continue;
                int curse = GetRemoteCurseCount(id);
                sb.Append(';').Append(id).Append(':').Append(loc.Map).Append(':').Append(loc.Branch)
                  .Append(':').Append(curse).Append(':').Append((int)TeammateAvailability(n,id,now,forMenu:true));
            }
        }
        return sb.ToString();
    }

    private void BuildBeautifiedPauseOverlay(DefaultPause ui, NetNode? n, bool inCoop, long now)
    {
        ClearPauseOverlay();

        menuPlayers.Clear();
        if (inCoop && n != null)
        {
            foreach (var (id, loc) in locations.OrderBy(e => e.Key))
                if (id != n.id && now - loc.Seen < TeammateTravelPolicy.MaxVisualRosterAgeMs)
                    menuPlayers.Add(id);
        }

        // Snapshot remote HP for display in the teammate cards
        var hpById = new Dictionary<int, (int Life, int MaxLife)>();
        if (inCoop && n != null && n.TryGetRemoteHpSnapshots(out var snaps))
        {
            try
            {
                foreach (var s in snaps)
                    hpById[s.Id] = (s.Life, s.MaxLife);
            }
            finally
            {
                NetNode.ReleaseConsumedList(snaps);
            }
        }

        var root = new dc.h2d.Object(ui.root);
        pauseOverlayRoot = root;
        if(inCoop && n!=null && ui.root.getScene() is {} scene)
        {
            const double buttonWidth=126;
            var pt=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null){x=scene.width-14-buttonWidth,y=14};
            root.globalToLocal(pt);
            bool unavailable=ManualRecoveryInProgress(n) || !CanAskManualRecovery(n);
            var restore=AddInteractivePillButton(root,System.Math.Max(14,pt.x),System.Math.Max(8,pt.y),buttonWidth,26,
                ManualRecoveryInProgress(n)?"恢复中…":"手动恢复",
                unavailable?0x292B35:0x263347,0x3A506F,unavailable?0x686970:0xCFA054,
                unavailable?0xA1A7B8:0xF5DFAB,0.70,()=>AskManualWorldRecovery(ui));
#if TOGETHER_QA
            Qa6413RememberRecoveryButton(restore,unavailable);
#endif
        }
#if TOGETHER_QA
        else if(!inCoop)Qa6413SoloPauseWitness(ui);
#endif

        const double mainX = 14.0;
        const double mainY = 14.0;
        double sceneW=ui.root.getScene()?.width??1280;
        double mainW=Math.Min(406,Math.Max(286,sceneW-28));
        const double headerH = 34.0;
        const double rowH = 70.0;
        const double rowGap = 7.0;

        double bodyH = menuPlayers.Count > 0
            ? 8.0 + menuPlayers.Count * (rowH + rowGap) + 4.0
            : 34.0;
        double mainH = headerH + bodyH + (inCoop?54.0:0.0);

        var mainContainer = new dc.h2d.Object(root);
        mainContainer.x = mainX;
        mainContainer.y = mainY;
        // On narrow windows, allow the intentionally opened developer drawer to
        // take this corner instead of drawing two overlapping hit targets.
        mainContainer.visible=inCoop &&
            !(debugPanelExpanded && CanOpenDebugControls(n) && sceneW<816);

        var bg = new Graphics(mainContainer);
        DrawGothicPanel(bg, mainW, mainH, headerH, accentColor: 0xCFA054);

        // Header emblem + title
        DrawDiamond(bg, 14.0, 15.0, 4.0, 0xF5D276);
        var title = dc.Assets.Class.makeText(
            (inCoop ? "联机队友 · 传送到队友" : "共生 · 单人模式").AsHaxeString(),
            0xF6DC8C,
            false,
            mainContainer);
        title.customScale = 0.68;
        title.onResize();
        title.x = 24.0;
        title.y = 7.0;

        if(CanOpenDebugControls(n) && ui.root.getScene() is {} debugScene)
        {
            const double w=126;
            var buttonP=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null)
                {x=Math.Max(12,debugScene.width-14-w),y=inCoop?45:14};
            root.globalToLocal(buttonP);
            var debugToggle=AddInteractivePillButton(root,buttonP.x,buttonP.y,w,24,
                debugPanelExpanded?"收起开发工具":"开发工具 [F9]",
                0x263448,0x364968,0x55708D,0xCFDCEF,.58,()=>
                {debugPanelExpanded=!debugPanelExpanded;debugConfirmMap=null;pauseUiRebuildRequested=true;});
#if TOGETHER_QA
            Qa651UiControl("debug-toggle",debugToggle);
#endif
            if(debugPanelExpanded)
            {
                double drawerX=Math.Max(8,debugScene.width-14-372);
                double drawerY=inCoop?75:44;
                var drawerP=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null){x=drawerX,y=drawerY};
                root.globalToLocal(drawerP);
                if(debugActionTab==0)BuildDebugWarpDrawer(root,ui,drawerP.x,drawerP.y);
                else BuildDebugActionDrawer(root,ui,drawerP.x,drawerP.y);
            }
        }

        if(inCoop)
        {
            if(n!=null)BuildTradeUi(root,mainContainer,n,ui,mainW,mainH,mainX,mainY);
            bool held=IsRecoveryBarrierBlocking(n);
            var rallyButton=AddInteractivePillButton(mainContainer,x:9.0,y:mainH-26.0,w:mainW-18.0,h:19.0,
                label:held?"正在核验世界 · 稍后可再次传送":"发送集合信号 [G] · 不会自动传送队友",
                baseBg:0x24321F,hoverBg:0x35482D,border:0x829257,textColor:0xEBF5BD,scale:0.50,
                onClick:()=>{SendRallySignal();});
#if TOGETHER_QA
            Qa6412RememberRallyNativeButton(rallyButton);
#endif
        }
        if (menuPlayers.Count == 0)
        {
            var hint = dc.Assets.Class.makeText(
                (inCoop ? "暂无在线队友" : "单人模式 · 无队友传送").AsHaxeString(),
                0x8FA2C2,
                false,
                mainContainer);
            hint.customScale = 0.56;
            hint.onResize();
            hint.x = 12.0;
            hint.y = headerH + 9.0;
        }
        else
        {
            TryGetCurrentVisibilityContext(out var localMap, out var localBranch);
            for (int i = 0; i < menuPlayers.Count; i++)
            {
                int id = menuPlayers[i];
                var loc = locations[id];
                string rawName = n != null && n.TryGetRemoteUsername(id, out var user) && !string.IsNullOrWhiteSpace(user)
                    ? TogetherRules.Clean(user, 10)
                    : (id == 1 ? "房主" : $"玩家{id}");
                string roleTag = id == 1 ? "房主" : "队友";
                string mapLabel = TravelName(loc.Map);
                bool sameMap = string.Equals(loc.Map, localMap, StringComparison.Ordinal);
                bool inSub = loc.Branch != 0;
                int curse = GetRemoteCurseCount(id);
                hpById.TryGetValue(id, out var hp);
                int safeMax = System.Math.Max(1, hp.MaxLife);
                int safeLife = hp.MaxLife > 0 ? System.Math.Clamp(hp.Life, 0, safeMax) : 0;
                bool hasHp = hp.MaxLife > 0;
                bool downed = hasHp && safeLife <= 0;

                double ry = headerH + 8.0 + i * (rowH + rowGap);
                var rowObj = new dc.h2d.Object(mainContainer);
                rowObj.x = 8.0;
                rowObj.y = ry;
                double rw = mainW - 16.0;
                double actionW = mainW >= 370 ? 146.0 : 126.0;
                double actionX = rw-actionW-8.0;
                const double barX = 12.0, barY = 55.0, barW = 98.0, barH = 7.0;

                var rowBg = new Graphics(rowObj);
                void RedrawRow(bool hovered)
                {
                    rowBg.clear();
                    int fill = hovered ? 0x222E4B : 0x141A2B;
                    int border = hovered ? 0xE2B55A : (downed ? 0x9E353B : (curse > 0 ? 0x8A52C7 : 0x2B3652));
                    FillRect(rowBg, 0, 0, rw, rowH, border, 1.0);
                    FillRect(rowBg, 1, 1, rw - 2, rowH - 2, fill, 0.96);

                    // Left role/hover accent stripe
                    int stripe = hovered ? 0xF5CE6E : (id == 1 ? 0xCFA054 : 0x5B92CC);
                    FillRect(rowBg, 1, 1, 3, rowH - 2, stripe, 1.0);

                    // Hotkey pill [1]
                    FillRect(rowBg, 9, 7, 22, 16, hovered ? 0x4A3818 : 0x222B42, 1.0);
                    FillRect(rowBg, 10, 8, 20, 14, hovered ? 0x2F230E : 0x161D2F, 1.0);

                    // Mini HP bar
                    FillRect(rowBg, barX - 1, barY - 1, barW + 2, barH + 2, 0x070A12, 1.0);
                    FillRect(rowBg, barX, barY, barW, barH, 0x1A2233, 1.0);
                    if (hasHp && safeLife > 0)
                    {
                        double pct = (double)safeLife / safeMax;
                        int barCol = pct <= 0.25 ? 0xD43F46 : pct <= 0.55 ? 0xDF9434 : 0x42BD68;
                        FillRect(rowBg, barX, barY, System.Math.Max(2.0, barW * pct), barH, barCol, 1.0);
                        FillRect(rowBg, barX, barY, System.Math.Max(2.0, barW * pct), 2.0, 0xFFFFFF, 0.22);
                    }
                }
                RedrawRow(false);

                var keyTxt = dc.Assets.Class.makeText($"{i + 1}".AsHaxeString(), 0xF6D986, false, rowObj);
                keyTxt.customScale = 0.56;
                keyTxt.onResize();
                keyTxt.x = 16.0;
                keyTxt.y = 8.0;

                var nameTxt = dc.Assets.Class.makeText($"{rawName} ({roleTag})".AsHaxeString(), 0xF5E9CE, false, rowObj);
                nameTxt.customScale = 0.62;
                nameTxt.onResize();
                nameTxt.x = 36.0;
                nameTxt.y = 3.0;

                var availability=TeammateAvailability(n,id,now,forMenu:true);
                bool mayTravel=availability==TeammateTravelState.Ready;
                string locLabel = sameMap
                    ? (loc.Branch==localBranch?"同区":"同图 · 不同区域")
                    : TrimLabel(mapLabel,mainW>=370?10:6)+(inSub?" · 子区":"");
                var mapTxt = dc.Assets.Class.makeText(locLabel.AsHaxeString(), sameMap ? 0x8DE8B0 : 0x88D4F5, false, rowObj);
                mapTxt.customScale = 0.54;
                mapTxt.onResize();
                mapTxt.x = 12.0;
                mapTxt.y = 26.0;

                string statusStr = downed
                    ? "已倒地"
                    : curse > 0
                        ? $"诅咒 {curse}"
                        : hasHp
                            ? $"{safeLife}/{safeMax}"
                            : (sameMap ? "同图" : "跨图");
                int statusColor = downed ? 0xFF8A8A : curse > 0 ? 0xD8A3FF : 0xB8C9E0;
                var subTxt = dc.Assets.Class.makeText(statusStr.AsHaxeString(), statusColor, false, rowObj);
                subTxt.customScale = 0.45;
                subTxt.onResize();
                subTxt.x = 118.0;
                subTxt.y = 46.0;
                if(mainW<346 && hasHp && !downed && curse==0)
                    subTxt.visible=false;

                string actionText=mayTravel?"传送到此队友":TeammateTravelPolicy.Text(availability);
                if(mayTravel)
                {
                    int capturedId=id;
                    var teammateAction=AddInteractivePillButton(rowObj,actionX,18,actionW,32,actionText,
                        0x263348,0x385779,0xA78656,0xFFE8BA,.52,()=>SelectTraveler(ui,capturedId));
#if TOGETHER_QA
                    Qa651UiControl("teammate-"+capturedId,teammateAction);
#endif
                }
                else
                {
                    string shown=TrimLabel(actionText,10);
                    var goTxt=dc.Assets.Class.makeText(shown.AsHaxeString(),0x9DA8B9,false,rowObj);
                    goTxt.customScale=.47;goTxt.onResize();
                    goTxt.x=actionX+Math.Max(3.0,(actionW-SafeTextWidth(goTxt,shown))/2);goTxt.y=22;
                }
            }
        }

    }

    private void BuildDebugWarpDrawer(dc.h2d.Object root, DefaultPause ui, double x, double y)
    {
        const double panelW = 372.0;
        const double headerH = 30.0;
        const int pageSize = 12;

        if (debugCategoryIndex < 0 || debugCategoryIndex >= DebugMapCategories.Length)
            debugCategoryIndex = 0;

        var nextTargets = ResolveCurrentLevelNextTargets();
        int branchCount = System.Math.Min(nextTargets.Count, 3);
        var (_, maps) = DebugMapCategories[debugCategoryIndex];
        int totalPages = System.Math.Max(1, (maps.Length + pageSize - 1) / pageSize);
        if (debugPageIndex < 0 || debugPageIndex >= totalPages)
            debugPageIndex = 0;

        int startIdx = debugPageIndex * pageSize;
        int visibleCount = System.Math.Min(pageSize, maps.Length - startIdx);
        int rows = (visibleCount + 1) / 2;

        double nextSectionH = 36.0 + (branchCount > 1 ? 26.0 : 0.0);
        double tabsH = 28.0;
        double gridH = rows * 29.0 + 6.0;
        double pagerH = totalPages > 1 ? 28.0 : 4.0;
        double panelH = headerH + 8.0 + nextSectionH + 8.0 + tabsH + 6.0 + gridH + pagerH + 6.0;

        var drawer = new dc.h2d.Object(root);
        drawer.x = x;
        drawer.y = y;

        var bg = new Graphics(drawer);
        DrawGothicPanel(bg, panelW, panelH, headerH, accentColor: 0xE3B254);

        DrawDiamond(bg, 14.0, 15.0, 4.0, 0xFFCF66);
        var hdr = dc.Assets.Class.makeText("Debug 传送控制台".AsHaxeString(), 0xFFE494, false, drawer);
        hdr.customScale = 0.68;
        hdr.onResize();
        hdr.x = 24.0;
        hdr.y = 7.0;

        string curTag = $"当前: {TravelName(DebugArea)}";
        var curTxt = dc.Assets.Class.makeText(curTag.AsHaxeString(), 0x9BC2E8, false, drawer);
        curTxt.customScale = 0.54;
        curTxt.onResize();
        curTxt.x = System.Math.Max(160.0, panelW - SafeTextWidth(curTxt, curTag) - 10.0);
        curTxt.y = 9.0;

        AddInteractivePillButton(drawer,136,4,108,22,"刷怪 / 发道具",0x253048,0x364868,0x6D8199,0xE2EBFF,.53,
            ()=>{debugActionTab=1;debugConfirmMap=null;pauseUiRebuildRequested=true;});
        double cursorY = headerH + 8.0;
        if(debugConfirmMap is {} selected)
        {
            string audience=_net is {IsAlive:true,IsHost:true}?"全队":"自己";
            bool canGo=CanExecuteDebugWarp(_net);
            var info=dc.Assets.Class.makeText(($"目标：{TravelName(selected)} · 影响{audience}").AsHaxeString(),0xFFE4A8,false,drawer);
            info.customScale=.58;info.onResize();info.x=12;info.y=cursorY;
            var cancelDebug=AddInteractivePillButton(drawer,12,cursorY+26,102,24,"返回选择",
                0x1A263A,0x263856,0x5B769D,0xBFD4EC,.55,
                ()=>{debugConfirmMap=null;pauseUiRebuildRequested=true;});
            var confirmDebug=AddInteractivePillButton(drawer,122,cursorY+26,panelW-134,24,
                canGo?$"确认传送{audience}":"当前不能传送",
                0x3A301D,0x57472D,0xBC995F,0xF5E0B1,.58,()=>ConfirmDebugDestination(ui));
#if TOGETHER_QA
            Qa651UiControl("debug-cancel",cancelDebug);Qa651UiControl("debug-confirm",confirmDebug);
#endif
            return;
        }

        // No invented next level at a terminal arena.
        string? primaryNext = nextTargets.FirstOrDefault();
        var selectDebug=AddInteractivePillButton(
            drawer,
            x: 10.0,
            y: cursorY,
            w: panelW - 20.0,
            h: 28.0,
            label: primaryNext==null?"此处无已知下一关":$"选择下一关 → {TravelName(primaryNext)}",
            baseBg: 0x3D2D12,
            hoverBg: 0x5B431A,
            border: 0xE8B959,
            textColor: 0xFFF0B8,
            scale: 0.62,
            onClick: () => {if(primaryNext!=null)SelectDebugDestination(ui,primaryNext);});
#if TOGETHER_QA
        Qa651UiControl("debug-select",selectDebug);
#endif
        cursorY += 34.0;

        // Branch exits row when current map has multiple exits
        if (branchCount > 1)
        {
            double gap = 6.0;
            double bw = (panelW - 20.0 - gap * (branchCount - 1)) / branchCount;
            for (int b = 0; b < branchCount; b++)
            {
                string branchMap = nextTargets[b];
                AddInteractivePillButton(
                    drawer,
                    x: 10.0 + b * (bw + gap),
                    y: cursorY,
                    w: bw,
                    h: 22.0,
                    label: $"→ {TrimLabel(TravelName(branchMap), 8)}",
                    baseBg: 0x1A253B,
                    hoverBg: 0x2A3D61,
                    border: 0x4E6E9E,
                    textColor: 0xBFE0FF,
                    scale: 0.52,
                    onClick: () => SelectDebugDestination(ui,branchMap));
            }
            cursorY += 26.0;
        }

        // Thin divider
        FillRect(bg, 10.0, cursorY + 2.0, panelW - 20.0, 1.0, 0x2A3550, 1.0);
        cursorY += 8.0;

        // Category tabs (4 tabs)
        double tabGap = 6.0;
        double tabW = (panelW - 20.0 - tabGap * (DebugMapCategories.Length - 1)) / DebugMapCategories.Length;
        for (int c = 0; c < DebugMapCategories.Length; c++)
        {
            int catIdx = c;
            bool active = c == debugCategoryIndex;
            AddInteractivePillButton(
                drawer,
                x: 10.0 + c * (tabW + tabGap),
                y: cursorY,
                w: tabW,
                h: 24.0,
                label: DebugMapCategories[c].Title,
                baseBg: active ? 0x352915 : 0x141B2D,
                hoverBg: active ? 0x4A381D : 0x222E4A,
                border: active ? 0xE6B85C : 0x313E5E,
                textColor: active ? 0xFFE9A8 : 0x9FB3D4,
                scale: 0.56,
                onClick: () =>
                {
                    debugCategoryIndex = catIdx;
                    debugPageIndex = 0;
                    pauseUiRebuildRequested = true;
                });
        }
        cursorY += tabsH + 6.0;

        // 2-column map grid
        const double colGap = 8.0;
        double colW = (panelW - 20.0 - colGap) / 2.0;
        for (int idx = 0; idx < visibleCount; idx++)
        {
            var entry = maps[startIdx + idx];
            int col = idx % 2;
            int row = idx / 2;
            bool isCurrent = string.Equals(entry.Id, DebugArea, StringComparison.Ordinal);

            double bx = 10.0 + col * (colW + colGap);
            double by = cursorY + row * 29.0;

            AddInteractivePillButton(
                drawer,
                x: bx,
                y: by,
                w: colW,
                h: 24.0,
                label: isCurrent ? $"● {entry.Label}" : entry.Label,
                baseBg: isCurrent ? 0x1A332B : 0x141B2B,
                hoverBg: isCurrent ? 0x24473C : 0x243352,
                border: isCurrent ? 0x52C782 : 0x2C3854,
                textColor: isCurrent ? 0x9EF5BE : 0xDCE7F7,
                scale: 0.54,
                onClick: () => SelectDebugDestination(ui,entry.Id));
        }
        cursorY += gridH;

        // Pagination controls
        if (totalPages > 1)
        {
            AddInteractivePillButton(
                drawer,
                x: 10.0,
                y: cursorY,
                w: 88.0,
                h: 22.0,
                label: "◀ 上一页",
                baseBg: 0x182034,
                hoverBg: 0x283657,
                border: 0x455880,
                textColor: 0xC8D8F0,
                scale: 0.54,
                onClick: () =>
                {
                    debugPageIndex = (debugPageIndex - 1 + totalPages) % totalPages;
                    pauseUiRebuildRequested = true;
                });

            string pageLabel = $"第 {debugPageIndex + 1} / {totalPages} 页";
            var pgTxt = dc.Assets.Class.makeText(pageLabel.AsHaxeString(), 0xB8C7DE, false, drawer);
            pgTxt.customScale = 0.54;
            pgTxt.onResize();
            pgTxt.x = (panelW - SafeTextWidth(pgTxt, pageLabel)) * 0.5;
            pgTxt.y = cursorY + 4.0;

            AddInteractivePillButton(
                drawer,
                x: panelW - 98.0,
                y: cursorY,
                w: 88.0,
                h: 22.0,
                label: "下一页 ▶",
                baseBg: 0x182034,
                hoverBg: 0x283657,
                border: 0x455880,
                textColor: 0xC8D8F0,
                scale: 0.54,
                onClick: () =>
                {
                    debugPageIndex = (debugPageIndex + 1) % totalPages;
                    pauseUiRebuildRequested = true;
                });
        }
    }

    private static void DrawGothicPanel(Graphics g, double w, double h, double headerH, int accentColor)
    {
        // Soft drop shadow
        FillRect(g, 3, 3, w, h, 0x000000, 0.50);
        // Outer dark iron bevel (chamfered 2px corners)
        FillRect(g, 2, 0, w - 4, h, 0x060810, 1.0);
        FillRect(g, 0, 2, w, h - 4, 0x060810, 1.0);
        // Inner slate frame
        FillRect(g, 1, 1, w - 2, h - 2, 0x2C3752, 1.0);
        // Main dark obsidian fill
        FillRect(g, 2, 2, w - 4, h - 4, 0x0E1320, 0.96);
        // Header strip
        FillRect(g, 2, 2, w - 4, headerH - 2, 0x161E31, 0.98);
        // Gilded top accent trim + header separator
        FillRect(g, 4, 1, w - 8, 2, accentColor, 0.95);
        FillRect(g, 2, headerH, w - 4, 1, accentColor, 0.45);
        // Corner gold rivets
        FillRect(g, 4, 4, 2, 2, accentColor, 0.7);
        FillRect(g, w - 6, 4, 2, 2, accentColor, 0.7);
        FillRect(g, 4, h - 6, 2, 2, accentColor, 0.45);
        FillRect(g, w - 6, h - 6, 2, 2, accentColor, 0.45);
    }

    private static void DrawDiamond(Graphics g, double cx, double cy, double r, int color)
    {
        FillRect(g, cx - r, cy - 1, r * 2, 2, color, 1.0);
        FillRect(g, cx - 1, cy - r, 2, r * 2, color, 1.0);
        FillRect(g, cx - r * 0.6, cy - r * 0.6, r * 1.2, r * 1.2, color, 1.0);
    }

    private static void FillRect(Graphics g, double x, double y, double w, double h, int color, double alpha)
    {
        if (w <= 0 || h <= 0)
            return;
        int c = color;
        double a = alpha;
        g.beginFill(Ref<int>.From(ref c), Ref<double>.From(ref a));
        g.drawRect(x, y, w, h);
        g.endFill();
    }

    private static Interactive AddInteractivePillButton(
        dc.h2d.Object parent,
        double x,
        double y,
        double w,
        double h,
        string label,
        int baseBg,
        int hoverBg,
        int border,
        int textColor,
        double scale,
        Action onClick)
    {
        var holder = new dc.h2d.Object(parent);
        holder.x = x;
        holder.y = y;

        var g = new Graphics(holder);
        void Render(bool hovered)
        {
            g.clear();
            FillRect(g, 0, 0, w, h, hovered ? 0xF0C96E : border, 1.0);
            FillRect(g, 1, 1, w - 2, h - 2, hovered ? hoverBg : baseBg, 0.98);
            FillRect(g, 1, 1, w - 2, 2, 0xFFFFFF, hovered ? 0.16 : 0.08);
        }
        Render(false);

        var txt = dc.Assets.Class.makeText(label.AsHaxeString(), textColor, false, holder);
        txt.customScale = scale;
        txt.onResize();
        double tw = SafeTextWidth(txt, label);
        txt.x = System.Math.Max(4.0, (w - tw) * 0.5);
        txt.y = System.Math.Max(2.0, (h - 14.0 * scale) * 0.5 - 1.5);

        var hit = new Interactive(w, h, holder, null);
        hit.onOver = new HlAction<dc.hxd.Event>(_ => Render(true));
        hit.onOut = new HlAction<dc.hxd.Event>(_ => Render(false));
        hit.onClick = new HlAction<dc.hxd.Event>(_ => onClick());
        return hit;
    }

    private static double SafeTextWidth(dc.ui.Text? text, string fallback)
    {
        if (text == null)
            return fallback.Length * 8.0;
        try
        {
            double w = text.textWidth * text.scaleX;
            return w > 0 ? w : fallback.Length * 8.0;
        }
        catch
        {
            return fallback.Length * 8.0;
        }
    }

    private static string TrimLabel(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
            return text;
        return text[..(maxLen - 1)] + "…";
    }
}
