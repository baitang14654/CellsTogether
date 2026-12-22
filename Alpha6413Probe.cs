#if TOGETHER_QA
using dc;
using dc.en;
using dc.pr;
using dc.ui;
using dc.en.inter;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Net;
using Math=System.Math;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private bool Qa6413 => Qa645Scenario is "resume6413" or "combat6413" or "scope6413" or "manual6413" or "boss651" or "travel651" or "guest652";
    private int qa6413Stage,qa6413Visit;
    private long qa6413Since,qa6413At,qa6413Sample;
    private SaveChoice? qa6413Choice;
    private static bool Qa6413BossSave=>Environment.GetEnvironmentVariable("QA6413_USE_BOSS_SAVE")=="1";
    private static bool Qa6413Elite=>Environment.GetEnvironmentVariable("QA6413_ELITE")=="1";
    private int Qa6413Slot=>Qa645Scenario=="guest652"?2:(Qa645Scenario=="combat6413" || Qa645Scenario=="boss651" && Qa6413BossSave)?(qaRole=="host"?
        (Qa6413BossSave?(int.TryParse(Environment.GetEnvironmentVariable("QA6413_FIXTURE_SLOT"),out var index)?index:2):1):3):(qaRole=="host"?4:2);
    private void Prepare6413Proof(string dir)
    {
        if(!Qa6413)return;
        if(Qa645Scenario=="guest652")Prepare652(dir);
        bool resume=Qa645Scenario is "resume6413" or "scope6413";
        if(resume && qaRole=="host")
        {
            string src=Path.GetFullPath("Together/QA6/alpha6413-user-20261217-0908/private-original/save/MSave");
            if(!Directory.Exists(src) || !dir.Contains("QA6",StringComparison.Ordinal)) throw new InvalidOperationException("Missing isolated 6413 evidence");
            var dst=Path.Combine(dir,"MSave");Directory.CreateDirectory(dst);
            foreach(string p in Directory.GetFiles(src))
                if(Path.GetFileName(p).Contains("_4.",StringComparison.Ordinal) || Path.GetFileName(p).StartsWith("layout_4_",StringComparison.Ordinal))
                    File.Copy(p,Path.Combine(dst,Path.GetFileName(p)));
        }
        if((Qa645Scenario is "combat6413" or "boss651") && Qa6413BossSave && qaRole=="host")
        {
            var configured=Environment.GetEnvironmentVariable("QA6413_FIXTURE")??"a6411-threat-boss-d";
            if(!System.Text.RegularExpressions.Regex.IsMatch(configured,"^a[0-9a-z-]+$"))throw new InvalidOperationException("Unsafe fixture");
            var src=Path.GetFullPath($"Together/QA6/{configured}/host/MSave");
            var dst=Path.Combine(dir,"MSave");Directory.CreateDirectory(dst);
            foreach(string p in Directory.GetFiles(src))File.Copy(p,Path.Combine(dst,Path.GetFileName(p)));
        }
        if(resume && qaRole=="guest")
        {
            Qa646WriteNative(Qa646Person("TeleportKey",5,true),$"MSave/user_{Qa6413Slot}.dat");
            Qa646WriteNative(Qa646Person("WallJumpKey",4,true),$"user_{Qa6413Slot}.dat");
            Qa644Write("6413-personal-baseline",Qa645FileHash($"MSave/user_{Qa6413Slot}.dat")+":"+Qa645FileHash($"user_{Qa6413Slot}.dat"));
        }
        if(Qa645Scenario=="combat6413")Install6413CombatWitness();
        if(Qa645Scenario=="boss651")
        {
            if(Environment.GetEnvironmentVariable("QA651_RUSH_PREREQUISITE_FIXTURE") is {} fixture &&
                System.Text.RegularExpressions.Regex.IsMatch(fixture,"^a651-boss-R[0-9]+$") &&
                dir.Contains("QA6",StringComparison.Ordinal))
            {
                string src=Path.GetFullPath($"Together/QA6/{fixture}/{qaRole}/practice-rush-profile.dat");
                var raw=System.IO.File.ReadAllBytes(src);
                if(!SaveIdentity.IsNative(raw))throw new InvalidDataException("QA native Rush profile unavailable");
                var dst=Path.Combine(dir,"MSave");
                Directory.CreateDirectory(dst);
                System.IO.File.WriteAllBytes(Path.Combine(dst,$"user_{Qa6413Slot}.dat"),raw);
                Logger.Information("[QA651][RUSH] Starts a fresh native map using the prepared isolated profile; role={Role} slot={Slot}",qaRole,Qa6413Slot);
            }
            else if(Environment.GetEnvironmentVariable("QA651_SETUP_ROUTE")=="1")
            {
                if(!dir.Contains("QA6",StringComparison.Ordinal))throw new InvalidOperationException("651 fixture is not isolated");
                var profile=Qa646Person("HomKey",0,true);
                SetupPlaythroughLobbyUser(profile);
                Qa646WriteNative(profile,$"MSave/user_{Qa6413Slot}.dat");
                Logger.Information("[QA651] Fresh isolated native slot {Slot} with {Cells} cells: {Role}",Qa6413Slot,profile.br_numActivated(),qaRole);
            }
            Install651Witness();
        }
        Qa6413InstallRenderWitness();
        Hook__SaveChoice.__constructor__ += (orig,self,screen) =>
        {
            orig(self,screen);
            if(LobbySession._multiplayerSaveMenuKind==LobbySession.MultiplayerSaveMenuKind.MultiplayerSlots)
                qa6413Choice=self;
        };
        dc.Hook_Main.getGame+=(orig,main,mode)=>
        {
            Logger.Information("[QA6413] Native getGame called role={Role} mode={Mode} soloCursor={Cursor} selected={Selected}",
                qaRole,mode.GetType().Name,main.options?.curSlot,LobbySession.ResolveSaveSlotNumber(null));
            var g=orig(main,mode);
            Logger.Information("[QA6413] Native getGame result role={Role} mode={Mode} map={Map} seed={Seed}",
                qaRole,mode.GetType().Name,g?.curLevel?.map?.id,g?.data?.gameSeed);
            return g;
        };
    }
    private bool Dispatch6413(long now)
    {
        if(!Qa6413)return false;
        if(QaSeen("failed") || QaSeen("6413-finished-"+qaRole))return true;
        if(qa6413Since==0)qa6413Since=now;
        if(now-qa6413Since>(Qa645Scenario=="boss651"?1500000:165000)){QaFail($"6413 test expired: {qaRole},stage={qa6413Stage},visit={qa6413Visit},area={Area}");return true;}
        if(Qa645Scenario=="resume6413" && qa6413Stage==5 && qa6413Visit==0 &&
           QaSeen("6413-return-started-host") && TitleScreen.Class.ME is {destroyed:false})
        {
            // The room closure may return the client through the real automatic exit
            // before the fixture can request its own exit. Count either native path.
            qa6413Stage=6;qa6413At=now;
        }
        if(qa6413Stage==6)
        {
            if(TitleScreen.Class.ME==null || now-qa6413At<2200)return true;
            if(_net?.IsAlive==true)
            {
                StopNetworkFromMenu(); // native lobby's Disconnect; matches the user returning to lobby
                qa6413At=now;
                return true;
            }
            Qa644Write("6413-back-to-title-"+qaRole,$"real native title after first ClockTower; process {Environment.ProcessId}");
            if(!QaSeen("6413-back-to-title-host") || !QaSeen("6413-back-to-title-guest"))return true;
            qa6413Choice=null;qa6413Visit=1;qa6413Stage=0;qa6413At=now;
            return true;
        }
        if(qa6413Stage==0)
        {
            if(now-qaStart<2500 || TitleScreen.Class.ME is not {} title)return true;
            // Force the actual native single-player cursor away from the co-op row to expose
            // any LoadSave path that accidentally reads the cursor or cached title owner.
            LobbySession.SetCurrentSaveSlot(0);
            LobbySession._menuTransport=LobbySession.ConnectionTransport.Lan;
            LobbySession._mpIp="127.0.0.1"; LobbySession._mpPort=32451;
            if(qaRole=="host"){ StartHostWithEndpoint(new IPEndPoint(IPAddress.Loopback,32451)); LobbySession.ShowHostStatusMenu(title); }
            else {StartClientFromMenu("127.0.0.1",32451); LobbySession.ShowClientWaitingMenu(title);}
            qa6413Stage=1;qa6413At=now;
            return true;
        }
        if(qa6413Stage==1)
        {
            if(_net is not {IsAlive:true,id:>0} || TitleScreen.Class.ME is not {} t || now-qa6413At<1300)return true;
            LobbySession.OpenMultiplayerSlotMenu(t);
            qa6413Stage=2;qa6413At=now;
            return true;
        }
        if(qa6413Stage==2)
        {
            if(qa6413Choice is not {} c || c.saves is not {} all)return true;
            int row=0;
            for(;row<all.length;row++)if(all.array[row] is SaveWindow w && w.si?.index==Qa6413Slot)break;
            if(row>=all.length)row=Qa6413Slot;
            if(row>=all.length){QaFail("6413 native slot unavailable");return true;}
            bool force=true;c.select(row,Ref<bool>.From(ref force));
            if(!LobbySession.TryGetSelectedSaveSlot(c,out int slot) || slot!=Qa6413Slot)
            {QaFail("6413 selected an incorrect native slot");return true;}
            c.onValidate();
            if(LobbySession.ResolveSaveSlotNumber(null)!=slot){QaFail("6413 native lobby slot lost");return true;}
            Logger.Information("[QA6413] Selected actual native co-op index={Slot} display={Ui} role={Role}",slot,slot+1,qaRole);
            qa6413Stage=3;qa6413At=now;
            return true;
        }
        if(qa6413Stage==3)
        {
            if(TitleScreen.Class.ME is not {} t || now-qa6413At<1200)return true;
            if(LobbySession._multiplayerSaveMenuKind!=LobbySession.MultiplayerSaveMenuKind.None)
            {
                if(qa6413Choice is {destroyed:false} c)c.onCancel();else t.onLeavingSaveMenu();
                qa6413At=now;return true;
            }
            LobbySession.SetLocalReady(true,sendToRemote:true,refreshMenu:true);
            qa6413Stage=4;qa6413At=now;
            return true;
        }
        if(qa6413Stage==4)
        {
            if(now-qa6413At<1500)return true;
            if(qaRole=="host")
            {
                if(TitleScreen.Class.ME is not {} t || !LobbySession.AllPlayersReady() || NetNode.ConnectedClientCount!=1)return true;
                if(Qa645Scenario is ("manual6413" or "travel651") || Qa645Scenario is ("combat6413" or "boss651") && !Qa6413BossSave)
                    LobbySession.StartHostRunNormalMode(t);
                else
                {
                    if(!LobbySession.CanHostStartContinue(out string reason)){QaFail("6413 native Continue not ready: "+reason);return true;}
                    LobbySession.ContinueHostRun(t);
                }
            }
            qa6413Stage=5;qa6413At=now;qaStep=3;
            return true;
        }
        if(Qa645Scenario=="combat6413") {if(qa6413ManualPhase>=5)Qa6413Manual(now);else Qa6413Combat(now);return true;}
        if(Qa645Scenario=="scope6413") { Qa6413Scope(now);return true; }
        if(Qa645Scenario=="boss651") { Qa651Tick(now);return true; }
        if(Qa645Scenario=="travel651") { Qa651UiTick(now);return true; }
        if(Qa645Scenario=="guest652"){Qa652Tick(now);return true;}
        if(Qa645Scenario=="manual6413") { Qa6413Manual(now);return true; }
        if(!Qa644Ready(false) || me?._level is not {} level || Area!="ClockTower")return true;
        if(now-qa6413Sample<1500)return true;
        qa6413Sample=now;
        var wit=CurrentNativeWorld(level);
        var actors=Qa648Entities(level).OfType<Mob>().Where(m=>m.life>0 && m.spr!=null).ToArray();
        if(wit.Run!=917429 || wit.Seed!=917440 || actors.Length<20) return true;
        var real=actors.Where(m=>MobSync.ApiTryGetSyncId(m)>0).ToArray();
        var sig=string.Join(",",real.Select(m=>$"{MobSync.ApiTryGetSyncId(m)}:{m.GetType().Name}").OrderBy(s=>s,StringComparer.Ordinal));
        Qa644Write($"6413-resumed-{qa6413Visit}-{qaRole}",$"{wit.Summary()}|{real.Length}|{sig}|unboundNative={actors.Length-real.Length}");
        if(qaRole=="guest" && File.ReadAllText(QaBarrier("6413-personal-baseline"))!=Qa645FileHash($"MSave/user_{Qa6413Slot}.dat")+":"+Qa645FileHash($"user_{Qa6413Slot}.dat"))
        {QaFail("6413 guest private saves mutated");return true;}
        if(!QaSeen($"6413-resumed-{qa6413Visit}-host") || !QaSeen($"6413-resumed-{qa6413Visit}-guest"))return true;
        if(qa6413Visit==0)
        {
            if(qaRole=="host" || QaSeen("6413-return-started-host"))
            {
                if(now-qa6413At<18500)return true;
                if(qaRole=="host") { _=Main.Class.ME.writeSave();QaMark("6413-return-started-host"); }
                qa6413Stage=6;qa6413At=now;LobbySession.ForceExitToMainMenu();
            }
            return true;
        }
        if(now-qa6413At<15000)return true;
        var wanted=qa6413Target??=real.OfType<dc.en.mob.Ninja>().FirstOrDefault();
        if(wanted!=null && !QaSeen("6413-gpu-resumed-1-"+qaRole))
        {
            if(!QaSeen("6413-resume-camera-"+qaRole))
            {
                me.setPosCase(wanted.cx+2,wanted.cy,null,null);
                QaMark("6413-resume-camera-"+qaRole);
            }
            qa6413FrameTag="resumed-1";
            return true;
        }
        Logger.Information("[QA6413] Native ClockTower Continued role={Role} {World} nativeMobCount={Count}",qaRole,wit.Summary(),actors.Length);
        QaMark("6413-finished-"+qaRole);Logger.Information("[QA6] Complete");
        return true;
    }

    private long qa6413CombatAt,qa6413PlacedAt,qa6413LastPosition,qa6413LastSample,qa6413ScopeDoorAt;
    private bool qa6413Wake;
    private Mob? qa6413Target;
    private ZDoor? qa6413Door;
    private int qa6413Draws,qa6413FrameDrawStart,qa6413RoleStage,qa6413PrevHP=-1,qa6413DoorsTried,qa6413PhaseAttacks,qa6413ScopeHits;
    private long qa6413PhaseHitAt,qa6413ActionAt,qa6413RearAt;
    private int qa6413RearDirection,qa6413RearHP,qa6413RearCount;
    private double qa6413RearStartX;
    private string Qa6413Rear
    {
        get
        {
            string configured=Environment.GetEnvironmentVariable("QA6413_REAR")??"";
            return configured!="both"?configured:QaSeen("6413-combat-native-down")?"roll":"stationary";
        }
    }
    private bool qa6413DodgeArmed;
    internal static void Qa6413GuestIntent(Mob m,string skill,int target,int direction)
    {
        if(Instance is not {} v || v.Qa645Scenario!="combat6413" || v.qa6413Target!=m ||
           v.qaRole!="guest" || direction==0 || v.Qa6413Rear=="")return;
        if(!skill.EndsWith(":cc",StringComparison.Ordinal) && !skill.EndsWith(":attack",StringComparison.Ordinal) &&
           !skill.EndsWith(":dash",StringComparison.Ordinal))return;
        double offset=(me.cx+me.xr-m.cx-m.xr)*direction;
        if(skill.StartsWith("@oldprep:",StringComparison.Ordinal))
        {
            v.qa6413RearHP=me.life;
            v.qa6413RearAt=Environment.TickCount64;v.qa6413RearDirection=direction;
            v.qa6413RearStartX=offset;
            v.qa6413DodgeArmed=v.Qa6413Rear=="roll" && target==2 && offset>0.20;
        }
        else if(v.qa6413RearAt!=0 && Environment.TickCount64-v.qa6413RearAt<1600)
        {
            v.Logger.Information("[QA6413][REAR] {Mode} {Mob} {Skill} aimPeer={Peer} atPrep={Before:F2} atExecute={After:F2} committedDir={Dir} pointLife={Past}/{Now} executed={Count}",
               v.Qa6413Rear,m.GetType().Name,skill,target,v.qa6413RearStartX,offset,v.qa6413RearDirection,v.qa6413RearHP,me.life,++v.qa6413RearCount);
            v.qa6413FrameTag="rear-"+v.qa6413RearCount;
        }
    }
    private readonly HashSet<int> qa6413DoorTried=[];
    private string qa6413FrameTag="";
    private readonly Dictionary<string,int> qa6413Effects=new(StringComparer.Ordinal);

    private dc.h2d.Interactive? qa6413RecoveryButton;
    private dc.ui.pause.DefaultPause? qa6413NativePause;
    private bool qa6413RecoveryDisabled;
    private dc.ui.pause.DefaultPause? qa6413BarrierPause;
    private long qa6413BarrierPauseAt;
    private int qa6413ManualPhase;
    private long qa6413SoloStarted;
    private void Qa6413SoloPauseWitness(dc.ui.pause.DefaultPause ui)
    {
        if(Qa6413 && qa6413ManualPhase==6 && _net?.IsAlive!=true && ui.root?.getScene()!=null)
            QaMark("6413-esc-solo-no-recovery-"+qaRole);
    }

    private long qa6413ManualSince,qa6413ManualPeerSeen,qa6413ManualClicks;
    private Level? qa6413ManualFirst,qa6413ManualNew;
    private int qa6413AliveHp;
    private string qa6413ActorGear="";
    private void Qa6413RememberRecoveryButton(dc.h2d.Interactive b,bool disabled)
    {
        if(Qa645Scenario is not ("manual6413" or "guest652"))return;
        qa6413RecoveryButton=b;qa6413RecoveryDisabled=disabled;
        var sc=b.getScene();
        var p=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null);
        p.x=p.y=0;
        b.localToGlobal(p);
        if(sc!=null && Math.Abs(sc.width-p.x-126-14)<5 && Math.Abs(p.y-14)<5)
            Qa644Write("6413-esc-anchor-"+qaRole,$"right={sc.width-(p.x+126):F1},top={p.y:F1},viewWidth={sc.width},disabled={disabled}");
        if(disabled && ManualRecoveryInProgress(_net))QaMark("6413-esc-disabled-"+qaRole);
    }

    private void Qa6413Manual(long now)
    {
        if(qa6413ManualPhase==4)
        {
            if(!QaSeen("6413-manual-passed-host") || !QaSeen("6413-manual-passed-guest"))return;
            qa6413ManualPhase=5;
            LobbySession.ForceExitToMainMenu();
            return;
        }
        if(qa6413ManualPhase==5)
        {
            if(TitleScreen.Class.ME is not {destroyed:false} || Main.Class.ME is not {} main)return;
            if(_net?.IsAlive==true){StopNetworkFromMenu();return;}
            main.launchGame(new LaunchMode.NewGame(false,false),null,0.8);
            qa6413ManualPhase=6;qa6413SoloStarted=now;qa6413NativePause=null;
            return;
        }
        if(qa6413ManualPhase==6)
        {
            if(QaSeen("6413-esc-solo-no-recovery-"+qaRole))
            {
                if(qa6413NativePause!=null)qa6413NativePause.shouldClose=true;
                QaMark("6413-finished-"+qaRole);Logger.Information("[QA6] Complete");return;
            }
            if(now-qa6413SoloStarted>=3700 && Game.Class.ME?.hero?._level is {destroyed:false,map:{} nativeMap} &&
               nativeMap.id.ToString()=="PrisonStart" && _net?.IsAlive!=true)
            {
                qa6413NativePause??=new dc.ui.pause.DefaultPause();
                if(qa6413NativePause?.root?.getScene() is {} && pauseOverlayRoot==null)
                    QaMark("6413-esc-solo-no-recovery-"+qaRole);
            }
            return;
        }
        if(_net is not {IsAlive:true} n || me?._level is not {} level || Area!="PrisonStart")return;
        qa6413ManualSince=qa6413ManualSince==0?now:qa6413ManualSince;
        bool requester=Environment.GetEnvironmentVariable("QA6413_MANUAL_HOST")=="1"?n.IsHost:!n.IsHost;
        if(qa6413ManualPhase==0)
        {
            if(!Qa644Ready(false) || (!n.IsHost&&!personalRestored))return;
            qa6413ManualPhase=1;
            qa6413ManualFirst=level;
            Qa646SetEquipment(n.IsHost?"StartSword":"StartShield");
            level.game.data.money=n.IsHost?146:271;
            qa6413AliveHp=me.life=n.IsHost?85:73;
            qa6413ActorGear=Qa646Inventory();
            QaMark("6413-manual-armed-"+qaRole);
            return;
        }
        if(qa6413ManualPhase==1)
        {
            if(!QaSeen("6413-manual-armed-host") || !QaSeen("6413-manual-armed-guest"))return;
            if(qa6413NativePause==null)
            {
                qa6413NativePause=new dc.ui.pause.DefaultPause();
                qa6413ManualPeerSeen=now;
                Qa644Write("6413-window-esc-"+qaRole,Environment.ProcessId.ToString());
                return;
            }
            if(now-qa6413ManualPeerSeen<3300 || qa6413RecoveryButton==null)return;
            // The role not requesting closes its own menu normally so neither input
            // nor a deliberately paused teammate can stall the authority proof.
            if(!requester)
            {
                qa6413NativePause.shouldClose=true;qa6413ManualPhase=2;
                QaMark("6413-manual-other-closed");return;
            }
            if(!QaSeen("6413-manual-other-closed") || qa6413RecoveryDisabled)return;
            var button=qa6413RecoveryButton;
            button.onClick?.Invoke(null!);
            button.onClick?.Invoke(null!);
            qa6413ManualClicks=now;
            qa6413ManualPhase=2;
            QaMark("6413-manual-native-click-"+qaRole);
            return;
        }
        if(qa6413ManualPhase==2)
        {
            if(hostBarrier!=null || guestBarrier!=null)
            {
                qa6413ManualPhase=3;QaMark("6413-manual-barrier-"+qaRole);
            }
            return;
        }
        if(IsRecoveryBarrierBlocking(n))
        {
            if(qa6413BarrierPauseAt==0)
            {
                qa6413BarrierPauseAt=now;
                qa6413BarrierPause=new dc.ui.pause.DefaultPause();
            }
            if(qa6413BarrierPause!=null && (QaSeen("6413-esc-disabled-"+qaRole) || now-qa6413BarrierPauseAt>350))
            {
                qa6413BarrierPause.shouldClose=true;qa6413BarrierPause=null;
            }
            return;
        }
        if(qa6413BarrierPause!=null){qa6413BarrierPause.shouldClose=true;qa6413BarrierPause=null;}
        if(following!=0 || !TravelReady || !QaSeen("6413-manual-barrier-"+qaRole))return;
        if(!n.IsHost && qa6413ManualFirst!=level){QaFail("same-grid manual refresh unexpectedly replaced native level");return;}
        qa6413ManualNew??=level;
        if(qa6413ActorGear!=Qa646Inventory() || me.life!=qa6413AliveHp || level.game.data.money!=(n.IsHost?146:271))
        {QaFail("manual recovery altered personal inventory, HP or gold");return;}
        if(n.IsHost && qa6413ManualFirst!=level){QaFail("manual recovery rewound host");return;}
        Qa644Write("6413-manual-passed-"+qaRole,$"layout={CurrentNativeWorld(level).Summary()}, replacedNative={qa6413ManualFirst!=level}, gear={qa6413ActorGear}, hp={me.life}, gold={level.game.data.money}");
        if(!QaSeen("6413-manual-passed-host") || !QaSeen("6413-manual-passed-guest"))return;
        if(Environment.GetEnvironmentVariable("QA6413_MANUAL_SOLO")=="1")qa6413ManualPhase=4;
        else {QaMark("6413-finished-"+qaRole);Logger.Information("[QA6] Complete");}
    }

    private void Qa6413InstallRenderWitness()
    {
        dc.h2d.Hook_RenderContext.drawTile+=(orig,ctx,draw,tile)=>
        {
            var did=orig(ctx,draw,tile);
            if(did && qa6413Target?.spr==draw && draw.visible && draw.alpha>0.05)qa6413Draws++;
            return did;
        };
    }
    private void Qa6413Render(Level level)
    {
        if(Qa645Scenario=="boss651"){Qa651AfterRender(level);return;}
        if(qa6413FrameTag.Length==0)return;
        string tag=qa6413FrameTag;
        string target=QaBarrier($"6413-{tag}-{qaRole}");
        string frame=target+".png";
        if(!File.Exists(frame))
        {
            if((Qa645Scenario=="scope6413" || tag.StartsWith("resumed",StringComparison.Ordinal)) && (qa6413Target==null || qa6413Draws<=qa6413FrameDrawStart))return;
            try
            {
                Qa645ReadWorldPng(level,frame);
                Qa644Write($"6413-gpu-{tag}-{qaRole}",$"source=native viewport; mob={qa6413Target?.GetType().Name??"-"}; draws={qa6413Draws}; nativeX={qa6413Target?.cx},nativeY={qa6413Target?.cy}; player={me.cx},{me.cy}; life={me.life}");
            }
            catch(InvalidOperationException){return;}
        }
        qa6413FrameTag="";
    }

    private void Qa6413Fx(dc.Fx fx,string what,double x,double y,int color=0,double shape=0)
    {
        if(qaRole.Length==0 || fx.level!=me?._level || Area!="Bridge" || levelRecoveryActive) return;
        if(qaRole=="guest" && !playingAuthoritativeBossArt && IsHostConfirmedInSameLevelAndBranch() &&
           what is ("shield" or "scream" or "ring"))return; // suppressed native request is not a rendered frame
        qa6413Effects.TryGetValue(what,out int count);
        qa6413Effects[what]=++count;
        if(count>3 && count%30!=0)return;
        if(what is "ring" or "shield" or "fire" or "ground" or "ember" or "scream" or "shockGround" or "shockNative")
            qa6413FrameTag=what+"-"+count;
        Logger.Information("[QA6413][FX] role={Role} source={Effect} authoritativeArt={Authority} at={X:F1},{Y:F1} param={Param} color={Color:x} hp={HP} count={Count}",qaRole,what,playingAuthoritativeBossArt,x,y,shape,color,me.life,count);
    }
    private bool levelRecoveryActive=>IsRecoveryBarrierBlocking(_net);

    private void Install6413CombatWitness()
    {
        Hook_Fx.behemothBlazeArmor+=(orig,fx,e,r,c)=>
        {orig(fx,e,r,c);if(e is dc.en.mob.boss.Behemoth)Qa6413Fx(fx,"ring",e.cx*24,e.cy*24,c,r);};
        Hook_Fx.behemothScream+=(orig,fx,x,y,d,baseDelay,c)=>
        {orig(fx,x,y,d,baseDelay,c); Qa6413Fx(fx,"scream",x,y,BossFxRef(c,0),BossFxRef(baseDelay,0.0));};
        Hook_Fx.fireWall+=(orig,fx,wall,r,h,c,width)=>
        {orig(fx,wall,r,h,c,width); if(wall?.mob is dc.en.mob.boss.Behemoth)Qa6413Fx(fx,"fire",wall.cx*24,wall.cy*24,BossFxRef(c,0),h);};
        Hook_Fx.fireEmber+=(orig,fx,x,y,dir,w,h)=>
        {orig(fx,x,y,dir,w,h); Qa6413Fx(fx,"ember",x,y,0,h);};
        Hook_Fx.globalShield+=(orig,fx,e,c,a,ending,padding)=>
        { orig(fx,e,c,a,ending,padding);if(e is dc.en.mob.boss.Behemoth)Qa6413Fx(fx,"shield",e.cx*24,e.cy*24,c,a); };
        Hook_Fx.damageAura+=(orig,fx,e,r,c,a)=>
        { orig(fx,e,r,c,a);if(e is dc.en.mob.boss.Behemoth)Qa6413Fx(fx,"ring",e.cx*24,e.cy*24,c,r); };
        Hook_Fx.fireNova+=(orig,fx,x,y,r)=>
        { orig(fx,x,y,r);Qa6413Fx(fx,"nova",x,y,0,r); };
        Hook_Fx.aoeFire+=(orig,fx,x,y,o)=>
        { orig(fx,x,y,o);Qa6413Fx(fx,"fire",x,y); };
        Hook_Fx.groundFire+=(orig,fx,x,y)=>
        { orig(fx,x,y);Qa6413Fx(fx,"ground",x,y); };
        Hook_Fx.fireWallPrepare+=(orig,fx,x,y,r)=>
        { orig(fx,x,y,r);Qa6413Fx(fx,"wallPrepare",x,y,0,r); };
        Hook_Fx.chargeCircle+=(orig,fx,x,y,r,i,c)=>
        { orig(fx,x,y,r,i,c);Qa6413Fx(fx,"chargeCircle",x,y,c??0,r); };
        Hook_Fx.dispShockWave+=(orig,fx,x,y,r,a,d)=>
        { orig(fx,x,y,r,a,d);Qa6413Fx(fx,"shockWave",x,y,0,r); };
        Hook_Fx.shockwave+=(orig,fx,x,y,r)=>
        { orig(fx,x,y,r);Qa6413Fx(fx,"shockNative",x,y,0,r); };
        Hook_Fx.shockwaveGroundSmoke+=(orig,fx,x,y,dir)=>
        { orig(fx,x,y,dir);Qa6413Fx(fx,"shockGround",x,y,0,dir); };
        Hook_Hero.onDamage+=(orig,h,a)=>
        {
            int before=h.life;
            orig(h,a);
            if(h!=me || qa6413Target==null || a==null)return;
            if(a.source is Mob mob)
            {
                Logger.Information("[QA6413][HIT] role={Role} mob={Mob} id={Id} pos={Mx},{My} facing={Dir}, actorPos={Hx},{Hy}, hp={Last}/{Before}/{After}, carrier={Carrier}, selfDown={Down} ms={Time} frame={Frame:F2} damageObject={Object:x}",
                    qaRole,mob.GetType().Name,MobSync.ApiTryGetSyncId(mob),mob.cx,mob.cy,mob.dir,h.cx,h.cy,qa6413PrevHP,before,h.life,a.carrier?.GetType().Name,_localFakeDead,Environment.TickCount64,h._level?.ftime,((HaxeProxyBase)a).HashlinkPointer);
                qa6413PrevHP=h.life;
                if(mob==qa6413Target && qaRole=="guest" && QaSeen("6413-combat-native-down"))
                    Qa644Write("6413-real-hit-"+Area,$"{mob.GetType().Name} guest actual native onDamage {qa6413PrevHP}->{h.life}; {h.cx},{h.cy}");
            }
        };
    }
    internal static void Qa6413BranchDamageWitness(int id,int before,int after)
    {
        if(before>after && Instance?.Qa645Scenario=="scope6413")
            Qa644Write("6413-branch-damage-host",$"same native authoritative outside enemy {id} HP {before}->{after}, source guest");
    }
    internal static void Qa6413CombatStage(Mob m,int id,string skill)
    {
        if(Instance is not {} v || v.Qa645Scenario!="combat6413" || v.qa6413Target!=m)return;
        if(m._level!=me?._level)return;
        var entity=m.aTarget;
        v.Logger.Information("[QA6413][ATTACK] role={Role} mob={Type} id={Mob} skill={Skill} peer={Peer} mob=({Mx:F1},{My:F1}) dir={Dir} target=({X:F1},{Y:F1})",
            v.qaRole,m.GetType().Name,MobSync.ApiTryGetSyncId(m),skill,id,m.cx+m.xr,m.cy+m.yr,m.dir,entity==null?0:entity.cx+entity.xr,entity==null?0:entity.cy+entity.yr);
        if(id==2 && skill.Contains(":",StringComparison.Ordinal) && !skill.StartsWith("@oldprep:",StringComparison.Ordinal))
            Qa644Write("6413-host-executed-"+v.Area,$"{m.GetType().Name} native {skill} against peer 2, local downed={v._localFakeDead}");
        if(skill.StartsWith("@oldprep:",StringComparison.Ordinal))
            v.qa6413FrameTag="attack-"+skill.Split(':')[1];
    }

    private void Qa6413Combat(long now)
    {
        if(!LobbySession._inActualRun || _net is not {IsAlive:true} n || me?._level is not {} level || me.destroyed)return;
        string dest=Environment.GetEnvironmentVariable("QA6413_COMBAT")??"Bridge";
        if(Area!=dest)
        {
            if(Qa644Ready(false))Qa648NaturalPath(now,level,n.IsHost,dest);
            return;
        }
        if(qa6413CombatAt==0)qa6413CombatAt=now;
        if(n.IsHost && _localFakeDead)QaMark("6413-combat-native-down");
        if(qa6413Target is {destroyed:true})return;
        if(n.IsHost && !QaSeen("6413-combat-id"))
        {
            if(Qa6413Elite && qa6413ActionAt==0 && Qa644Ready(false))
            {
                var shrine=Qa648Entities(level).OfType<EliteShrine>().FirstOrDefault(e=>!e.used);
                if(shrine!=null)
                {
                    qa6413ActionAt=now;
                    me.setPosCase(shrine.cx,shrine.cy,null,null);
                    shrine.trigger(me);
                    Logger.Information("[QA6413] Native elite shrine trigger at {X},{Y} used={Used}",shrine.cx,shrine.cy,shrine.used);
                    return;
                }
            }
            var candidate=dest=="Bridge" ?
                Qa648Entities(level).OfType<dc.en.mob.boss.Behemoth>().FirstOrDefault():
                Qa648Entities(level).OfType<Mob>().FirstOrDefault(m=>(Qa6413Elite?m.elite:m is dc.en.mob.Shield) && m.life>0 && MobSync.ApiTryGetSyncId(m)>0);
            if(candidate==null)return;
            Qa644Write("6413-combat-id",$"{MobSync.ApiTryGetSyncId(candidate)}");
            qa6413Target=candidate;
        }
        if(!QaSeen("6413-combat-id"))return;
        qa6413Target??=MobSync.ApiTryGetMobBySyncId(int.Parse(File.ReadAllText(QaBarrier("6413-combat-id"))));
        if(qa6413Target is not {destroyed:false,life:>0} mob)return;
        qa6413PrevHP=me.life;
        if(!QaSeen("6413-combat-present-"+qaRole))
        {
            if(!Qa644Ready(false) && !QaSeen("6413-combat-native-down"))return;
            if(!_localFakeDead)me.maxLife=me.life=900;
            if(!_localFakeDead)me.setPosCase(mob.cx+(Qa6413Elite &&
                Environment.GetEnvironmentVariable("QA6413_NO_DEATH")=="1"?(n.IsHost?-10:2):(n.IsHost?-3:4)),mob.cy,null,null);
            qa6413PlacedAt=now;
            QaMark("6413-combat-present-"+qaRole);
            return;
        }
        if(!QaSeen("6413-combat-present-host") || !QaSeen("6413-combat-present-guest"))return;
        if(!qa6413Wake && n.IsHost && !_localFakeDead && now-qa6413PlacedAt>2500 && me._level.game.curCine==null)
        {
            qa6413Wake=true;
            if(dest=="Bridge")
            {
                me.setPosCase(mob.cx-2,mob.cy,null,null);
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,9,null,mob);
            }
        }
        int deathDelay=Environment.GetEnvironmentVariable("QA6413_REAR")=="both"?20500:5500;
        if(now-qa6413PlacedAt>deathDelay && n.IsHost && me._level.game.curCine==null && Environment.GetEnvironmentVariable("QA6413_NO_DEATH")!="1" && !QaSeen("6413-combat-native-down"))
        {
            me.kill();
            if(_localFakeDead)QaMark("6413-combat-native-down");
        }
        if(n.IsHost && Qa6413Rear=="stationary" && !_localFakeDead &&
           now-qa6413LastPosition>480 && now-qa6413PlacedAt>2700)
        {
            var f=mob.dir==0?1:mob.dir;
            if((me.cx+me.xr-mob.cx-mob.xr)*f is <0.35 or >2.75 && !mob.aiLocked())
                me.setPosCase(mob.cx+f,mob.cy,null,null);
            qa6413LastPosition=now;
        }
        if(!n.IsHost && qa6413DodgeArmed && me._level.game.curCine==null &&
           now-qa6413RearAt>=55 && now-qa6413RearAt<350 &&
           me.mainSkillsManager?.getMainSkill(dc.tool.mainSkills.DodgeRoll.Class) is dc.tool.mainSkills.DodgeRoll roll &&
           roll.canUse())
        {
            qa6413DodgeArmed=false;me.dir=-qa6413RearDirection;roll.start();
            Logger.Information("[QA6413][REAR] Native DodgeRoll.start active={Active}, delayMs={Delay}, prepSide={Offset:F2}",
                roll.isActive(),now-qa6413RearAt,qa6413RearStartX);
        }
        if(!n.IsHost && now-qa6413LastPosition>1700 && now-qa6413PlacedAt>2700 && me._level.game.curCine==null && !_localFakeDead)
        {
            if((Qa6413Rear=="roll" || Qa6413Rear=="stationary") && now-qa6413RearAt<1450)return;
            int side=Qa6413Rear=="stationary"?-mob.dir:Qa6413Rear=="roll"?mob.dir:
                Environment.GetEnvironmentVariable("QA6413_OPPOSITE")=="1"?-mob.dir:
                (qa6413RoleStage%2==0?1:-1);
            if(side==0)side=1;
            int distance=dest=="Bridge"?
              (Environment.GetEnvironmentVariable("QA6413_PHASE")=="1" && qa6413PhaseAttacks>=5?new[]{4,8,3,9,2,6}[qa6413RoleStage%6]:3):
                Qa6413Rear=="stationary"?3:1;
            qa6413LastPosition=now;
            qa6413RoleStage++;
            if(Qa6413Rear!="stationary" || (me.cx+me.xr-mob.cx-mob.xr)*mob.dir>-2)
                me.setPosCase(mob.cx+side*distance,mob.cy,null,null);
            if(me.life<300)me.life=900;
        }
        if(!n.IsHost && dest=="Bridge" && qa6413PhaseAttacks<8 &&
           Environment.GetEnvironmentVariable("QA6413_PHASE")=="1" &&
           QaSeen("6413-real-hit-Bridge") && now-qa6413PhaseHitAt>4000 &&
           me.life>0 && !_localFakeDead && me._level.game.curCine==null)
        {
            qa6413PhaseHitAt=now;qa6413PhaseAttacks++;
            me.setPosCase(mob.cx+(mob.dir==1?-1:1),mob.cy,null,null);
            var prior=mob.life;
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,System.Math.Max(1,mob.maxLife/10),null,mob);
            Logger.Information("[QA6413] Guest made a native phase-driving hit {Index} local hp={Before}->{After}",qa6413PhaseAttacks,prior,mob.life);
        }
        if(now-qa6413LastSample>2000)
        {
            qa6413LastSample=now;
            var peer=n.IsHost?2:1;
            if(n.IsHost)
            {
                Logger.Information("[QA6413] Host native combat hp={HP} npc={NPC} life={Life}, target={Target}, nemesis={Nemesis}, localDown={Down}, peerDown={Peer}, locked={Lock}, old={Old}, mobPos={X},{Y}, begin={Frame}",
                    me.life,mob.GetType().Name,mob.life,MobSync.Qa6411ActualAttackTarget(mob),mob.nemesisTarget?.GetType().Name,_localFakeDead,IsRemotePlayerDowned(peer),mob.aiLocked(),mob.queuedOldSkill?.GetType().Name,mob.cx,mob.cy,level.ftime);
                if(dest=="Bridge" && now-qa6413PlacedAt>16000 && qa6413RoleStage<1 && qa6413Wake && me._level.game.curCine==null)
                {
                    // Advance a native fight phase via actual damage, not toggled FX.
                    qa6413RoleStage=1;
                    if(!_localFakeDead)_=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,mob.maxLife/3,null,mob);
                }
            }
            else Logger.Information("[QA6413] Guest combat hp={HP} hostDown={Down}, mobPos={X},{Y} dir={Dir} player={PX},{PY}",
                me.life,IsRemotePlayerDowned(peer),mob.cx,mob.cy,mob.dir,me.cx,me.cy);
            if(qa6413FrameTag.Length==0)qa6413FrameTag="combat-"+(now-qa6413CombatAt)/3000;
        }
        if(now-qa6413CombatAt<(Environment.GetEnvironmentVariable("QA6413_PHASE")=="1"?79000:50000))return;
        if(Environment.GetEnvironmentVariable("QA6413_END_SOLO")=="1")
        {
            QaMark("6413-combat-ready-for-title-"+qaRole);
            if(QaSeen("6413-combat-ready-for-title-host") && QaSeen("6413-combat-ready-for-title-guest"))
            {
                qa6413ManualPhase=5;LobbySession.ForceExitToMainMenu();
            }
            return;
        }
        QaMark("6413-finished-"+qaRole);
        Logger.Information("[QA6] Complete");
    }

    private void Qa6413Scope(long now)
    {
        if(!LobbySession._inActualRun || _net is not {IsAlive:true} n || me?._level is not {} level || me.destroyed || Area!="ClockTower")return;
        if(qa6413CombatAt==0){qa6413CombatAt=now; me.maxLife=me.life=1400;}
        if(!QaSeen("6413-scope-native-target"))
        {
            if(!n.IsHost || !Qa644Ready(false))return;
            var mob=Qa648Entities(level).OfType<Mob>().Where(m=>m.life>0 && MobSync.ApiTryGetSyncId(m)>0 &&
                m.GetType().Name is "Archer" or "Ninja" or "ClusterGrenader")
                .OrderBy(m=>Math.Abs(me.cx-m.cx)+Math.Abs(me.cy-m.cy)).FirstOrDefault();
            if(mob==null)return;
            Qa644Write("6413-scope-native-target",$"{MobSync.ApiTryGetSyncId(mob)},{mob.cx},{mob.cy},{mob.GetType().Name}");
            qa6413Target=mob;
        }
        string[] row=File.ReadAllText(QaBarrier("6413-scope-native-target")).Split(',');
        int id=int.Parse(row[0]),x=int.Parse(row[1]),y=int.Parse(row[2]);
        if(!level.isSubLevel)qa6413Target??=MobSync.ApiTryGetMobBySyncId(id)??
            Qa648Entities(level).OfType<Mob>().FirstOrDefault(m=>m.GetType().Name==row[3] && Math.Abs(x-m.cx)<=2 && Math.Abs(y-m.cy)<=1);
        string step=n.IsHost?(level.isSubLevel?"inside":"outside"):(QaSeen("6413-branch-host-inside")?"outside-split":"outside");
        if(!QaSeen("6413-gpu-"+step+"-"+qaRole) && now-qa6413Sample>1100)
        {
            qa6413Sample=now;qa6413FrameTag=step;qa6413FrameDrawStart=qa6413Draws;
            if(!level.isSubLevel && (n.IsHost || !QaSeen("6413-branch-host-inside")) && qa6413Target is {} m)
                me.setPosCase(m.cx-3,m.cy,null,null);
            else if(level.isSubLevel)
            {
                qa6413Target=Qa648Entities(level).OfType<Mob>().Where(m=>m.life>0 && MobSync.ApiTryGetSyncId(m)>0)
                    .OrderBy(m=>Math.Abs(me.cx-m.cx)+Math.Abs(me.cy-m.cy)).FirstOrDefault();
                if(qa6413Target is {} insideMob)me.setPosCase(insideMob.cx-3,insideMob.cy,null,null);
            }
        }
        if(n.IsHost && !level.isSubLevel && QaSeen("6413-gpu-outside-host") && QaSeen("6413-gpu-outside-guest"))
        {
            var available=Qa648Entities(level).OfType<ZDoor>().Where(d=>d.destMap!=null && !d.lockZDoor && d.GetType().Name=="ZDoor").ToArray();
            var subs=Enumerable.Range(0,level.game.subLevels?.length??0).Select(i=>level.game.subLevels!.getDyn(i)).OfType<Level>().Where(s=>s.isSubLevel).ToArray();
            bool HasMobs(ZDoor d)=>subs.Any(s=>s.entities!=null && NativeLayoutFingerprint(s.map)==NativeLayoutFingerprint(d.destMap) && Qa648Entities(s).OfType<Mob>().Any(m=>m.life>0));
            if(qa6413Door==null && qa6413DoorsTried==0 && QaSeen("6413-door-catalog")==false)
            {
                Qa644Write("6413-door-catalog",string.Join(";",available.Select(d=>$"{d.linkId}={d.cx},{d.cy},mobs={HasMobs(d)}"))+
                    " subs="+string.Join(",",subs.Select(s=>CurrentNativeWorld(s).Summary())));
            }
            qa6413Door??=available.Where(d=>!qa6413DoorTried.Contains(d.linkId)).OrderByDescending(HasMobs)
                .ThenBy(d=>Math.Abs(x-d.cx)+Math.Abs(y-d.cy)).FirstOrDefault();
            if(qa6413Door==null)return;
            if(qa6413ScopeDoorAt==0)
            {
                qa6413ScopeDoorAt=now;me.cancelVelocities();me.setPosCase(qa6413Door.cx,qa6413Door.cy,null,null);
                return;
            }
            if(now-qa6413ScopeDoorAt>600 && !me.controlsLocked(Ref<bool>.Null))
            {
                me.cancelVelocities();me.setPosCase(qa6413Door.cx,qa6413Door.cy,null,null);
                bool can=qa6413Door.canBeActivated(me);
                if(qa6413DoorsTried<12)Logger.Information("[QA6413][DOOR] link={Link}, can={Can}, door={X},{Y}, actor={MX},{MY}, cine={Cine}",qa6413Door.linkId,can,qa6413Door.cx,qa6413Door.cy,me.cx,me.cy,level.game.curCine?.GetType().Name);
                qa6413DoorsTried++;
                qa6413DoorTried.Add(qa6413Door.linkId);
                if(can)qa6413Door.onActivate(me,false);
                qa6413Door=null;qa6413ScopeDoorAt=0;
            }
        }
        if(n.IsHost && level.isSubLevel && !QaSeen("6413-branch-host-inside"))
        {
            Qa644Write("6413-branch-host-inside",$"{CurrentNativeWorld(level).Summary()}; native living mobs={Qa648Entities(level).OfType<Mob>().Count(m=>m.life>0)}");
            qa6413At=now;
        }
        if(!n.IsHost && !level.isSubLevel && QaSeen("6413-branch-host-inside") &&
           QaSeen("6413-gpu-outside-split-guest") && TryGetRemoteLocationBranch(1,out var hostArea,out int hostBranch) && hostArea=="ClockTower" && hostBranch!=0 &&
           qa6413Target is {destroyed:false,life:>0} target && qa6413ScopeHits<3 && now-qa6413ActionAt>5600)
        {
            qa6413ActionAt=now;
            qa6413ScopeHits++;
            me.setPosCase(target.cx-1,target.cy,null,null);
            var life=target.life;
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,22,null,target);
            Logger.Information("[QA6413][SCOPE] Guest native blow outside host door mob={Mob} hp={Before}->{After} hostBranch={Branch}",
                MobSync.ApiTryGetSyncId(target),life,target.life,hostBranch);
        }
        if(now-qa6413LastSample>1700)
        {
            qa6413LastSample=now;
            Logger.Information("[QA6413][SCOPE] role={Role} area={Scope} same mob target={Id} native act={Native} spriteVisible={Vis} draws={Draw} player={X},{Y} hp={HP}",
                qaRole,CurrentNativeWorld(level).Summary(),qa6413Target==null?0:MobSync.ApiTryGetSyncId(qa6413Target),qa6413Target?.spr?.groupName?.ToString(),qa6413Target?.spr?.visible,qa6413Draws,me.cx,me.cy,me.life);
        }
        if(!QaSeen("6413-branch-host-inside") || !QaSeen("6413-gpu-inside-host") || !QaSeen("6413-gpu-outside-split-guest") ||
            !QaSeen("6413-branch-damage-host") || now-qa6413CombatAt<36000)return;
        QaMark("6413-finished-"+qaRole);
        Logger.Information("[QA6] Complete");
    }
}
#endif
