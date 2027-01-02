using dc.en;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Text.Json;
using File=System.IO.File;
using Path=System.IO.Path;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record PersonalRoomFile(int Format,string World,int Seed,Dictionary<string,PersonalRun> Players,int NativeAttempt=0,
        WorldPickups.Save? Pickups=null,HostTradeJournal? HostTrade=null,
        int? SharedContent=null,FloorProgress.MapSave[]? Floors=null,SoloUse[]? SelfRescues=null,
        DeferredScrollBook.Entry[]? HeldScrolls=null,ChestBook.Entry[]? Chests=null,bool InventoryTiers=false,
        PersonalRun? UnassignedTrade=null,Dictionary<string,double>? Clocks=null,Dictionary<string,string>? Cooldowns=null);
    private byte[] EncodeRoom(Dictionary<string,PersonalRun> profiles)
    {
        var state=new PersonalRoomFile(2,personalRoomWorld,personalRoomSeed,profiles,personalNativeAttempt,
            worldPickups.Capture(),hostTradeRecovery,personalNet?.SharedContent,floorProgress.Capture(),soloUsed.ToArray(),scrollBank.Capture(),chestBook.Capture(),InventoryTiers:true,UnassignedTrade:unassignedTrade,Clocks:guestClocks,Cooldowns:guestCooldowns);
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(state);
        if(bytes.Length>PersonalAssembly.MaxRoomBytes)
            bytes=JsonSerializer.SerializeToUtf8Bytes(state with {Floors=null});
        if(bytes.Length>PersonalAssembly.MaxRoomBytes)
            bytes=JsonSerializer.SerializeToUtf8Bytes(state with {Floors=null,Chests=null});
        if(bytes.Length>PersonalAssembly.MaxRoomBytes)throw new System.IO.InvalidDataException("Co-op profile limit exceeded.");
        return bytes;
    }

    internal static int? SavedRoomContent(string world)
    {
        try
        {
            int slot=LobbySession.ResolveSaveSlotNumber(null);
            var path=LobbySession.GetAbsoluteSavePath($"MSave/player_states_{slot}.json");
            if(new FileInfo(path) is {Exists:true,Length:>0 and <=PersonalAssembly.MaxRoomBytes} &&
               JsonSerializer.Deserialize<PersonalRoomFile>(File.ReadAllBytes(path)) is {Format:2,SharedContent:int mask} saved &&
               saved.World==world && RoomDlc.IsMask(mask))return mask;
        }
        catch(System.IO.IOException) {}
        catch(System.UnauthorizedAccessException) {}
        catch(JsonException) {}
        return null;
    }

    private string personalRoomWorld="";
    private int personalRoomSeed,personalRoomSlot=-1;
    private NetNode? personalNet,pendingFreshPersonalNet;
    private dc.pr.Game? personalRoomGame;
    private int personalNativeAttempt;
    private long actorEpoch;
    private PersonalTierSnapshot? personalTierFloor;

    internal void BeginFreshPersonalAttempt(NetNode n){if(n.IsHost)pendingFreshPersonalNet=n;}
    private long personalNextHello,personalNextSend,personalSerial;
    private bool personalRestored,personalLookupFinished;
    private JoinReturnPoint? personalResumePoint,personalSafePoint;
    private long personalNextPointAt;
    private string lastPersonalSent="";
    private (long Serial,string Body)? pendingPersonalSave;
    private readonly Dictionary<int,(long Lease,string Key)> personalPeers=[];
    private readonly Dictionary<int,(long Serial,bool PositionAccepted)> personalCommittedSerial=[];
    private readonly Dictionary<int,PersonalAssembly> personalUploads=[];
    private readonly PersonalAssembly personalDownload=new();
    private Dictionary<string,PersonalRun> personalProfiles=new(StringComparer.Ordinal);
    private PersonalRun? unassignedTrade;
    private readonly Dictionary<string,GuestSessionState> guestSessions=new(StringComparer.Ordinal);

    private bool personalRush;
    private string PersonalRoomPath()=>LobbySession.GetAbsoluteSavePath(
        personalRush ? $"MSave/rush_states_{personalRoomSlot}.json" : $"MSave/player_states_{personalRoomSlot}.json");

    private bool SyncPersonalRoom(NetNode n)
    {
        if(me?._level?.game is not {user:{} user,data:{} active} native ||
           MUser.GetCurrentCoopId() is not {} world) return false;
        // Boss Rush is a separate native Game. mainGameData is the
        // suspended story run on the host and may be null for a guest.
        bool rush=native.isBossRush();
        if((rush?active:user.mainGameData) is not {gameSeed:>0} run)return false;
        int slot=LobbySession.ResolveSaveSlotNumber(null);
        if(personalNet==n && personalRush==rush && personalRoomWorld==world && personalRoomSeed==run.gameSeed && personalRoomSlot==slot &&
           (n.IsHost ? personalNativeAttempt==run.curRunId &&
                (pendingFreshPersonalNet!=n || SameNativeProxy(personalRoomGame,native)) : SameNativeProxy(personalRoomGame,native)))
        {
            personalRoomGame=native;
            return pendingFreshPersonalNet!=n;
        }
        bool fresh=n.IsHost && pendingFreshPersonalNet==n;
        if(fresh)pendingFreshPersonalNet=null;
        personalRoomGame=native;
        personalRush=rush;
        personalNativeAttempt=run.curRunId;
        ResetFloorProgress();
        ResetChests();
        ResetTeamRun();
        actorEpoch=n.IsHost?NextPersonalSerial():0;
        personalTierFloor=null;
        lastLiveLoadout=null;
        manualLoadout=null;
        restoredPersonalTier=null;
        personalTierFailures=0;
        retryPersonalTierAt=0;
        personalNet=n;
        personalRoomWorld=world;
        personalRoomSeed=run.gameSeed;
        personalRoomSlot=slot;
        personalNextSend=personalNextHello=0;
        lastPersonalSent="";
        pendingPersonalSave=null;
        pendingPersonalRestore=null;
        pendingArenaReturn=null;
        receivedArenaReturn=0;
        personalRestoreFailedSeed=0;
        personalLoadSerial=failedActorEpoch=manualActorUntil=0;
        personalFailures=0;
        requireSavedActor=false;
        personalRestored=personalLookupFinished=false;
        personalResumePoint=personalSafePoint=null;
        personalNextPointAt=0;
        personalPeers.Clear();
        guestSessions.Clear();
        guestClocks.Clear();
        guestCooldowns.Clear();
        lastClockSkills=null;
        lastClockUpload=-1;
        nextClockAt=nextClockSave=0;
        dirtyClocks=false;
        personalUploads.Clear();
        personalCommittedSerial.Clear();
        personalDownload.Reset();
        personalProfiles=new(StringComparer.Ordinal);
        unassignedTrade=null;
        ResetWorldPickups();
        ResetTradeRoom();
        if(n.IsHost && !fresh)
        {
            try
            {
                var file=new FileInfo(PersonalRoomPath());
                if(file.Exists && file.Length is >0 and <=PersonalAssembly.MaxRoomBytes &&
                    JsonSerializer.Deserialize<PersonalRoomFile>(File.ReadAllBytes(file.FullName)) is
                        {Format:1 or 2,Players:{Count:<=64}} saved &&
                    saved.World==world && saved.Seed==run.gameSeed && (saved.Format==1 || saved.NativeAttempt==run.curRunId))
                {
                    worldPickups.Restore(saved.Pickups);
                if(saved.SharedContent==n.SharedContent)
                {
                    floorProgress.Restore(run.gameSeed,saved.Floors);
                    chestBook.Restore(run.gameSeed,saved.Chests);
                    if(saved.SelfRescues is {Length:<=256} spent)
                        foreach(var use in spent)
                            if(use.Floor.IsValid && use.Floor.Run==run.gameSeed && IsPersonalKey(use.Key))
                                soloUsed.Add(use);
                }
                    if(saved.HostTrade is {BeforeLength:64} journal && ValidPersonalRun(journal.Plan))
                        hostTradeRecovery=saved.InventoryTiers?journal:journal with {Plan=ImportDisplayedTiers(journal.Plan)};
                    foreach(var (key,profile) in saved.Players)
                    {
                        if(!IsPersonalKey(key) || !ValidPersonalRun(profile))continue;
                        if(saved.Clocks?.TryGetValue(key,out var seconds)==true && PresenceWire.ValidTime(seconds))guestClocks[key]=seconds;
                        if(guestClocks.ContainsKey(key)&&saved.Cooldowns?.TryGetValue(key,out var timers)==true&&
                           timers!=null&&ActiveCooldown.Read(timers,out _))guestCooldowns[key]=timers;
                        var restored=saved.InventoryTiers?profile:ImportDisplayedTiers(profile);
                        personalProfiles[key]=restored.ReturnPoint?.ValidFor(run.gameSeed)==true?restored:restored with {ReturnPoint=null};
                    }
                    if(saved.UnassignedTrade is {TradeMark:not null,ReturnPoint:null} withheld && ValidPersonalRun(withheld))
                        unassignedTrade=saved.InventoryTiers?withheld:ImportDisplayedTiers(withheld);
                    if(LobbySession.GetRoomPersonalKey(world) is {} hostKey)
                    {
                        if(RoomIdentity.RestoreGuestRoster(personalProfiles,hostKey,run.gameSeed,ref unassignedTrade))
                            Logger.Information("[Relay] Restored the guest profile from a shared local installation");
                        if(unassignedTrade!=null)
                            Logger.Information("[Relay] Preserved an unassigned legacy trade outside the guest roster");
                    }
                    scrollBank.Restore(saved.HeldScrolls,worldPickups);
                    if(!saved.InventoryTiers)scrollBank.ImportLegacyResults(personalProfiles);
                }
            }
            catch(Exception e) { Logger.Warning(e,"[Together][RoomSave] Could not read host's per-player records"); }
        }
        return true;
    }

    private static bool IsPersonalKey(string? key) => PersonalChannel.Hex(key,40);
    private static bool ValidPersonalRun(PersonalRun? p) => PersonalProfile.Valid(p);

    private PersonalRun? CapturePersonalRun()
    {
        if(me?._level?.game?.data is not {} game || me.inventory?.items==null) return null;
        var gear=new List<PersonalGear>();
        var backpack=me.inventory.getBackpackWeapon();
        foreach(var item in EquippedSlots(me.inventory))
        {
            if(item.getItemKind()?.ToString() is not {} id || !LobbySession.IsRoomResourceId(id)) continue;
            var affixes=new List<string>();
            for(int j=0;item.affixes!=null && j<item.affixes.length && j<16;j++)
                if(((object?)item.affixes.getDyn(j))?.ToString() is {} affix && LobbySession.IsRoomResourceId(affix))
                    affixes.Add(affix);
            gear.Add(new(id,item.getRawItemLevel(),item.posID,SameNativeProxy(backpack,item),affixes.ToArray()));
        }
        var stats=ScrollTiers(me.inventory);
        return new(System.Math.Clamp(game.money,0,100000000),gear.OrderBy(g=>g.Slot).ToArray(),Tiers:stats.IsValid?stats:null,TradeMark:localTradeMark,Cells:Math.Clamp(me.cells,0,100000000),Flask:ReadStock(),
            Fragments:Math.Clamp(me.inventory.countItemKind("QuarterUp".AsHaxeString()),0,3),PendingTier:PendingPersonalTier(),
            Talisman:CaptureTalisman(me.inventory.getTalisman()));
    }

    // A late join is created at the entrance, then moved straight to the host.
    // No starter pick-up is guaranteed on that path. Equip only the native basic
    // sword when BOTH weapon slots are empty; never consult another actor.
    private bool RestoreJoiningActor(PersonalRun? saved,out bool starterAdded)
    {
        starterAdded=false;
        var own=saved??CapturePersonalRun();
        if(own==null || !ValidPersonalRun(own))return false;
        bool late=Area is not ("" or "PrisonStart" or "BossRushHUB");
        if(saved==null && !late)return true;
        return RestorePersonalRun(own,late,out starterAdded);
    }

    // The native constructor throws on unknown ids. A missing item or
    // affix must not interrupt a trade or write scrolls into a gear slot.
    private static InventItem? CreateProfileGear(PersonalGear gear)
    {
        if(!LobbySession.IsRoomResourceId(gear.Id) ||
           dc.Data.Class.item?.byId?.get(gear.Id.AsHaxeString())==null ||
           gear.Affixes.Any(a=>!LobbySession.IsRoomResourceId(a) ||
               dc.Data.Class.affix?.byId?.get(a.AsHaxeString())==null))return null;
        var item=InventItem.Class.fromItem(gear.Id.AsHaxeString(),null);
        return item?.kind is InventItemKind.Weapon or InventItemKind.Active ? item:null;
    }

    private static PersonalTalisman? CaptureTalisman(InventItem? item)
    {
        if(item?.getItemKind()?.ToString() is not {} id || !PersonalTalisman.Ordinary(id))return null;
        static string[] Read(dc.hl.types.ArrayObj? values)
        {
            if(values==null)return [];
            var ids=new string[Math.Min(17,values.length)];
            for(int i=0;i<ids.Length;i++)ids[i]=((object?)values.getDyn(i))?.ToString()??"";
            return ids;
        }
        return new(id,item.getRawItemLevel(),Read(item.affixes),Read(item.inactiveAffixes));
    }

    private static bool StageTalisman(Inventory staged,PersonalTalisman? saved)
    {
        // Legacy profiles do not describe an amulet. A quest can also own
        // the slot. In either case leave that native item in place.
        if(saved==null)return true;
        var prior=staged.getTalisman();
        var current=CaptureTalisman(prior);
        if(prior!=null && current==null || PersonalTalisman.Same(current,saved))return true;
        if(!saved.Valid(LobbySession.IsRoomResourceId) ||
            dc.Data.Class.item?.byId?.get(saved.Id.AsHaxeString())==null ||
            saved.Affixes.Concat(saved.Inactive).Any(a=>dc.Data.Class.affix?.byId?.get(a.AsHaxeString())==null))
            return false;
        var amulet=InventItem.Class.fromItem(saved.Id.AsHaxeString(),null);
        if(amulet?.kind is not InventItemKind.Talisman || amulet._itemData==null)return false;
        amulet.setItemLevel(saved.Level);
        foreach(var a in saved.Affixes)amulet.addAffix(a.AsHaxeString(),Ref<bool>.Null);
        foreach(var a in saved.Inactive)amulet.addInactiveAffix(a.AsHaxeString());
        if(!PersonalTalisman.Same(saved,CaptureTalisman(amulet)))return false;
        // Inventory.add throws if even one talisman remains. This operation
        // is performed only on the detached inventory, before commit.
        if(prior!=null)staged.remove(prior);
        if(staged.hasTalisman())return false;
        staged.add(amulet);
        return PersonalTalisman.Same(saved,CaptureTalisman(staged.getTalisman()));
    }

    private static bool IsDualHand(InventItem item) =>
        item.kind is InventItemKind.Weapon && (item.hasTag("DualWeaponBase".AsHaxeString()) ||
            item.hasTag("DualWeaponOffhand".AsHaxeString()));

    private static bool RestoreHandLinks(Inventory staged)
    {
        if(staged.nbWeapons!=2 || staged.getEquippedWeaponOn(0) is not {} a ||
           staged.getEquippedWeaponOn(1) is not {} b || a.pairedItem!=null || b.pairedItem!=null ||
           a.altItem!=null || b.altItem!=null || !IsDualHand(a) || !IsDualHand(b))return true;

        static PersonalHand Read(InventItem i)=>new(Kind(i)??"",i.posID,
            i.hasTag("DualWeaponBase".AsHaxeString()),i.hasTag("DualWeaponOffhand".AsHaxeString()),
            i._itemData?.commonProps?.item?.ToString());
        var left=Read(a);
        var right=Read(b);
        if(!left.NeedsPairWith(right) && !right.NeedsPairWith(left))return true;
        // Link the two detached originals. createPairedItem() instead would
        // allocate a third, unequipped object with no restored affixes.
        a.setPairedItem(b);
        b.setPairedItem(a);
        return SameNativeProxy(a.pairedItem,b) && SameNativeProxy(b.pairedItem,a);
    }

    private bool RestorePersonalRun(PersonalRun p) => RestorePersonalRun(p,false,out _);

    private bool RestorePersonalRun(PersonalRun p,bool ensureWeapon,out bool starterAdded)
    {
        if(!TryStagePersonalRun(p,ensureWeapon,out starterAdded,out var staged))return false;
        return CommitStagedPersonalRun(p,staged!);
    }

    private bool TryStagePersonalRun(PersonalRun p,bool ensureWeapon,out bool starterAdded,out Inventory? result)
    {
        starterAdded=false; result=null;
        if(!ValidPersonalRun(p) || p.Tiers is {FromInventory:false} || me?._level?.game?.data is null || me.inventory is not {} bag) return false;
#if TOGETHER_QA
        if(QaClockRejectStaging(p))return false;
#endif
        var equipment=new List<(PersonalGear Slot,InventItem Item)>();
        PersonalGear? backpack=null;
        foreach(var row in p.Gear)
        {
            // Older profiles could serialize the same backpack twice.
            if(row.Backpack)
            {
                if(backpack!=null)
                {
                    if(row.Id!=backpack.Id || row.Level!=backpack.Level || row.Slot!=backpack.Slot ||
                       !row.Affixes.SequenceEqual(backpack.Affixes))return false;
                    continue;
                }
                backpack=row;
            }
            var item=CreateProfileGear(row);
            if(item?._itemData==null || TogetherRules.Keys.Contains(row.Id) || TogetherRules.SharedRune(row.Id)) return false;
            item.setItemLevel(row.Level);
            foreach(var modifier in row.Affixes)
                item.addAffix(modifier.AsHaxeString(),Ref<bool>.Null);
            // Native addAffix may reject an incompatible modifier without
            // throwing. Reject the detached bag instead of silently taking
            // quality, legendary or special affixes off a real weapon.
            if((item.affixes?.length??0)!=row.Affixes.Length)return false;
            for(int a=0;a<row.Affixes.Length;a++)
                if(((object?)item.affixes!.getDyn(a))?.ToString()!=row.Affixes[a])return false;
            equipment.Add((row,item));
        }
        if(ensureWeapon && !equipment.Any(x=>!x.Slot.Backpack && x.Item.getWeaponData()!=null))
        {
            if(equipment.Count>=8)return false;
            var basic=InventItem.Class.fromItem("StartSword".AsHaxeString(),null);
            if(basic?._itemData==null || basic.getWeaponData()==null)return false;
            basic.setItemLevel(1);
            basic.addAffix("StartItem".AsHaxeString(),Ref<bool>.Null);
            equipment.Add((new PersonalGear("StartSword",1,0,false,["StartItem"]),basic));
            starterAdded=true;
        }
        // Native Inventory.add may equip a new item immediately. A second equip on a full
        // weapon bar throws in HashLink (e.g. the second weapon is a Shield), long before
        // actorLoad is acknowledged. Validate each native step against a detached inventory;
        // the real bag, perks, scrolls, gold and user data are untouched on failure.
        var staged=bag.clone();
        if(staged==null || SameNativeProxy(staged,bag))return false;
#if TOGETHER_QA
        if(Qa645Scenario=="guest652")Logger.Information("[QA652] inventory limits live={LiveW}/{LiveA}, clone={CloneW}/{CloneA}",bag.nbWeapons,bag.nbActives,staged.nbWeapons,staged.nbActives);
#endif
        // Inventory.clone() is an unbounded staging bag (99999/99999).
        // These fields are slot LIMITS, not equipped counts. Never transplant them
        // into Hero.inventory: the native hot path walks the range for each skill.
        staged.nbWeapons=bag.nbWeapons;
        staged.nbActives=bag.nbActives;
        // A legacy bag may contain two clones of the same backpack slot.
        // Stage the amulet and scroll counters separately after both hands.
        foreach(var old in EquippedSlots(staged))staged.remove(old);
        if(staged.getBackpackWeapon() is {} duplicate)staged.remove(duplicate);
        foreach(var (slot,item) in equipment.OrderBy(v=>v.Slot.Backpack).ThenBy(v=>v.Slot.Slot))
        {
            if(slot.Backpack)
            {
                if(staged.getBackpackWeapon()!=null || !staged.canPutInBackpack(item))return false;
                // putInBackpack assigns posID=2 and pushes the item itself.
                staged.putInBackpack(item);
                if(!SameNativeProxy(staged.getBackpackWeapon(),item))return false;
            }
            else
            {
                // Inventory.add immediately calls equip. With a third hand
                // or active, HashLink throws before the post-add check runs.
                // An occupied or out-of-bounds destination cannot be staged.
                bool weapon=item.kind is InventItemKind.Weapon;
                if(slot.Slot<0 || slot.Slot>=(weapon?staged.nbWeapons:staged.nbActives) ||
                   weapon && slot.Slot>1 || (weapon?staged.getEquippedWeaponOn(slot.Slot):
                       staged.getActiveOn(slot.Slot))!=null)return false;
                staged.add(item);
                if(!staged.isEquiped(item))
                {
                    if(item.getWeaponData()!=null && !staged.hasEmptyWeaponSlot())return false;
                    if(!staged.equip(item) || !staged.isEquiped(item))return false;
                }
                item.posID=slot.Slot;
            }
        }
        if(equipment.Any(x=>x.Slot.Backpack ? !SameNativeProxy(staged.getBackpackWeapon(),x.Item) : !staged.isEquiped(x.Item)))return false;
        if(!RestoreHandLinks(staged) || !StageTalisman(staged,p.Talisman))return false;
        if(p.Tiers is {IsValid:true} stats && !RestoreScrollTokens(staged,stats))return false;
        if(!SetScrollTokens(staged,"QuarterUp",p.Fragments))return false;
        result=staged;
        return true;
    }

    private static List<InventItem> EquippedSlots(Inventory bag)
    {
        var gear=new List<InventItem>();
        for(int i=0;i<bag.nbWeapons;i++)if(bag.getEquippedWeaponOn(i) is {} w)gear.Add(w);
        for(int i=0;i<bag.nbActives;i++)if(bag.getActiveOn(i) is {} a)gear.Add(a);
        if(bag.getBackpackWeapon() is {} b)gear.Add(b);
        return gear;
    }

    private dc.tool.mainSkills.Heal? HealingSkill =>
        me?.mainSkillsManager?.getMainSkill(dc.tool.mainSkills.Heal.Class) as dc.tool.mainSkills.Heal;

    private FlaskStock? ReadStock()
    {
        if(HealingSkill is not {} skill)return null;
        var stock=new FlaskStock(skill.get_healings(),skill.get_maxHealings());
        return stock.Valid?stock:null;
    }

    private bool ApplyStock(FlaskStock stock)
    {
        if(!stock.Valid || HealingSkill is not {} skill || skill.get_maxHealings() is not (>=0 and <=99))return false;
        int max=skill.get_maxHealings();
        int wanted=Math.Min(stock.Count,max);
        if(skill.get_healings()==wanted)return true;
        skill.set_healings(wanted);
        skill.setFlaskGlow();
        dc.ui.HUD.Class.ME?.setHealings(wanted,max);
        return skill.get_healings()==wanted;
    }

    private static void RefreshEquippedItems(Hero hero,int gold)
    {
        hero.hudSetMoney(gold);
        var hud=dc.ui.HUD.Class.ME;
        bool updateHud=hud!=null;
        hero.onEquipedItemsChange(Ref<bool>.From(ref updateHud),Ref<bool>.Null,Ref<bool>.Null);
        if(hud==null)return;
        hero.hudSetCells(hero.cells);
        hero.hudUpdateKeyStock();
        hero.applyHudLockFade();
        var slots=hud.skills;
        for(int i=0;slots!=null && i<slots.length;i++)
            if(slots.getDyn(i) is dc.ui.hud.Skill skill)skill.updateAmmo();
        hud.skillBackpack?.updateAmmo();
    }

    private bool CommitStagedPersonalRun(PersonalRun p,Inventory staged)
    {
        var hero=me;
        if(hero?._level?.game?.data is not {} game || hero.inventory is not {} bag ||
           p.Tiers is {FromInventory:false})return false;
        // Clone builds a new list but native equipment callbacks still run against
        // the live inventory. Keep its original objects and slot IDs until success.
        var items=bag.items;
        var slots=EquippedSlots(bag).Select(i=>(Item:i,Slot:i.posID)).ToArray();
        int gold=game.money,cells=hero.cells;
        var previousTiers=p.Tiers!=null?ScrollTiers(bag):null;
        var previousStock=p.Flask!=null?ReadStock():null;
        bool committed=false;
        try
        {
            foreach(var (item,_) in slots)item.posID=-1;
            bag.items=staged.items;
            game.money=p.Gold;
            hero.cells=p.Cells;
            RefreshEquippedItems(hero,p.Gold);
            if(p.Tiers!=null && !RefreshPersonalTiers(p.Tiers))return false;
            if(p.Flask!=null && HealingSkill!=null && !ApplyStock(p.Flask))return false;
            if(p.Tiers!=null && _net is {IsAlive:true,IsHost:false})
                personalTierFloor=PersonalTierSnapshot.MostProgress(personalTierFloor,p.Tiers);
            localTradeMark=p.TradeMark;
            restoredPersonalTier=p.PendingTier;
            committed=true;
            return true;
        }
        finally
        {
            if(!committed)
            {
                bag.items=items;
                foreach(var (item,slot) in slots)item.posID=slot;
                game.money=gold;
                hero.cells=cells;
                if(SameNativeProxy(me,hero))
                {
                    try
                    {
                        RefreshEquippedItems(hero,gold);
                        if(previousTiers!=null && !RefreshPersonalTiers(previousTiers))
                            Logger.Warning("[Together][RoomSave] Original scroll counts did not refresh after rollback");
                        if(previousStock!=null && !ApplyStock(previousStock))
                            Logger.Warning("[Together][RoomSave] Could not refresh flask after rollback");
                    }
                    catch(Exception ex)
                    {
                        Logger.Warning(ex,"[Together][RoomSave] Restored the original bag, but its native refresh failed");
                    }
                }
            }
        }
    }

    private static PersonalRun ImportDisplayedTiers(PersonalRun old)=>
        old with {Tiers=old.Tiers?.FromLegacyDisplay(old.Gear)};

    // Hero.computeTiers() includes weapon, skill, amulet and ColorlessUp
    // modifiers. Only these three inventory counters survive a gear change.
    private static PersonalTierSnapshot ScrollTiers(Inventory bag)=>new(
        1+bag.countItemKind("BrutalityUp".AsHaxeString()),
        1+bag.countItemKind("TacticUp".AsHaxeString()),
        1+bag.countItemKind("SurvivalUp".AsHaxeString()));

    private static bool SetScrollTokens(Inventory bag,string id,int wanted)
    {
        if(wanted is <0 or >127)return false;
        var key=id.AsHaxeString();
        int before=bag.countItemKind(key);
        for(int i=before;i<wanted;i++)
        {
            var native=InventItem.Class.fromItem(key,null);
            if(native?._itemData==null)return false;
            bag.add(native);
        }
        for(int i=before;i>wanted;i--)
            if(!bag.removeOne(key))return false;
        return bag.countItemKind(key)==wanted;
    }

    private static bool RestoreScrollTokens(Inventory bag,PersonalTierSnapshot wanted) =>
        SetScrollTokens(bag,"BrutalityUp",Math.Max(0,wanted.Brutality-1)) &&
        SetScrollTokens(bag,"TacticUp",Math.Max(0,wanted.Tactics-1)) &&
        SetScrollTokens(bag,"SurvivalUp",Math.Max(0,wanted.Survival-1));

    private bool ApplyPersonalTiers(PersonalTierSnapshot wanted)
    {
        if(!wanted.FromInventory || me?.inventory is not {} own)return false;
        var previous=ScrollTiers(own);
        if(!previous.FromInventory)return false;
        if(RestoreScrollTokens(own,wanted) && RefreshPersonalTiers(wanted))return true;
        RestoreScrollTokens(own,previous);
        RefreshPersonalTiers(previous);
        return false;
    }

    private bool RefreshPersonalTiers(PersonalTierSnapshot wanted)
    {
        if(me?._level?.game?.data is not {} run || me.inventory is not {} bag)return false;
        // The vault of earned points is the native inventory, not the HUD or
        // GameData's cached tier fields. New TierSelect pickups recompute from
        // these tokens; restoring only the displayed totals loses prior points.
        me.computeTiers();
        run.brutalityTier=me.brutalityTier;
        run.tacticTier=me.tacticTier;
        run.survivalTier=me.survivalTier;
        if(dc.ui.HUD.Class.ME!=null)
        {
            bool animate=false;
            me.hudSetBrutality(me.brutalityTier,ref animate);
            me.hudSetTactic(me.tacticTier,ref animate);
            me.hudSetSurvival(me.survivalTier,ref animate);
            me.updateLifeBar();
        }
#if TOGETHER_QA
        if(Qa645Scenario=="guest652")Logger.Information("[QA654] Native tier data set actor={B}/{T}/{S} tokens={KB}/{KT}/{KS}",
            me.brutalityTier,me.tacticTier,me.survivalTier,bag.countItemKind("BrutalityUp".AsHaxeString()),
            bag.countItemKind("TacticUp".AsHaxeString()),bag.countItemKind("SurvivalUp".AsHaxeString()));
#endif
        return ScrollTiers(bag)==wanted;
    }

    private static bool SamePersonalGear(PersonalRun a,PersonalRun b) =>
        a.Gear.Length==b.Gear.Length && a.Gear.Zip(b.Gear).All(pair =>
            pair.First.Id==pair.Second.Id && pair.First.Slot==pair.Second.Slot &&
            pair.First.Level==pair.Second.Level && pair.First.Backpack==pair.Second.Backpack &&
            pair.First.Affixes.SequenceEqual(pair.Second.Affixes,StringComparer.Ordinal));

    // Rotate only on a real gear transition. Ordinary coin pickups must not
    // overwrite the last few loadouts. Backups are never applied automatically.
    private static string PreviousEquipmentPath(string dst,string token)
    {
        var backups=Enumerable.Range(0,4).Select(i=>new FileInfo($"{dst}.{token}.gear{i}.bak"));
        return backups.OrderBy(b=>b.Exists?b.LastWriteTimeUtc:DateTime.MinValue).First().FullName;
    }

    private PersonalChannel PersonalMessages(NetNode n)=>new(personalRoomWorld,personalRoomSeed,actorEpoch,n.IsHost);
    private long NextPersonalSerial()=>personalSerial=System.Math.Max(personalSerial+1,DateTime.UtcNow.Ticks);
    private void SendPersonalParts(NetNode n,int peer,string verb,long serial,string encoded)
    {
        var channel=PersonalMessages(n);
        int count=PersonalChannel.PageCount(encoded);
        if(count is <1 or >PersonalAssembly.Limit)
        {
            Logger.Warning("[RoomSave] Invalid personal snapshot size for {Verb}: {Size}",verb,encoded.Length);
            return;
        }
#if TOGETHER_QA
        if(verb=="actorState")ProfileUpload(serial,count);
#endif
        for(int i=0;i<count;i++)
        {
            var line=channel.Slice(verb,serial,i,count,encoded);
            if(n.IsHost) n.SendTogetherTo(peer,line);
            else n.SendTogether(line);
        }
    }

    private (int Seed,long Epoch,string Body)? pendingPersonalRestore;
    private int personalRestoreFailedSeed;
    private long personalLoadSerial,failedActorEpoch,manualActorUntil;
    private int personalFailures;
    private bool requireSavedActor;
    private PersonalRun? lastLiveLoadout;
    private (NativeWorldWitness World,long Until)? manualLoadout;

    // Only the requesting guest can fill an entirely missing loadout. Keep
    // live money, HP, counters, amulet, keys and choices. An inventory from
    // before a gift or swap cannot be used to recreate the transferred item.
    private bool CheckManualLoadout(ref PersonalRun current)
    {
        manualLoadout=null;
        if(current.Gear.Length>0)return true;
        if(lastLiveLoadout is not {Gear.Length:>0} previous || current.TradeMark!=previous.TradeMark)
        {
            MultiplayerUI.PushSystemMessage("本局没有与当前交易记录匹配的装备，已保留现状。",5,1);
            return true;
        }
        try
        {
            var bag=me.inventory;
            for(int i=0;i<bag.items.length;i++)
                if(bag.items.getDyn(i) is InventItem {kind:InventItemKind.Weapon or InventItemKind.Active})
                {
                    MultiplayerUI.PushSystemMessage("背包中还有武器或技能，未覆盖现有物品。",5,1);
                    return true;
                }
            var repaired=current with {Gear=previous.Gear};
            if(RestorePersonalRun(repaired))
            {
                current=repaired;
                MultiplayerUI.PushSystemMessage("已按本局最近的装备记录补齐空栏。",5);
                return true;
            }
        }
        catch(Exception ex){Logger.Warning(ex,"[RoomSave] Manual equipment check failed");}
        MultiplayerUI.PushSystemMessage("装备或词条暂时无法装入，已保留原装备记录。",5,1);
        return false;
    }

    // The host can resend actorLoad for the current lease. Never play a
    // second load over an established actor, nor let a late empty response
    // or an unrelated epoch replace a guest's rejected equipment.
    private void AskForPersonalRetry(NetNode n,NativeWorldWitness here,long now)
    {
        if(n.IsHost || personalNet!=n)return;
        if(personalRestored)
        {
            manualLoadout=(here,now+15000);
            personalNextSend=0;
            lastPersonalSent="";
            return;
        }
        if(actorEpoch!=0)return;
        if(personalRestoreFailedSeed==personalRoomSeed)
        {
            manualActorUntil=now+12000;
            pendingPersonalRestore=null;
            personalDownload.Reset();
            personalFailures=0;
        }
        personalNextHello=0;
    }

    private void TickRoomPersonal(NetNode n,bool force=false)
    {
        if(n.IsHost || !SyncPersonalRoom(n) || (TradeSealed && !force) || IsRemoteKingTransitionActive ||
           me?._level?.game is not {curCine:null} || following!=0) return;
        long now=Environment.TickCount64;
        if(!personalRestored)
        {
            if(pendingPersonalRestore is {} received && received.Seed==personalRoomSeed)
            {
                if(personalFailures!=0 && now<personalNextHello || !TravelReady || !MayMergeNativeWorld(n) ||
                   me._level is not {destroyed:false} here || !SameNativeProxy(here.game?.curLevel,here) ||
                   !IsHostConfirmedInSameLevelAndBranch() && now<_continueCatchupUntilMs)return;
                pendingPersonalRestore=null;
                bool canRetry=false;
                try
                {
                    var saved=PersonalProfile.DecodeActor(received.Body,out var session);
                    if(received.Body!="-" && !ValidPersonalRun(saved))throw new InvalidDataException("personal profile invalid");
                    canRetry=true;
                    if(!RestoreJoiningActor(saved,out bool added))throw new InvalidDataException("native equipment arrangement rejected");
                    canRetry=false;
                    RestorePersonalClock(saved);
                    if(session!=null)ResumeGuestSession(session);
                    personalResumePoint=saved?.ReturnPoint?.ValidFor(personalRoomSeed)==true?saved.ReturnPoint:null;
                    personalSafePoint=personalResumePoint;
                    actorEpoch=received.Epoch;
                    personalRestored=true;
                    bool recovered=personalRestoreFailedSeed!=0;
                    personalRestoreFailedSeed=personalFailures=0;
                    failedActorEpoch=manualActorUntil=0;
                    requireSavedActor=false;
                    if(recovered)
                    {
                        nextWorldWitnessAt=nextTeamSend=personalNextSend=0;
                        pauseUiRebuildRequested=true;
                    }
                    lastPersonalSent=received.Body=="-"?"":received.Body;
                    if(saved is {Gear.Length:>0})lastLiveLoadout=saved;
                    LogRestoredEquipment(received.Body!="-",added,recovered);
                }
                catch(Exception ex)
                {
                    // The native inventory may be between owners during the first
                    // frame after a door. Retry only a validated, uncommitted bag.
                    personalRestoreFailedSeed=personalRoomSeed;
                    failedActorEpoch=received.Epoch;
                    requireSavedActor|=received.Body!="-";
                    manualActorUntil=0;
                    bool retry=canRetry && ++personalFailures<=2;
                    if(retry)
                    {
                        pendingPersonalRestore=received;
                        personalNextHello=now+(personalFailures==1?850:2300);
                    }
                    Logger.Warning(ex,"[Together][RoomSave] Original actor retained, restore failed seed={Seed} retry={Retry}",personalRoomSeed,retry);
                    if(!retry)MultiplayerUI.PushSystemMessage(canRetry
                        ?"装备栏未能载入，房主记录已保留。请在 Esc 菜单点手动恢复。"
                        :"个人记录校验或应用失败，已停止上传。可用手动恢复重新核对。",6,1);
                }
                finally{personalLookupFinished=true;}
                return;
            }
            if(personalRestoreFailedSeed==personalRoomSeed && now>=manualActorUntil)
            {
                if(manualActorUntil>0)
                {
                    manualActorUntil=0;
                    MultiplayerUI.PushSystemMessage("未收到匹配本局的个人记录，已保留房主存档。",6,1);
                }
                return;
            }
            if(now>=personalNextHello && LobbySession.GetGuestRoomKey(personalRoomWorld) is {} token)
            {
                personalNextHello=now+650;
                n.SendTogether($"actorHello|{personalRoomWorld}|{personalRoomSeed}|{token}");
            }
        }
        else if(force || now>=personalNextSend)
        {
            if(manualLoadout is {} request && now>=request.Until)
            {
                manualLoadout=null;
                MultiplayerUI.PushSystemMessage("角色仍在过场或忙碌中，装备核对已超时。请稍后重试。",5,1);
            }
            // Never publish the temporary inventory of a map load, an automatic
            // entrance, or a recomposed actor that has not passed the world gate.
            if(IsJoinPlacementPending(n) || !MayMergeNativeWorld(n) || me?._level is not {destroyed:false} active ||
               !SameNativeProxy(active.game?.curLevel,active) || passageFrames>0 || ResumingLevel ||
               !TravelReady && !DownedWorldReady && !force && personalTierDialogs.Count==0)return;
            personalNextSend=now+240;
            if(CapturePersonalRun() is not {} current || !ValidPersonalRun(current)) return;
            if(manualLoadout is {} repair && !TradeSealed && !LocalMenuOpen && TravelReady)
            {
                if(!repair.World.SameGrid(CurrentNativeWorld(active)))
                {
                    manualLoadout=null;
                    MultiplayerUI.PushSystemMessage("所在区域已变化，已取消本次装备核对。",4,1);
                }
                else if(!CheckManualLoadout(ref current))return;
            }
            if(current.Gear.Length>0)lastLiveLoadout=current;
            else if(lastLiveLoadout?.TradeMark!=current.TradeMark)lastLiveLoadout=null;
            var confirmedTiers=PersonalTierSnapshot.MostProgress(personalTierFloor,current.Tiers);
            if(confirmedTiers!=current.Tiers && confirmedTiers!=null)
            {
                if(!ApplyPersonalTiers(confirmedTiers))return;
                current=current with {Tiers=confirmedTiers};
            }
            personalTierFloor=confirmedTiers;
            if(force || now>=personalNextPointAt)
            {
                personalNextPointAt=now+3500;
                var grid=CurrentNativeWorld(active);
                if(TravelReady && !UsingCollector && grid.IsValid && grid.Run==personalRoomSeed && TryGetSafeJoinCell(active,out var at))
                    personalSafePoint=new(grid,at.X,at.Y);
            }
            var live=new GuestSessionState(me.life,me.maxLife,confirmedDamage,rescues,gifts);
            var encoded=PersonalProfile.Encode(current with {ReturnPoint=personalSafePoint,Session=live.Valid?live:null});
            if(encoded!=lastPersonalSent)
            {
                lastPersonalSent=encoded;
                pendingPersonalSave=(NextPersonalSerial(),encoded);
            }
            if(pendingPersonalSave is {} pending) SendPersonalParts(n,0,"actorState",pending.Serial,pending.Body);
        }
    }

    private bool CommitGuestProfile(int sender,int seed,long serial,string token,PersonalRun? previous,PersonalRun update)
    {
        bool gearChanged=previous!=null && (!SamePersonalGear(previous,update) ||
            !PersonalTalisman.Same(previous.Talisman,update.Talisman));
        // Health and counters can change on every hit. Keep those changes
        // in memory without replacing the room file or rotating gear.
        if(previous!=null && !gearChanged &&
           previous==(update with {Gear=previous.Gear,Talisman=previous.Talisman}))return true;
        var next=new Dictionary<string,PersonalRun>(personalProfiles,StringComparer.Ordinal){[token]=update};
        // Atomic per selected HOST slot only. Neither account's local guest files are used.
        string dst=PersonalRoomPath(), tmp=dst+"."+Environment.ProcessId+".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.WriteAllBytes(tmp,EncodeRoom(next));
#if TOGETHER_QA
        using var heldProfile=HoldProfile(sender,serial,dst,tmp,update);
#endif
        if(File.Exists(dst))File.Replace(tmp,dst,gearChanged?PreviousEquipmentPath(dst,token):null);
        else File.Move(tmp,dst);
#if TOGETHER_QA
        if(heldProfile!=null){profileHeld=false;QaFail("replacement ignored read handle");return false;}
#endif
        if(gearChanged || previous==null)
            Logger.Information("[Together][RoomSave] Gear committed peer={Peer} seed={Seed} items={Items} previousSaved={Backup}",
                sender,seed,string.Join(",",update.Gear.Select(g=>$"{g.Id}:{g.Level}@{g.Slot}")),gearChanged);
        personalProfiles=next;
        return true;
    }

    private void LogRestoredEquipment(bool existing,bool added,bool recovered)
    {
        // Reading a native view for diagnostics cannot reject a committed actor.
        try
        {
            if(recovered)MultiplayerUI.PushSystemMessage("已恢复个人装备和属性，正在核对待领卷轴。",5);
            var restored=CapturePersonalRun();
            Logger.Information("[Together][RoomSave] Personal state from host seed={Seed} existing={Existing} gear={Count} starter={Starter} items={Items}",
                personalRoomSeed,existing,restored?.Gear.Length,added,
                string.Join(",",restored?.Gear.Select(g=>$"{g.Id}:{g.Level}@{g.Slot}")??[]));
            if(added)MultiplayerUI.PushSystemMessage("个人记录中没有已装备的武器，已补一把初始剑。",5,1);
        }
        catch(Exception ex){Logger.Warning(ex,"[RoomSave] Could not inspect restored equipment");}
    }

    private void ResumeGuestSession(GuestSessionState session)
    {
        int hp=session.LifeAt(me.maxLife);
        if(hp<=0)throw new InvalidDataException("invalid recovered guest health");
        // The temporary full-health hero still owns a rally ceiling. Drop
        // it with the HP in one native update, or a hit can undo the restore.
        me.setLifeAndRally(hp,hp);
        confirmedDamage=session.Damage;
        rescues=session.Rescues;
        gifts=session.Gifts;
        nextTeamSend=nextTeamUpdate=0;
    }

    private bool ReceiveRoomPersonal(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("actorHello" or "actorState" or "actorLoad" or "actorSaved" or "actorTrade")) return false;
        if(p.Length<4 || !SyncPersonalRoom(n))return true;
        var channel=PersonalMessages(n);
        int seed=channel.Seed;
        try
        {
            if(channel.Hello(p,sender))
            {
                if(LobbySession.GetRoomPersonalKey(personalRoomWorld) is not {} hostKey)return true;
                var token=RoomIdentity.Guest(p[3],hostKey);
                long lease=n.CombatPlayerLease(sender);
                if(!PersonalChannel.MayBind(sender,lease,token,personalPeers,n.CombatPlayerLease))return true;
                if(personalPeers.GetValueOrDefault(sender)!=(lease,token))
                {
                    if(token!=p[3])Logger.Information("[Relay] Assigned a separate local guest profile to peer {Peer}",sender);
                    personalUploads.Remove(sender);
                    personalCommittedSerial.Remove(sender);
                }
                personalPeers[sender]=(lease,token);
                var stored=personalProfiles.GetValueOrDefault(token);
                if(stored!=null && guestSessions.TryGetValue(token,out var live))stored=stored with {Session=live};
                if(stored!=null && guestClocks.TryGetValue(token,out double seconds))stored=stored with {ResumeSeconds=seconds,ResumeCooldowns=guestCooldowns.GetValueOrDefault(token)};
                SendPersonalParts(n,sender,"actorLoad",NextPersonalSerial(),PersonalProfile.Encode(stored));
                SendArenaReturn(n,sender,lease,token);
            }
            else if(pendingPersonalSave is {} sent && channel.Acknowledges(p,sender,sent.Serial))
            {
                pendingPersonalSave=null;
                if(p[4]=="0")
                {
                    personalSafePoint=null;
                    personalNextPointAt=Environment.TickCount64+1000;
                }
            }
            else if(channel.Read(p,sender,out var part))
            {
                long serial=part.Serial,epoch=part.Epoch;
                if(p[0]=="actorLoad" && !personalRestored && pendingPersonalRestore==null &&
                   serial>personalLoadSerial && (personalRestoreFailedSeed!=seed ||
                       manualActorUntil>Environment.TickCount64 && epoch==failedActorEpoch && (!requireSavedActor || part.Data!="-")) &&
                   part.Append(personalDownload,out string restore))
                {
                    personalLoadSerial=serial;
                    pendingPersonalRestore=(seed,epoch,restore);
                }
                else if(p[0]=="actorTrade" && personalRestored &&
                    serial>lastTradeWireSerial && part.Append(tradeDownload,out var tradeWire))
                {
                    if(JsonSerializer.Deserialize<PersonalRun>(Convert.FromBase64String(tradeWire)) is {} incoming &&
                       MatchesApprovedTrade(incoming))
                    {
                        lastTradeWireSerial=serial;
                        incomingTradeRecovery=incoming;
                        tradeLocalSealUntil=Environment.TickCount64+30000;
                    }
                }
                else if(p[0]=="actorState" &&
                    personalPeers.TryGetValue(sender,out var peer) && peer.Lease==n.CombatPlayerLease(sender))
                {
                    var token=peer.Key;
                    var committed=personalCommittedSerial.GetValueOrDefault(sender);
                    if(serial<=committed.Serial)
                    {
#if TOGETHER_QA
                        if(part.Index==0)ProfileResend(serial,committed.Serial);
#endif
                        if(part.Index==0) n.SendTogetherTo(sender,$"actorSaved|{personalRoomWorld}|{seed}|{serial}|{(committed.PositionAccepted?1:0)}");
                        return true;
                    }
                    if(!personalUploads.TryGetValue(sender,out var partial)) personalUploads[sender]=partial=new();
                    if(!part.Append(partial,out string wire) ||
                       PersonalProfile.DecodeActor(wire,out var session) is not {} update ||
                       update.ResumeSeconds!=null || update.Tiers is {FromInventory:false} || (!personalProfiles.ContainsKey(token) && personalProfiles.Count>=64)) return true;
                    // Commit memory and acknowledgement only after the write
                    // succeeds; a failed save must not poison a rejoin response.
                    personalProfiles.TryGetValue(token,out var previous);
                    if(previous?.TradeMark!=update.TradeMark)
                    {
                        if(previous?.TradeMark!=null)SendTradeProfile(n,sender,previous);
                        return true;
                    }
                    // The new attempt is fenced with its own epoch. Within an active
                    // attempt don't let a transient empty native inventory wipe a real one.
                    var pointAccepted=update.ReturnPoint==null || update.ReturnPoint==previous?.ReturnPoint ||
                        update.ReturnPoint.ValidFor(seed) && worldPeerWitnesses.TryGetValue(sender,out var peerWorld) &&
                        peerWorld.World.SameGrid(update.ReturnPoint.World) && peerWorld.Ready &&
                        TeammateTravelPolicy.PositionFresh(Environment.TickCount64-peerWorld.At);
                    update=PersonalProfile.Merge(previous,update,pointAccepted);
                    // Commit the live snapshot only after any required file replacement.
                    if(!CommitGuestProfile(sender,seed,serial,token,previous,update))return true;
                    if(session!=null)guestSessions[token]=session;
                    else guestSessions.Remove(token);
                    personalCommittedSerial[sender]=(serial,pointAccepted);
#if TOGETHER_QA
                    if(OmitProfileAck(n,sender,serial))return true;
#endif
                    n.SendTogetherTo(sender,$"actorSaved|{personalRoomWorld}|{seed}|{serial}|{(pointAccepted?1:0)}");
                    Logger.Debug("[Together][RoomSave] Saved personal room state peer={Peer} seed={Seed} gear={Count}",sender,seed,update.Gear.Length);
                }
            }
#if TOGETHER_QA
            if(p[0]=="actorSaved")ProfileReceipt(sender,p);
#endif
        }
#if TOGETHER_QA
        catch(IOException e) when(profileHeld && profileWrites==1 && sender==2 &&
                                  e.HResult==unchecked((int)0x80070020))
        {
            ProfileDenied(e);
        }
#endif
        catch(Exception e) {Logger.Warning(e,"[Together][RoomSave] Personal record not accepted");}
        return true;
    }
}

internal static partial class LobbySession
{
    internal static string? GetRoomPersonalKey(string world)
    {
        if(string.IsNullOrWhiteSpace(_playerId)) return null;
        // Room-specific pseudonym: the installation identity is never sent or saved by the host.
        return RoomIdentity.Local(world,_playerId);
    }

    private static readonly LocalGuestSeat guestSeat=new();

    internal static string? GetGuestRoomKey(string world)
    {
        var key=GetRoomPersonalKey(world);
        if(key is null)return null;
        try {return guestSeat.Acquire(key);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // The host will still isolate one same-install client. Never invent
            // a changing identity or let two clients share a live session.
            return key;
        }
    }
}
