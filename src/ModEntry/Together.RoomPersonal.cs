using dc.en;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using File=System.IO.File;
using Path=System.IO.Path;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record PersonalGear(string Id,int Level,int Slot,bool Backpack,string[] Affixes);
    private sealed record PersonalRun(int Gold,PersonalGear[] Gear,JoinReturnPoint? ReturnPoint=null,PersonalTierSnapshot? Tiers=null,string? TradeMark=null,int Cells=0);
    private sealed record PersonalRoomFile(int Format,string World,int Seed,Dictionary<string,PersonalRun> Players,int NativeAttempt=0,
        WorldPickups.Save? Pickups=null,HostTradeJournal? HostTrade=null);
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

    private string PersonalRoomPath()=>LobbySession.GetAbsoluteSavePath($"MSave/player_states_{personalRoomSlot}.json");

    private bool SyncPersonalRoom(NetNode n)
    {
        if(me?._level?.game is not {user.mainGameData:{gameSeed:>0} run} native ||
           MUser.GetCurrentCoopId() is not {} world) return false;
        int slot=LobbySession.ResolveSaveSlotNumber(null);
        if(personalNet==n && personalRoomWorld==world && personalRoomSeed==run.gameSeed && personalRoomSlot==slot &&
           (n.IsHost ? personalNativeAttempt==run.curRunId &&
                (pendingFreshPersonalNet!=n || personalRoomGame==native) : personalRoomGame==native))
        {
            personalRoomGame=native;
            return pendingFreshPersonalNet!=n;
        }
        bool fresh=n.IsHost && pendingFreshPersonalNet==n;
        if(fresh)pendingFreshPersonalNet=null;
        personalRoomGame=native;
        personalNativeAttempt=run.curRunId;
        actorEpoch=n.IsHost?NextPersonalSerial():0;
        personalTierFloor=null;
        personalNet=n;
        personalRoomWorld=world;
        personalRoomSeed=run.gameSeed;
        personalRoomSlot=slot;
        personalNextSend=personalNextHello=0;
        lastPersonalSent="";
        pendingPersonalSave=null;
        pendingPersonalRestore=null;
        personalRestoreFailedSeed=0;
        personalRestored=personalLookupFinished=false;
        personalResumePoint=personalSafePoint=null;
        personalNextPointAt=0;
        personalPeers.Clear();
        personalUploads.Clear();
        personalCommittedSerial.Clear();
        personalDownload.Reset();
        personalProfiles=new(StringComparer.Ordinal);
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
                    if(saved.HostTrade is {BeforeLength:64} journal && ValidPersonalRun(journal.Plan))
                        hostTradeRecovery=journal;
                    foreach(var (key,profile) in saved.Players)
                        if(IsPersonalKey(key) && ValidPersonalRun(profile))
                            personalProfiles[key]=profile.ReturnPoint?.ValidFor(run.gameSeed)==true?profile:profile with {ReturnPoint=null};
                }
            }
            catch(Exception e) { Logger.Warning(e,"[Together][RoomSave] Could not read host's per-player records"); }
        }
        return true;
    }

    private static bool IsPersonalKey(string? key) =>
        key is {Length:40} && key.All(char.IsAsciiHexDigit);
    private static bool ValidPersonalRun(PersonalRun? p) => p is {Cells:>=0 and <=100000000,Gold:>=0 and <=100000000,Gear:{Length:<=8}} &&
        (p.Tiers==null || p.Tiers.IsValid) &&
        (p.TradeMark==null || p.TradeMark.Length==32 && p.TradeMark.All(char.IsAsciiHexDigit)) &&
        p.Gear.All(g=>g is {Level:>=0 and <=200,Slot:>=-16 and <=64,Affixes:{Length:<=16}} &&
            LobbySession.IsRoomResourceId(g.Id) && g.Affixes.All(LobbySession.IsRoomResourceId));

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
        // Hero owns the live combat stats. GameData is the serialization backing
        // copy and can lag a native TierSelect until a later checkpoint.
        var stats=new PersonalTierSnapshot(me.brutalityTier,me.tacticTier,me.survivalTier);
        return new(System.Math.Clamp(game.money,0,100000000),gear.OrderBy(g=>g.Slot).ToArray(),Tiers:stats.IsValid?stats:null,TradeMark:localTradeMark,Cells:Math.Clamp(me.cells,0,100000000));
    }

    // A late join is created at the entrance, then moved straight to the host.
    // No starter pick-up is guaranteed on that path. Equip only the native basic
    // sword when BOTH weapon slots are empty; never consult another actor.
    private bool RestoreJoiningActor(PersonalRun? saved,out bool starterAdded)
    {
        starterAdded=false;
        var own=saved??CapturePersonalRun();
        if(own==null || !ValidPersonalRun(own))return false;
        bool late=Area is not ("" or "PrisonStart");
        if(saved==null && !late)return true;
        return RestorePersonalRun(own,late,out starterAdded);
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
        if(!ValidPersonalRun(p) || me?._level?.game?.data is null || me.inventory is not {} bag) return false;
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
            var item=InventItem.Class.fromItem(row.Id.AsHaxeString(),null);
            if(item?._itemData==null || TogetherRules.Keys.Contains(row.Id) || TogetherRules.SharedRune(row.Id)) return false;
            item.setItemLevel(row.Level);
            foreach(var modifier in row.Affixes)
                item.addAffix(modifier.AsHaxeString(),Ref<bool>.Null);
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
        if(staged==null || staged==bag)return false;
#if TOGETHER_QA
        if(Qa645Scenario=="guest652")Logger.Information("[QA652] inventory limits live={LiveW}/{LiveA}, clone={CloneW}/{CloneA}",bag.nbWeapons,bag.nbActives,staged.nbWeapons,staged.nbActives);
#endif
        // Inventory.clone() is an unbounded staging bag (99999/99999).
        // These fields are slot LIMITS, not equipped counts. Never transplant them
        // into Hero.inventory: the native hot path walks the range for each skill.
        staged.nbWeapons=bag.nbWeapons;
        staged.nbActives=bag.nbActives;
        // A legacy bag may contain two clones of the same backpack slot.
        // Leave perks, talismans, scrolls and non-equipped gear untouched.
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
                if(slot.Slot is <0 or >1 && item.getWeaponData()!=null)return false;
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
        if(p.Tiers is {IsValid:true} stats && !RestoreScrollTokens(staged,stats))return false;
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

    private bool CommitStagedPersonalRun(PersonalRun p,Inventory staged)
    {
        if(me?._level?.game?.data is not {} game || me.inventory is not {} bag)return false;
        foreach(var old in EquippedSlots(bag))old.posID=-1;
        bag.items=staged.items;
        localTradeMark=p.TradeMark;
        game.money=p.Gold;
        me.hudSetMoney(p.Gold);
        me.cells=p.Cells;
        var hud=dc.ui.HUD.Class.ME;
        bool updateHud=hud!=null;
        me.onEquipedItemsChange(Ref<bool>.From(ref updateHud),Ref<bool>.Null,Ref<bool>.Null);
        if(hud!=null)
        {
            me.hudSetCells(me.cells);
            me.applyHudLockFade();
            var slots=hud.skills;
            for(int i=0;slots!=null && i<slots.length;i++)
                if(slots.getDyn(i) is dc.ui.hud.Skill skill)skill.updateAmmo();
            hud.skillBackpack?.updateAmmo();
        }
        if(p.Tiers is {IsValid:true} savedTiers)
        {
            if(!RefreshPersonalTiers(savedTiers))return false;
            if(_net is {IsAlive:true,IsHost:false})
                personalTierFloor=PersonalTierSnapshot.MostProgress(personalTierFloor,savedTiers);
        }

        return true;
    }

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
        if(!wanted.IsValid || me?.inventory is not {} own)return false;
        if(!RestoreScrollTokens(own,wanted))return false;
        return RefreshPersonalTiers(wanted);
    }

    private bool RefreshPersonalTiers(PersonalTierSnapshot wanted)
    {
        if(me?._level?.game?.data is not {} run || me.inventory is not {} bag)return false;
        // The vault of earned points is the native inventory, not the HUD or
        // GameData's cached tier fields. New TierSelect pickups recompute from
        // these tokens; restoring only the displayed totals loses prior points.
        run.brutalityTier=wanted.Brutality;
        run.tacticTier=wanted.Tactics;
        run.survivalTier=wanted.Survival;
        me.computeTiers();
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
        return me.brutalityTier>=wanted.Brutality && me.tacticTier>=wanted.Tactics && me.survivalTier>=wanted.Survival;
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

    private static string PersonalWire(PersonalRun? p) =>
        p==null?"-":Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(p));
    private long NextPersonalSerial()=>personalSerial=System.Math.Max(personalSerial+1,DateTime.UtcNow.Ticks);
    private void SendPersonalParts(NetNode n,int peer,string verb,long serial,string encoded)
    {
        int count=(encoded.Length+PersonalAssembly.Size-1)/PersonalAssembly.Size;
        if(count is <1 or >PersonalAssembly.Limit)
        {
            Logger.Warning("[RoomSave] Invalid personal snapshot size for {Verb}: {Size}",verb,encoded.Length);
            return;
        }
        for(int i=0;i<count;i++)
        {
            int off=i*PersonalAssembly.Size;
            var line=$"{verb}|{personalRoomWorld}|{personalRoomSeed}|{serial}|{i}|{count}|{actorEpoch}|"+
                encoded.Substring(off,System.Math.Min(encoded.Length-off,PersonalAssembly.Size));
            if(n.IsHost) n.SendTogetherTo(peer,line);
            else n.SendTogether(line);
        }
    }

    private (int Seed,long Epoch,string Body)? pendingPersonalRestore;
    private int personalRestoreFailedSeed;
    private void TickRoomPersonal(NetNode n,bool force=false)
    {
        if(n.IsHost || !SyncPersonalRoom(n) || (TradeFreezesWorld && !force) || IsRemoteKingTransitionActive ||
           me?._level?.game is not {curCine:null} || following!=0) return;
        long now=Environment.TickCount64;
        if(!personalRestored)
        {
            if(pendingPersonalRestore is {} received && received.Seed==personalRoomSeed)
            {
                if(!TravelReady || !MayMergeNativeWorld(n) ||
                   !IsHostConfirmedInSameLevelAndBranch() && now<_continueCatchupUntilMs)return;
                pendingPersonalRestore=null;
                try
                {
                    var saved=received.Body=="-"?null:JsonSerializer.Deserialize<PersonalRun>(Convert.FromBase64String(received.Body));
                    if(received.Body!="-" && !ValidPersonalRun(saved))throw new InvalidDataException("personal profile invalid");
                    personalResumePoint=saved?.ReturnPoint?.ValidFor(personalRoomSeed)==true?saved.ReturnPoint:null;
                    personalSafePoint=personalResumePoint;
                    if(!RestoreJoiningActor(saved,out bool added))throw new InvalidDataException("native equipment arrangement rejected");
                    actorEpoch=received.Epoch;
                    personalRestored=true;
                    lastPersonalSent=received.Body=="-"?"":received.Body;
                    var restored=CapturePersonalRun();
                    Logger.Information("[Together][RoomSave] Personal state from host seed={Seed} existing={Existing} gear={Count} starter={Starter} items={Items}",
                        personalRoomSeed,received.Body!="-",restored?.Gear.Length,added,
                        string.Join(",",restored?.Gear.Select(g=>$"{g.Id}:{g.Level}@{g.Slot}")??[]));
                    if(added)MultiplayerUI.PushSystemMessage("个人记录中没有已装备的武器，已补一把初始剑。",5,1);
                }
                catch(Exception ex)
                {
                    // Keep the original profile on the host. Don't continually invoke a
                    // failed native operation or overwrite saved equipment with a starter kit.
                    personalRestoreFailedSeed=personalRoomSeed;
                    Logger.Warning(ex,"[Together][RoomSave] Kept the existing actor profile; equipment was not restored in this session");
                    MultiplayerUI.PushSystemMessage("本次未恢复个人装备；房主档中的原记录未覆盖。可重新连接再试。",6,1);
                }
                finally{personalLookupFinished=true;}
                return;
            }
            if(personalRestoreFailedSeed==personalRoomSeed)return;
            if(now>=personalNextHello && LobbySession.GetRoomPersonalKey(personalRoomWorld) is {} token)
            {
                personalNextHello=now+650;
                n.SendTogether($"actorHello|{personalRoomWorld}|{personalRoomSeed}|{token}");
            }
        }
        else if(force || now>=personalNextSend)
        {
            // Never publish the temporary inventory of a map load, an automatic
            // entrance, or a recomposed actor that has not passed the world gate.
            if(IsJoinPlacementPending(n) || !MayMergeNativeWorld(n) || me?._level is not {destroyed:false} active ||
               active.game?.curLevel!=active || passageFrames>0 || ResumingLevel ||
               !TravelReady && !DownedWorldReady && !force)return;
            personalNextSend=now+240;
            if(CapturePersonalRun() is not {} current || !ValidPersonalRun(current)) return;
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
            var encoded=PersonalWire(current with {ReturnPoint=personalSafePoint});
            if(encoded!=lastPersonalSent)
            {
                lastPersonalSent=encoded;
                pendingPersonalSave=(NextPersonalSerial(),encoded);
            }
            if(pendingPersonalSave is {} pending) SendPersonalParts(n,0,"actorState",pending.Serial,pending.Body);
        }
    }

    private bool ReceiveRoomPersonal(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("actorHello" or "actorState" or "actorLoad" or "actorSaved" or "actorTrade")) return false;
        if(p.Length<4 || !SyncPersonalRoom(n) || p[1]!=personalRoomWorld ||
           !int.TryParse(p[2],out int seed) || seed!=personalRoomSeed) return true;
        try
        {
            if(p[0]=="actorHello" && n.IsHost && sender is >=2 and <=4 && p.Length==4 && IsPersonalKey(p[3]))
            {
                var token=p[3];
                long lease=n.CombatPlayerLease(sender);
                if(lease<=0 || personalPeers.Any(kv=>kv.Key!=sender && kv.Value.Key==token &&
                    kv.Value.Lease==n.CombatPlayerLease(kv.Key)))return true;
                if(personalPeers.GetValueOrDefault(sender)!=(lease,token))
                {
                    personalUploads.Remove(sender);
                    personalCommittedSerial.Remove(sender);
                }
                personalPeers[sender]=(lease,token);
                SendPersonalParts(n,sender,"actorLoad",NextPersonalSerial(),PersonalWire(personalProfiles.GetValueOrDefault(token)));
            }
            else if(p[0]=="actorSaved" && !n.IsHost && sender==1 && p.Length==5 && p[4] is ("0" or "1") &&
                long.TryParse(p[3],out long ack) && pendingPersonalSave is {} sent && sent.Serial==ack)
            {
                pendingPersonalSave=null;
                if(p[4]=="0")
                {
                    personalSafePoint=null;
                    personalNextPointAt=Environment.TickCount64+1000;
                }
            }
            else if(p.Length==8 && long.TryParse(p[3],out long serial) &&
                int.TryParse(p[4],out int num) && int.TryParse(p[5],out int count) && long.TryParse(p[6],out long epoch) && epoch>0)
            {
                if(p[0]=="actorLoad" && !n.IsHost && sender==1 && !personalRestored &&
                    personalDownload.Read(epoch,serial,num,count,p[7],out string restore))
                {
                    if(personalRestoreFailedSeed!=seed && pendingPersonalRestore is null)
                        pendingPersonalRestore=(seed,epoch,restore);
                }
                else if(p[0]=="actorTrade" && !n.IsHost && sender==1 && epoch==actorEpoch && personalRestored &&
                    serial>lastTradeWireSerial && tradeDownload.Read(epoch,serial,num,count,p[7],out var tradeWire))
                {
                    if(JsonSerializer.Deserialize<PersonalRun>(Convert.FromBase64String(tradeWire)) is {} incoming &&
                       ValidPersonalRun(incoming) && incoming.TradeMark is {} mark && mark!=localTradeMark &&
                       mark==tradeSealId)
                    {
                        lastTradeWireSerial=serial;
                        incomingTradeRecovery=incoming;
                        tradeLocalSealUntil=Environment.TickCount64+30000;
                    }
                }
                else if(p[0]=="actorState" && n.IsHost && epoch==actorEpoch && sender is >=2 and <=4 &&
                    personalPeers.TryGetValue(sender,out var peer) && peer.Lease==n.CombatPlayerLease(sender))
                {
                    var token=peer.Key;
                    var committed=personalCommittedSerial.GetValueOrDefault(sender);
                    if(serial<=committed.Serial)
                    {
                        if(num==0) n.SendTogetherTo(sender,$"actorSaved|{personalRoomWorld}|{seed}|{serial}|{(committed.PositionAccepted?1:0)}");
                        return true;
                    }
                    if(!personalUploads.TryGetValue(sender,out var partial)) personalUploads[sender]=partial=new();
                    if(!partial.Read(epoch,serial,num,count,p[7],out string wire) ||
                       JsonSerializer.Deserialize<PersonalRun>(Convert.FromBase64String(wire)) is not {} update ||
                       !ValidPersonalRun(update) || (!personalProfiles.ContainsKey(token) && personalProfiles.Count>=64)) return true;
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
                    if(previous is {Gear.Length:>0} && update.Gear.Length==0)
                        update=update with {Gear=previous.Gear};
                    update=update with {Tiers=PersonalTierSnapshot.MostProgress(previous?.Tiers,update.Tiers)};
                    var pointAccepted=update.ReturnPoint==null || update.ReturnPoint==previous?.ReturnPoint ||
                        update.ReturnPoint.ValidFor(seed) && worldPeerWitnesses.TryGetValue(sender,out var peerWorld) &&
                        peerWorld.World.SameGrid(update.ReturnPoint.World) && peerWorld.Ready &&
                        TeammateTravelPolicy.PositionFresh(Environment.TickCount64-peerWorld.At);
                    if(update.ReturnPoint==null || !pointAccepted)update=update with {ReturnPoint=previous?.ReturnPoint};
                    var next=new Dictionary<string,PersonalRun>(personalProfiles,StringComparer.Ordinal){[token]=update};
                    // Atomic per selected HOST slot only. Neither account's local guest files are used.
                    string dst=PersonalRoomPath(), tmp=dst+"."+Environment.ProcessId+".tmp";
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    File.WriteAllBytes(tmp,JsonSerializer.SerializeToUtf8Bytes(new PersonalRoomFile(2,personalRoomWorld,seed,next,personalNativeAttempt,worldPickups.Capture(),hostTradeRecovery)));
                    bool gearChanged=previous!=null && !SamePersonalGear(previous,update);
                    if(File.Exists(dst))File.Replace(tmp,dst,gearChanged?PreviousEquipmentPath(dst,token):null);
                    else File.Move(tmp,dst);
                    if(gearChanged || previous==null)
                        Logger.Information("[Together][RoomSave] Gear committed peer={Peer} seed={Seed} items={Items} previousSaved={Backup}",
                            sender,seed,string.Join(",",update.Gear.Select(g=>$"{g.Id}:{g.Level}@{g.Slot}")),gearChanged);
                    personalProfiles=next;
                    personalCommittedSerial[sender]=(serial,pointAccepted);
                    n.SendTogetherTo(sender,$"actorSaved|{personalRoomWorld}|{seed}|{serial}|{(pointAccepted?1:0)}");
                    Logger.Debug("[Together][RoomSave] Saved personal room state peer={Peer} seed={Seed} gear={Count}",sender,seed,update.Gear.Length);
                }
            }
        }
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
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(world+"|"+_playerId)))[..40];
    }
}
