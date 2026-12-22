#if TOGETHER_QA
using dc.en;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private long qa6412Started,qa6412PersonalReadyAt,qa6412BarrierSeenAt,qa6412ActiveTicks,qa6412BlockedTicks,qa6412ActiveStart;
    private int qa6412FreezeX,qa6412FreezeY,qa6412FreezeHp,qa6412WorkEpoch;
    private long qa6412FreezeFromTicks;
    private string? qa6412OwnWeapon;
    private int qa6412OwnGold,qa6412OwnHp;
    private Level? qa6412OldLevel,qa6412FirstFrozenLevel;
    private Mob? qa6412DeadFixture;
    private int qa6412KillBase=-1,qa6412DeadFixtureId;
    private bool qa6412Injected,qa6412Warm;
    private static string Qa6412Case=>Environment.GetEnvironmentVariable("QA6412_CASE")??"layout";
    internal static bool Qa6412DeferNormalDoor(NetNode n,string source,string target)
    {
        if(n.IsHost || Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")!="barrier6412" || Qa6412Case!="doorwait" ||
            source!="PrisonRoof" || target!="T_Bridge" || IsRecoveryBarrierBlocking(n))return false;
        QaMark("6412-door-original-activation-deferred");
        return true;
    }
    private int qa6412RallySent,qa6412RallyReceived;
    private long qa6412RallyAt;
    private Level? qa6412RallyLevel;
    private dc.h2d.Interactive? qa6412RallyNativeButton;
    private dc.ui.pause.DefaultPause? qa6412NativePause;
    private bool qa6412RallyClicked;

    private void Qa6412RememberRallyNativeButton(dc.h2d.Interactive b)
    {
        if(Qa645Scenario=="rally6412")qa6412RallyNativeButton=b;
    }

    private void Qa6412RallyPanel(dc.ui.pause.DefaultPause ui)
    {
        if(Qa645Scenario!="rally6412" || ui.root==null || pauseOverlayRoot==null)return;
        Qa644Write("6412-rally-panel-"+qaRole,"actual native pause menu and co-op overlay active");
        if(Environment.GetEnvironmentVariable("QA6412_MENU_DRIVER")=="1" && !qa6412RallyClicked &&
            qa6412RallyNativeButton is {} button && QaSeen("6412-rally-panel-guest") && QaSeen("6412-rally-panel-host"))
        {
            qa6412RallyClicked=true;
            button.onClick?.Invoke(null!);
            button.onClick?.Invoke(null!); // ordinary repeat click must respect the cooldown.
            QaMark("6412-rally-native-click-"+qaRole);
        }
    }

    private void Qa6412RallyNotice(NetNode n,int sender,string map,int branch,string text)
    {
        if(Qa645Scenario!="rally6412")return;
        if(sender==n.id)qa6412RallySent++;else qa6412RallyReceived++;
        qa6412RallyAt=Environment.TickCount64;
        Qa644Write("6412-rally-notice-"+qaRole+"-"+sender,$"authored id={sender}, rendered HUD notice for {map}/{branch}: {text}");
    }

    private void Qa6412RallyProof(long now)
    {
        if(qaStep<3 || QaSeen("failed") || QaSeen("6412-finished-"+qaRole))return;
        if(!Qa644Ready(false) || me?._level is not {} level || _net is not {} n || Area!="PrisonStart")return;
        qa6412RallyLevel??=level;
        Qa644Write("6412-rally-ready-"+qaRole,$"{Environment.ProcessId}|{CurrentNativeWorld(level).Summary()}");
        if(Environment.GetEnvironmentVariable("QA6412_MENU_DRIVER")=="1" && qa6412NativePause==null &&
            QaSeen("6412-rally-ready-guest") && QaSeen("6412-rally-ready-host"))
            qa6412NativePause=new dc.ui.pause.DefaultPause();
        if(qa6412RallySent>1 || qa6412RallyReceived>1){QaFail("6412 duplicate rally label");return;}
        if(qa6412RallySent!=1 || qa6412RallyReceived!=1 || now-qa6412RallyAt<1400 || !QaSeen("6412-rally-panel-"+qaRole))return;
        if(level!=qa6412RallyLevel || following!=0){QaFail("6412 rally moved the recipient");return;}
        QaMark("6412-finished-"+qaRole);
        Logger.Information("[QA6412] Native pause-menu rally applied once to both correct HUDs without travel; role={Role}",qaRole);
        Logger.Information("[QA6] Complete");
    }

    private void Qa6412ObserveLevelTick(Level level,bool blocked)
    {
        if(Qa645Scenario!="barrier6412" || level!=me?._level)return;
        if(blocked && IsRecoveryBarrierBlocking(_net))qa6412BlockedTicks++;
        if(!blocked)qa6412ActiveTicks++;
    }

    private bool Qa6412PreventCheckpoint()
    {
        if(Qa645Scenario!="barrier6412" || Qa6412Case!="timeout")return false;
        QaMark("6412-intentional-local-restore-refusal");
        return true;
    }

    private bool Dispatch6412(long now)
    {
        if(Qa645Scenario=="rally6412"){Qa6412RallyProof(now);return true;}
        if(Qa645Scenario is not ("barrier6412" or "audit6412"))return false;
        if(qaStep<3 || QaSeen("failed") || QaSeen("6412-finished-"+qaRole))return true;
        long epoch=hostBarrier?.Gate.Ticket.Epoch ?? guestBarrier?.Ticket.Epoch ?? 0;
        if(epoch>0 && me?._level is {} frozen)
        {
            if(qa6412WorkEpoch!=epoch)
            {
                qa6412WorkEpoch=(int)epoch;
                qa6412BarrierSeenAt=now;
                qa6412FirstFrozenLevel=frozen;
                qa6412FreezeX=me.cx;qa6412FreezeY=me.cy;qa6412FreezeHp=me.life;
                qa6412FreezeFromTicks=qa6412BlockedTicks;
                qa6412ActiveStart=qa6412ActiveTicks;
                Qa644Write("6412-private-at-barrier-"+qaRole,$"gear={Qa646Inventory()} gold={frozen.game.data.money} nativeHp={me.life}/{me.maxLife}");
            }
            if(frozen==qa6412FirstFrozenLevel && now-qa6412BarrierSeenAt>=420 &&
                qa6412BlockedTicks-qa6412FreezeFromTicks>=14 && qa6412ActiveTicks==qa6412ActiveStart &&
                me.cx==qa6412FreezeX && me.cy==qa6412FreezeY && me.life==qa6412FreezeHp)
            {
                Qa644Write("6412-frozen-"+qaRole,
                    $"ticket={epoch} boot still running after {now-qa6412BarrierSeenAt}ms; skipped native level updates={qa6412BlockedTicks-qa6412FreezeFromTicks}; hero position and HP unchanged");
            }
        }
        if(Qa6412Case=="doorwait" && qa6412Warm && QaSeen("6412-private-guest") && QaSeen("6412-private-host") &&
            _net is {} doorNet && me?._level is {} doorLevel)
        {
            if(doorNet.IsHost && Area=="PrisonRoof" && qa6412WorkEpoch==0)
                Qa648NaturalPath(now,doorLevel,true,"T_Bridge");
            if(Area=="T_Bridge" && qa6412WorkEpoch>0 && QaSeen("6412-door-original-activation-deferred") &&
                !IsRecoveryBarrierBlocking(doorNet) && MayMergeNativeWorld(doorNet) &&
                qa6412ActiveTicks>qa6412ActiveStart+65 && Qa644Ready(false))
            {
                Qa644Write("6412-door-recovered-"+qaRole,CurrentNativeWorld(doorLevel).Summary());
                QaMark("6412-finished-"+qaRole);Logger.Information("[QA6] Complete");
            }
            if(qa6412Started!=0 && now-qa6412Started>100000)QaFail("6412 committed-door recovery timed out: " + Area);
            return true;
        }
        if(Qa6412Case=="timeout" && Qa645Scenario=="barrier6412")
        {
            if(qaRole=="guest" && qa6412Injected && dc.pr.TitleScreen.Class.ME!=null && _net?.IsAlive!=true)
            {
                Qa644Write("6412-timeout-guest","guest actually at the original title after refusing to adopt the checkpoint");
                QaMark("6412-finished-guest");Logger.Information("[QA6] Complete");return true;
            }
            if(qaRole=="host" && qa6412WorkEpoch>0 && hostBarrier==null && qa6412ActiveTicks>qa6412ActiveStart+75 &&
                QaSeen("6412-timeout-guest") && me is {} remaining && !remaining.controlsLocked(Ref<bool>.Null) && CheckQa6412Own())
            {
                Qa644Write("6412-timeout-host","same host level, local personal items and HP intact; native level and control resumed");
                QaMark("6412-finished-host");Logger.Information("[QA6] Complete");return true;
            }
        }
        if(!Qa644Ready(false) || me?._level is not {} level || _net is not {} n)return true;
        if(qa6412Started==0)qa6412Started=now;
        if(now-qa6412Started>95000){QaFail($"6412 timeout role={qaRole} map={Area} injected={qa6412Injected} epoch={qa6412WorkEpoch} ticket={epoch}");return true;}
        if(!qa6412Warm)
        {
            // Let the normal join-profile restore finish first. Otherwise the
            // fixture writes its gear one callback before the genuine old profile
            // arrives, and mistakenly blames the later recovery for that change.
            if(!n.IsHost && !personalRestored)return true;
            if(Qa645Scenario=="barrier6412" && (Area!="PrisonRoof" || ComputeCanonicalBranchToken(level)!=0))return true;
            if(Qa645Scenario=="audit6412" && Area!="PrisonStart")return true;
            qa6412OwnWeapon=n.IsHost?"StartSword":"StartShield";
            qa6412OwnGold=n.IsHost?143:271;
            qa6412OwnHp=n.IsHost?87:73;
            Qa646SetEquipment(qa6412OwnWeapon);
            me.maxLife=150;
            me.life=qa6412OwnHp;
            level.game.data.money=qa6412OwnGold;
            me.hudSetMoney(qa6412OwnGold);
            qa6412Warm=true;
            qa6412PersonalReadyAt=now;
            Qa644Write("6412-private-"+qaRole,$"loadout={Qa646Inventory()} gold={level.game.data.money} HP={me.life}");
        }

        if(Qa645Scenario=="audit6412")
        {
            if(!QaSeen("6412-private-guest") || !QaSeen("6412-private-host"))return true;
            if(!Qa648NaturalPath(now,level,n.IsHost,"PrisonRoof"))return true;
            if(qa6412OwnWeapon==null || !me.hasWeaponEquipped(qa6412OwnWeapon.AsHaxeString())){QaFail("6412 personal equipment crossed over");return true;}
            if(!QaSeen("6412-generated-PrisonCourtyard-"+qaRole) || !QaSeen("6412-generated-PrisonRoof-"+qaRole))return true;
            QaMark("6412-finished-"+qaRole);Logger.Information("[QA6] Complete");return true;
        }

        if(!QaSeen("6412-private-guest") || !QaSeen("6412-private-host") || now-qa6412PersonalReadyAt<1500)return true;
        if(!qa6412Injected && !IsRecoveryBarrierBlocking(n) && qa6412WorkEpoch==0 && !CheckQa6412Own())
        {
            QaFail($"6412 fixture personal values changed before recovery: {Qa646Inventory()} gold={level.game.data.money} HP={me.life}");
            return true;
        }
        if(Qa6412Case=="runkill" && !Check6412DeathBeforeRecovery(n,level))return true;
        if(!n.IsHost && !qa6412Injected)
        {
            qa6412Injected=true;
            qa6412OldLevel=level;
            var original=CurrentNativeWorld(level);
            if(Qa6412Case=="layout")
            {
                var room=Enumerable.Range(0,level.map.rooms.length)
                    .Select(i=>level.map.rooms.getDyn(i)).OfType<dc.level.Room>()
                    .Where(r=>r.tplName!=null && r.rType!=null && r.wid>3)
                    .OrderByDescending(r=>System.Math.Abs(r.x-me.cx)).First();
                var template=Enumerable.Range(0,level.map.rooms.length)
                    .Select(i=>level.map.rooms.getDyn(i)).OfType<dc.level.Room>()
                    .First(r=>r.tplName!=null && r.tplName.ToString()!=room.tplName.ToString()).tplName;
                room.tplName=template;
                s_worldMapStamps.Remove(level.map);
            }
            else if(Qa6412Case is "run" or "runkill")level.game.data.gameSeed=883844;
            else level.map.seed=619024;
            var differing=CurrentNativeWorld(level);
            Qa644Write("6412-injected",original.Summary()+" => "+differing.Summary());
            Logger.Information("[QA6412] Local-only native fixture difference kind={Kind} old={Before} changed={After}",
                Qa6412Case,original.Summary(),differing.Summary());
            return true;
        }

        if(Qa6412Case=="timeout" || qa6412WorkEpoch==0 || IsRecoveryBarrierBlocking(n) ||
            !MayMergeNativeWorld(n) || qa6412ActiveTicks<=qa6412ActiveStart+65 || Area!="PrisonRoof" ||
            !QaSeen("6412-frozen-guest") || !QaSeen("6412-frozen-host") ||
            !n.IsHost && (level==qa6412OldLevel || following!=0))return true;
        if(!CheckQa6412Own()){QaFail($"6412 per-player state lost across recovery: gear={Qa646Inventory()} gold={level.game.data.money}/{qa6412OwnGold} HP={me.life}/{qa6412OwnHp}");return true;}
        if(Qa6412Case=="runkill")
        {
            int expected=qa6412KillBase+(n.IsHost?1:0);
            if(qa6412DeadFixtureId<=0 || level.game.data.killCount!=expected ||
                MobSync.ApiTryGetMobBySyncId(qa6412DeadFixtureId) is {destroyed:false,life:>0})
            {QaFail($"6412 old kill replayed or mob resurrected; native counter {level.game.data.killCount}/{expected} id={qa6412DeadFixtureId}");return true;}
            Qa644Write("6412-death-preserved-"+qaRole,$"prior real dead mob id={qa6412DeadFixtureId} not alive; native personal kill count stayed {expected}");
        }
        Qa644Write("6412-native-resume-"+qaRole,
            $"world {CurrentNativeWorld(level).Summary()}; active native frames resumed; exact personal HP={me.life}, gold={level.game.data.money}, gear={Qa646Inventory()}");
        QaMark("6412-finished-"+qaRole);
        Logger.Information("[QA6412] Native level and owner data verified after barrier, role={Role}",qaRole);
        Logger.Information("[QA6] Complete");
        return true;
    }

    private bool Check6412DeathBeforeRecovery(NetNode n,Level level)
    {
        if(qa6412KillBase<0)qa6412KillBase=level.game.data.killCount;
        if(QaSeen("6412-native-death-guest") && QaSeen("6412-native-death-host"))return true;
        if(n.IsHost && !QaSeen("6412-kill-id"))
        {
            if(qa6412DeadFixture==null)
            {
                int tier=1;
                qa6412DeadFixture=Mob.Class.create("Zombie".AsHaxeString(),level,me.cx+4,me.cy,1,Ref<int>.From(ref tier));
                return false;
            }
            int id=MobSync.ApiTryGetSyncId(qa6412DeadFixture);
            if(id>0)Qa644Write("6412-kill-id",id.ToString());
        }
        if(!QaSeen("6412-kill-id"))return false;
        qa6412DeadFixtureId=int.Parse(System.IO.File.ReadAllText(QaBarrier("6412-kill-id")));
        qa6412DeadFixture??=MobSync.ApiTryGetMobBySyncId(qa6412DeadFixtureId);
        if(qa6412DeadFixture is not {} mob)return false;
        if(!mob.destroyed && mob.life>0)
        {
            QaMark("6412-kill-alive-"+qaRole);
            if(n.IsHost && QaSeen("6412-kill-alive-guest") && !QaSeen("6412-kill-native-strike"))
            {
                var initial=(me.cx,me.cy);
                me.setPosPixel((mob.cx+mob.xr)*24-17,(mob.cy+mob.yr)*24);
                me.dir=1;
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,mob.life+100,null,mob);
                me.setPosCase(initial.cx,initial.cy,null,null);
                QaMark("6412-kill-native-strike");
            }
            return false;
        }
        int expected=qa6412KillBase+(n.IsHost?1:0);
        if(level.game.data.killCount==expected)
            Qa644Write("6412-native-death-"+qaRole,$"id={qa6412DeadFixtureId} went through a native kill before pause; this player's counter {qa6412KillBase}->{level.game.data.killCount}");
        return false;
    }

    private bool CheckQa6412Own()=>qa6412OwnWeapon!=null && me.life==qa6412OwnHp &&
        me._level.game.data.money==qa6412OwnGold && me.hasWeaponEquipped(qa6412OwnWeapon.AsHaxeString());

    private void Qa6412CaptureGenerator(Level level,string role)
    {
        if(Qa645Scenario!="audit6412" || level.map?.id?.ToString() is not ("PrisonCourtyard" or "PrisonRoof") ||
            level.isSubLevel || !qa6412Warm)return;
        var raw=Qa648Entities(level).OfType<Mob>().Where(m=>!m.destroyed)
            .Select(m=>$"{m.GetType().Name}:{m.cx},{m.cy}").OrderBy(s=>s,StringComparer.Ordinal).ToArray();
        var title=CurrentNativeWorld(level).Summary();
        Qa644Write("6412-generated-"+level.map.id+"-"+role,
            title+"\nlocalEquipment="+qa6412OwnWeapon+"\ncount="+raw.Length+"\n"+string.Join("\n",raw));
    }
}
#endif
