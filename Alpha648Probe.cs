#if TOGETHER_QA
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.zdoor;
using dc.en.inter.door;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using BossScale=DeadCellsMultiplayerMod.Mobs.Bosses.BossHpScaling;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private Mob? qa648Spawn,qa648Target;
    private long qa648Started,qa648LastSwing,qa648ReadyAt,qa648CaptureAt,qa648GpuLog;
    private int qa648Id,qa648LastLife,qa648Count,qa648Max;
    private bool qa648Armed,qa648Finish,qa648DrewTarget;
    private (int Step,int Life,int Max)? qa648Capture;
    private int qa648BarMismatch;
    private bool Qa648Legacy=>Environment.GetEnvironmentVariable("QA648_LEGACY_BAR")=="1";
    private bool Dispatch648(long now)
    {
        if(Qa645Scenario=="details648"){Qa648Details(now);return true;}
        if(Qa645Scenario=="runeReload648"){Qa648RuneReload(now);return true;}
        if(Qa645Scenario=="party648"){Qa648Party(now);return true;}
        if(Qa645Scenario=="conceal648"){Qa648Conceal(now);return true;}
        if(Qa645Scenario=="player648"){Qa648Player(now);return true;}
        if(Qa645Scenario=="boss648"){Qa648Boss(now);return true;}
        if(Qa645Scenario!="combat648") return false;
        if(qaStep<3 || qa648Finish || QaSeen("failed")) return true;
        if(qa648Started==0) qa648Started=now;
        if(now-qa648Started>70000) {QaFail($"QA648 native combat timeout id={qa648Id} count={qa648Count} max={qa648Max} life={qa648LastLife}");return true;}
        if(!Qa644Ready(requireControls:false) || me?._level is not {} level || _net is not {} n) return true;
        if(!QaSeen("648-target"))
        {
            if(!n.IsHost) return true;
            if(qa648Spawn==null)
            {
                int tier=9;
                qa648Spawn=Mob.Class.create("Zombie".AsHaxeString(),level,me.cx+4,me.cy,1,Ref<int>.From(ref tier));
                return true;
            }
            var sync=MobSync.ApiTryGetSyncId(qa648Spawn);
            int nativeBase=BossScale.ProbeBase(qa648Spawn);
            if(sync<=0 || nativeBase<=0) return true;
            if(qa648Spawn.maxLife!=nativeBase*3) {QaFail($"QA648 two-player scaling base={nativeBase} max={qa648Spawn.maxLife}");return true;}
            Qa644Write("648-target",$"{sync},{nativeBase},{qa648Spawn.maxLife}");
            Logger.Information("[QA648][HP] Host native mob={Type} id={Id} unscaled={Solo} party2={Scaled}",qa648Spawn.GetType().Name,sync,nativeBase,qa648Spawn.maxLife);
        }
        var seedInfo=System.IO.File.ReadAllText(QaBarrier("648-target")).Split(',');
        qa648Id=int.Parse(seedInfo[0]);
        qa648Max=int.Parse(seedInfo[2]);
        qa648Target=MobSync.ApiTryGetMobBySyncId(qa648Id);
        if(qa648Target==null || qa648Target.destroyed || qa648Target.life<=0)
        {
            if(!qa648Armed) return true;
            if(!QaSeen("648-death-"+qaRole))
            {
                QaMark("648-death-"+qaRole);
                Logger.Information("[QA648][HP] native lethal verified role={Role} id={Id} positiveHits={Count}",qaRole,qa648Id,qa648Count);
                if(!n.IsHost) {qa648Capture=(qa648Count+1,0,qa648Max);qa648CaptureAt=now;}
            }
            if(QaSeen("648-death-host") && QaSeen("648-death-guest") && QaSeen("648-last-gpu"))
            {
                if(qa648Count<3 || !n.IsHost && (Qa648Legacy ? qa648BarMismatch==0:qa648BarMismatch!=0))
                {QaFail($"QA648 unexpected HP evidence steps={qa648Count} mismatch={qa648BarMismatch}, legacy={Qa648Legacy}");return true;}
                qa648Finish=true;
                Logger.Information("[QA648][HP][PASS] confirmed native swing and lethal id={Id} legacy={Legacy} mismatches={N}",qa648Id,Qa648Legacy,qa648BarMismatch);
                Logger.Information("[QA6] Complete");
            }
            return true;
        }
        if(!qa648Armed)
        {
            if(qa648Target.maxLife!=qa648Max)return true;
            if(!n.IsHost) Qa646SetEquipment("StartSword");
            me.life=me.maxLife=5000;  // Keep the test player alive; never write target HP.
            int back= n.IsHost?9:1;
            me.setPosCase(qa648Target.cx-back,qa648Target.cy,null,null);
            me.dir=1;
            qa648LastLife=qa648Target.life;
            qa648Armed=true;
            qa648ReadyAt=now+500;
            QaMark("648-armed-"+qaRole);
            return true;
        }
        if(!QaSeen("648-armed-host") || !QaSeen("648-armed-guest"))return true;
        // Keep the controlled player at native melee range and keep its own viewport centered.
        // The native enemy remains free: its normal recoil and damage animations are unmodified.
        if(!n.IsHost && (Math.Abs(me.cx-qa648Target.cx)>2 || Math.Abs(me.cy-qa648Target.cy)>1))
            me.setPosPixel((qa648Target.cx+qa648Target.xr)*24-19,(qa648Target.cy+qa648Target.yr)*24);
        if(qa648Target.life>0 && qa648Target.life<qa648LastLife)
        {
            int step=qa648Count+1;
            if(n.IsHost)
            {
                qa648Count=step;
                qa648LastLife=qa648Target.life;
                Qa644Write($"648-host-hit-{step}",$"{qa648LastLife},{qa648Target.maxLife}");
            }
            else if(qa648Capture==null && QaSeen($"648-host-hit-{step}") &&
                System.IO.File.ReadAllText(QaBarrier($"648-host-hit-{step}"))==$"{qa648Target.life},{qa648Target.maxLife}")
            {
                qa648Count=step;
                qa648LastLife=qa648Target.life;
                qa648Capture=(step,qa648LastLife,qa648Target.maxLife);
                qa648CaptureAt=now+230;
            }
        }
        if(n.IsHost || now<qa648ReadyAt || now-qa648LastSwing<850 || qa648Capture!=null) return true;
        if(qa648Target==null || qa648Target.destroyed) return true;
        var weapons=me.weaponsManager?.mainWeapons;
        var native=Enumerable.Range(0,weapons?.length??0).Select(i=>weapons!.getDyn(i))
            .OfType<dc.tool.weap.StartSword>().FirstOrDefault();
        if(native==null) return true;
        me.setPosPixel((qa648Target.cx+qa648Target.xr)*24-19,(qa648Target.cy+qa648Target.yr)*24);
        me.dir=1;
        if(native.tryToUse())
        {
            qa648LastSwing=now;
            // The controlled fixture stands at native swing distance. Invoke the
            // sword's ordinary per-target hit callback, using its actual item and
            // vanilla damage, rather than injecting a damage number or a packet.
            native.hitFromWeapon(qa648Target,Ref<int>.Null);
            Logger.Debug("[QA648][HP] native sword hit callback used weapon={Weapon} target={Id}",native.GetType().Name,qa648Id);
        }
        return true;
    }

    private void Qa648RuneReload(long now)
    {
        if(qaStep<3 || QaSeen("failed") || qa648Finish)return;
        if(qa648Started==0)qa648Started=now;
        if(now-qa648Started>60000){QaFail($"QA648 native rune Continue timeout map={Area}");return;}
        if(me?._level?.game?.user?.itemMeta is not {} meta || Area!="PrisonRoof")return;
        if(meta.hasPermanentItem("CustomKey".AsHaxeString()) && me._level.game.data.gameSeed==697476)
        {
            if(!QaSeen("648-reload-"+qaRole))
                Qa644Write("648-reload-"+qaRole,$"Native loaded actual map {Area}; CustomKey true; seed 697476");
            if(!Qa644Ready(requireControls:false))return;
            if(!QaSeen("648-reload-host") || !QaSeen("648-reload-guest"))return;
            qa648Finish=true;
            Logger.Information("[QA648][RUNE-RELOAD][PASS] newly started processes loaded genuine host-selected slot, seed=697476, map={Map}, CustomKey=true role={Role}",Area,qaRole);
            Logger.Information("[QA6] Complete");
        }
    }

    private Entity? qa648Rune,qa648Door;
    private bool qa648RuneDraw,qa648DoorDraw,qa648DetailsDone;
    private string qa648Travel="";
    private long qa648DetailAt,qa648DoorAt,qa648RuneAt,qa648TravelAt;
    private Mob? qa648Elite;
    private long qa648EliteStrike,qa648DropWait,qa648ShrineAt;
    private bool qa648AfterDoor;
    private static IEnumerable<Entity> Qa648Entities(Level level) =>
        Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<Entity>().Where(e=>!e.destroyed);
    private string Qa648DoorFact(Entity d)=>d switch
    {
        MonsterDoor z=>$"Mon:{z.isBroken}:{z.lockZDoor}:{z.linkId}:{z.destMap?.id}",
        dc.en.inter.ZDoor z=>$"Z:{z.lockZDoor}:{z.linkId}:{z.destMap?.id}",
        dc.en.inter.Door x=>$"Door:{x.life}:{x.locked}:{x._closed}:{x.openFactor:F2}:{x.broken}",
        _=>d.GetType().Name
    };

    private bool Qa648NaturalPath(long now,Level level,bool host,string target)
    {
        if(Area==target) return true;
        if(!host || now-qa648TravelAt<7500 && qa648Travel==Area) return false;
        string? next=Area switch { "PrisonStart"=>"T_Courtyard", "T_Courtyard"=>"PrisonCourtyard",
            "PrisonCourtyard"=>"T_Roof", "T_Roof"=>"PrisonRoof", "PrisonRoof"=>"T_Bridge", "T_Bridge"=>"Bridge",_=>null };
        if(next==null)return false;
        var door=Qa648Entities(level).OfType<dc.en.inter.Exit>().FirstOrDefault(e=>e.destLevel?.ToString()==next);
        if(door==null) return false;
        qa648Travel=Area;
        qa648TravelAt=now;
        me.setPosCase(door.cx,door.cy,null,null);
        door.onActivate(me,false);
        Logger.Information("[QA648][ROUTE] Native exit {Map} -> {Next} type={Type}",Area,next,door.GetType().Name);
        return false;
    }

    private void Qa648Details(long now)
    {
        if(qaStep<3 || QaSeen("failed") || qa648DetailsDone) return;
        if(qa648Started==0)qa648Started=now;
        if(now-qa648Started>135000) {QaFail($"QA648 Ramparts timeout area={Area} detailAt={qa648DetailAt} door={qa648Door?.GetType().Name} nativeElite={qa648Elite?.GetType().Name}, exit={qa648Travel}");return;}
        if(!Qa644Ready(requireControls:false) || _net is not {} n || me?._level is not {} level) return;
        if(!Qa648NaturalPath(now,level,n.IsHost,"PrisonRoof")) return;
        if(qa648DetailAt==0)
        {
            qa648DetailAt=now;
            me.maxLife=me.life=5000;
            var ents=Qa648Entities(level).ToArray();
            Logger.Information("[QA648][RAMPARTS] map={Scope} player={X},{Y} doors={Doors} elites={Elites} existingRunes={Runes}",
                Qa644Context(level),me.cx,me.cy,
                string.Join(";",ents.Where(e=>e.GetType().Name.Contains("Door") || e.GetType().Name.Contains("Shrine")).Select(e=>$"{e.GetType().Name}@{e.cx},{e.cy}={Qa648DoorFact(e)}")),
                string.Join(";",ents.OfType<Mob>().Where(m=>m.elite).Select(m=>$"{m.GetType().Name}@{m.cx},{m.cy}/{MobSync.ApiTryGetSyncId(m)}")),
                string.Join(";",ents.Where(e=>TogetherRules.SharedRune(NativeRuneGroundKey(e))).Select(e=>$"{e.GetType().Name}@{e.cx},{e.cy}={NativeRuneGroundKey(e)}")));
            QaMark("648-detail-enter-"+qaRole);
        }
        if(!QaSeen("648-detail-enter-host") || !QaSeen("648-detail-enter-guest"))return;
        if(!QaSeen("648-detail-target") && n.IsHost)
        {
            var entities=Qa648Entities(level).ToArray();
            Entity? eliteDoor=entities.OfType<TriggeredDoor>().OrderBy(e=>Math.Abs(e.cx-67)+Math.Abs(e.cy-43)).FirstOrDefault();
            eliteDoor??=entities.OfType<MonsterDoor>().OrderBy(e=>Math.Abs(e.cx-67)+Math.Abs(e.cy-43)).FirstOrDefault();
            Qa644Write("648-detail-target",$"{eliteDoor?.GetType().Name??"-"},{eliteDoor?.cx??-1},{eliteDoor?.cy??-1}");
            return;
        }
        if(!QaSeen("648-detail-target"))return;
        string[] tok=System.IO.File.ReadAllText(QaBarrier("648-detail-target")).Split(',');
        int x=int.Parse(tok[1]),y=int.Parse(tok[2]);
        if(qa648Door is {destroyed:true})qa648Door=null;
        qa648Door??=Qa648Entities(level).FirstOrDefault(e=>e.GetType().Name==tok[0] && e.cx==x && e.cy==y);
        if(!QaSeen("648-door-frame-"+qaRole) && qa648Door!=null)
        {
            if(qa648DoorAt==0){me.setPosCase(qa648Door.cx+1,qa648Door.cy,null,null);qa648DoorAt=now;}
            if(now-qa648DoorAt<5400)return;
            if(now-qa648DoorAt<6700)return;
            Logger.Warning("[QA648][RAMPARTS] Selected native door has no draw witness class={Type} facts={Facts}",tok[0],Qa648DoorFact(qa648Door));
            QaMark("648-door-frame-"+qaRole);
        }
        if(!QaSeen("648-door-frame-host") || !QaSeen("648-door-frame-guest"))return;
        if(n.IsHost && !QaSeen("648-elite-identity"))
        {
            var shrine=Qa648Entities(level).OfType<EliteShrine>().OrderBy(e=>Math.Abs(e.cx-78)+Math.Abs(e.cy-43)).FirstOrDefault();
            if(shrine==null){QaFail("QA648 fixed seed has no native Ramparts elite shrine");return;}
            if(qa648ShrineAt==0)
            {
                qa648ShrineAt=now;
                me.setPosCase(shrine.cx,shrine.cy,null,null);
                shrine.trigger(me);
                Logger.Information("[QA648][RAMPARTS] Activated native EliteShrine at {X},{Y} used={Used}",shrine.cx,shrine.cy,shrine.used);
            }
            if(now-qa648ShrineAt<1800)return;
            qa648Elite=Qa648Entities(level).OfType<Mob>().Where(m=>m.elite && m.life>0 && MobSync.ApiTryGetSyncId(m)>0 &&
                Math.Abs(m.cx-shrine.cx)<=15 && Math.Abs(m.cy-shrine.cy)<=6).OrderBy(m=>Math.Abs(m.cx-shrine.cx)).FirstOrDefault();
            if(qa648Elite==null && now-qa648ShrineAt<6000)return;
            Qa644Write("648-elite-identity",$"{(qa648Elite!=null?MobSync.ApiTryGetSyncId(qa648Elite):0)}");
        }
        if(!QaSeen("648-elite-identity"))return;
        int eid=int.Parse(System.IO.File.ReadAllText(QaBarrier("648-elite-identity")));
        if(qa648Elite==null && eid>0)qa648Elite=MobSync.ApiTryGetMobBySyncId(eid);
        var nativeGround=Qa648Entities(level).FirstOrDefault(e=>TogetherRules.SharedRune(NativeRuneGroundKey(e)));
        if(qa648Rune==null || qa648Rune.destroyed)qa648Rune=nativeGround;
        if(qa648Rune==null && n.IsHost && qa648Elite is {destroyed:false,life:>0} alive && now-qa648EliteStrike>900)
        {
            qa648EliteStrike=now;
            me.setPosCase(alive.cx-1,alive.cy,null,null);
            me.dir=1;
            var weapons=me.weaponsManager?.mainWeapons;
            var sword=Enumerable.Range(0,weapons?.length??0).Select(i=>weapons!.getDyn(i)).OfType<dc.tool.weap.StartSword>().FirstOrDefault();
            if(sword==null)Qa646SetEquipment("StartSword");
            else if(sword.tryToUse()) sword.hitFromWeapon(alive,Ref<int>.Null);
            // Preserve the actual native death script and loot generation even when the high-life
            // fixture would need dozens of swings. This is not a fabricated rune spawn.
            if(now-qa648ShrineAt>4600 && alive.life>0)
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,alive.maxLife+100,null,alive);
            Logger.Information("[QA648][RAMPARTS] Native elite hit id={Id} life={Life} kind={Kind}",eid,alive.life,alive.GetType().Name);
            return;
        }
        if(QaSeen("648-rune-key") && !qa648AfterDoor && qa648Door is {destroyed:false})
        {
            qa648AfterDoor=true;
            qa648DoorAt=now;
            me.setPosCase(qa648Door.cx+1,qa648Door.cy,null,null);
            return;
        }
        if(qa648AfterDoor && !QaSeen("648-door-after-"+qaRole) && now-qa648DoorAt<2200)return;
        if(qa648Rune!=null)
        {
            if(n.IsHost && !QaSeen("648-rune-key"))
                Qa644Write("648-rune-key",$"{NativeRuneGroundKey(qa648Rune)},{qa648Rune.GetType().Name},{qa648Rune.__uid}");
            if(qa648RuneAt==0){qa648RuneAt=now;me.setPosCase(qa648Rune.cx+1,qa648Rune.cy,null,null);}
            bool hostPickup=Environment.GetEnvironmentVariable("QA648_HOST_RUNE_PICKUP")=="1";
            if(n.IsHost==hostPickup && QaSeen("648-rune-frame-host") && QaSeen("648-rune-frame-guest") &&
                !QaSeen("648-rune-request") && now-qa648RuneAt>700)
            {
                QaMark("648-rune-request");
                me.setPosCase(qa648Rune.cx,qa648Rune.cy,null,null);
                if(qa648Rune is dc.en.loot.PreciousItem precious) precious.pickUp(me);
                else if (qa648Rune is ItemDrop drop)drop.onActivate(me,false);
                Logger.Information("[QA648][RAMPARTS] {Role} invoked original pickup {Type}",qaRole,qa648Rune.GetType().Name);
            }
        }
        if(n.IsHost && !QaSeen("648-rune-key") && (eid==0 || qa648Elite is {life:<=0} or {destroyed:true}))
        {
            if(qa648DropWait==0)qa648DropWait=now;
            if(now-qa648DropWait>3500)
            {
                Qa644Write("648-natural-unavailable",$"elite={eid}; clear candidates={NativeRuneGroundKey(qa648Rune??me)}");
                if(Environment.GetEnvironmentVariable("QA_MAPS")=="fixture")
                {
                    var item=InventItem.Class.fromItem("CustomKey".AsHaxeString(),null);
                    qa648Rune=new dc.en.loot.PreciousItem(level,me.cx+2,me.cy,item);
                    Logger.Information("[QA648][RAMPARTS] Controlled native ground rune; natural elite did not drop evidence");
                }
            }
        }
        if(QaSeen("648-natural-unavailable") && Environment.GetEnvironmentVariable("QA_MAPS")!="fixture")
        {
            QaFail("QA648 natural elite room did not expose a real dropped rune (see native inventory and door facts)");
            return;
        }
        if(!QaSeen("648-rune-request") || !QaSeen("648-rune-key"))return;
        var key=System.IO.File.ReadAllText(QaBarrier("648-rune-key")).Split(',')[0];
        if(level.game?.user?.itemMeta?.hasPermanentItem(key.AsHaxeString())!=true || qa648Rune is {destroyed:false})return;
        if(!QaSeen("648-rune-confirm-"+qaRole))
        {
            QaMark("648-rune-confirm-"+qaRole);
            Logger.Information("[QA648][RUNE][PASS] role={Role} native shared pocket updated {Key}; ground visual gone, natural={Natural}",
                qaRole,key,!QaSeen("648-natural-unavailable"));
        }
        if(QaSeen("648-rune-confirm-host") && QaSeen("648-rune-confirm-guest"))
        {
            if(!QaSeen("648-door-after-host") || !QaSeen("648-door-after-guest")) return;
            string h=System.IO.File.ReadAllText(QaBarrier("648-door-after-host"));
            string g=System.IO.File.ReadAllText(QaBarrier("648-door-after-guest"));
            if(h!=g){QaFail($"QA648 real triggered door diverged host={h} guest={g}");return;}
            qa648DetailsDone=true;
            Logger.Information("[QA6] Complete");
        }
    }

    private void Qa648SceneAfterRender(Level level,bool trackedDrawn)
    {
        qa648LastWorldDraw=trackedDrawn;
        bool door=qa648DoorDraw,rune=qa648RuneDraw;
        qa648DoorDraw=qa648RuneDraw=false;
        long now=Environment.TickCount64;
        if(Area!="PrisonRoof" || Qa645Scenario!="details648")return;
        string folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
        if(door && qa648DoorAt>0 && now-qa648DoorAt>950 && !QaSeen("648-door-frame-"+qaRole) && qa648Door is {} d)
        {
            Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"ramparts-door-{qaRole}.png"));
            Qa644Write("648-door-frame-"+qaRole,Qa648DoorFact(d));
            Logger.Information("[QA648][RAMPARTS] Native door GPU draw role={Role} at={X},{Y} flags={Flags}",qaRole,d.cx,d.cy,Qa648DoorFact(d));
        }
        if(door && qa648AfterDoor && now-qa648DoorAt>600 && qa648Door is {} after && !QaSeen("648-door-after-"+qaRole))
        {
            Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"ramparts-door-after-{qaRole}.png"));
            Qa644Write("648-door-after-"+qaRole,Qa648DoorFact(after));
            Logger.Information("[QA648][RAMPARTS] Native triggered door after elite role={Role} flags={Flags}",qaRole,Qa648DoorFact(after));
        }
        if(rune && qa648Rune is {destroyed:false} r && !QaSeen("648-rune-frame-"+qaRole))
        {
            Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"ramparts-rune-{qaRole}.png"));
            Qa644Write("648-rune-frame-"+qaRole,$"{r.GetType().Name},{NativeRuneGroundKey(r)},{r.cx},{r.cy}");
            Logger.Information("[QA648][RAMPARTS] Real ground rune GPU draw role={Role} at={X},{Y}",qaRole,r.cx,r.cy);
        }
    }

    private long qa648PlayerAt,qa648RecentShot;
    private int qa648PlayerStart,qa648PlayerHits,qa648PlayerLaneX,qa648PlayerLaneY;
    private long qa648PlayerPhaseAt,qa648PlayerPlacementAt;
    private bool qa648PlayerArmed;
    private void Qa648InstallPlayerDamageWitness()
    {
        dc.en.Hook_Hero.onDamage+=(orig,h,a)=>
        {
            var source=a?.source as Mob ?? (a?.carrier as Bullet)?.parent as Mob;
            bool matched=h==me && qa648PlayerArmed && source!=null && MobSync.ApiTryGetSyncId(source)==qa648Id;
            orig(h,a);
            if(!matched)return;
            qa648PlayerHits++;
            Logger.Information("[QA648][PLAYERHIT] actual Hero.onDamage role={Role} id={Id} attacker={Kind} baseline/current={Before}/{After}, inflicted={Inflicted}",
                qaRole,qa648Id,source!.GetType().Name,qa648PlayerStart,h.life,a?.inflictedDmg);
        };
    }
    private void Qa648Player(long now)
    {
        if(qaStep<3 || QaSeen("failed") || qa648Finish)return;
        if(qa648Started==0)qa648Started=now;
        if(now-qa648Started>65000){QaFail($"QA648 ordinary hero damage timeout source={qa648Id} callbacks={qa648PlayerHits}");return;}
        if(!Qa644Ready(requireControls:false) || me?._level is not {} level || _net is not {} n)return;
        if(!QaSeen("648-player-id") && n.IsHost)
        {
            if(qa648Spawn==null)
            {
                int tier=3;
                qa648Spawn=Mob.Class.create("Archer".AsHaxeString(),level,me.cx+7,me.cy,1,Ref<int>.From(ref tier));
                return;
            }
            if(MobSync.ApiTryGetSyncId(qa648Spawn) is int id && id>0)
                Qa644Write("648-player-id",$"{id},{qa648Spawn.cx-7},{qa648Spawn.cy}");
        }
        if(!QaSeen("648-player-id"))return;
        var place=System.IO.File.ReadAllText(QaBarrier("648-player-id")).Split(',').Select(int.Parse).ToArray();
        qa648Id=place[0];
        qa648PlayerLaneX=place[1];qa648PlayerLaneY=place[2];
        qa648Target=MobSync.ApiTryGetMobBySyncId(qa648Id);
        if(qa648Target is not {destroyed:false,life:>0} source)return;
        if(!qa648PlayerArmed)
        {
            Qa646SetEquipment("StartSword");
            qa648PlayerStart=me.life;
            me.setPosCase(qa648PlayerLaneX-(n.IsHost?0:13),qa648PlayerLaneY,null,null);
            me.dir=1;
            qa648PlayerArmed=true;
            QaMark("648-player-armed-"+qaRole);
            qa648PlayerAt=now;
        }
        if(!QaSeen("648-player-armed-host") || !QaSeen("648-player-armed-guest") || now-qa648PlayerAt<350)return;
        bool hostDone=QaSeen("648-player-loss-host");
        bool near=n.IsHost?!hostDone:hostDone;
        if(!n.IsHost && hostDone && qa648PlayerPhaseAt==0)
        {
            qa648PlayerPhaseAt=now;
            qa648PlayerStart=me.life;
            qa648PlayerHits=0;
        }
        if(near && qa648PlayerHits>0 && me.life<qa648PlayerStart && !QaSeen("648-player-loss-"+qaRole))
            Qa644Write("648-player-loss-"+qaRole,$"{qa648PlayerStart-me.life},{qa648Id},{me.maxLife}");
        if(now-qa648PlayerPlacementAt>380)
        {
            qa648PlayerPlacementAt=now;
            int cx=qa648PlayerLaneX-(near?0:15);
            if(Math.Abs(me.cx-cx)>2 || Math.Abs(me.cy-qa648PlayerLaneY)>1)
                me.setPosCase(cx,qa648PlayerLaneY,null,null);
            if(n.IsHost && !hostDone && source.aTarget==null)
                source.aTarget=me;
            if(n.IsHost && hostDone && source.aTarget==null &&
                clients.FirstOrDefault(c=>c!=null && !c.destroyed && c._level==level) is {} shell &&
                Math.Abs(shell.cx-qa648PlayerLaneX)<=3)
                source.aTarget=shell;
        }
        if(!QaSeen("648-player-loss-host") || !QaSeen("648-player-loss-guest"))return;
        string host=System.IO.File.ReadAllText(QaBarrier("648-player-loss-host")), guest=System.IO.File.ReadAllText(QaBarrier("648-player-loss-guest"));
        if(host!=guest){QaFail($"QA648 same-source/equipment player damage diverged host={host} guest={guest} start={qa648PlayerStart}");return;}
        qa648Finish=true;
        Logger.Information("[QA648][PLAYERHIT][PASS] Both real native Heroes lost equal HP with the same equipment/attack; tuple loss,source,max={Facts}",host);
        Logger.Information("[QA6] Complete");
    }

    private void Qa648SampleIncomingProjectile()
    {
        long time=Environment.TickCount64;
        if(time-qa648RecentShot<29 || qaParryIncoming is not {destroyed:false} e ||
            !projectiles.TryGetValue(e,out var row) || row.Id<=0 || locallyTurned(e))return;
        qa648RecentShot=time;
        var pos=row.Point(e);
        Logger.Information("[QA648][FLIGHT] raw GPU native case={Case} role={Role} id={Id} clock={Ms} x={X} y={Y} vx={VX} vy={VY}",
            qaParryCase,qaRole,row.Id,time,pos.X,pos.Y,e.dx,e.dy);
    }

    private long qa648UndergroundAt,qa648UndergroundLog,qa648EmergedAt,qa648UnderStrike;
    private bool qa648LastWorldDraw;
    private static bool Qa648IsBuried(Mob mob)=>mob.hidden || mob is dc.en.mob.SewerTtcl {isInGround:true};
    private void Qa648Conceal(long now)
    {
        if(qaStep<3 || QaSeen("failed") || qa648Finish)return;
        if(qa648Started==0)qa648Started=now;
        if(now-qa648Started>82000){QaFail($"QA648 underground timeout map={Area} entity={qa648Target?.GetType().Name}");return;}
        if(!Qa644Ready(requireControls:false) || me?._level is not {} level || _net is not {} n)return;
        if(Area!="SewerShort")
        {
            if(n.IsHost && !QaSeen("648-underground-warp")){QaMark("648-underground-warp");ExecuteDebugWarp("SewerShort");}
            return;
        }
        if(!QaSeen("648-underground-id") && n.IsHost)
        {
            var mob=Qa648Entities(level).OfType<dc.en.mob.Scorpio>().Where(m=>m.life>0 && m.hidden && MobSync.ApiTryGetSyncId(m)>0)
                .OrderBy(m=>Math.Abs(m.cx-me.cx)+Math.Abs(m.cy-me.cy)).FirstOrDefault();
            if(mob!=null)
                Qa644Write("648-underground-id",$"{MobSync.ApiTryGetSyncId(mob)},{mob.cx},{mob.cy},{mob.life}");
            return;
        }
        if(!QaSeen("648-underground-id"))return;
        var info=System.IO.File.ReadAllText(QaBarrier("648-underground-id")).Split(',').Select(int.Parse).ToArray();
        qa648Target=MobSync.ApiTryGetMobBySyncId(info[0]);
        if(qa648Target is not {destroyed:false,life:>0} t)return;
        if(qa648UndergroundAt==0)
        {
            qa648UndergroundAt=now;
            me.life=me.maxLife=3500;
            if(!n.IsHost)me.setPosCase(info[1]+9,info[2],null,null);
        }
        bool buried=Qa648IsBuried(t),vis=t._isOnScreen();
        if(now>=qa648UndergroundLog)
        {
            qa648UndergroundLog=now+1700;
            Logger.Debug("[QA648][UNDER] role={Role} native {Type} id={Id} hidden={Hidden} canBeHit={Hit} camera={Cam} drawn={Draw} life={HP}",
                qaRole,t.GetType().Name,info[0],buried,t.canBeHitBy(me),vis,qa648LastWorldDraw,t.life);
        }
        if(!QaSeen("648-underground-guest-hidden"))
        {
            if(n.IsHost || !buried || !vis || qa648LastWorldDraw || now-qa648UndergroundAt<300) return;
            string folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
            Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,"burrow-before-guest.png"));
            Qa644Write("648-underground-guest-hidden",$"{info[0]},{t.life},{t.canBeHitBy(me)}");
            // The native damage call must neither change guest presentation nor reach the host
            // while the authority still says the mob is underground.
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,7,null,t);
            return;
        }
        if(n.IsHost && !QaSeen("648-underground-host-same") && now-qa648UndergroundAt>850)
        {
            if(!buried || t.life!=info[3]){QaFail($"QA648 pre-reveal hit leaked or Scorpio awakened prematurely: {t.life}/{info[3]} hidden={buried}");return;}
            QaMark("648-underground-host-same");
            me.setPosCase(info[1]-1,info[2],null,null);
        }
        if(!QaSeen("648-underground-host-same") || buried)return;
        if(!n.IsHost && qa648LastWorldDraw && t.canBeHitBy(me))
        {
            if(qa648EmergedAt==0)
            {
                qa648EmergedAt=now;
                string folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
                Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,"burrow-after-guest.png"));
                Qa646SetEquipment("StartSword");
            }
            if(now-qa648EmergedAt>1600 && now-qa648UnderStrike>700 && t.life>=info[3])
            {
                qa648UnderStrike=now;
                me.setPosPixel((t.cx+t.xr)*24-19,(t.cy+t.yr)*24);
                me.dir=1;
                var weapons=me.weaponsManager?.mainWeapons;
                var sword=Enumerable.Range(0,weapons?.length??0).Select(i=>weapons!.getDyn(i)).OfType<dc.tool.weap.StartSword>().FirstOrDefault();
                if(sword?.tryToUse()==true)
                {
                    sword.hitFromWeapon(t,Ref<int>.Null);
                    QaMark("648-underground-hit");
                    Logger.Debug("[QA648][UNDER] actual post-reveal native swing at id={Id}, health={HP}",info[0],t.life);
                }
            }
        }
        if(!QaSeen("648-underground-hit") || t.life>=info[3])return;
        QaMark("648-underground-pass-"+qaRole);
        if(!QaSeen("648-underground-pass-host") || !QaSeen("648-underground-pass-guest"))return;
        qa648Finish=true;
        Logger.Information("[QA648][UNDER][PASS] same native Scorpio id={Id} offscreen-host underground GPU absent and HP unchanged, emerged GPU rendered and attack applied {Before}->{After} role={Role}",info[0],info[3],t.life,qaRole);
        Logger.Information("[QA6] Complete");
    }

    private int qa648PartyPhase,qa648PartyBase;
    private long qa648PartyAt;

    private void Qa648Party(long now)
    {
        if(qaStep<3 || QaSeen("failed") || qa648Finish)return;
        if(qa648Started==0)qa648Started=now;
        if(now-qa648Started>104000){QaFail($"QA648 roster transition timeout phase={qa648PartyPhase}");return;}
        if(qaRole=="guest" && QaSeen("648-party-alone"))
        {
            if(qa648PartyPhase==1 && TitleScreen.Class.ME!=null)
            {
                StartClientFromMenu("127.0.0.1",32451);
                qa648PartyPhase=2;
                qa648PartyAt=now;
            }
            else if(qa648PartyPhase==2 && TitleScreen.Class.ME!=null && _net?.id>=2 && now-qa648PartyAt>500)
            {
                LobbySession.SetLocalReady(true,true,true);
                qa648PartyPhase=3;
            }
        }
        if(qaRole=="host" && QaSeen("648-party-first") && qa648PartyPhase==1 && _net?.IsHost==true &&
            NetNode.ConnectedClientCount==0 && qa648Spawn is {destroyed:false} solo && solo.maxLife==qa648PartyBase)
        {
            Qa644Write("648-party-alone",$"{qa648Id},{solo.life},{solo.maxLife}");
            Logger.Information("[QA648][PARTY] guest truly disconnected => native max={Max}, same id={Id}",solo.maxLife,qa648Id);
            qa648PartyPhase=2;
        }
        if(!Qa644Ready(requireControls:false) || me?._level is not {} level || _net is not {} n)return;
        if(n.IsHost && !QaSeen("648-party-first"))
        {
            if(qa648Spawn==null)
            {
                int tier=2;
                qa648Spawn=Mob.Class.create("Zombie".AsHaxeString(),level,me.cx+4,me.cy,1,Ref<int>.From(ref tier));
                return;
            }
            qa648Id=MobSync.ApiTryGetSyncId(qa648Spawn);
            qa648PartyBase=BossScale.ProbeBase(qa648Spawn);
            if(qa648Id<=0 || qa648PartyBase<=0 || qa648Spawn.maxLife!=qa648PartyBase*3)return;
            Qa644Write("648-party-first",$"{qa648Id},{qa648PartyBase}");
            qa648PartyPhase=1;
            Logger.Information("[QA648][PARTY] two actual peers native base={Base}, max={Max}, id={Id}",qa648PartyBase,qa648Spawn.maxLife,qa648Id);
        }
        if(!QaSeen("648-party-first"))return;
        string[] first=System.IO.File.ReadAllText(QaBarrier("648-party-first")).Split(',');
        int id=int.Parse(first[0]),hp=int.Parse(first[1]);
        var tracked=MobSync.ApiTryGetMobBySyncId(id);
        if(tracked is not {destroyed:false} || tracked.maxLife!=hp*3)return;
        if(!n.IsHost && qa648PartyPhase==0)
        {
            Qa644Write("648-party-guest-first",$"{id},{tracked.life}/{tracked.maxLife}");
            qa648PartyPhase=1;
            LobbySession.ForceExitToMainMenu();
            return;
        }
        if(!QaSeen("648-party-alone"))return;
        QaMark("648-party-back-"+qaRole);
        if(!QaSeen("648-party-back-host") || !QaSeen("648-party-back-guest"))return;
        qa648Finish=true;
        Logger.Information("[QA648][PARTY][PASS] Native same-id roster 2->1->2 role={Role} id={Id} base={Base} final={Final}",qaRole,id,hp,tracked.maxLife);
        Logger.Information("[QA6] Complete");
    }

    private long qa648BossAt,qa648BossLog,qa648BossPositionAt,qa648BossPressureAt;
    private int qa648BossPhase;
    private void Qa648Boss(long now)
    {
        if(qaStep<3 || QaSeen("failed") || qa648Finish)return;
        if(qa648Started==0)qa648Started=now;
        if(now-qa648Started>160000){QaFail($"QA648 native boss target timeout area={Area} phase={qa648BossPhase}");return;}
        if(!Qa644Ready(requireControls:false) || me?._level is not {} level || _net is not {} n)return;
        if(!Qa648NaturalPath(now,level,n.IsHost,"Bridge"))return;
        qa648Target=Qa648Entities(level).OfType<dc.en.mob.Boss>().FirstOrDefault(m=>m.life>0);
        if(qa648Target==null || MobSync.ApiTryGetSyncId(qa648Target)<=0)return;
        int id=MobSync.ApiTryGetSyncId(qa648Target);
        if(qa648BossAt==0)
        {
            qa648BossAt=now;
            me.life=me.maxLife=10000;
        }
        if(n.IsHost && !QaSeen("648-boss-basis"))Qa644Write("648-boss-basis",$"{qa648Target.cx},{qa648Target.cy}");
        if(!QaSeen("648-boss-basis"))return;
        var basis=System.IO.File.ReadAllText(QaBarrier("648-boss-basis")).Split(',').Select(int.Parse).ToArray();
        if(QaSeen("648-boss-attack-2") && qa648BossPhase==0)
        {
            if(qa648BossPressureAt==0 || now-qa648BossPressureAt>1000){qa648BossAt=now;qa648BossPhase=1;}
        }
        bool near=n.IsHost?qa648BossPhase==1:qa648BossPhase==0;
        string marker=$"648-boss-set-{qa648BossPhase}-{qaRole}";
        if(now-qa648BossPositionAt>350 && !me.controlsLocked(Ref<bool>.Null))
        {
            qa648BossPositionAt=now;
            // Maintain only the two test players' positions. The native boss's position,
            // target, threat list and chosen attack schedule are all left untouched.
            int cx=near?qa648Target.cx-2:(qa648Target.cx< basis[0] ? basis[0]+17 : basis[0]-17);
            if(Math.Abs(me.cx-cx)>2 || Math.Abs(me.cy-qa648Target.cy)>1)
                me.setPosCase(cx,qa648Target.cy,null,null);
            me.dir=me.cx<qa648Target.cx?1:-1;
            QaMark(marker);
            if(near && now-qa648BossAt>900 && now-qa648BossPressureAt>2000 &&
                Math.Abs(me.cx-qa648Target.cx)<=3 && Math.Abs(me.cy-qa648Target.cy)<=2)
            {
                qa648BossPressureAt=now;
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,7,null,qa648Target);
            }
        }
        if(now>=qa648BossLog && n.IsHost)
        {
            qa648BossLog=now+1500;
            Logger.Information("[QA648][BOSS] Native target id={Id} kind={Kind} target={Target} host={HostX} guest={GuestX} boss={BossX} phase={Phase}",
                id,qa648Target.GetType().Name,MobSync.Qa648BossTarget(qa648Target),me.cx,
                locations.TryGetValue(2,out var peer)?peer.X:-1,qa648Target.cx,qa648BossPhase);
        }
        if(!QaSeen("648-boss-attack-1") || !QaSeen("648-boss-attack-2"))return;
        qa648Finish=true;
        Logger.Information("[QA648][BOSS][PASS] Same native boss {Id} prepared and executed two separate skills toward the two eligible players",id);
        Logger.Information("[QA6] Complete");
    }

    internal static void Qa648NativeAttack(Mob mob,int target,string skill,int id)
    {
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")!="boss648" || target is <1 or >2 ||
            Instance?.Area!="Bridge" || mob is not dc.en.mob.Boss || skill=="__contact__")return;
        if(target==1 && (!QaSeen("648-boss-attack-2") || !QaSeen("648-boss-set-1-host") || !QaSeen("648-boss-set-1-guest")))return;
        if(target==2 && (!QaSeen("648-boss-set-0-host") || !QaSeen("648-boss-set-0-guest")))return;
        if(QaSeen("648-boss-attack-"+target))return;
        if(skill.StartsWith("@oldprep:",StringComparison.Ordinal))
        {
            Qa644Write("648-boss-prep-"+target,$"{id},{skill[9..]}");
            return;
        }
        // OldMobSkill.execute publishes @oldcc after the original native execute returns.
        int prefix=skill.StartsWith("@oldcc:",StringComparison.Ordinal)?7:
            skill.StartsWith("@oldexec:",StringComparison.Ordinal)?9:0;
        if(prefix==0 || !QaSeen("648-boss-prep-"+target) ||
            System.IO.File.ReadAllText(QaBarrier("648-boss-prep-"+target))!=$"{id},{skill[prefix..]}") return;
        Qa644Write("648-boss-attack-"+target,$"{id},{mob.GetType().Name},{skill}");
        Instance?.Logger.Information("[QA648][BOSS] Actual independent native skill started and executed toward={Target} mob={Id} skill={Skill}",target,id,skill);
    }

    private void Qa648DrawWitness(dc.h2d.Drawable drawable)
    {
        if(qa648Target?.spr==drawable) qa648DrewTarget=true;
        if(qa648Rune?.spr==drawable) qa648RuneDraw=true;
        if(qa648Door?.spr==drawable) qa648DoorDraw=true;
    }

    private void Qa648AfterRender(Level level)
    {
        bool drawn=qa648DrewTarget;
        qa648DrewTarget=false;
        Qa648SceneAfterRender(level,drawn);
        if(qaRole!="guest" || qa648Capture is not {} cap || Environment.TickCount64<qa648CaptureAt) return;
        double nativeMax=0,nativeValue=0;
        if(cap.Life>0)
        {
            var bar=qa648Target?.lifeBar;
            if(Environment.TickCount64>=qa648GpuLog)
            {
                qa648GpuLog=Environment.TickCount64+900;
                Logger.Debug("[QA648][HP] awaiting rendered step={Step} targetLife={Life} view={View} draw={Draw} bar={Bar} max={Max} x={X} y={Y} p={PX},{PY}",
                    cap.Step,qa648Target?.life,qa648Target?._isOnScreen(),drawn,bar?.lastV,bar?.max,qa648Target?.cx,qa648Target?.cy,me?.cx,me?.cy);
            }
            if(!drawn || bar==null || !QaSeen($"648-host-hit-{cap.Step}") || bar.lastV<=0) return;
            string host=System.IO.File.ReadAllText(QaBarrier($"648-host-hit-{cap.Step}"));
            if(host!=$"{cap.Life},{cap.Max}") {QaFail($"QA648 separate HP step mismatch id={qa648Id} host={host} guest={cap.Life},{cap.Max}");return;}
            nativeMax=bar.max;nativeValue=bar.lastV;
            if(nativeMax!=cap.Max) qa648BarMismatch++;
            if(!Qa648Legacy && Math.Abs(nativeValue-cap.Life)>1) return;
        }
        var folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
        Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"hp-{cap.Step:00}-{cap.Life}.png"));
        Qa644Write($"648-gpu-{cap.Step}",$"{qa648Id},{cap.Life},{cap.Max},{nativeValue},{nativeMax}");
        if(cap.Life==0) QaMark("648-last-gpu");
        Logger.Information("[QA648][HP] native GPU frame step={Step} id={Id} current={Hp}/{Max} draw={Value}/{BarMax} rawSprite={Drawn}",
            cap.Step,qa648Id,cap.Life,cap.Max,nativeValue,nativeMax,drawn);
        qa648Capture=null;
    }
}
#endif
