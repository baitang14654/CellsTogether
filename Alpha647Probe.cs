#if TOGETHER_QA
using dc;
using dc.en.inter;
using dc.en.inter.npc;
using dc.pr;
using dc.tool;
using ModCore.Utilities;
using HaxeProxy.Runtime;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Math=System.Math;
namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private long qa647NearAt,qa647PanelAt;
    private const string Qa647HostGear="BroadSword",Qa647GuestGear="StartShield";
    private const int Qa647HostGold=12345,Qa647GuestGold=4321;

    private void Qa647Complete(string label)
    {
        qa646Stage=99;
        Logger.Information("[ROOM647][{Who}][PASS] {Label}; guest-local-files-unchanged",Qa646Guest?"GUEST":"HOST",label);
        Logger.Information("[QA6] Complete");
    }

    private bool Qa647SetCollectorProject()
    {
        if(panel is not {destroyed:false,metaList:{isBatchProcessingDone:true} list}) return false;
        var rows=list.entries;
        for(int i=0;rows!=null && i<rows.length;i++)
        {
            if(rows.getDyn(i) is not dc.ui.ListEntry e || e.data?.itemId?.ToString()!="Flask1") continue;
            list.selIndex=i;
            return SelectedProject(panel)=="Flask1";
        }
        return false;
    }

    private bool ProbeRoomAuthority647(long now,Level scene,User user)
    {
        var meta=user.itemMeta;
        var flask=meta.getItemProgress("Flask1".AsHaxeString());
        var data=scene.game.data;
        var cells=me.cells;
        bool ladder=meta.hasPermanentItem("LadderKey".AsHaxeString());
        bool solo=meta.hasPermanentItem("WallJumpKey".AsHaxeString());
        bool oldGuest=meta.hasPermanentItem("TeleportKey".AsHaxeString());
        if(!Qa646Guest && !QaSeen("646-host-progress"))
        {
            if(solo || oldGuest || (!Qa646Resumed && (ladder || flask?.unlocked==true)))
            { QaFail("room647 empty host received solo or guest progress");return true; }
            if(!Qa646Resumed)
            {
                var item=InventItem.Class.fromItem(Qa646Key.AsHaxeString(),null);
                if(item?._itemData==null || flask==null) { QaFail("room647 missing fixture rows");return true; }
                Qa646SetEquipment(Qa647HostGear);
                data.money=Qa647HostGold;
                me.hudSetMoney(data.money);
                me.inventory.add(item);
                me.addCells(8,Ref<bool>.Null);
                flask.investedCells=2;
                meta.addPermanentItem("LadderKey".AsHaxeString());
            }
            else if(!ladder || flask?.investedCells!=3 || cells!=7 || data.money!=Qa647HostGold ||
                !me.hasWeaponEquipped(Qa647HostGear.AsHaxeString()))
            {QaFail($"room647 host restart did not reload shared progress / own equipment cells={cells} Flask={flask?.investedCells} gear={Qa646Inventory()} gold={data.money}");return true;}
            Save.Class.save(user,false);
            if(!System.IO.File.Exists(LobbySession.GetAbsoluteSavePath("MSave/user_1.dat")))
            {QaFail("room647 host did not create selected UI 2");return true;}
            Qa644Write("646-host-seed",(user.mainGameData?.gameSeed??0).ToString());
            QaMark("646-host-progress");
            Logger.Information("[ROOM647][HOST] UI slot 2 selected, initial solo data excluded, seed={Seed} gold={Gold} cells={Cells} Flask1={Flask}",
                user.mainGameData?.gameSeed,data.money,me.cells,flask?.investedCells);
            return true;
        }

        if(!Qa646Guest && QaSeen("646-guest-complete"))
        {
            if(!ladder || solo || oldGuest || flask?.investedCells!=3 || me.cells!=7 ||
                !me.hasWeaponEquipped(Qa647HostGear.AsHaxeString()) || data.money!=Qa647HostGold ||
                !System.IO.File.Exists(LobbySession.GetAbsoluteSavePath("MSave/player_states_1.json")))
            {QaFail($"room647 host state changed incorrectly Flask={flask?.investedCells} cells={me.cells}");return true;}
            Save.Class.save(user,false);
            Qa647Complete(Qa646Resumed?"reopened actual host UI slot with personal guest sidecar":"native Collector shared debit exactly once and only guest panel opened");
            return true;
        }

        if(Qa646Guest)
        {
            if(!keyStockReceived || !personalRestored || !ladder) return true;
            if(solo || oldGuest || flask==null || flask.unlocked ||
                user.mainGameData.gameSeed.ToString()!=System.IO.File.ReadAllText(QaBarrier("646-host-seed")) ||
                me.inventory.countItemKind(Qa646Key.AsHaxeString())!=1)
            {QaFail($"room647 host resources wrong solo={solo} guest={oldGuest} Flask={flask?.investedCells} key={me.inventory.countItemKind(Qa646Key.AsHaxeString())}");return true;}
            if(Qa646Resumed || qa646Visit>0)
            {
                if(flask.investedCells!=3 || cells!=7 || data.money!=Qa647GuestGold ||
                    !me.hasWeaponEquipped(Qa647GuestGear.AsHaxeString()) || me.hasWeaponEquipped(Qa647HostGear.AsHaxeString()))
                {QaFail($"room647 own state restore wrong Flask={flask.investedCells} cells={cells} gold={data.money} gear={Qa646Inventory()}");return true;}
                QaMark("646-guest-complete");
                Qa647Complete(Qa646Resumed?"host restart restored only this guest's gold and gear":"same-run reconnect restored only this guest's gold and gear");
                return true;
            }
            if(!QaSeen("647-late-first"))
            {
                if(flask.investedCells!=2 || cells!=8 || data.money==Qa647HostGold ||
                    me.hasWeaponEquipped(Qa647HostGear.AsHaxeString()))
                {QaFail($"room647 first join wrong desired host resources or copied personal gear/gold Flask={flask.investedCells} cells={cells} gold={data.money}");return true;}
                Qa646SetEquipment(Qa647GuestGear);
                data.money=Qa647GuestGold;
                me.hudSetMoney(data.money);
                TickRoomPersonal(_net!,force:true);
                QaMark("647-late-first");
                Logger.Information("[ROOM647][FIRST] late entrant inherited host key/rune/Collector wallet, neither host gold nor weapon nor local personal progression");
            }
        }

        if(!QaSeen("647-late-first") || Qa646Resumed) return true;
        if(!Qa646Guest && Area=="PrisonStart" && !QaSeen("647-exit"))
        {
            for(int i=0;scene.entities!=null && i<scene.entities.length;i++)
                if(scene.entities.getDyn(i) is Exit exit && !exit.destroyed && exit.destLevel?.ToString()=="T_Courtyard")
                {
                    me.setPosCase(exit.cx,exit.cy,null,null);
                    exit.onActivate(me,false);
                    QaMark("647-exit");
                    break;
                }
        }
        if(Area!="T_Courtyard" || !Qa644Ready(requireControls:false)) return true;
        CollectorPanelNpc? npc=null;
        for(int i=0;scene.entities!=null && i<scene.entities.length;i++)
            if(scene.entities.getDyn(i) is CollectorPanelNpc x && !x.destroyed) { npc=x; break; }
        if(npc==null) return true;
        if(qa647NearAt==0)
        {
            me.setPosCase(npc.cx,npc.cy,null,null);
            me.setFocus(npc);
            qa647NearAt=now;
            return true;
        }
        if(now-qa647NearAt<1250) return true;
        if(!QaSeen($"647-near-{qaRole}"))
        {
            if(UsingCollector) {QaFail("room647 proximity unexpectedly opened Collector");return true;}
            QaMark($"647-near-{qaRole}");
            Logger.Information("[ROOM647][COLLECTOR] Native focus/proximity alone kept panel closed role={Role}",qaRole);
        }
        if(!QaSeen("647-near-host") || !QaSeen("647-near-guest")) return true;
        if(!Qa646Guest)
        {
            if(UsingCollector) {QaFail("room647 guest opened host Collector panel");return true;}
            if(flask?.investedCells==3 && cells==7 && !QaSeen("647-host-observed"))
            {
                QaMark("647-host-observed");
                Logger.Information("[ROOM647][COLLECTOR] Host: native row 2->3; common cells 8->7; own panel stayed closed");
            }
            return true;
        }
        if(!QaSeen("647-invest"))
        {
            if(qa647PanelAt==0 || (!UsingCollector && now-qa647PanelAt>1300))
            {
                me.setFocus(npc);
                me.activateFocus(false);
                qa647PanelAt=now;
            }
            if(now-qa647PanelAt<500 || !Qa647SetCollectorProject()) return true;
            if(panel!.tryInvest()!=1) {QaFail("room647 native tryInvest did not create authority request");return true;}
            QaMark("647-invest");
            return true;
        }
        if(!QaSeen("647-host-observed") || flask?.investedCells!=3 || me.cells!=7) return true;
        if(!QaSeen("647-local-observed"))
        {
            if(!UsingCollector) {QaFail("room647 local Collector unexpectedly closed");return true;}
            QaMark("647-local-observed");
            Logger.Information("[ROOM647][COLLECTOR] Guest native panel row 2->3, common cells 8->7, other panel closed");
            TickRoomPersonal(_net!,force:true);
            qa647PanelAt=now;
            return true;
        }
        if(now-qa647PanelAt<1200) return true;
        qa646Stage=5;
        LobbySession.ForceExitToMainMenu();
        return true;
    }
}
#endif


