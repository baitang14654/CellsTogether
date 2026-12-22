using dc.en;
using dc.en.inter;
using dc.tool;
using dc.ui;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal bool AwaitingScroll => choice!=null || ticket!=0 || pendingChoices.Count>0;
    private TierSelect? choice;
    private ChoiceRound? round => authorityScrolls.GetValueOrDefault(CurrentWorldScope)?.Ballot;
    private int choiceIndex;
    private readonly ScrollLedger scrolls = new();
    private int ticket => scrolls.Ticket;
    private string activeSpot => scrolls.Active;
    private string choiceSpot = "";
    private bool voted;
    private TierSelect? releasing;
    private readonly HashSet<TierSelect> released = [];
    private readonly HashSet<dc.Entity> checkScrolls = [];
    private long nextSend;
    private readonly Dictionary<string,HostScrollRound> authorityScrolls = [];
    private (string Scope,string Spot,long Until)? localScrollRequest;
    private long liveRoundUntil;
    private readonly HashSet<int> online=[];
    private void RefreshOnline(NetNode n)
    {
        online.Clear();n.CopyConnectedClientIdsTo(online);online.Add(1);
    }
    // Preserve overlapping native dialogs (supporting 2+ simultaneous scrolls), including their exact tier choices.
    private readonly List<(TierSelect Ui,string Spot,int Index,bool Voted)> pendingChoices = [];
    private readonly Dictionary<int,long> remoteScrollBusy = [];
    private long nextDialogAt;

    internal bool HasAnyScrollActivity()
    {
        if (AwaitingScroll || round != null)
            return true;
        if (remoteScrollBusy.Count == 0)
            return false;
        var now = Environment.TickCount64;
        foreach (var until in remoteScrollBusy.Values)
            if (now < until)
                return true;
        return false;
    }

    private void NotifyScrollBusy(NetNode? n, bool busy)
    {
        if (n is not { IsAlive: true, IsHost: false } || string.IsNullOrEmpty(Area))
            return;
        n.SendTogether($"scrollBusy|{Area}|{(busy ? 1 : 0)}");
    }
    private dc.pr.Level? worldScopeLevel;
    private int worldScopeRunSeed, worldScopeMapSeed;
    private string worldScope="";

    internal string CurrentWorldScope
    {
        get
        {
            if (me?._level is not {destroyed:false} level || level.map is not {} map ||
                level.game?.data is not {} data || map.id==null) return "";
            if (worldScopeLevel != level || worldScopeRunSeed!=data.gameSeed || worldScopeMapSeed!=map.seed)
            {
                worldScopeLevel=level;
                worldScopeRunSeed=data.gameSeed;
                worldScopeMapSeed=map.seed;
                worldScope=CoopWorldScope.Encode(map.id.ToString(),data.gameSeed,map.seed,ComputeCanonicalBranchToken(level),NativeLayoutFingerprint(map));
            }
            return worldScope;
        }
    }

    private string Area => me?._level?.map?.id?.ToString() ?? "";
    private static string Kind(InventItem? item) => item?._itemData?.id?.ToString() ?? "";
    private static string Spot(string name,dc.Entity? e) => $"{name}:{e?.cx ?? -1}:{e?.cy ?? -1}";
    private static bool ParseSpot(string s,out string kind,out int x,out int y)
    {
        x = y = 0;
        var parts = s.Split(':');
        kind = parts[0];
        return parts.Length == 3 && int.TryParse(parts[1],out x) && int.TryParse(parts[2],out y)
            && x is >= -1 and <= 50000 && y is >= -1 and <= 50000;
    }

    private void InstallTogether()
    {
        Hook_TierSelect.update += TierUpdate;
        Hook_TierSelect.validate += TierValidate;
        Hook_TierSelect.checkForFastCancel += (orig,ui) => { if (ui != choice) orig(ui); };
        Hook_TierSelect.onDispose += (orig,ui) =>
        {
            if (ui == choice)
            {
                choice = null;
                choiceSpot = "";
                voted = false;
                if (pendingChoices.Count == 0 && ticket == 0)
                    NotifyScrollBusy(_net, false);
            }
            for (int i = pendingChoices.Count - 1; i >= 0; i--)
                if (pendingChoices[i].Ui == ui) pendingChoices.RemoveAt(i);
            released.Remove(ui);
            orig(ui);
        };
        // The reward popup can outlive its level. Its onValidate callback calls
        // Game.resume even after the level's LightedLayers have been disposed.
        Hook_Level.unblur += (orig,level) =>
        {
            if (level.destroyed || level.scroller==null)
            {
                Logger.Debug("[Together] Ignored late unblur after level disposal");
                return;
            }
            orig(level);
        };
        // Keep Boot and modal UI running while combat simulation is suspended.
        Hook_Level.update += (orig,level) =>
        {
            // Stop only the currently played world's simulation. Boot, native
            // menus, camera drawing and the recovery protocol continue to tick.
            if(level==me?._level && (choice!=null || TradeFreezesWorld || ShouldPauseNativeWorld(level)))
            {
#if TOGETHER_QA
                Qa6412ObserveLevelTick(level,true);
#endif
                return;
            }
            orig(level);
#if TOGETHER_QA
            Qa6412ObserveLevelTick(level,false);
#endif
        };
        // Registration may happen before the constructor sets item and coordinates.
        Hook_Level.registerEntity += (orig,level,entity) =>
        {
            orig(level,entity);
            Mobs.MobsSynchronization.MobsSynchronization.ObserveProvisionalReplicaEffect(level,entity);
            bool inCurrentLevel = SameNativeProxy(level, me?._level);
            if (inCursedChestDropDepth > 0 && entity is ItemDrop && inCurrentLevel)
                personalScrollDrops.Add(entity);
            if (entity is Bullet or Grenade && _net?.IsAlive==true && inCurrentLevel && registeredShots.Count<256)
                registeredShots.Add(entity);
            if (entity is ShieldPylon shieldPylon && inCurrentLevel)
                OnShieldPylonRegistered(shieldPylon);
            if ((scrolls.HasReceipts || worldPickups.Count>0) && inCurrentLevel &&
                entity is UpgradeShrine or ItemDrop or dc.en.loot.PreciousItem)
                checkScrolls.Add(entity);
        };
        Hook_UpgradeShrine.canBeActivated += (orig,shrine,hero) =>
            !AlreadyCollected(shrine) && orig(shrine,hero);
        Hook_UpgradeShrine.onActivate += (orig,e,h,held) =>
        {if(h!=me || !TryStartLocalScroll(e))orig(e,h,held);};
        Hook_ItemDrop.onActivate += (orig,e,h,held) =>
        {
            if (h == me && ItemDropCanReachPickItem(e, h, held) &&
                (TryStartLocalScroll(e) || TryPreemptKeyItemDrop(e))) return;
            orig(e,h,held);
        };
        Hook_ItemDrop.canBeActivated += (orig,drop,hero) =>
            !AlreadyCollected(drop) && !AlreadyPickedKey(drop) && orig(drop,hero);
        Hook_Level.unregisterEntity += (orig,level,entity) =>
        {
            orig(level,entity);
            if (entity is dc.en.mob.Shield shield && guardWarnings.Count>0) DropGuard(shield);
            if (entity!=null && entity is Active or Grenade or Bullet)
            {
                try { ForgetEntity(entity); }
                catch (Exception ex) { Logger.Debug(ex,"[Together] Retired device during teardown"); }
            }
        };
        InstallTravel();
        InstallItems();
        InstallVisuals();
        InstallLocalPerks();
        InstallShots();
        InstallAttackCues();
        InstallWorldInter();
        InstallSharedTraversal();
    }

    private void ClearRoom()
    {
        safeGroundLevel=null;safeGround=null;belowLevelSince=nextGroundSample=0;
        choice = null;
        localScrollRequest=null;
        liveRoundUntil=0;
        nextSend = 0;
        choiceSpot = "";
        voted = false;
        releasing = null;
        released.Clear();
        scrolls.ClearLevel();
        checkScrolls.Clear();
        pendingChoices.Clear();
        remoteScrollBusy.Clear();
        nextDialogAt = 0;
        ResetKeys();
        ClearVisuals();
        ClearShots();
        ClearAttackCues();
        ClearWorldInter();
        worldScopeLevel=null;
        worldScope="";
        ClearPanelRound();
        silent.Clear(); lastContact.Clear(); nextPulse=0;
        perkBusy.Clear();
        localPerkPanel = null;
        nextPerkNotice = 0;
        if (typing) MultiplayerModUI.Connection.ConnectionUI.SetHxdTextInput(false);
        typing = localSpeech = false;
        draft = "";
        try { inputLine?.remove(); } catch { }
        inputLine = null;
    }

    private void DiscardTier(TierSelect ui)
    {
        if (released.Add(ui)) ui.destroy();
    }

    private bool HasPendingChoiceSpot(string spot)
    {
        for (int i = 0; i < pendingChoices.Count; i++)
            if (pendingChoices[i].Spot == spot) return true;
        return false;
    }

    private bool HasPendingChoiceUi(TierSelect ui)
    {
        for (int i = 0; i < pendingChoices.Count; i++)
            if (pendingChoices[i].Ui == ui) return true;
        return false;
    }

    // A mouse click can validate before the first update. Both hooks must use the
    // same registration path, including for a stale native dialog after an end.
    private bool PrepareTier(TierSelect ui)
    {
        if (ui.sourceEnt is { destroyed:false } source && source._level!=null && me?._level!=null &&
            source._level!=me._level && _net?.IsAlive==true)
        {
            DiscardTier(ui);
            return false;
        }
        if (HasPendingChoiceUi(ui)) return false;
        if (ui == choice || ui.closing) return true;
        var n = _net;
        if (n?.IsAlive != true || n.id < 1 || me == null || ui.hero != me || !LobbySession._inActualRun)
            return true;
        var kind = Kind(ui.ii);
        if (!TogetherRules.Scroll(kind)) return true;
        if (IsPersonalScrollEntity(ui.sourceEnt)) return true;
        if (IsRemoteKingTransitionActive || MultiplayerModUI.LevelExit.LevelExitSync.Active?.IsTransitionInProgress == true)
        {
            DiscardTier(ui);
            return false;
        }
        var origin=ui.sourceEnt ?? me;
        var spot=ScrollLedger.RewardKey(Area,kind,origin.cx,origin.cy);
        if (TakenScroll(CurrentWorldScope,spot) || scrolls.Spent(spot) || choiceSpot == spot || HasPendingChoiceSpot(spot))
        {
            DiscardTier(ui);
            return false;
        }
        if (choice != null)
        {
            // Stash concurrent local scroll dialog cleanly so it opens right after the active round.
            if (ui.root != null) ui.root.visible = false;
            pendingChoices.Add((ui, spot, ui.curTierId, false));
            QueueLocalScroll(n,spot);
            return false;
        }
        choice = ui;
        choiceSpot = spot;
        nextSend = 0;
        QueueLocalScroll(n,spot);
        return true;
    }

    private void TierUpdate(Hook_TierSelect.orig_update orig,TierSelect ui)
    {
        // Native closing animations can run for several frames after validate.
        if (released.Contains(ui)) { if (ui.closing) orig(ui); return; }
        if (!PrepareTier(ui)) return;
        if (ui==choice && ticket==0) return; // provisional native menu is never authoritative
        if (ui == choice && voted)
        {
            ui.curTierId = choiceIndex;
            ui.title?.set_text("等待其他玩家选择…".AsHaxeString());
            return;
        }
        orig(ui);
    }

    private void TierValidate(Hook_TierSelect.orig_validate orig,TierSelect ui)
    {
        if (ui == releasing)
        {
            releasing = null;
            orig(ui);
            return;
        }
        if (released.Contains(ui) || !PrepareTier(ui)) return;
        if (choice != ui || _net?.IsAlive != true)
        {
            orig(ui);
            return;
        }
        if (ticket==0 || activeSpot!=choiceSpot)return;
        if (!voted)
        {
            voted = true;
            choiceIndex = ui.curTierId;
            nextSend = 0;
        }
    }

    private static InventItem? ScrollItem(dc.Entity entity) => entity switch
    {
        UpgradeShrine shrine => shrine.item,
        ItemDrop drop => drop.item,
        _ => null
    };

    private bool AlreadyCollected(dc.Entity entity)
    {
        if (entity.destroyed || entity._level is not { destroyed: false } level || IsPersonalScrollEntity(entity)) return false;
        var kind=Kind(ScrollItem(entity));
        if (!TogetherRules.Scroll(kind)) return false;
        string scope = level == me?._level ? CurrentWorldScope : FingerprintScope(CurrentNativeWorld(level));
        if (scope.Length == 0) return false;
        string area = level.map?.id?.ToString() ?? "";
        return TakenScroll(scope, ScrollLedger.RewardKey(area, kind, entity.cx, entity.cy));
    }

    private dc.Entity? FindScroll(int x,int y)
    {
        var list=me?._level?.entities;
        for(int i=0;list!=null && i<list.length && i<4096;i++)
            if(list.getDyn(i) is dc.Entity {destroyed:false} e &&
               TogetherRules.Scroll(Kind(ScrollItem(e))) && !IsPersonalScrollEntity(e) && PickupSite("scroll",e)==(x,y))return e;
        return null;
    }

    private void OpenRemote(string spot)
    {
        if (scrolls.Spent(spot)) return;
        if (!ParseSpot(spot,out var kind,out int x,out int y) || !TogetherRules.Scroll(kind)) return;
        for (int i = 0; i < pendingChoices.Count; i++)
        {
            if (pendingChoices[i].Spot != spot) continue;
            var prior = pendingChoices[i];
            pendingChoices.RemoveAt(i);
            if (choice != null && choice != prior.Ui)
            {
                if (choice.root != null) choice.root.visible = false;
                pendingChoices.Add((choice, choiceSpot, choiceIndex, voted));
            }
            choice = prior.Ui;
            if (choice.root != null) choice.root.visible = true;
            choiceSpot = prior.Spot;
            choiceIndex = prior.Index;
            voted = prior.Voted;
            nextSend = 0;
            return;
        }
        var source = FindScroll(x,y);
        var local=source==null?null:ScrollItem(source);
        var item = Kind(local)==kind ? local : InventItem.Class.fromItem(kind.AsHaxeString(),null);
        if (item?._itemData == null) return;
        if (choice != null)
        {
            if(SameScrollSite(choiceSpot,spot))DiscardTier(choice);
            else
            {
                pendingChoices.Add((choice,choiceSpot,choiceIndex,voted));
                if (choice.root != null) choice.root.visible = false;
            }
            voted = false;
        }
        for(int i=pendingChoices.Count-1;i>=0;i--)
            if(SameScrollSite(pendingChoices[i].Spot,spot))
            {
                var wrong=pendingChoices[i].Ui;pendingChoices.RemoveAt(i);DiscardTier(wrong);
            }
        // applyItemPickEffect reads sourceEnt.globalSprX even for synthetic rewards.
        choice = new TierSelect(me,source ?? me,item);
        choiceSpot = spot;
    }

    private bool FinishRound(int number,string spot,bool grant)
    {
        if (!scrolls.Finish(number,spot)) return false;
        nextDialogAt = Environment.TickCount64 + 850;
        liveRoundUntil=0;
        remoteScrollBusy.Clear();
        for (int i = pendingChoices.Count - 1; i >= 0; i--)
        {
            if (!SameScrollSite(pendingChoices[i].Spot,spot)) continue;
            var paused = pendingChoices[i];
            pendingChoices.RemoveAt(i);
            DiscardTier(paused.Ui);
        }

        var source = ParseSpot(spot,out _,out int x,out int y) ? FindScroll(x,y) : null;
        if (source != null) checkScrolls.Add(source);
        if (_net is { IsAlive: true, IsHost: true } hostNet)
            BroadcastHostGameTime(hostNet, force: true);
        if (choice == null || choiceSpot != spot) return true;
        var ui = choice;
        choice = null;
        choiceSpot = "";
        bool commit = grant && voted;
        voted = false;
        if (pendingChoices.Count == 0)
            NotifyScrollBusy(_net, false);
        if (!commit) { DiscardTier(ui); return true; }
        if (!released.Add(ui)) return true;
        try
        {
            // The committed pickup is erased on both peers while validate runs a
            // native closing animation. Its deferred effect must not dereference
            // that now-retired entity. Hero survives through this scoped commit.
            ui.sourceEnt = me;
            ui.curTierId = choiceIndex;
            releasing = ui;
            ui.validate();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex,"[Together] Scroll {Spot} failed to apply, closing dialog",spot);
            ui.destroy();
        }
        finally { releasing = null; }
        return true;
    }

    private void ReceiveTogether(NetNode n,int sender,string data)
    {
        var p = data.Split('|');
        if (n.IsHost) Contact(sender);
        if (p[0]=="pulse" || ReceiveWorldBarrier(n,sender,p) || ReceiveManualWorldRecovery(n,sender,p) || ReceiveWorldWitness(n,sender,p) || ReceiveRallySignal(n,sender,p)) return;
        if (p.Length == 2 && n.IsHost && p[0] == "chat") { RelayChat(n,sender,p[1]); return; }
        if (p.Length == 3 && !n.IsHost && p[0] == "say" && int.TryParse(p[1],out int from))
        { ShowChat(n,from,TogetherRules.Clean(p[2])); return; }
        if(IsRecoveryBarrierBlocking(n))
        {
            if(p[0]=="loc")ReceiveTravel(n,sender,p);
            return;
        }
        if (ReceiveCurseOrDebugMessage(n,sender,p)) return;
        if (ReceiveGameTimeSync(n,sender,p)) return;
        if (ReceiveBloodRevive(n,sender,p)) return;
        if (p.Length >= 2 && p[0] == "saveSync")
        {
            if (!n.IsHost && sender == 1 && LobbySession._inActualRun)
                saveTravelAt = Environment.TickCount64 + 100;
            return;
        }
        if (p.Length < 3) return;
        if (ReceiveTravel(n,sender,p)) return;
        if (!MayMergeNativeWorld(n))return;
        if(n.IsHost && IsKnownPeerWorldDivergent(n,sender) &&
            p[0] is "sceneAsk" or "winterAsk" or "pylon" or "runeTake" or "ask" or "vote" or "scrollBusy")return;
        if (n.IsHost && p[0] == "scrollBusy" && p[1] == Area)
        {
            if (p[2] == "1") remoteScrollBusy[sender] = Environment.TickCount64 + 8000;
            else remoteScrollBusy.Remove(sender);
            return;
        }
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveResidentBranchCombat(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveAuthoritativeRoster(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveMobHitReceipt(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveShieldParry(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveRecovery(n,sender,p)) return;
        if (ReceiveStory(n,sender,p)) return;
        if (ReceiveWorldInter(n,sender,p)) return;
        if (ReceiveShieldPylon(n,sender,p)) return;
        if (ReceiveDynamicDrop(n,sender,p) || ReceiveRoomPersonal(n,sender,p) || ReceiveSharedProgress(n,sender,p) || ReceiveTrade(n,sender,p)) return;
        if (ReceiveAttackCue(n,sender,p) || ReceiveBossFx(n,sender,p)) return;
        if (ReceiveShot(n,sender,p)) return;
        if (p[0] is "vis" or "rvis")
        {
            if (CoopWorldScope.Matches(CurrentWorldScope,p[1]) && (n.IsHost || sender==1))
                ReceiveVisual(n,sender,p);
            return;
        }
        if (!IsRemoteKingTransitionActive && (ReceiveKey(n,sender,p) || ReceiveAuthoritativeScroll(n,sender,p) ||
            ReceiveTraversal(n,sender,p) || ReceiveRoomDetails(n,sender,p))) return;
        if (p[1] != Area || IsRemoteKingTransitionActive) return;
        if (n.IsHost && p[0]=="perk" && p.Length==3)
        {
            if (p[2]=="1") perkBusy[sender] = Environment.TickCount64+2000;
            else perkBusy.Remove(sender);
            return;
        }
        if (!n.IsHost && p[0]=="guard") { Mobs.MobsSynchronization.MobsSynchronization.ReceiveGuard(p); return; }
    }

    internal string WorldScopeForShieldParry=>CurrentWorldScope;
    partial void ProbeTitle();
    partial void ProbeFrame();
    private long nextFaultLog;
    private void TickTogether()
    {
        try
        {
            ProbeFrame();
            var n = _net;
            if(n is {IsAlive:true})TickDownedPause(n);
            if (n?.IsAlive != true || n.id < 1 || !LobbySession._inActualRun || me?._level == null)
            {
                if (n?.IsAlive!=true || !LobbySession._inActualRun)
                {
                    StartTravelSession(null);
                    if(pendingJoinLanding is {} disconnected && (!disconnected.Net.IsAlive || disconnected.Net!=n))ClearJoinLanding(disconnected);
                    EnsureWorldBarrierSession(null);
                    // Scope is a live level cache, never keep a disposed native
                    // level rooted across an idle menu/disconnected session.
                    worldScopeLevel=null;
                    worldScope="";
                }
                if (choice != null || typing || pendingChoices.Count > 0 || displays.Count > 0 || devices.Count > 0 || registeredShots.Count>0 || projectiles.Count>0 || pendingParries.Count>0) ClearRoom();
                if (n?.IsAlive != true && UsingCollector) ResetCollector();
                if (pendingAttackCues.Count!=0 || seenAttackCues.Count!=0 || hostNativeAttackCueAt.Count!=0) ClearAttackCues();
                return;
            }
            // A save inside a rift restores the parent map as a dormant sublevel.
            // Keep the HP adoption gate until the actual combat map is active.
            if (ResumingLevel && Area!="Challenge" && !IsRemoteKingTransitionActive && me._level.entities is {length:>0})
            {
                CancelResume();
                Mobs.MobsSynchronization.MobsSynchronization.ResumeLevel(me._level,PriorParty());
                MarkContinueSaveResumed();
                if (n.IsHost) BroadcastHostGameTime(n, force: true);
            }
            StartTravelSession(n);
            EnsureWorldBarrierSession(n);
            RefreshTravelLeases(n);
            for (var i=0; i<64 && n.ReadTogether(out var incoming); i++)
                ReceiveTogether(n,incoming.Sender,incoming.Data);
            long worldNow=Environment.TickCount64;
            TickNativeWorldWitness(n,worldNow);
            TickWorldBarrier(n,worldNow);
            if(!n.IsHost)TickJoinLanding(n,worldNow);
            if(MayMergeNativeWorld(n))
            {
                TickResidentBranchCombat(n,worldNow);
                TickGuestBossFx(n,worldNow);
            }
            if(!MayMergeNativeWorld(n))
            {
                bool recovering=IsRecoveryBarrierBlocking(n);
                try { s_authorizedBarrierTravel=recovering; TickTravel(n,recoveryOnly:recovering); }
                finally { s_authorizedBarrierTravel=false; }
                Pulse(n);
                TickChat(n);
                return;
            }
            if(n.IsHost) LobbySession.ObserveHostRunningWorld(me._level.game?.user,Area);
            else if(me._level.game?.user is {} replica && replica.mainGameData is {gameSeed:>0} room &&
                LobbySession.ApplyRoomResources(replica,room.gameSeed,me)) RefreshCollector();
            TickDownedRoomMove();
            TickReviveRecovery();
            TickFatalFallRecovery(worldNow);
            TickGameTimeSync(n);
            TickCollector(n);
            TickRoomDetails(n);
            TickAuthoritativeRunes(n);
            TickRoomPersonal(n);
            TickTrade(n);
            if (IsRemoteKingTransitionActive) return;
            TickTravel(n);
            if (IsRemoteKingTransitionActive) return;
            TickStory(n);
            TickWorldInter(n);
            Pulse(n);
            TickChoice(n);
            // Let native pickup callbacks finish first. Remove only matching live
            // scrolls, including ones registered after their end packet arrived.
            if (checkScrolls.Count != 0)
            {
                var entities = checkScrolls.ToArray();
                checkScrolls.Clear();
                foreach (var entity in entities)
                    if (AlreadyCollected(entity) || AlreadyPickedKey(entity)) entity.destroy();
            }
            TickKeys(n);
            TickChat(n);
            InspectRegisteredShots();
            TickShots(n);
            TickAttackCues(n);
            TickVisuals(n);
        }
        catch (Exception e)
        {
            if (Environment.TickCount64 > nextFaultLog)
            {
                Logger.Warning(e,"[Together] UI or synchronization update failed");
                nextFaultLog = Environment.TickCount64 + 3000;
            }
        }
    }
}
