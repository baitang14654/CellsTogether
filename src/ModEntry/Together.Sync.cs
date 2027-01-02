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
    // A picker can be returned through a different wrapper during update and
    // disposal. These sets normally hold zero or one entry. A stable bucket
    // keeps removal valid even when destruction clears the native pointer.
    private static readonly IEqualityComparer<TierSelect> tierIdentity=
        EqualityComparer<TierSelect>.Create(SameNativeProxy,_=>0);
    private readonly HashSet<TierSelect> personalTierDialogs=new(tierIdentity);
    internal bool ScrollDialogOpen => personalTierDialogs.Count>0 || choice!=null;
    internal bool AwaitingScroll => ScrollDialogOpen || ticket!=0 || localScrollRequest!=null;
    private bool openingSavedPicker;
    private TierSelect? openingTier;
    private long nextTierCheck;
    private Game? tierPauseGame;
    private TierSelect? choice;
    private int choiceIndex;
    private readonly ScrollLedger scrolls = new();
    private int ticket => scrolls.Ticket;
    private string activeSpot => scrolls.Active;
    private string choiceSpot = "";
    private bool voted;
    private TierSelect? releasing;
    private readonly HashSet<TierSelect> released = new(tierIdentity);
    private readonly HashSet<dc.Entity> checkScrolls = [];
    private long nextSend;
    private (string Scope,string Spot,long Until)? localScrollRequest;
    private long liveRoundUntil;
    private readonly HashSet<int> online=[];
    private void RefreshOnline(NetNode n)
    {
        online.Clear();n.CopyConnectedClientIdsTo(online);online.Add(1);
    }
    private readonly Dictionary<int,(long Seat,long Until)> remoteScrollBusy=[];
    private long nextDialogAt;

    internal bool HasAnyScrollActivity()
    {
        if (AwaitingScroll)
            return true;
        if (remoteScrollBusy.Count == 0)
            return false;
        var now = Environment.TickCount64;
        if(_net is not {} net || DoorGroup(net) is not {} group)return false;
        foreach(var (peer,busy) in remoteScrollBusy)
            if(now<busy.Until && busy.Seat==group.Epoch && ConfirmedSeatMember(net,group,peer))return true;
        return false;
    }

    private void NotifyScrollBusy(NetNode? n, bool busy)
    {
        if(n is not {IsAlive:true,IsHost:false,LocalSeat:{} seat} || actorEpoch<=0 || !seat.Contains(1))return;
        n.SendTogether(PresenceWire.Scroll(actorEpoch,seat.Epoch,busy));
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
            if (!SameNativeProxy(worldScopeLevel,level) || worldScopeRunSeed!=data.gameSeed || worldScopeMapSeed!=map.seed)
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
    private static bool ParseSpot(string s,out string kind,out int x,out int y) =>
        PickupWire.Spot(s,out kind,out x,out y);

    private void InstallTogether()
    {
        InstallPartySounds();
        InstallPartyAttacks();
        Hook__TierSelect.__constructor__ += (orig,ui,hero,source,item) =>
        {
            if(openingSavedPicker && SameNativeProxy(hero,me))openingTier=ui;
            orig(ui,hero,source,item);
#if TOGETHER_QA
            QaTierConstructed(ui);
            Logger.Information("[ScrollQA] TierSelect item={Item} source={Source} personal={Personal}",Kind(item),source?.GetType().Name,IsPersonalScrollEntity(source));
#endif
            if(!openingSavedPicker && SameNativeProxy(hero,me) && _net?.IsAlive==true && LobbySession._inActualRun)
            {
                personalTierDialogs.Add(ui);
                personalNextSend=0;
                NotifyScrollBusy(_net,true);
            }
        };
        Hook_TierSelect.update += TierUpdate;
        Hook_TierSelect.validate += TierValidate;
        Hook_TierSelect.checkForFastCancel += (orig,ui) => { if (!SameNativeProxy(ui,choice)) orig(ui); };
        Hook_TierSelect.onDispose += (orig,ui) =>
        {
            var interrupted=SameNativeProxy(ui,choice) && !ui.closing ? tierPauseGame : null;
            if(SameNativeProxy(ui,choice))
            {
                tierPauseGame=null;
                choice=null;choiceSpot="";voted=false;
                if(picking!=null)FinishRound(ticket,activeSpot,false);
            }
            if(SameNativeProxy(resumedPersonalDialog,ui))
            {
                if(!ui.closing && !released.Contains(ui))
                {
                    interrupted=tierPauseGame;
                    var kind=Kind(ui.ii);
                    if(kind=="QuarterUp" || DeferredScrollBook.Eligible(kind))DelayPersonalPicker(kind);
                }
                if(ui.closing)personalTierFailures=0;
                resumedPersonalDialog=null;
                tierPauseGame=null;
            }
            if(personalTierDialogs.Remove(ui) && !AwaitingScroll)NotifyScrollBusy(_net,false);
            released.Remove(ui);
            orig(ui);
            if(interrupted!=null)ResumeTierPause(interrupted,ui);
#if TOGETHER_QA
            QaTierRetired(ui);
#endif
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
        // Only recovery can suspend this level. An individual scroll or
        // trade menu must leave other players' enemies and projectiles alive.
        InstallIndividualTime();
        InstallEndings();
        Hook_Level.update += (orig,level) =>
        {
            // Stop only the currently played world's simulation. Boot, native
            // menus, camera drawing and the recovery protocol continue to tick.
            if(SameNativeProxy(level,me?._level) && (ShouldPauseNativeWorld(level) || PauseOwnMap(level) || finale is {Done:true} && RoomEndingActive))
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
            if(entity is ItemDrop or dc.en.loot.PreciousItem && _net is {IsAlive:true})
                nextRuneScan=0; // inspect only after the native constructor has returned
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
        {
#if TOGETHER_QA
            QaScrollFocus(h,e,"shrine");
#endif
            if(SameNativeProxy(h,me) && _net?.IsAlive==true && LobbySession._inActualRun && e.item==null)return;
            if(!SameNativeProxy(h,me) || !TryStartLocalScroll(e))orig(e,h,held);
        };
        Hook_ItemDrop.onActivate += (orig,e,h,held) =>
        {
#if TOGETHER_QA
            QaScrollFocus(h,e,"floor");
#endif
            if (SameNativeProxy(h,me) && ItemDropCanReachPickItem(e, h, held) &&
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
        InstallGardenFuses();
        InstallAttackCues();
        InstallWorldInter();
        InstallSharedTraversal();
    }

    private void ClearRoom()
    {
        safeGroundLevel=null;safeGround=null;belowLevelSince=nextGroundSample=0;
        picking=null;
        holdTicket=0;
        if(choice!=null)DiscardTier(choice);
        tierPauseGame=null;
        choice = null;
        localScrollRequest=null;
        liveRoundUntil=0;
        nextSend = 0;
        choiceSpot = "";
        voted = false;
        releasing = null;
        released.Clear();
        personalTierDialogs.Clear();
        resumedPersonalDialog=null;
        scrolls.ClearLevel();
        checkScrolls.Clear();
        remoteScrollBusy.Clear();
        nextDialogAt = 0;
        ResetKeys();
        ClearSignalMarkers();
        pendingSounds.Clear();
        gameSounds.Clear();
        ClearVisuals();
        ClearShots();
        ClearAttackCues();
        ClearWorldInter();
        ResetGathering();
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

    // v35 #19015 takes modalPause before allocating the controller and
    // options. #19002 disposes the controller but only #19001 resumes play.
    private void ResumeTierPause(Game game,TierSelect? owner)
    {
        if(!game.wasModalPause || IsRemoteKingTransitionActive || game.curCine!=null ||
           me is not {destroyed:false,_level:{destroyed:false} active} ||
           !SameNativeProxy(active.game,game) || !SameNativeProxy(game.curLevel,active) ||
           ChoosingPerk || UsingCollector || TradeSealed || travelMenu is {destroyed:false,shouldClose:false} ||
           dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false} ||
           choice!=null && !SameNativeProxy(choice,owner) ||
           personalTierDialogs.Any(other=>!SameNativeProxy(other,owner) && !other.destroyed))return;
        game.resume();
        modalMenuOpen=false;
        nextWorldWitnessAt=0;
    }

    private TierSelect? TryBuildTier(InventItem item)
    {
        if(openingSavedPicker || choice!=null || personalTierDialogs.Count>0 || me?._level?.game is not {curCine:null,wasModalPause:false} game ||
           !SameNativeProxy(game.curLevel,me._level))return null;
        openingSavedPicker=true;
        try
        {
            var ui=new TierSelect(me,me,item);
            nextTierCheck=Environment.TickCount64+1600;
            tierPauseGame=game;
            return ui;
        }
        catch(Exception ex)
        {
            Logger.Warning(ex,"[Together][Scroll] Kept the selection after native picker creation failed");
            try { if(openingTier is {destroyed:false} partial)partial.destroy(); }
            catch(Exception cleanup){Logger.Debug(cleanup,"[Together][Scroll] Partial dialog already retired");}
            finally { ResumeTierPause(game,openingTier); }
            return null;
        }
        finally { openingTier=null;openingSavedPicker=false; }
    }

    private void DiscardTier(TierSelect ui,bool owned=false)
    {
        if(!released.Add(ui))return;
        // TierSelect starts Game.modalPause. Its disposal only removes the
        // controller and HUD. Vanilla normally resumes inside validate(),
        // which a deliberate F7/timeout/canceled transaction must not call.
        bool ours=SameNativeProxy(ui,choice) || personalTierDialogs.Contains(ui) || owned;
        var game=ours && !ui.closing && SameNativeProxy(ui.hero,me) ? tierPauseGame??me?._level?.game : null;
        if(owned || SameNativeProxy(ui,choice) || SameNativeProxy(ui,resumedPersonalDialog))tierPauseGame=null;
        try { if(!ui.destroyed)ui.destroy(); else released.Remove(ui); }
        finally { if(game!=null)ResumeTierPause(game,ui); }
    }

    // Only a persisted offer creates a multiplayer picker. Scripted and
    // personal TierSelect instances must never wait for a non-existent
    // floor pickup, even if the native item happens to be AnyUp.
    private bool PrepareTier(TierSelect ui)
    {
        if (ui.sourceEnt is {destroyed:false, _level:{} sourceLevel} && me?._level is {} active &&
            !SameNativeProxy(sourceLevel,active) && _net?.IsAlive==true)
        {
            DiscardTier(ui);
            return false;
        }
        if(SameNativeProxy(ui,choice) || ui.closing || _net?.IsAlive!=true || !LobbySession._inActualRun)return true;
        if(ui.sourceEnt is UpgradeShrine or ItemDrop && !IsPersonalScrollEntity(ui.sourceEnt) &&
           TogetherRules.Scroll(Kind(ui.ii)) && AlreadyCollected(ui.sourceEnt))
        {
            DiscardTier(ui);
            return false;
        }
        return true;
    }

    private void TierUpdate(Hook_TierSelect.orig_update orig,TierSelect ui)
    {
        // Native closing animations can run for several frames after validate.
        if (released.Contains(ui)) { if (ui.closing) orig(ui); return; }
        if (!PrepareTier(ui)) return;
        if(SameNativeProxy(ui,choice) && holdTicket==ticket && ticket>0)return;
        if (SameNativeProxy(ui,choice) && voted)
        {
            ui.curTierId = choiceIndex;
            ui.title?.set_text("正在保存你的选择…".AsHaxeString());
            return;
        }
        if(SameNativeProxy(ui,choice) && CanDeferCurrent())
        {
            long seconds=Math.Max(1,(liveRoundUntil-Environment.TickCount64+999)/1000);
            ui.title?.set_text($"选择属性    F7 暂缓    {seconds} 秒后自动保留".AsHaxeString());
            if(me!=null && !me.controlsLocked(Ref<bool>.Null))me.lockControlsS(.12);
        }
        orig(ui);
    }

    private void TierValidate(Hook_TierSelect.orig_validate orig,TierSelect ui)
    {
        if (SameNativeProxy(ui,releasing))
        {
            releasing = null;
#if TOGETHER_QA
            QaTierValidation(ui,"commit");
#endif
            orig(ui);
#if TOGETHER_QA
            QaTierValidation(ui,"return");
#endif
            return;
        }
        if(ui.destroyed || released.Contains(ui) || !PrepareTier(ui))return;
        if(ui.closing && personalTierDialogs.Contains(ui))return;
        if (!SameNativeProxy(choice,ui) || _net?.IsAlive != true)
        {
#if TOGETHER_QA
            QaTierValidation(ui,"native");
#endif
            orig(ui);
#if TOGETHER_QA
            QaTierValidation(ui,"return");
#endif
            if(personalTierDialogs.Contains(ui) && ui.closing)personalNextSend=0;
            return;
        }
        if (ticket==0 || holdTicket==ticket || activeSpot!=choiceSpot)return;
        if (!voted)
        {
            if(picking is {} r)
            {
                pickColor=SelectedColor(ui,ui.curTierId);
                if(!DeferredScrollBook.Permitted(r.Kind,pickColor))return;
                liveRoundUntil=Environment.TickCount64+7500;
            }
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
        string scope = SameNativeProxy(level,me?._level) ? CurrentWorldScope : FingerprintScope(CurrentNativeWorld(level));
        if (scope.Length == 0) return false;
        string area = level.map?.id?.ToString() ?? "";
        if(entity is ItemDrop drop && area!="Challenge")return SpentItemScroll(scope,drop);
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
        if(choice!=null || picking is not {} receipt || receipt.Ticket!=ticket || scrolls.Spent(spot,receipt.DropId) ||
           !ParseSpot(spot,out var kind,out _,out _) || !DeferredScrollBook.Eligible(kind))return;
        var item=InventItem.Class.fromItem(kind.AsHaxeString(),null);
        if(item?._itemData==null)return;
        // The ground entity has already been retired. Both validation and
        // its delayed effect need a live native source for the animation.
        if(TryBuildTier(item) is not {} ui)
        {
            FinishRound(receipt.Ticket,spot,false);
            nextScrollStatus=0;
            return;
        }
        choice=ui;
        choiceSpot=spot;
        NotifyScrollBusy(_net,true);
    }

    private bool FinishRound(int number,string spot,bool grant)
    {
        if (!scrolls.Finish(number,spot)) return false;
        holdTicket=0;
        picking=null;
        nextDialogAt = Environment.TickCount64 + 850;
        liveRoundUntil=0;
        if(localScrollRequest==null)NotifyScrollBusy(_net,false);

        var source = ParseSpot(spot,out _,out int x,out int y) ? FindScroll(x,y) : null;
        if (source != null) checkScrolls.Add(source);
        if (choice == null || choiceSpot != spot) return true;
        var ui = choice;
        choice = null;
        choiceSpot = "";
        bool commit = grant && voted;
        voted = false;
        if (!commit) { DiscardTier(ui,owned:true); return true; }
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
            if(!ui.destroyed)ui.destroy();
            if(tierPauseGame is {} game)ResumeTierPause(game,ui);
        }
        finally { releasing = null;tierPauseGame=null; }
        return true;
    }

    private void ReceiveTogether(NetNode n,int sender,string data,long until)
    {
        var p = data.Split('|');
        if (n.IsHost) Contact(sender);
        if(p[0]=="victory"){ReceiveEnding(n,sender,p);return;}
        if(p[0] is "ffrule" or "ffask" or "ffhit"){ReceiveFriendly(n,sender,p);return;}
        if(p[0]=="sfx"){ReceivePartySound(n,sender,p);return;}
        if(p[0]=="seat"){ReceiveSeat(n,sender,p);return;}
        if(p[0]=="pitBack"){ReceiveArenaReturn(n,sender,p);return;}
        if(p[0] is "ring" or "pit" or "pitStatus"){ReceiveArenaTraffic(n,sender,p);return;}
        if(p[0] is "floorHP" or "floorRequest" or "floorPage")
        {
            ReceiveFloorProgress(n,sender,p);
            if(n.IsHost && p[0]=="floorHP")n.ForgetClosingDeath(sender,data);
            return;
        }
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
        if (p[0] is "chestSeen" or "chestState" or "shopBought" or "shopSold"){ReceiveChest(n,sender,p);return;}
#if TOGETHER_QA
        if (p[0]=="solo" && QaInterceptSolo(n,sender,p))return;
#endif
        if (p[0]=="solo"){ ReceiveSoloRescue(n,sender,p); return; }
        if (ReceiveGameTimeSync(n,sender,p)) return;
        if (ReceiveBloodRevive(n,sender,p,data)) return;
        if (p.Length >= 2 && p[0] == "saveSync")
        {
            if (PersonalChannel.Flush(p,sender,n.IsHost,LobbySession._inActualRun))
                saveTravelAt = Environment.TickCount64 + 100;
            return;
        }
        if (p.Length < 3) return;
        if (ReceiveTravel(n,sender,p)) return;
        if (p[0]=="floorItem"){if(MayMergeNativeWorld(n))ReceiveFloorItem(n,sender,p);return;}
        if (!MayMergeNativeWorld(n))return;
        if(n.IsHost && IsKnownPeerWorldDivergent(n,sender) &&
           p[0] is "winterAsk" or "pylon" or "runeTake" or "scrollBusy")return;
        if(n.IsHost && p[0]=="scrollBusy")
        {
            if(DoorGroup(n) is not {} group || !PresenceWire.ReadScroll(p,sender,actorEpoch,group.Epoch,out bool busy) ||
               !ConfirmedSeatMember(n,group,sender))return;
            if(busy)remoteScrollBusy[sender]=(group.Epoch,Environment.TickCount64+3000);
            else remoteScrollBusy.Remove(sender);
            return;
        }
        if(p[0] is "watch" or "watchEnd" or "watchCount"){ReceiveWatch(n,sender,p,until);return;}
        if(p[0] is "banner" or "bannerHit"){ReceiveFlag(n,sender,p);return;}
        if(p[0] is "gardenTap" or "gardenFuse"){ReceiveGardenFuse(n,sender,p);return;}
        if(p[0]=="arena"){ReceiveArenaInvite(n,sender,p);return;}
        if(p[0]=="choke"){ReceiveDeath(n,sender,p);return;}
        if(p[0] is "sickles" or "sickleBreak"){ReceiveDeathSickles(n,sender,p);return;}
        if(p[0] is "queenContact" or "queenCancel"){ReceiveQueenHand(n,sender,p);return;}
        if(p[0]=="qact"){ReceiveQueenVisitor(n,sender,p);return;}
        if(p[0]=="qprop"){ReceiveQueenObject(n,sender,p);return;}
        if(p[0]=="qarrow"){ReceiveQueenArrow(n,sender,p);return;}
        if(p[0]=="keeperContact"){ReceiveKeeperContact(n,sender,p);return;}
        if(p[0] is "gripContact" or "gripCancel"){ReceiveDooku(n,sender,p);return;}
        if(p[0]=="teamStrike"){ReceiveTeamStrike(n,sender,p);return;}
        if(p[0]=="bossFocus"){ReceiveBossFocus(n,sender,p);return;}
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveResidentBranchCombat(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveAuthoritativeRoster(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveMobHitReceipt(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveShieldParry(n,sender,p)) return;
        if (Mobs.MobsSynchronization.MobsSynchronization.ReceiveRecovery(n,sender,p)) return;
        if (ReceiveStory(n,sender,p)) return;
        if (ReceiveWorldInter(n,sender,p)) return;
        if (ReceiveShieldPylon(n,sender,p)) return;
        if (ReceiveDynamicDrop(n,sender,p) || ReceiveRoomPersonal(n,sender,p) || ReceiveDeferred(n,sender,p) || ReceiveSharedProgress(n,sender,p) || ReceiveTrade(n,sender,p)) return;
        if (ReceiveAttackCue(n,sender,p,until) || ReceiveBossFx(n,sender,p)) return;
        if (ReceiveShot(n,sender,p)) return;
        if (p[0] is "vis" or "rvis")
        {
            if (CoopWorldScope.Matches(CurrentWorldScope,p[1]))
                ReceiveVisual(n,sender,p);
            else if (n.IsHost) RelayParkedVisual(n,sender,p);
            return;
        }
        if (!IsRemoteKingTransitionActive && (ReceiveKey(n,sender,p) || ReceiveAuthoritativeScroll(n,sender,p) ||
            ReceiveTraversal(n,sender,p) || ReceiveRoomDetails(n,sender,p))) return;
        if (p[1] != Area || IsRemoteKingTransitionActive) return;
        if (p[0]=="perk")
        {
            PresenceWire.ReceivePerk(p,n.IsHost,sender,Area,Environment.TickCount64,perkBusy);
            return;
        }
        if (p[0]=="guard") { Mobs.MobsSynchronization.MobsSynchronization.ReceiveGuard(p,n.DrivesCombat,sender,Area); return; }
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
                CloseStrikePanel();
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
            if (AwaitingScroll || typing || displays.Count>0 || devices.Count>0 || registeredShots.Count>0 ||
                projectiles.Count>0 || pendingParries.Count>0)ClearRoom();
                if (n?.IsAlive != true && UsingCollector) ResetCollector();
                if (pendingAttackCues.Count!=0 || seenAttackCues.Count!=0 || hostNativeAttackCueAt.Count!=0) ClearAttackCues();
                return;
            }
            // A save inside a rift restores the parent map as a dormant sublevel.
            // Keep the HP adoption gate until the actual combat map is active.
            if (ResumingLevel && Area!="Challenge" && !IsRemoteKingTransitionActive && me._level.entities is {length:>0})
            {
                var priorHealth=PriorHealth();
                CancelResume();
                Mobs.MobsSynchronization.MobsSynchronization.ResumeLevel(me._level,priorHealth);
                MarkContinueSaveResumed();
            }
            StartTravelSession(n);
            EnsureWorldBarrierSession(n);
            // The observer's socket may close after another peer's Up
            // reached the wire, but before the next main-thread pump.
            var aidRoster=n.IsHost && n.PendingRescue is {} pendingAid
                ? pendingAid.BeforeHostRefresh(assignments[pendingAid.Ticket.Target]) : default;
            RefreshTravelLeases(n);
            for (var i=0; i<64 && n.ReadTimedTogether(out var incoming,out long until); i++)
                ReceiveTogether(n,incoming.Sender,incoming.Data,until);
            long worldNow=Environment.TickCount64;
            TickNativeWorldWitness(n,worldNow);
        TickArena(n,worldNow);
            TickWorldBarrier(n,worldNow);
            TickFriendlyFire(n,worldNow);
            TickDebugAccess(n,worldNow);
            TickRoomEnding(n,worldNow);
            TickRescueReceipt(n,worldNow,aidRoster);
            if(!n.IsHost){TickJoinLanding(n,worldNow);FinishArenaReturn(n);}
            if(standardLinks.Count!=0 || pendingStandards!=null)RetireFlags(n);
            TickDeathSickles(n,worldNow);
            TickQueenVisitor(n,worldNow);
            if(MayMergeNativeWorld(n))
            {
                TickPersonalStoryPeers(n);
                TickResidentBranchCombat(n,worldNow);
                TickGuestBossFx(n,worldNow);
            }
            if(!MayMergeNativeWorld(n))
            {
                CloseStrikePanel();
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
            FlushFloorProgress(n,worldNow);
            TickTrade(n);
            if (IsRemoteKingTransitionActive) return;
            TickTravel(n);
            if (IsRemoteKingTransitionActive) return;
            TickStory(n);
            TickWorldInter(n);
        TickChests(n,worldNow);
            Pulse(n);
            TickChoice(n);
            TickDeferred(n,worldNow);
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
            Mobs.Bosses.BeholderArenaSync.TickReplica(n,me?._level,worldNow);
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