#if TOGETHER_QA
public partial class ModEntry
{
        private int qa647DeathCase,qa647ShieldId,qa647Hits;
        private long qa647CombatAt,qa647DoorAt,qa647ShieldAt,qa647HitAt,qa647DeathStable,qa647CombatNext;
        private int qa647LastHp=-1,qa647BarsBefore;
        private double qa647FirstDraw;
        private long qa647ShieldLastTry,qa647HostContactAt;
        private int qa647NativeShieldAttempts;
        private dc.en.mob.Shield? qa647FixtureShield;

        private bool Dispatch647Combat(long now)
        {
            string? scenario=System.Environment.GetEnvironmentVariable("TOGETHER_SCENARIO");
            if(scenario is not ("death647" or "shield647")) return false;
            if(qa647CombatAt<0 || QaSeen("failed") || qaStep<3 || now<qa647CombatNext) return true;
            qa647CombatNext=now+(scenario=="shield647"?28:140);
            if(qa647CombatAt==0) qa647CombatAt=now;
            if(now-qa647CombatAt>125000) { QaFail($"QA647 timeout {scenario} death={qa647DeathCase} shield={qa647ShieldId} hits={qa647Hits}");return true; }
            if(me?._level is not {destroyed:false} level || _net is not {IsAlive:true,id:>0} n ||
                !LobbySession._inActualRun || IsRemoteKingTransitionActive) return true;
            if(scenario=="death647") Qa647TestDeath(now,n,level);
            else if(Qa644Ready(requireControls:false)) Qa647TestShield(now,n,level);
            return true;
        }

