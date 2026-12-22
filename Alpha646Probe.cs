#if TOGETHER_QA
using dc;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using dc.ui;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Net;
using System.Runtime.InteropServices;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private bool Qa647=>Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="room647";
    private bool Qa646=>Qa647 || Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="late646";
    private bool Qa646HasOwn=>Qa647 || Environment.GetEnvironmentVariable("QA_MAPS")=="owned";
    private bool Qa646Resumed=>Environment.GetEnvironmentVariable("QA_MAPS")=="resumed";
    private bool Qa646Guest=>qaRole=="guest";
    private int Qa646Slot=>Qa646Guest?2:1;
    private SaveChoice? qa646Choice,qa646ValidatedChoice;
    private long qa646At,qa646GuestStableAt;
    private int qa646Stage,qa646Visit;
    private string qa646DonorHash="";
    private User? qa646Donor;
    private const string Qa646Key="PrisonDepthsKey1";

    private void Qa646WriteNative(User person,string relative)
    {
        var raw=Save.Class.genSave(person,false);
        if(raw==null || raw.length<64) throw new InvalidOperationException("QA646 native fixture serialization failed");
        byte[] bytes=new byte[raw.length];
        Marshal.Copy(raw.b,bytes,0,bytes.Length);
        if(!SaveIdentity.IsNative(bytes)) throw new InvalidOperationException("QA646 non-native fixture");
        var file=LobbySession.GetAbsoluteSavePath(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        System.IO.File.WriteAllBytes(file,bytes);
    }

    private User Qa646Person(string rune,int cells,bool unlocked)
    {
        if (!LobbySession.TryPrepareCustomModeUser(new User(),out var person))
            throw new InvalidOperationException("QA646 could not construct native User");
        person.itemMeta.addPermanentItem(rune.AsHaxeString());
        var row=person.itemMeta.getItemProgress("Flask1".AsHaxeString());
        row.investedCells=cells;
        row.unlocked=unlocked;
        return person;
    }

    private void Qa646Prepare()
    {
        if(!Qa646) return;
        qa646Donor=Qa646Person("WallJumpKey",7,true);
        Qa646WriteNative(qa646Donor,$"user_{Qa646Slot}.dat");
        Qa646WriteNative(qa646Donor,"user_0.dat");
        qa646DonorHash=Qa645FileHash($"user_{Qa646Slot}.dat");
        if(Qa646Guest && Qa646HasOwn)
        {
            Qa646WriteNative(Qa646Person("TeleportKey",Qa647?5:2,Qa647),$"MSave/user_{Qa646Slot}.dat");
            if(!MUser.SetCoopId("fixture_own_host_world",targetSlot:Qa646Slot,guestOnly:false))
                throw new InvalidOperationException("QA646 could not create local prior world index");
            Qa644Write("private-index",Qa645FileHash($"MSave/user_{Qa646Slot}.coop.json"));
            Qa644Write("private-native",Qa645FileHash($"MSave/user_{Qa646Slot}.dat"));
        }
        if(!Qa646Guest && Qa646Resumed)
        {
            var fixture=Qa647?Environment.GetEnvironmentVariable("QA647_FIXTURE")??"a647-authority-good":"a646-seeded8";
            if(!System.Text.RegularExpressions.Regex.IsMatch(fixture,"^[a-zA-Z0-9-]+$"))
                throw new InvalidOperationException("Unsafe QA fixture name");
            var source=System.IO.Path.GetFullPath($"Together/QA6/{fixture}/host/MSave");
            var names=new List<string>{"user_1.dat","user_1.coop.json","room_1.json"};
            if(Qa647) names.Add("player_states_1.json");
            foreach(var name in names)
            {
                var dest=LobbySession.GetAbsoluteSavePath("MSave/"+name);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                System.IO.File.Copy(System.IO.Path.Combine(source,name),dest,false);
            }
            foreach(var layout in Directory.GetFiles(source,"layout_1_*.json"))
                System.IO.File.Copy(layout,LobbySession.GetAbsoluteSavePath("MSave/"+System.IO.Path.GetFileName(layout)),false);
        }
        Hook__SaveChoice.__constructor__+=(orig,self,screen)=>
        {
            orig(self,screen);
            if (LobbySession._multiplayerSaveMenuKind==LobbySession.MultiplayerSaveMenuKind.MultiplayerSlots)
                qa646Choice=self;
        };
    }

    private void Qa646SetEquipment(string use)
    {
        var item=InventItem.Class.fromItem(use.AsHaxeString(),null);
        if(item?._itemData==null) { QaFail("QA646 missing equipment "+use);return; }
        me.inventory.removeAllEquipments();
        me.inventory.add(item);
        me.inventory.equip(item);
        me.onEquipedItemsChange(Ref<bool>.Null,Ref<bool>.Null,Ref<bool>.Null);
    }

    private bool Qa646PrivateUntouched()
    {
        if(Qa645FileHash($"user_{Qa646Slot}.dat")!=qa646DonorHash) return false;
        if(!Qa646Guest || !Qa646HasOwn) return true;
        return Qa645FileHash($"MSave/user_{Qa646Slot}.coop.json")==System.IO.File.ReadAllText(QaBarrier("private-index")) &&
            Qa645FileHash($"MSave/user_{Qa646Slot}.dat")==System.IO.File.ReadAllText(QaBarrier("private-native"));
    }

    private bool Qa646UseNativeSlot()
    {
        if (qa646Choice is not {} choice || choice.saves is not {} all) return false;
        int i;
        for(i=0;i<all.length;i++)
            if(all.array[i] is SaveWindow w && w.si?.index==Qa646Slot) break;
        // An empty native window may have no SaveInfo at all; its native index
        // is then the offered selection row, as in the game's own validation.
        if(i>=all.length && Qa646Slot<all.length) i=Qa646Slot;
        if(i>=all.length)
        {
            if(Environment.TickCount64-qa646At<7500) return false;
            QaFail($"QA646 native UI did not expose index={Qa646Slot}, only {all.length} rows");return false;
        }
        bool instant=true;
        choice.select(i,Ref<bool>.From(ref instant));
        if (!LobbySession.TryGetSelectedSaveSlot(choice,out int actual) || actual!=Qa646Slot)
        { QaFail("QA646 wrong native slot index");return false; }
        var view=all.array[i] as SaveWindow;
        bool exists=view?.si?.exists==true;
        bool expected=Qa646Guest ? Qa646HasOwn : Qa646Resumed;
        bool physical=System.IO.File.Exists(LobbySession.GetAbsoluteSavePath($"MSave/user_{actual}.dat"));
        if (qa646Visit==0 && physical!=expected)
        { QaFail($"QA646 wrong physical slot UI={Qa646Slot+1} index={actual} exists={exists} physical={physical} expected={expected}");return false; }
        // The stock SaveInfo header may mark a personal meta-only profile as no active run.
        // The row's selected native identity and valid canonical user file define ownership.
        if (exists!=physical)
            Logger.Information("[QA646][MENU] native header active={Active}, exact local user file={File}",exists,physical);
        Logger.Information("[QA646][MENU][PASS] native save slot UI={Human} index={Index} exists={Exists} role={Role}",actual+1,actual,exists,qaRole);
        qa646Choice=null;
        qa646ValidatedChoice=choice;
        choice.onValidate();
        if(LobbySession.ResolveSaveSlotNumber(null)!=Qa646Slot)
        {QaFail("QA646 native selection not pinned");return false;}
        return true;
    }

    private string Qa646Inventory()
    {
        var list=me.inventory.items;
        return string.Join(",",Enumerable.Range(0,list?.length??0).Select(i=>list!.getDyn(i)).OfType<InventItem>().Select(Kind));
    }

    private bool Dispatch646(long now)
    {
        if(!Qa646) return false;
        if(qa646Stage==99 || QaSeen("failed"))
        {
            if(Qa647 && Qa646Guest && !QaSeen("647-guest-natural-title") && _net?.IsAlive!=true &&
               dc.pr.Game.Class.ME is not {destroyed:false} && TitleScreen.Class.ME is {destroyed:false})
            {
                if(!Qa646PrivateUntouched()) {QaFail("room647 guest local files changed on natural title return");return true;}
                QaMark("647-guest-natural-title");
                Logger.Information("[ROOM647][EXIT] Guest returned to native title after host closed, own local files unchanged");
            }
            return true;
        }
        if(now-qaStart>210000) { QaFail($"QA646 timed out ({qaRole} stage={qa646Stage} visit={qa646Visit})");return true;}
        if(now<qaNext) return true;
        qaNext=now+170;
        var screen=TitleScreen.Class.ME;
        if(qa646Stage==0)
        {
            if(now-qaStart<2300 || screen==null || (Qa646Guest && !QaSeen("646-host-progress"))) return true;
            if(!Qa646Guest)
            {
                dc.Main.Class.ME.user=screen.user=qa646Donor!;
                LobbySession._menuTransport=LobbySession.ConnectionTransport.Lan;
                LobbySession._mpIp="127.0.0.1";
                LobbySession._mpPort=32451;
                StartHostWithEndpoint(new IPEndPoint(IPAddress.Loopback,32451));
                LobbySession.ShowHostStatusMenu(screen);
                // Provisional default-slot world must not touch disk; next we select the real UI Slot 2.
                LobbySession.RememberPendingLaunch(PendingLaunchAction.NewGame,false,false,true);
            }
            else
            {
                StartClientFromMenu("127.0.0.1",32451);
                LobbySession.ShowClientWaitingMenu(screen);
            }
            qa646Stage=1;
            qa646At=now;
            return true;
        }
        if(qa646Stage==1)
        {
            if(screen==null || now-qa646At<1400 || (Qa646Guest && _net?.id<=1)) return true;
            LobbySession.OpenMultiplayerSlotMenu(screen);
            qa646At=now;
            qa646Stage=2;
            return true;
        }
        if(qa646Stage==2)
        {
            if(!Qa646UseNativeSlot()) return true;
            qa646Stage=3;
            qa646At=now;
            return true;
        }
        if(qa646Stage==3)
        {
            if(screen==null || now-qa646At<1200) return true;
            if (LobbySession._multiplayerSaveMenuKind!=LobbySession.MultiplayerSaveMenuKind.None)
            {
                Logger.Information("[QA646][MENU] Leaving native saves with selected index={Index}",LobbySession.ResolveSaveSlotNumber(null));
                if (qa646ValidatedChoice is {destroyed:false} open) open.onCancel();
                else screen.onLeavingSaveMenu();
                qa646At=now;
                return true;
            }
            LobbySession.SetLocalReady(true,sendToRemote:true,refreshMenu:true);
            if(!Qa646Guest)
            {
                Logger.Information("[QA646][MENU] Activating normal-mode start from host title; ready={Ready}",LobbySession.AllPlayersReady());
                if(Qa646Resumed) LobbySession.ContinueHostRun(screen);
                else LobbySession.StartHostRunNormalMode(screen);
            }
            qa646Stage=4;
            qa646At=now;
            return true;
        }
        if(qa646Stage==5)
        {
            if(screen==null || _net?.IsAlive==true) return true;
            qa646Stage=0;
            qa646Visit++;
            return true;
        }
        if (qa646Stage!=4 || _net?.IsAlive!=true || !LobbySession._inActualRun ||
            me?._level is not {destroyed:false} scene || me.destroyed ||
            scene.game?.user is not {} player) return true;
        if (Qa646Guest)
        {
            if (!Qa644Ready(requireControls:false)) return true;
        }
        else if (scene.game?.curCine is {} cine)
        {
            if (cine is not (dc.cine.LevelTransition or dc.cine.ExitLevelStairs or dc.cine.ExitLevelWalk))
                try { cine.cm?.skip(); } catch { }
            return true;
        }
        if(!Qa646PrivateUntouched()) { QaFail("QA646 original/local unrelated bytes changed");return true; }
        if(Qa647) return ProbeRoomAuthority647(now,scene,player);
        var meta=player.itemMeta;
        bool wall=meta.hasPermanentItem("WallJumpKey".AsHaxeString());
        bool ladder=meta.hasPermanentItem("LadderKey".AsHaxeString());
        bool teleport=meta.hasPermanentItem("TeleportKey".AsHaxeString());
        var flask=meta.getItemProgress("Flask1".AsHaxeString());
        if(!Qa646Guest)
        {
            if(!QaSeen("646-host-progress"))
            {
                if(wall || ladder!=Qa646Resumed || teleport || flask?.unlocked==true)
                { QaFail("QA646 empty host inherited original single-player inventory/rune metadata");return true; }
                if(System.IO.File.Exists(LobbySession.GetAbsoluteSavePath("MSave/user_0.coop.json")) ||
                    MUser.GetCurrentCoopId()==null)
                { QaFail("QA646 wrong/provisional host co-op index persisted");return true; }
                if (!System.IO.File.Exists(LobbySession.GetAbsoluteSavePath("local.probe")))
                { QaFail("QA646 isolation lost"); return true; }
                if(Qa646Resumed)
                {
                    Logger.Information("[QA646][CONTINUED][PASS] host native slot 2 re-opened with acquired key and rune");
                    if(me.inventory.countItemKind(Qa646Key.AsHaxeString())!=1)
                    {QaFail("QA646 continued host lost real shared key");return true;}
                }
                else
                {
                    Logger.Information("[QA646][EMPTY][PASS] UI slot=2 index=1 starting inventory={Items} no single-player rune/Flask",Qa646Inventory());
                    var key=InventItem.Class.fromItem(Qa646Key.AsHaxeString(),null);
                    if(key?._itemData==null) {QaFail("QA646 missing native shared key");return true;}
                    me.inventory.add(key);
                    meta.addPermanentItem("LadderKey".AsHaxeString());
                }
                if(!SyncTraversalScope() || (sharedTraversal&1)==0)
                {QaFail("QA646 native rune addition did not reach run ledger");return true;}
                Qa646SetEquipment("StartSword");
                Save.Class.save(player,false);
                if(!System.IO.File.Exists(LobbySession.GetAbsoluteSavePath("MSave/user_1.dat")))
                {QaFail("QA646 host native save not written to UI 2");return true;}
                Qa644Write("646-host-seed",(player.mainGameData?.gameSeed??0).ToString());
                QaMark("646-host-progress");
            }
            if(QaSeen("646-guest-complete"))
            {
                if (me.inventory.countItemKind(Qa646Key.AsHaxeString())!=1 || !ladder)
                {QaFail("QA646 host progression mutated by guest");return true;}
                qa646Stage=99;
                Logger.Information("[QA646][PASS] verified host remained in original running world after guest joins");
                Logger.Information("[QA6] Complete");
            }
            return true;
        }

        if (!keyStockReceived || (sharedTraversal&1)==0) return true;
        int expectedCells=qa646Visit>0?3:2;
        var expectedOwn=Qa646HasOwn;
        if (wall || ladder || teleport!=expectedOwn || flask?.unlocked==true || (expectedOwn && flask?.investedCells!=expectedCells) ||
            me.inventory.countItemKind(Qa646Key.AsHaxeString())!=1 ||
            (player.mainGameData?.gameSeed??0).ToString()!=System.IO.File.ReadAllText(QaBarrier("646-host-seed")))
        { QaFail($"QA646 late progress wrong wall={wall} ladder={ladder} teleport={teleport} cells={flask?.investedCells} key={me.inventory.countItemKind(Qa646Key.AsHaxeString())}");return true; }
        bool borrow=InTraversal(me,1,()=>meta.hasPermanentItem("LadderKey".AsHaxeString()));
        if (!borrow || meta.hasPermanentItem("LadderKey".AsHaxeString()))
        {QaFail("QA646 rune not present as traversal-only grant");return true;}
        if (Qa646Resumed)
        {
            if (me.controlsLocked(Ref<bool>.Null) || !Qa644Ready()) return true;
            if (qa646GuestStableAt==0) qa646GuestStableAt=now;
            if(now-qa646GuestStableAt<1800) return true;
            Logger.Information("[QA646][RESUMED][PASS] same map and playable; scoped rune granted, no permanent rune");
        }
        if(qa646Visit==0 && expectedOwn)
        {
            if (me.hasWeaponEquipped("StartSword".AsHaxeString()) &&
                Qa646Inventory().Contains("StartSword",StringComparison.Ordinal))
                Logger.Information("[QA646] Base weapon can overlap normal starter equipment; excluded from foreign gear comparison");
            Qa646SetEquipment("StartShield");
            meta.investOnItemProgress(flask!.itemId);
            WriteGuestCheckpoint();
            if (!HasGuestFile(player.mainGameData?.gameSeed??0)) {QaFail("QA646 sealed private run checkpoint missing");return true;}
            Logger.Information("[QA646][JOIN][PASS] first visit preserved owned teleport/cells, added shared key and runtime rune only; saved own shield");
            QaMark("646-first-owned");
            qa646Stage=5;
            LobbySession.ForceExitToMainMenu();
            return true;
        }

        if(qa646Visit>0 && (!me.hasWeaponEquipped("StartShield".AsHaxeString()) || !QaSeen("guest-native-read")))
        { QaFail("QA646 same-run reconnect did not restore own native equipment");return true; }
        Logger.Information("[QA646][JOIN][PASS] restored={Restore} existingLocal={Own} key=1 runesWorld={WorldRunes} ownTeleport={Personal} Flask={Cells} inventory={Items}",
            qa646Visit>0,expectedOwn,sharedTraversal,teleport,flask?.investedCells,Qa646Inventory());
        QaMark("646-guest-complete");
        qa646Stage=99;
        Logger.Information("[QA6] Complete");
        return true;
    }
}
#endif
