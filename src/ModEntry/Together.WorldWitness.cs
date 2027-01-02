using System.Globalization;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private NetNode? worldWitnessNet;
    private readonly long[] observedTravelLeases=new long[PartyLimits.Slots];

    // The wire id is reused. Reset both halves of a location before consuming
    // a replacement connection's first beacon, including its sequence floor.
    private void RefreshTravelLeases(NetNode n)
    {
        EnsureNativeWorldWitnessSession(n);
        if(!n.IsHost)return;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            long lease=n.CombatPlayerLease(id);
            if(observedTravelLeases[id]==lease)continue;
            if(lease==0 && observedTravelLeases[id]>0 && n.HasClosingDeaths(id))
            {
                // A disposed native proxy at a scene transition must never block lease cleanup.
                try { ApplyClosingDeaths(n,id); }
                catch(Exception ex) { Logger.Warning("[Relay] Skipped closing floor for {Peer}: {Reason}",id,ex.Message); }
            }
            // An ESC request can wait for the checkpoint. A new occupant did not ask for it.
            if(manualRecoveryNet==n && manualHostRecovery is {} pending)
            {
                int others=pending.Peers & ~WorldRecoveryTicket.Bit(id);
                manualHostRecovery=others==0 ? null : (pending.World,others,pending.Until);
            }
            ArenaDisconnected(id,observedTravelLeases[id]);
            observedTravelLeases[id]=lease;
            silent.Remove(id);
            lastContact.Remove(id);
            ClearPeerPresentation(id);
            for(int i=2;i<=PartyLimits.MaxPlayers;i++)
                if(assignments[i]?.Contains(id)==true)assignments[i]=null;
            nextSeats=0;
            worldPeerWitnesses.Remove(id);
            cards[id]=null;
            cardRelayAfter[id]=cardSeen[id]=0;
            worldPeerComparison.Remove(id);
            locations.Remove(id);
            lastMapRequest.Remove(id);
        }
    }
    private PlayerActivity previousActivity;
    internal bool FreeRoutes { get; private set; }
    // Game.modalPause also opens equipment replacement, stats, mutations
    // and forge menus that don't derive from ModalPopUp. Game.resume
    // clears wasModalPause even when the co-op pause hook kept AI running.
    private bool modalMenuOpen;
    internal bool LocalMenuOpen => (choice!=null || TradeSealed || modalMenuOpen || travelMenu is {destroyed:false,shouldClose:false}) &&
        _net is {IsAlive:true} && LobbySession._inActualRun;
    private bool IsInMenu(int id)
    {
        if(worldWitnessNet!=_net || id is <1 or >PartyLimits.MaxPlayers)return false;
        if(id!=1 && _net is {IsHost:false,LocalSeat:{} seat} && seat.Contains(id))
            return (seatMenus & (1<<id))!=0 && Environment.TickCount64-lastSeatAt<=3200;
        return worldPeerWitnesses.TryGetValue(id,out var frame) && frame.Activity.HasFlag(PlayerActivity.Menu) &&
            Environment.TickCount64-frame.At<=3200;
    }
    private PlayerActivity LocalActivity(NetNode n) =>
        (LocalCombatSheltered ? PlayerActivity.Menu : 0) | (_localFakeDead ? PlayerActivity.Downed : 0) |
        (n.IsHost && FreeRoutes ? PlayerActivity.FreeRoutes : 0);
    private readonly Dictionary<int,WorldPeerFrame> worldPeerWitnesses=new();
    private readonly Dictionary<int,string> worldPeerComparison=new();
    private long nextWorldWitnessAt,worldWitnessSeq;
    private string lastSentWitnessMap="";
    private int lastSentWitnessBranch=-1;
    private long nextBranchCombatLocAt;
    private string lastWorldRecovery="";
    private int worldRecoveryAttempts;
    private long nextWorldRecoveryAt;
    private NativeWorldWitness worldRecoveryTarget;

    private void EnsureNativeWorldWitnessSession(NetNode n)
    {
        if(worldWitnessNet==n)return;
        worldWitnessNet=n;
        ClearSeats();
        FreeRoutes=n.IsHost && MultiplayerSettingsStorage.FreeRoutes;
        previousActivity=0;
        modalMenuOpen=false;
        waitingCell=loadingCell=null;
        lastMismatchLayout=0;
        cellWitnessGrace=0;
        Array.Clear(observedTravelLeases);
        worldPeerWitnesses.Clear();
        worldPeerComparison.Clear();
        worldWitnessSeq=0;
        nextWorldWitnessAt=0;
        lastSentWitnessMap="";
        lastSentWitnessBranch=-1;
        nextBranchCombatLocAt=0;
        lastWorldRecovery="";
        worldRecoveryAttempts=0;
        nextWorldRecoveryAt=0;
        worldRecoveryTarget=default;
        if(worldSyncHold is {} hold && hold.Net!=n)worldSyncHold=null;
    }

    private bool ReceiveWorldWitness(NetNode n,int sender,string[] p)
    {
        if(p[0]!="wseed")return false;
        EnsureNativeWorldWitnessSession(n);
        worldPeerWitnesses.TryGetValue(sender,out var prior);
#if TOGETHER_QA
        if(qaWitnessPhase is 3 or 4 && p.Length>1 && long.TryParse(p[1],out var seq) && seq==qaStaleSequence)qaDuplicateArrivals++;
        if(QaRapidRejoin)QaRejoinRx(n,sender,p,prior);
#endif
        if(WorldPeerFrame.Read(p,n.IsHost,sender,Environment.TickCount64,prior) is not {} frame)return true;
        var world=frame.World;
        var activity=frame.Activity;
        if(!n.IsHost)FreeRoutes=activity.HasFlag(PlayerActivity.FreeRoutes);
        var priorWorld=prior?.World??default;
        worldPeerWitnesses[sender]=frame;
        if(n.IsHost && FreeRoutes && ArenaActorKey(sender,observedTravelLeases[sender]) is {} actor)
            arenaReturns.Witness(actor,observedTravelLeases[sender],activity.HasFlag(PlayerActivity.Downed));
        if(n.PendingRescue is {} rescue && rescue.Ticket.Target==sender &&
           !rescue.SameWorld(frame.World)) DiscardRescue(n);
        if((((prior?.Activity ?? 0) ^ activity) & (PlayerActivity.Menu | PlayerActivity.Downed))!=0)
        {
            nextSeats=0;
            if(world.SameGrid(CurrentNativeWorld(me?._level)))
                Mobs.MobsSynchronization.MobsSynchronization.NotifyPlayerCombatStateChanged("peer menu");
        }
        if(n.IsHost && !priorWorld.SameGrid(world))
            {nextSeats=0;Mobs.MobsSynchronization.MobsSynchronization.NotifyPeerChangedCombatBranch();}
        return true;
    }

    internal bool IsActiveCombatPeerOnCurrentGrid(NetNode n,int sender)=>
        (n.LocalSeat is not {Delegated:true} seat || seat.Contains(sender) && Environment.TickCount64-lastSeatAt<=3200) &&
        TryGetAuthorityPeer(n,sender,out var world,out _,out _,false) &&
        CurrentNativeWorld(me?._level).SameGrid(world);

    internal bool IsKnownPeerWorldDivergent(NetNode n,int sender)
    {
        if(!n.IsHost && n.LocalSeat is {Delegated:true} seat)return !seat.Contains(sender);
        if(!n.IsHost || worldWitnessNet!=n || !worldPeerWitnesses.TryGetValue(sender,out var peer) ||
            Environment.TickCount64-peer.At>3800)return false;
        var here=CurrentNativeWorld(me?._level);
        return here.IsValid && here.Map==peer.World.Map && here.Branch==peer.World.Branch && !here.SameGrid(peer.World);
    }

    private bool TryGetLiveHostFrame(NetNode n,[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorldPeerFrame? frame)
    {
        frame=null;
        if(n.IsHost || worldWitnessNet!=n || !worldPeerWitnesses.TryGetValue(1,out var saw) ||
            !saw.Ready || !TeammateTravelPolicy.PositionFresh(Environment.TickCount64-saw.At))return false;
        frame=saw;
        return true;
    }

    private bool TryGetLiveHostWorld(NetNode n,out NativeWorldWitness world)
    {
        world=TryGetLiveHostFrame(n,out var frame)?frame.World:default;
        return world.IsValid;
    }

    private (NetNode Net,long Serial,long Until)? loadingCell;
    private (NetNode Net,long Serial,long Until)? waitingCell;
    private long cellWitnessGrace;
    private ulong lastMismatchLayout;
    internal void BeginCellReload(NetNode n,NativeWorldRecipe recipe)
    {
        loadingCell=(n,recipe.Serial,Environment.TickCount64+15000);
        if(guestBarrier==null && guestBarrierWaitingUntil>0)
        {
            guestBarrierWaitingUntil=0;
            worldRecoveryTarget=default;
            worldSyncHold=null;
        }
    }

    internal bool CanAdoptCellRecipe(NetNode n,string map,int run,int cells)=>
        map=="PrisonStart" && !IsRemoteKingTransitionActive && !ResumingLevel && guestBarrier==null &&
        !IsJoinPlacementPending(n) && manualGuestWaitingUntil==0 &&
        TryGetLiveHostWorld(n,out var host) && host.Map==map && host.Run==run && host.Branch==0;

    internal bool MatchesCellReload(NetNode n,NativeWorldRecipe r)=>
        TryGetLiveHostWorld(n,out var host) && host.Layout==r.Layout && host.Seed==r.Seed &&
        localWorldRecipe is {} local && local.Net==n && r.IsCellChange(local.Recipe,CurrentNativeWorld(me?._level));

    internal bool CheckCellReload(NetNode n)
    {
        if(n.IsHost || guestBarrier!=null || localWorldRecipe is not {} applied || applied.Net!=n ||
           applied.Recipe.Map!="PrisonStart" || NativeRoomFor(n) is not {} room)return false;
        var local=CurrentNativeWorld(me?._level);
        if(local.Map!="PrisonStart" || local.Branch!=0 || local.Run!=applied.Recipe.Run)return false;
        long now=Environment.TickCount64;
        if(loadingCell is {} loading && loading.Net==n && loading.Serial>applied.Recipe.Serial && now<loading.Until)return true;
        var incoming=n.GetNativeWorldRecipe(room,local.Run,local.Map,applied.Recipe.Serial);
        if(incoming!=null && incoming.IsCellChange(applied.Recipe,local))
        {
            if(waitingCell?.Net!=n || waitingCell?.Serial!=incoming.Serial)waitingCell=(n,incoming.Serial,now+15000);
            if(now>=waitingCell.Value.Until)return false;
            if(MatchesCellReload(n,incoming))
            {
                if(!GameDataSync.TryGetRemoteBossRune(out int cells) || cells!=incoming.BossCells)
                    GameDataSync.ReceiveBossRune(incoming.BossCells.ToString(CultureInfo.InvariantCulture));
                if(!GameDataSync.HasPendingBossRuneReloadForLevel(local.Map))
                    GameDataSync.MarkPendingBossRuneReload(incoming.BossCells);
                GameDataSync.TryScheduleBossRuneReloadForCurrentLevel();
            }
            return true;
        }
        if(!GameDataSync.HasPendingBossRuneReloadForLevel(local.Map))return false;
        GameDataSync.TryScheduleBossRuneReloadForCurrentLevel();
        return true;
    }

    internal bool HasAppliedCellRecipe(NetNode n,NativeWorldRecipe recipe)=>
        localWorldRecipe is {} applied && applied.Net==n && applied.Recipe.Map==recipe.Map &&
        applied.Recipe.Run==recipe.Run && applied.Recipe.Graph==recipe.Graph &&
        applied.Recipe.BossCells==recipe.BossCells;

    internal void FlushBranchWitnessAndLocationImmediate()
    {
        nextWorldWitnessAt=0;
        nextBeacon=0;
        var n=_net;
        if(n is not {IsAlive:true} || !LobbySession._inActualRun)return;
        var local=CurrentNativeWorld(me?._level);
        if(!local.IsValid)return;
        long now=Environment.TickCount64;
        SendNativeWorldWitnessLine(n,local,now);
        if(TryGetCurrentVisibilityContext(out var map,out int branch))
        {
            nextBeacon=now+600;
            SendCurrentTravelLocation(n,map,branch);
        }
    }

    internal void FlushBranchLocationIfDue(NetNode n,long now)
    {
        if(_net!=n || !n.IsAlive || n.IsHost || now<nextBranchCombatLocAt)return;
        if(!TryGetCurrentVisibilityContext(out var map,out int branch))return;
        nextBranchCombatLocAt=now+120;
        nextBeacon=now+600;
        SendCurrentTravelLocation(n,map,branch);
    }

    private void SendNativeWorldWitnessLine(NetNode n,NativeWorldWitness local,long now)
    {
        // Activation may send before this connection's first game tick.
        // Bind here so that tick cannot rewind an already transmitted sequence.
        EnsureNativeWorldWitnessSession(n);
        nextWorldWitnessAt=now+650;
#if TOGETHER_QA
        if(qaFrozenWitness!=null || qaPausedGrid)return;
#endif
        lastSentWitnessMap=local.Map;
        lastSentWitnessBranch=local.Branch;
        var activity=LocalActivity(n);
        if((previousActivity ^ activity).HasFlag(PlayerActivity.Menu))
            Mobs.MobsSynchronization.MobsSynchronization.NotifyPlayerCombatStateChanged("local menu");
        previousActivity=activity;
        var line=WorldPeerFrame.Encode(++worldWitnessSeq,local,TravelReady || DownedWorldReady,activity);
        if(n.IsHost && NetNode.ConnectedClientCount>0 && TravelReady && passageFrames==0 && !UsingCollector && !ResumingLevel && !IsRecoveryBarrierBlocking(n) &&
           me?._level is {destroyed:false} here && SameNativeProxy(here.game?.curLevel,here) && TryGetSafeJoinCell(here,out var cell))
            line+=FormattableString.Invariant($"|{cell.X}|{cell.Y}");
#if TOGETHER_QA
        if(qaWitnessPhase==1)qaFrozenWitness=line;
#endif
        n.SendTogether(line);
#if TOGETHER_QA
        if(QaRapidRejoin)QaRejoinTx(n,worldWitnessSeq,worldWitnessNet==n);
#endif
    }

    private long nextCellRecipeTick;
    private void TickNativeWorldWitness(NetNode n,long now)
    {
        EnsureNativeWorldWitnessSession(n);
        modalMenuOpen = me?._level?.game is {} current && current.curCine is not {destroyed:false} &&
            (current.wasModalPause || dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false});
        var local=CurrentNativeWorld(me?._level);
        int separate=0;
        if(local.IsValid)
            foreach(var (id,frame) in worldPeerWitnesses)
                if(id is >=1 and <=PartyLimits.MaxPlayers && now-frame.At<=3000 && frame.World.Run==local.Run &&
                   !frame.World.SameGrid(local))
                    separate|=1<<id;
        n.SetSeparateMobGrids(separate);
        if(local.IsValid && !IsRecoveryBarrierBlocking(n))TickSeats(n,local,now);
        if(!local.IsValid)return;
        bool branchChanged=lastSentWitnessBranch!=local.Branch || !string.Equals(lastSentWitnessMap,local.Map,StringComparison.Ordinal);
        if(branchChanged || previousActivity!=LocalActivity(n) || now>=nextWorldWitnessAt)
        {
            SendNativeWorldWitnessLine(n,local,now);
            if(branchChanged && TryGetCurrentVisibilityContext(out var locMap,out int locBranch))
            {
                nextBeacon=now+600;
                SendCurrentTravelLocation(n,locMap,locBranch);
            }
            if(n.IsHost)
            {
                // Resumed native levels can exist before there was a loadMainLevel
                // hook in this process. Advertise the loaded room if it has a
                // retained host graph. No guest data ever becomes authoritative.
                var game=me?._level?.game;
                if(game!=null && game.curLevel is {isSubLevel:false} main && NativeRoomFor(n) is {} room &&
                    n.GetNativeWorldRecipe(room,local.Run,local.Map) is not {} &&
                    n.TryGetNativeWorldRecipeMaterial(local.Map,out var graph,out var graphDigest,out var rand) &&
                    TryRecoverLegacyNativeSides(n,main,out var recoveredSides))
                {
                    var inputs=CaptureWorldInputs(game.user);
                    n.PublishNativeWorldRecipe(new(room,n.NextNativeWorldRecipeSerial(),local.Run,local.Run,local.Map,
                        local.Seed,local.Layout,graph,graphDigest,rand,GameDataSync.GetBossRuneInt(game.user),game.data.isCustom,
                        inputs.Permanent,inputs.Lore,inputs.Story,new(StringComparer.Ordinal),
                        Sides:recoveredSides,Unlocked:CaptureWorldUnlocks(game.user),Revealed:CaptureWorldUnlocks(game.user,true),
                        Route:CaptureWorldRoute(game),Content:LobbySession.NativeWorldContentMask()));
                }
            }
        }
        if(n.IsHost)
        {
            foreach(var (id,peer) in worldPeerWitnesses)
            {
                if(!peer.Ready || now-peer.At>3200 || peer.World.Map!=local.Map || peer.World.Branch!=local.Branch)continue;
                var summary=$"{local.Summary()} host, {peer.World.Summary()} guest";
                if(worldPeerComparison.GetValueOrDefault(id)==summary)continue;
                worldPeerComparison[id]=summary;
                if(local.SameGrid(peer.World))Logger.Information("[WorldSeed] Both endpoints agree peer={Peer} {World}",id,local.Summary());
                else Logger.Warning("[WorldSeed] Peer native world mismatch peer={Peer}: {Pair}",id,summary);
            }
            return;
        }

        if(now>=nextCellRecipeTick)
        {
            nextCellRecipeTick=now+120;
            if(CheckCellReload(n))return;
        }
        if(barrierNet==n && guestBarrier!=null)return;
        if(barrierNet==n && guestBarrierWaitingUntil>0)
        {
            // A briefly sampled transition can settle without a reload. Never
            // strand a guest when both real worlds already agree again.
            if(TryGetLiveHostWorld(n,out var fresh) && local.SameGrid(fresh))
            {
                guestBarrierWaitingUntil=0;
                worldSyncHold=null;
                worldRecoveryTarget=default;
            }
            return;
        }

        if(supersededRecovery is {} moved && moved.Net==n)
        {
            if(TryGetLiveHostFrame(n,out var latest) &&
               WorldRecoveryTicket.CanRetargetSuperseded(moved.Previous,local,latest.World,moved.After,latest.Seq))
            {
                supersededRecovery=null;
                if(local.SameGrid(latest.World))
                {
                    worldSyncHold=null;
                    n.SendTogether($"repair|{local.Generation}|2|1");
                }
                else
                {
                    worldSyncHold=(n,"new host world after superseded checkpoint",now+26000);
                    worldRecoveryTarget=latest.World;
                    Follow(1,automatic:true);
                }
                Logger.Information("[WorldBarrier] Superseded checkpoint retargeted to {World}",latest.World.Summary());
            }
            else if(now>=moved.Until)
            {
                supersededRecovery=null;worldSyncHold=null;
                MultiplayerUI.PushSystemMessage("房主又换了区域，旧恢复已停止。可在 Esc 菜单里手动恢复。",6.0);
            }
            return;
        }

        if(worldSyncHold is {} expires && expires.Net==n && now>=expires.Until && !IsJoinPlacementPending(n))
        {
            LobbySession.AbortClientWorldSync(expires.Reason);
            return;
        }

        if(!TryGetLiveHostWorld(n,out var host))return;
        if(local.SameGrid(host))
        {
            if(worldSyncHold is {} held && held.Net==n)
            {
                worldSyncHold=null;
                Logger.Information("[WorldSeed] Host map repaired: {World}",host.Summary());
            }
            worldRecoveryTarget=default;
            return;
        }

        if(IsJoinPlacementPending(n))return; // One landing transaction owns late-join convergence.

        // Separate branch exploration is legal. Only detect a spontaneous mismatch
        // when players say they occupy the same branch, or a door/rejoin already
        // explicitly requested that this client follow the host.
        if(local.Map!=host.Map || local.Branch!=host.Branch)
        {
            if(worldSyncHold is not {} pending || pending.Net!=n)return;
        }
        else if(TravelReady || DownedWorldReady)
        {
            if(local.Map=="PrisonStart" && local.Run==host.Run && local.Branch==0)
            {
                if(CheckCellReload(n))return;
                // A ready witness can overtake both the rune and recipe.
                if(lastMismatchLayout!=host.Layout)
                {
                    lastMismatchLayout=host.Layout;cellWitnessGrace=now+1800;
                    n.RequestNativeWorldRecipe(local.Map);
                }
                if(now<cellWitnessGrace)return;
            }
            DenyNativeWorld(n,$"live native world differs guest={local.Summary()} host={host.Summary()}",false);
            BeginWaitingForHostBarrier(n,now);
            return;
        }
        else return;

        var key=host.Summary();
        if(lastWorldRecovery!=key)
        {
            lastWorldRecovery=key;
            worldRecoveryAttempts=0;
            nextWorldRecoveryAt=0;
        }
        worldRecoveryTarget=host;
        if(following==0 && now>=nextWorldRecoveryAt && worldRecoveryAttempts<2)
        {
            worldRecoveryAttempts++;
            nextWorldRecoveryAt=now+6500;
            MultiplayerUI.PushSystemMessage("地图与房主不一致，正在恢复房主关卡…",5,1);
            Follow(1,automatic:true);
        }
    }

}