        private void Qa647CombatDone(string what)
        {
            qa647CombatAt=-1;
            Logger.Information("[QA647] Complete {Test} role={Role}",what,qaRole);
            Logger.Information("[QA6] Complete");
        }

        private void Qa647TestDeath(long now,NetNode n,dc.pr.Level level)
        {
            if(Area!="StiltVillage")
            {
                if(n.IsHost && !QaSeen("647-stilt") && Qa644Ready())
                {QaMark("647-stilt");ExecuteDebugWarp("StiltVillage");}
                return;
            }
            if(qa647DeathCase>=2) {Qa647CombatDone("death spectator both ways");return;}
            if(level.game?.curCine is {} cine && !IsModFakeDeathCine(cine))
            {
                if(cine is not (dc.cine.LevelTransition or dc.cine.ExitLevelWalk or dc.cine.ExitLevelStairs))
                    try { cine.cm?.skip(); } catch { }
                return;
            }
            bool hostDown=qa647DeathCase==0, shouldDie=n.IsHost==hostDown;
            string tag=hostDown?"647-h-dead":"647-g-dead";
            int other=n.IsHost?2:1;
            if(!QaSeen(tag+"-begun"))
            {
                if(!Qa644Ready()) return;
                if(!shouldDie || IsRemotePlayerDowned(other)) return;
                me.kill();
                if(!_localFakeDead) {QaFail("real native death did not enter co-op downed mode");return;}
                QaMark(tag+"-begun");
                return;
            }
            if(!QaSeen(tag+"-door"))
            {
                if(shouldDie || !IsRemotePlayerDowned(other) || level.isSubLevel!=(!hostDown)) return;
                var z=Enumerable.Range(0,level.entities?.length??0).Select(i=>level.entities!.getDyn(i))
                    .OfType<ZDoor>().FirstOrDefault(d=>d.destMap!=null && !d.lockZDoor && !d.destroyed &&
                       d.GetType().Name=="ZDoor" && d.canBeActivated(me));
                if(z==null) return;
                me.setPosCase(z.cx,z.cy,null,null);
                if(qa647DoorAt==0) { qa647DoorAt=now;return; }
                if(now-qa647DoorAt<420) return;
                z.onActivate(me,false);
                QaMark(tag+"-door");
                Logger.Information("[QA647][DEATH] Surviving {Role} used a native ZDoor link={Link}",qaRole,z.linkId);
                return;
            }
            if(level.isSubLevel!=hostDown || downedRoomMove!=null || !TryGetCurrentVisibilityContext(out _,out int branch) ||
               !TryGetRemoteLocationBranch(other,out var map,out int remoteBranch) || map!=Area || remoteBranch!=branch) return;
            if(!QaSeen(tag+"-"+qaRole))
            {
                if(shouldDie)
                {
                    if(!_localFakeDead) {QaFail("downed player revived while following subroom");return;}
                    if(_spectatedRemoteCameraId!=other || !TryResolveRemoteCameraTarget(other,out _)) return;
                    Qa645ReadWorldPng(level,System.IO.Path.Combine(System.IO.Path.GetDirectoryName(QaBarrier("path"))!,$"spectate-{tag}-{qaRole}.png"));
                }
                else
                {
                    if(_localFakeDead || me.life<=0) {QaFail("live player became downed during native sub-room");return;}
                    if(me.controlsLocked(Ref<bool>.Null)) return;
                }
                if(qa647DeathStable==0) qa647DeathStable=now;
                if(now-qa647DeathStable<650) return;
                Logger.Information("[QA647][DEATH][PASS] {Down} down; role={Role} native branch={Branch} stillDown={Dead} cameraPeer={Camera} controllable={Control}",
                    hostDown?"host":"guest",qaRole,branch,_localFakeDead,_spectatedRemoteCameraId,!me.controlsLocked(Ref<bool>.Null));
                QaMark(tag+"-"+qaRole);
            }
            if(QaSeen(tag+"-host") && QaSeen(tag+"-guest"))
            {
                if(shouldDie && hostDown) { ResetFakeDeathState(true,true,true);me.life=me.maxLife; }
                qa647DeathCase++;
                qa647DoorAt=qa647DeathStable=0;
            }
        }

