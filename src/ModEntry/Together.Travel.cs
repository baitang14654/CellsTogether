using dc.en.inter;
using dc.ui.pause;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.UI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record Location(string Map,int Branch,int X,int Y,bool Ready,long Seen,int? MapSeed=null,int RunSeed=0,bool Standing=false);
    private sealed record ManualTeammateIntent(NetNode Session,int Id,string Map,int Branch,long HostLease);
    private ManualTeammateIntent? manualTeammateIntent;
    private (NetNode Net,string Map,int MapSeed,int RunSeed,long Until)? expectedFollowSeed;
    private sealed record Passage(string From,string To,long Start);
    private readonly Dictionary<int,Location> locations = new();
    private readonly HashSet<int> travelers = new();
    private NetNode? travelSession;
    private Passage? crossing;
    private long nextBeacon, nextCheck, travelUntil, nextAttempt, graphRequested;
    private int following;
    private long saveTravelAt;
    private bool automaticPassage;
    private string travelStatus="";
    private void TravelStatus(string message)
    {
        if(travelStatus==message) return;
        travelStatus=message;
        Logger.Information("[Travel] {Status}",message);
        MultiplayerUI.PushSystemMessage(message,5,1);
    }
    private string loadingMap="";
    private (string Door,long Until)? waitingDoor;
    private string usedDoor="";
    private long usedAt;
    private bool replayDoor;
    private DefaultPause? travelMenu;
    private readonly List<int> menuPlayers=[];
    private long menuOpened;

    internal bool IsHostConfirmedInSameLevelAndBranch()
    {
        if (_net is not { IsAlive: true, IsHost: false })
            return false;
        if (!TryGetCurrentVisibilityContext(out var here, out var localBranch) || string.IsNullOrEmpty(here))
            return false;
        if (!locations.TryGetValue(1, out var host))
            return false;
        if (Environment.TickCount64 - host.Seen > 4500)
            return false;
        return string.Equals(host.Map, here, StringComparison.Ordinal) && host.Branch == localBranch && !NeedsHostSeedConvergence(host);
    }

    internal bool TryGetRemoteLocationBranch(int userId, out string map, out int branch)
    {
        map = string.Empty;
        branch = 0;
        if (!locations.TryGetValue(userId, out var loc))
            return false;
        if (Environment.TickCount64 - loc.Seen > 6000)
            return false;
        map = loc.Map;
        branch = loc.Branch;
        return true;
    }

    private void StartTravelSession(NetNode? n)
    {
        if (travelSession==n) return;
        travelSession=n;
        saveTravelAt=0;
        expectedFollowSeed=null;
        lastMapRequest.Clear();
        savedMaps=null;
        ClearBossRelay();
        locations.Clear();
        travelers.Clear();
        nextBeacon=nextCheck=usedAt=0;
        crossing=null;
        waitingDoor=null;
        travelMenu=null;
        following=0;
        manualTeammateIntent=null;
        usedDoor=loadingMap="";
        ResetCurseStatusSync();
    }

    private void InstallTravel()
    {
        InstallTravelMaps();
        InstallPauseMenuUi();
    }

    private TeammateTravelState TeammateAvailability(NetNode? n,int id,long now,bool forMenu)
    {
        if(n is not {IsAlive:true} || id==n.id || !LobbySession._inActualRun || !locations.TryGetValue(id,out var target))
            return TeammateTravelState.PlayerGone;
        if(RecoveryBlocksManualGameplay || !MayMergeNativeWorld(n) || ManualRecoveryInProgress(n))return TeammateTravelState.Recovering;
        if(_localFakeDead || me?.life<=0)return TeammateTravelState.LocalDown;
        if(following!=0 && forMenu || DoingLocalTravelBlockingAction())return TeammateTravelState.LocalBusy;
        if(!TeammateTravelPolicy.PositionFresh(now-target.Seen))return TeammateTravelState.Stale;
        if(IsRemotePlayerDowned(id))return TeammateTravelState.PeerDown;
        if(!target.Ready)return TeammateTravelState.PeerBusy;
        if(!TryGetCurrentVisibilityContext(out var local,out var branch))return TeammateTravelState.LocalBusy;
        if(local!=target.Map)
        {
            if(local=="Challenge" || target.Map=="Challenge")return TeammateTravelState.PortalOnly;
            if(n.IsHost && !n.HasTravelMap(target.Map))return TeammateTravelState.NoAuthoritativeMap;
            if(!n.IsHost && id!=1 && !n.HasTravelMap(target.Map))return TeammateTravelState.NoAuthoritativeMap;
        }
        if(!target.Standing)return TeammateTravelState.PeerAirborne;
        if(me?._level is not {} here)return TeammateTravelState.LocalBusy;
        int requiredDoor=TeammateTravelPolicy.RequiredDoorBranch(local==target.Map,branch,target.Branch);
        if(requiredDoor>=0 && !EnumerateTeammateDoors(here,requiredDoor).Any())
            return TeammateTravelState.DoorUnavailable;
        return TeammateTravelState.Ready;
    }

    private bool DoingLocalTravelBlockingAction()=>AwaitingScroll || ChoosingPerk || UsingCollector ||
        IsRemoteKingTransitionActive || me?._level?.game is not {} g ||
        g.curCine is {destroyed:false};

    private void SelectTraveler(DefaultPause ui,int id)
    {
        if(travelMenu!=ui || ui.shouldClose)return;
        var state=TeammateAvailability(_net,id,Environment.TickCount64,forMenu:true);
        if(state!=TeammateTravelState.Ready || _net is not {} n || !locations.TryGetValue(id,out var target))
        { MultiplayerUI.PushSystemMessage(TeammateTravelPolicy.Text(state),4,1);return; }
        ui.shouldClose=true;
        Follow(id);
        manualTeammateIntent=new(n,id,target.Map,target.Branch,n.IsHost?n.CombatPlayerLease(id):0);
        travelUntil=Environment.TickCount64+TeammateTravelPolicy.MaxManualTravelMs;
    }

    internal void TriggerAutoCatchupToHost()
    {
        if (_net is not { IsAlive: true, IsHost: false })
            return;
        if (following != 0)
            return;
        Follow(1, automatic: true);
    }

    private void Follow(int id,bool automatic=false)
    {
        travelNonce=Guid.NewGuid().ToString("N");
        savedMaps=null;
        automaticPassage=automatic;
        manualTeammateIntent=null;
        following=id;
        travelUntil=Environment.TickCount64+30000;
        graphRequested=0;
        loadingMap="";
        nextAttempt=Environment.TickCount64+300;
        Logger.Information("[Travel] Following player {Id} from {Map}",id,Area);
        travelStatus="";
        TravelStatus("正在确认队友位置");
    }

    internal void WatchCrossing(string from,string to)
    {
#if TOGETHER_QA
        if(Environment.GetEnvironmentVariable("QA_MAPS")=="manual") return;
#endif
        if (from!=to) crossing=new(from,to,Environment.TickCount64);
    }

    private string? DescribeDoor(ZDoor? door)
    {
        if (replayDoor || door==null || door.destMap?.id==null || !TryGetCurrentVisibilityContext(out var map,out var branch)) return null;
        var source=CurrentNativeWorld(me?._level);
        var destination=NativeLayoutFingerprint(door.destMap);
        if(!source.IsValid || destination==0)return null;
        return FormattableString.Invariant(
            $"{map}|{branch}|{door.cx}|{door.cy}|{door.destMap.id}|{door.GetType().Name}|{source.Run}|{source.Seed}|{source.Generation}|{source.Layout}|{door.destMap.seed}|{destination}");
    }

    private void PublishDoor(string key)
    {
        usedDoor=key;
        usedAt=Environment.TickCount64;
        nextBeacon=0;
        if (waitingDoor?.Door==key) waitingDoor=null;
        _net?.SendTogether("door|"+key);
    }

    private bool ReceiveTravel(NetNode n,int sender,string[] p)
    {
        long now=Environment.TickCount64;
        if (p[0]=="savedMap") { SendSavedMaps(n,sender,p);return true; }
        if (p[0]=="loc")
        {
            if(!TogetherRules.ReadLocation(p,n.id,sender,n.IsHost,out var id,out var branch,out var x,out var y)) return true;
            // Only ID 1's own authenticated position authorizes a forced native map seed.
            int? seed=!n.IsHost && sender==1 && id==1 && p.Length is (9 or 10) ? int.Parse(p[7]) : null;
            bool stands=p.Length is (8 or 10) && p[^1]=="1";
            var hadPrior=locations.TryGetValue(id,out var priorLoc);
            locations[id]=new(p[2],branch,x,y,p[6]=="1",now,seed,seed.HasValue?int.Parse(p[8]):0,stands);
            if(n.IsHost && (!hadPrior || priorLoc!.Map!=p[2] || priorLoc.Branch!=branch))
                Mobs.MobsSynchronization.MobsSynchronization.NotifyPeerChangedCombatBranch();
            if (n.IsHost && (p[2]==Area || n.HasTravelMap(p[2]))) n.SendTogether(string.Join('|',p));
            return true;
        }
        if (p[0]=="catchup")
        {
#if TOGETHER_QA
            if(p.Length==4 && Qa6412DeferNormalDoor(n,p[2],p[3]))return true;
#endif
            if (!n.IsHost && sender==1 && p.Length==4 && p[1]==n.id.ToString() && Area==p[2] && !IsJoinPlacementPending(n) &&
                MultiplayerModUI.LevelExit.LevelExitSync.Active?.IsWaitingOnNativePassage(n,p[3])!=true &&
                following==0 && locations.TryGetValue(1,out var host) && host.Map==p[3]) Follow(1,true);
            return true;
        }
        if (p[0]!="door") return false;
        // A native ZDoor is not a whole-level passage. Living teammates stay in
        // their own branch unless they explicitly select Follow; only a fallen
        // spectator needs the native door replay to keep their living partner in view.
        if(!_localFakeDead)return true;
        if(p.Length!=13 || p[1]!=Area || !int.TryParse(p[2],out var doorBranch) ||
            !int.TryParse(p[3],out _) || !int.TryParse(p[4],out _) ||
            !int.TryParse(p[7],out var doorRun) || !int.TryParse(p[8],out var doorSeed) ||
            !int.TryParse(p[9],out var doorGen) || !ulong.TryParse(p[10],out var doorLayout) ||
            !int.TryParse(p[11],out _) || !ulong.TryParse(p[12],out _) || (!n.IsHost && sender!=1))return true;
        if (crossing != null) return true;
        var current=CurrentNativeWorld(me?._level);
        var declared=new NativeWorldWitness(doorRun,p[1],doorSeed,doorBranch,doorGen,doorLayout);
        if(!current.SameGrid(declared))
        {
            if(!n.IsHost && current.Map==declared.Map && current.Branch==declared.Branch)
                WithholdDivergentDoor(n,"native sublevel entrance does not match the host source");
            return true;
        }
        var key=string.Join('|',p,1,12);
        // Prevent bouncing if local player already entered this door (or another ZDoor just now).
        if ((key==usedDoor && now-usedAt<4000) || now-usedAt<2500) return true;
        waitingDoor=(key,now+10000);
        return true;
    }

    private bool TravelReady => !_localFakeDead && !AwaitingScroll && !ChoosingPerk &&
        me is {life:>0} && me._level?.game is {paused:false} game && (game.curCine==null || game.curCine.destroyed) &&
        !IsRemoteKingTransitionActive;

    private bool NeedsHostSeedConvergence(Location host)
    {
        if(host.MapSeed is not int seed || host.RunSeed<=0 || me?._level is not {isSubLevel:false,map:{} map} ||
            map.id?.ToString()!=host.Map)return false;
        var here=CurrentNativeWorld(me._level);
        return here.Run!=host.RunSeed || map.seed!=seed ||
            (worldRecoveryTarget.IsValid && here.Map==worldRecoveryTarget.Map && here.Branch==worldRecoveryTarget.Branch &&
                !here.SameGrid(worldRecoveryTarget));
    }

    private void SendCurrentTravelLocation(NetNode n,string map,int branch)
    {
        if(me is not {} local)return;
        string suffix="";
        if(n.IsHost && local._level is {} here && here.game?.data is {gameSeed:>0} data)
        {
            // A follower loads the real parent first, then enters the native side room.
            var parent=!here.isSubLevel ? here : null;
            if(parent==null)
            {
                var ancestor=here.from;
                for(int depth=0;ancestor!=null && ancestor!=here && depth<16;depth++,ancestor=ancestor.from)
                    if(!ancestor.isSubLevel && ancestor.map?.id?.ToString()==map){parent=ancestor;break;}
            }
            if(parent==null && here.game.subLevels is {} levels)
                for(int i=0;i<levels.length;i++)
                    if(levels.getDyn(i) is dc.pr.Level other && !other.isSubLevel && !other.destroyed &&
                        other.map?.id?.ToString()==map){parent=other;break;}
            if(parent?.map is {} native)suffix=FormattableString.Invariant($"|{native.seed}|{data.gameSeed}");
        }
        bool onFloor=false;
        try
        {
            onFloor=local.life>0 && Math.Abs(local.dy)<0.32 && local.distToGroundCase()<=1 &&
                local._level is {} l && IsNativeTeammateStand(l,local.cx,local.cy,null);
        }
        catch { }
        n.SendTogether($"loc|{n.id}|{map}|{branch}|{local.cx}|{local.cy}|{(TravelReady?1:0)}"+suffix+(onFloor?"|1":"|0"));
    }

    private int? ConsumeAuthoritativeFollowSeed(dc.pr.Game game,string? map,int? original)
    {
        if(expectedFollowSeed is not {} next)return original;
        if(Environment.TickCount64>next.Until || _net!=next.Net)
        {expectedFollowSeed=null;return original;}
        if(_net is not {IsAlive:true,IsHost:false} || next.Map!=map || game.data?.gameSeed!=next.RunSeed)return original;
        expectedFollowSeed=null;
        Logger.Information("[Travel] Loading host map {Map} with authoritative native map seed={Seed}",map,next.MapSeed);
        return next.MapSeed;
    }

    private void TickTravel(NetNode n,bool recoveryOnly=false)
    {
        long now=Environment.TickCount64;
        if(!recoveryOnly)TickCurseStatusSync(n);
        if(now>=nextBeacon && TryGetCurrentVisibilityContext(out var map,out int branch))
        {
            nextBeacon=now+600;
            SendCurrentTravelLocation(n,map,branch);
            if(n.IsHost)
            {
                travelers.Clear();
                n.CopyConnectedClientIdsTo(travelers);
                foreach(var id in locations.Keys.Where(k=>!travelers.Contains(k)).ToArray()) locations.Remove(id);
                if(crossing is {} c)
                {
                    if(now-c.Start>45000 || Area==c.To && travelers.Count>0 &&
                        travelers.All(i=>locations.TryGetValue(i,out var l) && l.Map==c.To && (l.Ready || IsRemotePlayerDowned(i)) && l.Seen>c.Start))
                    {
                        Logger.Information("[Travel] Passage {Map} acknowledged={Ack}",c.To,now-c.Start<=45000);
                        crossing=null;
                    }
                    else if(Area==c.To && now-c.Start>6000 && now>=nextCheck && (TravelReady || DownedWorldReady))
                    {
                        nextCheck=now+3500;
                        foreach(var id in travelers)
                            if(locations.TryGetValue(id,out var l) &&
                               (TogetherRules.MayRecoverPassage(c.From,l.Map,c.Start,l.Seen,now) ||
                                (l.Map!=c.To && l.Map.Length>0 && now-l.Seen<=4000 && l.Seen>c.Start)))
                            {
                                Logger.Warning("[Travel] Retrying passage to {Map} for {Id} (peerMap={PeerMap})",c.To,id,l.Map);
                                n.SendTogether($"catchup|{id}|{l.Map}|{c.To}");
                            }
                    }
                }
            }
        }
        var replayDoorNow=true;
#if TOGETHER_QA
        if (!n.IsHost && Area=="StiltVillage" && Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="exit644" &&
            QaSeen("split-host-is-exiting"))
            replayDoorNow=false; // Reproduce a guest whose exit from the previous room hasn't completed.
#endif
        if(recoveryOnly && (n.IsHost || guestBarrier is not {Restore:true,IssuedTravel:true,Applied:false} ||
            me?._level is not {} recoveringLevel || RecoveryIsActivatingNativeLevel(recoveringLevel,now)))return;
        if (!recoveryOnly && replayDoorNow && waitingDoor is {} door)
        {
            if(now>door.Until) waitingDoor=null;
            else if ((TravelReady || DownedWorldReady) && now>=nextAttempt)
            {
                nextAttempt=now+250;
                var list=me._level.entities;
                for(int i=0;i<list.length;i++)
                {
                    if (list.getDyn(i) is not ZDoor z || z.destroyed || DescribeDoor(z)!=door.Door) continue;
                    waitingDoor=null;
                    usedDoor=door.Door;usedAt=now;
                    Logger.Information("[Travel] Following door {Key} local link={Link}",usedDoor,z.linkId);
                    if(n.IsHost) n.SendTogether("door|"+usedDoor);
                    ReplayTravelDoor(z);
                    nextAttempt=now+1400;
                    return;
                }
            }
        }
        if(!recoveryOnly && saveTravelAt!=0 && now>=saveTravelAt && TravelReady)
        {
            saveTravelAt=0;
            if (!n.IsHost) TickRoomPersonal(n,force:true);
        }
        if(!recoveryOnly)
        {
            TickContinueCatchupAndCheckpoints(n, now);
            TickApprovedDebugFollow(n,now);
        }
        if(following==0 || now<nextAttempt) return;
        if(recoveryOnly && manualTeammateIntent!=null)
        {
            CancelManualTeammateTravel(TeammateTravelState.Recovering);
            return;
        }
        nextAttempt=now+180;
        if(now>travelUntil)
        {
            if(manualTeammateIntent!=null){CancelManualTeammateTravel(TeammateTravelState.UnsafeArrival);return;}
            following=0;
            MultiplayerUI.PushSystemMessage("传送超时，队友或目标关卡尚未就绪",8,1);
            return;
        }
        bool reviveOnPassage=automaticPassage && _localFakeDead && !_allDownedRestartQueued && !AwaitingScroll &&
            !IsRemoteKingTransitionActive && me._level.game.curCine==null;
        if(me is not {destroyed:false} travelHero || travelHero._level is not {destroyed:false} activeLevel)return;
        if (!TravelReady && !reviveOnPassage) { TravelStatus("等待本地剧情、菜单或加载结束"); return; }
        if(manualTeammateIntent is {} outstanding && (outstanding.Session!=n || outstanding.Id!=following ||
           (n.IsHost && (outstanding.HostLease==0 || outstanding.HostLease!=n.CombatPlayerLease(following))) ||
           !locations.ContainsKey(following)))
        {CancelManualTeammateTravel(TeammateTravelState.PlayerGone);return;}
        if (!locations.TryGetValue(following,out var target) || now-target.Seen>2500)
        { TravelStatus("等待队友重新上报位置"); return; }
        if(manualTeammateIntent is {} manual)
        {
            if(IsRemotePlayerDowned(following))
            {CancelManualTeammateTravel(TeammateTravelState.PeerDown);return;}
            if(!TeammateTravelPolicy.IsSameDestination(target.Map,target.Branch,manual.Map,manual.Branch))
            {CancelManualTeammateTravel(TeammateTravelState.TargetMoved);return;}
        }
        if (!target.Ready) { TravelStatus("等待队友结束剧情、选择或加载"); return; }
        if (!TryGetCurrentVisibilityContext(out string here,out int localBranch)) return;
        var joining=IsJoinPassage(n);
        NativeWorldWitness activeHost=default;
        if(joining && (passageFrames>0 || activeLevel.game?.curLevel!=activeLevel ||
            !TryGetLiveHostWorld(n,out activeHost) || activeHost.Map!=target.Map ||
            activeHost.Branch!=target.Branch || activeHost.Run!=target.RunSeed))return;
        if(!recoveryOnly && !joining && !n.IsHost && following==1 && automaticPassage &&
            MultiplayerModUI.LevelExit.LevelExitSync.Active?.IsWaitingOnNativePassage(n,target.Map)==true)
        {
            following=0; loadingMap=""; graphRequested=0; expectedFollowSeed=null;
            return; // The already accepted native exit owns this exact passage.
        }
        var localWitness=joining?CurrentNativeWorld(me?._level):default;
        bool isDifferentJoinGeneration=joining && localWitness.IsValid && localWitness.SameBranch(activeHost) &&
            !localWitness.SameGrid(activeHost);
        if (here!=target.Map || !n.IsHost && following==1 &&
            (isDifferentJoinGeneration || NeedsHostSeedConvergence(target) || recoveryOnly && BarrierNeedsParentReload(n,here,localBranch)))
        {
            if (here=="Challenge" || target.Map=="Challenge")
            {
                if (MultiplayerModUI.LevelExit.LevelExitSync.Active?.TryFollowPortal(travelHero,target.Map)==true)
                    nextAttempt=now+2400;
                return;
            }
            // The host relays only known maps. Clients also wait for its actual graph.
            if(localBranch!=0)
            {
                // Automatically leave a ZDoor sublevel back to the main map when following a
                // teammate who has already advanced to another biome.
                var subs=activeLevel.game.subLevels;
                var list=activeLevel.entities;
                if (subs!=null && list!=null)
                {
                    for(int i=0;i<list.length;i++)
                    {
                        if(list.getDyn(i) is not ZDoor z || z.destroyed || z.destMap==null || z.lockZDoor) continue;
                        bool leadsToMain=false;
                        for(int j=0;j<subs.length;j++)
                            if(subs.getDyn(j) is dc.pr.Level lvl && lvl.map==z.destMap && !lvl.isSubLevel)
                            { leadsToMain=true; break; }
                        if (!leadsToMain) continue;
                        if(manualTeammateIntent!=null && !TryUseNativeTeammateDoor(z))
                        {CancelManualTeammateTravel(TeammateTravelState.DoorUnavailable);return;}
                        if(manualTeammateIntent==null)ReplayTravelDoor(z);
                        nextAttempt=now+1200;
                        return;
                    }
                }
                TravelStatus("请先返回当前关卡的主地图");
                return;
            }
            if(n.IsHost && !n.HasTravelMap(target.Map))
            {
                if(manualTeammateIntent!=null){CancelManualTeammateTravel(TeammateTravelState.NoAuthoritativeMap);return;}
                following=0;
                TravelStatus("未保存上一关的地图，请让掉队的队友传送至房主");
                return;
            }
            if (loadingMap!=target.Map || graphRequested==0)
            {
                loadingMap=target.Map;
                TravelStatus($"正在同步{TravelName(loadingMap)}地图");
                graphRequested=now;
                if(!n.IsHost)
                {
                    n.RequestNativeWorldRecipe(loadingMap);
                    n.RequestLevelSeed(loadingMap);
                    n.RequestLevelGraph(loadingMap);
                }
                return;
            }
            if (graphRequested==0 || now-graphRequested<300) return;
            if(!n.IsHost)
            {
                // A seed and a graph packet alone are not admission to a level. Check the
                // current native recipe and its exact graph digest before starting a cine,
                // not inside the synchronous native load after the old world is disposed.
                int run=following==1?target.RunSeed:activeLevel.game.data.gameSeed;
                var recipe=NativeRoomFor(n) is {} room?n.GetNativeWorldRecipe(room,run,loadingMap):null;
                bool legacy=recipe==null && joining && !recoveryOnly && HasValidatedArchivedJoinMap(n,activeHost);
                if(!legacy && (recipe==null || following==1 && (target.MapSeed!=recipe.Seed ||
                       TryGetLiveHostWorld(n,out var verify) && verify.Map==loadingMap && verify.Branch==0 &&
                       (verify.Run!=recipe.Run || verify.Seed!=recipe.Seed || verify.Layout!=recipe.Layout)) ||
                    !GameDataSync.HasNativeRecipeGraphs(recipe)))
                {
                    if(now-graphRequested>=1000)
                    {
                        n.RequestNativeWorldRecipe(loadingMap);
                        n.RequestLevelSeed(loadingMap);
                        n.RequestLevelGraph(loadingMap);
                        if(recipe==null && joining && !recoveryOnly && activeHost.Branch==0)
                            n.SendTogether(FormattableString.Invariant($"savedMap|{loadingMap}|{travelNonce}|{activeHost.Run}|{activeHost.Seed}|{activeHost.Layout:x16}|{LobbySession.NativeWorldContentMask()}"));
                        graphRequested=now;
                    }
                    return;
                }
                if(following==1)
                {
                    if(!recoveryOnly)
                    {
                        if(!TryGetLiveHostWorld(n,out var verified) || verified.Run!=target.RunSeed ||
                           verified.Map!=target.Map || verified.Branch!=target.Branch)return;
                        worldRecoveryTarget=verified;
                    }
                    expectedFollowSeed=(n,loadingMap,legacy?activeHost.Seed:recipe!.Seed,target.RunSeed,now+14000);
                }
                if(!recoveryOnly && !legacy)ReserveNativeDoorRecipe(n,loadingMap,recipe!.Serial-1);
            }
            if(joining && pendingJoinLanding is {} pending)
            {
                if(pending.Loads>=4 || pending.AttemptedWorld.SameGrid(activeHost) && now<pending.RetryAt)return;
                pending.AttemptedWorld=activeHost;
                pending.Loads++;
                pending.RetryAt=now+6500;
            }
            graphRequested=0;
            Logger.Information("[Travel] Loading {Map} for player {Id}",loadingMap,following);
            Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
            if(reviveOnPassage) PrepareDownedExit(travelHero);
            PrepareRemoteKingsForLevelTransition("travel");
            try { _=new dc.cine.LevelTransition(loadingMap.AsHaxeString(),null,null,null,Ref<bool>.Null); }
            catch
            {
                expectedFollowSeed=null;
                FinishRemoteKingLevelTransition();
                if(reviveOnPassage) CancelDownedExit();
                following=0;
                MultiplayerUI.PushSystemMessage("关卡加载失败，请重新选择队友",14,1);
                throw;
            }
            nextAttempt=now+1500;
            return;
        }
        if (target.Branch!=localBranch)
        {
            // A house and its parent share the biome id. Match a local entrance to
            // the actual sublevel using canonical branch identity (visit-order independent).
            // If we are in one sublevel (localBranch != 0) and the teammate is in a DIFFERENT
            // sublevel (target.Branch != 0), exit to the main map (branch 0) first.
            int desiredStepBranch=TeammateTravelPolicy.RequiredDoorBranch(true,localBranch,target.Branch);
            foreach(var z in EnumerateTeammateDoors(activeLevel,desiredStepBranch))
            {
                if(manualTeammateIntent!=null && !TryUseNativeTeammateDoor(z))continue;
                if(manualTeammateIntent==null)ReplayTravelDoor(z);
                nextAttempt=now+1500;
                return;
            }
            if(manualTeammateIntent!=null)CancelManualTeammateTravel(TeammateTravelState.DoorUnavailable);
            return;
        }
        if(joining)
        {
            // The live join gate owns the one position application. Generic follow is only
            // responsible for loading the host's native map/branch in this case.
            if(localWitness.IsValid && localWitness.SameGrid(activeHost))FinishJoinPassage();
            return;
        }
        var terrain=activeLevel.map;
        if (terrain == null || target.X < 0 || target.Y < 0 || target.X >= terrain.wid || target.Y >= terrain.hei)
            return;
        int arriveX = target.X;
        int arriveY = target.Y;
        if(manualTeammateIntent!=null)
        {
            if(!target.Standing){TravelStatus(TeammateTravelPolicy.Text(TeammateTravelState.PeerAirborne));return;}
            if(!TryChooseNativeTeammateArrival(activeLevel,target,out arriveX,out arriveY))
            {TravelStatus(TeammateTravelPolicy.Text(TeammateTravelState.UnsafeArrival));return;}
        }
        else if (terrain.getRoomAt(arriveX, arriveY) == null)
        {
            // Teammate may be mid-jump or near a room border; find nearest valid room tile within +-4 tiles
            // instead of stalling Follow until the 30s timeout.
            bool foundRoom = false;
            for (int r = 1; r <= 4 && !foundRoom; r++)
            {
                for (int dy = -r; dy <= r && !foundRoom; dy++)
                {
                    for (int dx = -r; dx <= r && !foundRoom; dx++)
                    {
                        int nx = target.X + dx;
                        int ny = target.Y + dy;
                        if (nx >= 1 && nx < terrain.wid - 1 && ny >= 1 && ny < terrain.hei - 1 &&
                            terrain.getRoomAt(nx, ny) != null)
                        {
                            arriveX = nx;
                            arriveY = ny;
                            foundRoom = true;
                        }
                    }
                }
            }
            if (!foundRoom && (arriveX < 1 || arriveY < 1 || arriveX >= terrain.wid - 1 || arriveY >= terrain.hei - 1))
                return;
        }
        try { travelHero.cancelVelocities(); } catch { }
        ResetFatalFall(travelHero);
        travelHero.setPosCase(arriveX,arriveY,null,null);
        if(SafeJoinDestination(travelHero._level,arriveX,arriveY))
            travelHero.lastStablePt=new dc.tool.CPoint(arriveX,arriveY);
        MarkDiveNetGuardAfterSpawnOrRoomChange();
        SendCurrentRoomTarget(force:true);
        MainThreadPump.EnqueueMainThreadCoalesced("ghost:receive-coords", ReceiveGhostCoords);
        if (n.IsHost) BroadcastHostGameTime(n, force: true);
        Logger.Information("[Travel] Arrived {Map} branch={Branch} at {X},{Y}",here,localBranch,arriveX,arriveY);
        TravelStatus("已传送至队友身边");
        if(!n.IsHost && loadingMap==here) saveTravelAt=now+1200;
        following=0;
        manualTeammateIntent=null;
        nextBeacon=0;
    }
}