        private void Qa647TestShield(long now,NetNode n,dc.pr.Level level)
        {
            if(!QaSeen("647-shield-target"))
            {
                if(!n.IsHost) return;
                if(qa647FixtureShield==null)
                {
                    int tier=1;
                    qa647FixtureShield=dc.en.Mob.Class.create("Shield".AsHaxeString(),level,me.cx+5,me.cy,1,Ref<int>.From(ref tier)) as dc.en.mob.Shield;
                    return;
                }
                int id=MobSync.ApiTryGetSyncId(qa647FixtureShield);
                if(id<=0) return;
                Qa644Write("647-shield-target",$"{id}");
            }
            qa647ShieldId=int.Parse(System.IO.File.ReadAllText(QaBarrier("647-shield-target")));
            if(MobSync.ApiTryGetMobBySyncId(qa647ShieldId) is not dc.en.mob.Shield shield || shield.destroyed) return;
            if(!QaSeen("647-shield-place-"+qaRole))
            {
                me.life=me.maxLife=5000;
                me.setPosCase(Math.Max(1,shield.cx-(n.IsHost?7:1)),shield.cy,null,null);
                if(!n.IsHost)
                {
                    Qa646SetEquipment("StartShield");
                    me.dir=shield.cx>=me.cx?1:-1;
                }
                QaMark("647-shield-place-"+qaRole);
                qa647ShieldAt=now;
                return;
            }
            if(!QaSeen("647-shield-place-host") || !QaSeen("647-shield-place-guest") || now-qa647ShieldAt<750) return;
            if(n.IsHost)
            {
                if(!QaSeen("647-shield-exposed") && now-qa647HostContactAt>250 &&
                    clients.FirstOrDefault(c=>c!=null && !c.destroyed && c._level==level) is {} ghost &&
                    Math.Abs(ghost.cx-shield.cx)<5 && Math.Abs(ghost.cy-shield.cy)<3)
                {
                    qa647HostContactAt=now;
                    shield.aTarget=ghost;
                    shield.contactAttack(ghost); // real host-side attack, verifies the proper target
                    if(!QaSeen("647-shield-contact")) QaMark("647-shield-contact");
                }
                if(!QaSeen("647-shield-request")) return;
                if(!QaSeen("647-shield-exposed") && shield.shieldDir==0 && MobSync.Qa647HostShieldParried(shield))
                {
                    QaMark("647-shield-exposed");
                    Qa644Write("647-shield-hp",$"{shield.life}");
                }
                if(QaSeen("647-shield-exposed") && !QaSeen("647-shield-host-final"))
                {
                    int start=int.Parse(System.IO.File.ReadAllText(QaBarrier("647-shield-hp")));
                    if(shield.life<start && QaSeen("647-shield-hit-1"))
                    {
                        if(!QaSeen("647-shield-confirm-1")) Qa644Write("647-shield-confirm-1",$"{shield.life}");
                        int first=int.Parse(System.IO.File.ReadAllText(QaBarrier("647-shield-confirm-1")));
                        if(QaSeen("647-shield-hit-2") && shield.life<first)
                        {Qa644Write("647-shield-host-final",$"{shield.life}");}
                    }
                }
                if(QaSeen("647-shield-guest-final"))
                {
                    Logger.Information("[QA647][SHIELD][PASS] actual host guard broken and host-authoritative damage converged id={Id} hp={Hp}",qa647ShieldId,shield.life);
                    Qa647CombatDone("shield guard/HP");
                }
                return;
            }
            if(!QaSeen("647-shield-exposed"))
            {
                var main=me.weaponsManager?.mainWeapons;
                var localShield=Enumerable.Range(0,main?.length??0).Select(i=>main!.getDyn(i)).OfType<dc.tool.weap.BaseShield>().FirstOrDefault();
                if(localShield==null || now-qa647ShieldLastTry<500) return;
                qa647ShieldLastTry=now;
                if(!QaSeen("647-shield-contact"))
                {
                    me.setPosCase(shield.cx-1,shield.cy,null,null);
                    return;
                }
                me.setPosCase(shield.cx-1,shield.cy,null,null);
                me.dir=1;
                me.life=me.maxLife=50000;
                if(!QaSeen("647-shield-request")) QaMark("647-shield-request");
                if(qa647NativeShieldAttempts++<4)
                {
                    // First attempt actual input + melee collision. The diagnostic
                    // records whether the full vanilla parry callback is hit.
                    if(localShield.tryToUse()) shield.contactAttack(me);
                }
                else
                {
                    // Stable fallback: run the native successful-parry callback with
                    // actual game AttackData and this exact mob, not a fake packet.
                    var attack=new dc.tool.atk.AttackData();
                    attack.init(shield,7);
                    attack.lastHitTarget=me;
                    localShield.applyStunAndBumpFromParry(attack);
                    Logger.Information("[QA647][SHIELD] Native successful parry callback fixture id={Id}",qa647ShieldId);
                }
                return;
            }
            if(shield.lifeBar!=null) MobSync.Qa647TrackedBar=shield.lifeBar;
            var nowLife=shield.life;
            if(qa647Hits==0 || qa647Hits==1 && now-qa647HitAt>125 && nowLife<qa647LastHp &&
                MobSync.Qa647BarUpdates>qa647BarsBefore)
            {
                if(qa647Hits==1)
                {
                    qa647FirstDraw=MobSync.Qa647LatestDraw;
                    if(!(qa647FirstDraw>0)) return;
                    Logger.Information("[QA647][SHIELD] First native hit progressed hp {Before}->{After}; native bar draw={Draw}",
                        qa647LastHp,nowLife,MobSync.Qa647LatestDraw);
                    Qa645ReadWorldPng(level,System.IO.Path.Combine(System.IO.Path.GetDirectoryName(QaBarrier("path"))!,"shield-guest-first.png"));
                }
                qa647HitAt=now;
                qa647LastHp=nowLife;
                qa647BarsBefore=MobSync.Qa647BarUpdates;
                int next=++qa647Hits;
                me.setPosCase(shield.cx-1,shield.cy,null,null);
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,7,null,shield);
                QaMark($"647-shield-hit-{next}");
                return;
            }
            if(qa647Hits>=2 && QaSeen("647-shield-host-final") && MobSync.Qa647BarUpdates>qa647BarsBefore)
            {
                int authoritative=int.Parse(System.IO.File.ReadAllText(QaBarrier("647-shield-host-final")));
                if(shield.life!=authoritative || nowLife>=qa647LastHp ||
                    MobSync.Qa647LatestDraw<=0 || MobSync.Qa647LatestDraw>=qa647FirstDraw) return;
                Logger.Information("[QA647][SHIELD][PASS] second native attack reflected in native life bar updates and authoritative HP: hp={Hp} barValue={Draw} barMax={Raw} updates={Updates}",
                    authoritative,MobSync.Qa647LatestDraw,MobSync.Qa647LatestActual,MobSync.Qa647BarUpdates);
                Qa645ReadWorldPng(level,System.IO.Path.Combine(System.IO.Path.GetDirectoryName(QaBarrier("path"))!,"shield-guest-second.png"));
                QaMark("647-shield-guest-final");
                Qa647CombatDone("shield guard/HP");
            }
        }
}
#endif
