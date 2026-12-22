#if TOGETHER_QA
using dc.pr;
using Room=dc.level.Room;
using dc.en;
using dc.en.mob;
using dc.tool;
using dc.tool.mainSkills;
using HaxeProxy.Runtime;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using System.Text;
using dc.hl.types;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private Fly? qa6411Fly;
    private Grenade? qa6411Bomb;
    private long qa6411FlySince,qa6411DodgeAt,qa6411FlySurvived;
    private int qa6411DodgeCount;
    private bool qa6411FlyInsideBombTick;

    private void Qa6411InstallFlyWitness()
    {
        if(Qa645Scenario is not ("fly6411" or "fly6411load") || qaRole!="host")return;
        Hook_Grenade.fixedUpdate+=(orig,bomb)=>
        {
            if(qa6411Bomb!=bomb || qa6411Fly is not {destroyed:false,life:>0} fly || fly._level!=bomb._level)
            {orig(bomb);return;}
            int life=fly.life;
            bool candidate=System.Math.Abs(fly.cx-bomb.cx)<=5 && System.Math.Abs(fly.cy-bomb.cy)<=5;
            if(candidate)qa6411FlyInsideBombTick=true;
            try
            {
                orig(bomb);
                if(candidate && fly.life!=life && qa6411FlyInsideBombTick)
                {
                    qa6411FlySurvived=Environment.TickCount64;
                    Qa644Write("6411-fly-real-hit",$"native BombDodge -> Grenade.fixedUpdate -> Fly#{MobSync.ApiTryGetSyncId(fly)}: {life}->{fly.life}; ordinary native cooldown={fly.cd?.fastCheck!=null}");
                    Logger.Information("[QA6411][FLY] Native dodge-grenade hit real Fly HP {Before}->{After}, native cooldown={State}",life,fly.life,fly.cd?.fastCheck!=null);
                }
            }
            finally
            {
                qa6411FlyInsideBombTick=false;
            }
        };
    }

    private bool Dispatch6411(long now)
    {
        if(Qa6411ThreatProof(now))return true;
        if(Qa645Scenario is not ("fly6411" or "fly6411load"))return false;
        if(qaStep<3 || QaSeen("failed") || QaSeen("6411-fly-pass-"+qaRole))return true;
        if(!Qa644Ready(false) || me?._level is not {} l || _net is not {} n)return true;
        if(!Qa648NaturalPath(now,l,n.IsHost,"PrisonRoof"))return true;
        if(qa6411FlySince==0)qa6411FlySince=now;
        if(now-qa6411FlySince>53000)
        {QaFail($"6411 native BombDodge witness did not trigger role={qaRole}, target={qa6411Fly?.GetType().Name}, dodge={qa6411DodgeCount}, bomb={qa6411Bomb!=null}");return true;}
        if(n.IsHost && !QaSeen("6411-fly-real-hit"))
        {
            if(qa6411Fly==null)
            {
                var mob=Qa648Entities(l).OfType<Fly>().FirstOrDefault(f=>!f.destroyed && f.life>0);
                if(mob==null)return true;
                qa6411Fly=mob;
                var affix="BombDodge".AsHaxeString();
                InventItem? item=null;
                foreach(var id in new[]{"Talisman1","Talisman","StartAmulet"})
                {
                    var native=InventItem.Class.fromItem(id.AsHaxeString(),null);
                    if(native?._itemData==null)continue;
                    native.setItemLevel(12);
                    if(!native.canReceiveAffix(affix))continue;
                    native.addAffix(affix,Ref<bool>.Null);
                    if(!native.hasAffix(affix))continue;
                    item=native;break;
                }
                if(item==null){QaFail("No native amulet accepts BombDodge");return true;}
                me.inventory.removeAllEquipments();
                me.inventory.add(item);me.inventory.equip(item);
                me.onEquipedItemsChange(Ref<bool>.Null,Ref<bool>.Null,Ref<bool>.Null);
                if(!me.inventory.hasEquipedAffix("BombDodge".AsHaxeString()))
                {QaFail("No equipped real BombDodge affix");return true;}
                Qa644Write("6411-fly-native-id",$"{MobSync.ApiTryGetSyncId(mob)},{mob.cx},{mob.cy}");
            }
            if(now-qa6411DodgeAt<6100 || qa6411Fly.destroyed)return true;
            qa6411DodgeAt=now;
            qa6411DodgeCount++;
            var old=Qa648Entities(l).OfType<Grenade>().ToHashSet();
            me.setPosCase(qa6411Fly.cx,qa6411Fly.cy,null,null);
            if(me.mainSkillsManager?.getMainSkill(DodgeRoll.Class) is not DodgeRoll roll)
            {QaFail("native DodgeRoll unavailable");return true;}
            roll.start();
            qa6411Bomb=Qa648Entities(l).OfType<Grenade>().FirstOrDefault(g=>!old.Contains(g) && !g.destroyed);
            if(qa6411Bomb==null)
            {
                roll.onStart();
                qa6411Bomb=Qa648Entities(l).OfType<Grenade>().FirstOrDefault(g=>!old.Contains(g) && !g.destroyed);
            }
            Logger.Information("[QA6411][FLY] Driven by real DodgeRoll/BombDodge native grenade={Native} target={Id}",qa6411Bomb!=null,MobSync.ApiTryGetSyncId(qa6411Fly));
        }
        else if(QaSeen("6411-fly-real-hit"))
        {
            if(qa6411FlySurvived==0)qa6411FlySurvived=now;
            if(now-qa6411FlySurvived<6000)return true;
            QaMark("6411-fly-pass-"+qaRole);
            Logger.Information("[QA6] Complete");
        }
        return true;
    }

    private Mob? qa6411ThreatMob;
    private long qa6411ThreatSince,qa6411ThreatTick,qa6411ThreatLog,qa6411ThreatAt,qa6411KeepAt;
    private int qa6411ThreatStage,qa6411GuestShots;
    private long qa6411LastShot,qa6411SameNameAt,qa6411GuestFocusUntil;
    private int qa6411ThreatBefore;
    private bool qa6411BossWakeSwing;
    private const string Qa6411TwinName="TwinFixture";

    private bool Qa6411ThreatProof(long now)
    {
        bool bossOnly=Environment.GetEnvironmentVariable("QA6411_BOSS_ONLY")=="1";
        bool ordinaryOnly=Environment.GetEnvironmentVariable("QA6411_ORDINARY_ONLY")=="1";
        if(Qa645Scenario is not ("threat6411" or "threat651"))return false;
        if(qaStep<3 || QaSeen("failed") || QaSeen("6411-threat-done-"+qaRole))return true;
        if(qaRole=="guest" && qa6411ThreatStage==8 && dc.pr.TitleScreen.Class.ME!=null)
        {
            QaMark("6411-threat-guest-title");
            QaMark("6411-threat-done-guest");
            Logger.Information("[QA6] Complete");
            return true;
        }
        if(qaRole=="guest" && qa6411ThreatStage!=8 && Area=="Bridge" &&
            QaSeen("6411-threat-boss-shift") && QaSeen("6411-threat-boss-skill-2") && QaSeen("6411-threat-boss-skill-1"))
        {
            qa6411ThreatStage=8;
            Logger.Information("[QA6411][THREAT] Guest returning to native title after both witnessed skills");
            LobbySession.ForceExitToMainMenu();
            return true;
        }
        if(qaRole=="host" && QaSeen("6411-threat-guest-title") && NetNode.ConnectedClientCount==0 &&
            me?._level is { } solo && qa6411ThreatMob is {life:>0,destroyed:false} lastBoss)
        {
            if(now-qa6411ThreatTick>300 && !me.controlsLocked(Ref<bool>.Null))
            {
                qa6411ThreatTick=now;
                me.setPosCase(lastBoss.cx-2,lastBoss.cy,null,null);
            }
            if(MobSync.Qa6411ActualAttackTarget(lastBoss)==1)
            {
                if(qa6411ThreatStage!=7){qa6411ThreatStage=7;qa6411KeepAt=now;}
                if(now-qa6411KeepAt>2700)
                {
                    Qa644Write("6411-threat-boss-alone",$"{MobSync.ApiTryGetSyncId(lastBoss)}; guest actually left, boss still attacks 1");
                    QaMark("6411-threat-done-host");Logger.Information("[QA6] Complete");
                }
            }
            return true;
        }
        if(!Qa644Ready(false) || me?._level is not {} l || _net is not {} n)return true;
        if(qa6411ThreatSince==0)qa6411ThreatSince=now;
        if(now-qa6411ThreatSince>158000)
        {QaFail($"6411 native target witness timeout role={qaRole} phase={qa6411ThreatStage} map={Area} target={qa6411ThreatMob?.GetType().Name}");return true;}
        if(now-qa6411SameNameAt>1450)
        {
            qa6411SameNameAt=now;
            n.SendUsername(Qa6411TwinName);
            if(n.TryGetRemoteUsername(n.IsHost?2:1,out var seen)&&seen==Qa6411TwinName)
                QaMark("6411-threat-twin-"+qaRole);
        }
        if(!QaSeen("6411-threat-twin-host") || !QaSeen("6411-threat-twin-guest"))return true;
        if(ordinaryOnly && QaSeen("6411-threat-decay"))
        {
            QaMark("6411-threat-done-"+qaRole); Logger.Information("[QA6] Complete"); return true;
        }
        if(qa6411ThreatStage<4 && (bossOnly || QaSeen("6411-threat-decay") || QaSeen("651-threat-ordinary-incomplete")))
        {
            qa6411ThreatStage=4;
            qa6411ThreatMob=null;
            qa6411ThreatAt=qa6411KeepAt=0;
        }
        bool ordinary=qa6411ThreatStage<4;
        if(!Qa648NaturalPath(now,l,n.IsHost,ordinary?"PrisonRoof":"Bridge"))return true;
        string mode=ordinary?"ordinary":"boss";
        if(n.IsHost && !QaSeen("6411-threat-"+mode+"-id"))
        {
            qa6411ThreatMob=Qa648Entities(l).OfType<Mob>().Where(m=>m.life>0 && MobSync.ApiTryGetSyncId(m)>0 &&
                (ordinary?m is Archer:m is Boss) && l.map.getRoomAt(m.cx,m.cy) is {} r && r.wid>=11 &&
                (!ordinary || Enumerable.Range(0,7).Any(offset=> {
                    int x=m.cx-6+offset;
                    return Enumerable.Range(x,7).All(tile=>l.map.getRoomAt(tile,m.cy)?.id==r.id &&
                        System.Math.Abs(l.map.getGroundY(tile,m.cy)-m.cy)<=1);
                })))
                .OrderBy(m=>ordinary?System.Math.Abs(m.cx-114):0).FirstOrDefault();
            if(qa6411ThreatMob!=null)
                Qa644Write("6411-threat-"+mode+"-id",$"{MobSync.ApiTryGetSyncId(qa6411ThreatMob)},{qa6411ThreatMob.cx},{qa6411ThreatMob.cy}");
            return true;
        }
        if(!QaSeen("6411-threat-"+mode+"-id"))return true;
        var basis=System.IO.File.ReadAllText(QaBarrier("6411-threat-"+mode+"-id")).Split(',').Select(int.Parse).ToArray();
        int id=basis[0];
        if(qa6411ThreatMob is {destroyed:true} || qa6411ThreatMob!=null && qa6411ThreatMob._level!=l)qa6411ThreatMob=null;
        qa6411ThreatMob??=MobSync.ApiTryGetMobBySyncId(id);
        if(qa6411ThreatMob is not {destroyed:false,life:>0} mob)return true;
        if(qa6411ThreatAt==0)
        {
            qa6411ThreatAt=now;
            me.maxLife=me.life=5000; // Test-player endurance only, enemy HP/AI remain native.
            if(ordinary && !n.IsHost)Qa646SetEquipment("StartSword");
        }
        if(now-qa6411ThreatTick>225 && !me.controlsLocked(Ref<bool>.Null))
        {
            qa6411ThreatTick=now;
            var room=l.map.getRoomAt(mob.cx,mob.cy);
            if(room==null)return true;
            int near=n.IsHost?(ordinary?1:2):(ordinary?5:4);
            // The Concierge's real arena leash starts before its outer room ends. Keep the two
            // test players inside that combat area, continuing ordinary movement and swings.
            int side=ordinary?(room.x+room.wid-1-mob.cx>=7?1:-1):(mob.cx<59?1:-1);
            int offset=side*near;
            int cx=System.Math.Clamp(mob.cx+offset,room.x+1,room.x+room.wid-2);
            int cy=l.map.getGroundY(cx,mob.cy);
            if(System.Math.Abs(cy-mob.cy)>1)
            {
                cx=System.Math.Clamp(mob.cx-offset,room.x+1,room.x+room.wid-2);
                cy=l.map.getGroundY(cx,mob.cy);
                if(System.Math.Abs(cy-mob.cy)>1)return true;
            }
            if(me.cx!=cx || System.Math.Abs(me.cy-mob.cy)>1)me.setPosCase(cx,mob.cy,null,null);
            me.dir=cx>mob.cx?-1:1;
            if(me.life>0 && me.life<2000)me.life=me.maxLife;
        }
        if(!ordinary && n.IsHost && !qa6411BossWakeSwing && now-qa6411ThreatAt>=2600 &&
            MobSync.Qa6411ActualAttackTarget(mob)==0 && System.Math.Abs(me.cx-mob.cx)<=3 && System.Math.Abs(me.cy-mob.cy)<=2)
        {
            // Ordinary native starter swing if the arena did not already acquire an opponent.
            // Record the comparison only after this swing; there are no further boss hits.
            qa6411BossWakeSwing=true;
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,7,null,mob);
            Logger.Information("[QA6411][THREAT] arena host made one native warm-up hit");
        }

        if(ordinary)
        {
            // After one admitted hit its nine-second threat window fully expires.
            // Continue to the independent Boss scenario instead of waiting on a
            // handoff that can no longer happen without giving the guest a new hit.
            if(n.IsHost && Qa645Scenario=="threat651" && Environment.GetEnvironmentVariable("QA651_THREAT_COVER_BOSS")=="1" &&
                QaSeen("6411-threat-guest-real-hit") && now-qa6411ThreatAt>23600 && !QaSeen("6411-threat-decay"))
            {
                Qa644Write("651-threat-ordinary-incomplete",$"mob={id}; stage={qa6411ThreatStage}; accepted hit's threat window expired; do not count full handoff");
                qa6411ThreatStage=4;qa6411ThreatMob=null;qa6411ThreatAt=qa6411KeepAt=0;
                return true;
            }
            if(!n.IsHost)
            {
                if(QaSeen("6411-threat-distance") && !QaSeen("6411-threat-burst") &&
                    !QaSeen("6411-threat-guest-real-hit") && now-qa6411LastShot>1500 &&
                    System.Math.Abs(me.cx-mob.cx)<=6)
                {
                    qa6411LastShot=now;
                    qa6411GuestShots++;
                    if(qa6411GuestShots>2){QaFail("6411 guest native hit wasn't admitted");return true;}
                    int before=mob.life;
                    _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,System.Math.Max(12,mob.maxLife*.26),null,mob);
                    Logger.Information("[QA6411][THREAT] guest native accepted-damage test id={Id}, local {Before}->{After}",id,before,mob.life);
                    if(mob.life<before)Qa644Write("6411-threat-guest-real-hit",$"{id}:{before}->{mob.life}");
                }
                return true;
            }
            var actual=MobSync.Qa6411ActualAttackTarget(mob);
            if(!QaSeen("651-threat-separate-mobs") && MobSync.ApiTryGetSyncId(mob)>0)
            {
                var other=Qa648Entities(l).OfType<Mob>().FirstOrDefault(candidate=>candidate!=mob &&
                    candidate.life>0 && MobSync.ApiTryGetSyncId(candidate)>0 &&
                    (MobSync.Qa6411ActualAttackTarget(candidate),actual) is (1,2) or (2,1));
                if(other!=null)
                    Qa644Write("651-threat-separate-mobs",$"same native map, concurrent actual aTargets mob {id}->{actual} and mob {MobSync.ApiTryGetSyncId(other)}->{MobSync.Qa6411ActualAttackTarget(other)}");
            }
            int hostDist=System.Math.Abs(me.cx-mob.cx);
            int guestDist=locations.TryGetValue(2,out var peer)?System.Math.Abs(peer.X-mob.cx):999;
            if(now-qa6411ThreatLog>900)
            {
                qa6411ThreatLog=now;
                Logger.Information("[QA6411][THREAT] ordinary id={Id} target={Target} hostDist={HostDist} guestDist={GuestDist} life={Life} phase={Stage} AI-locked={Locked} mobtile={X},{Y}",
                    id,actual,hostDist,guestDist,mob.life,qa6411ThreatStage,mob.aiLocked(),mob.cx,mob.cy);
                if(Qa645Scenario=="threat651")
                    Logger.Information("[QA651][THREAT] ordinary #{Id} {Witness}",id,MobSync.Qa651TargetWitness(mob));
            }
            if(qa6411ThreatStage==0 && now-qa6411ThreatAt>1750 && actual==1 && guestDist>=hostDist+2 && guestDist<=7)
            {
                qa6411ThreatBefore=mob.life;
                Qa644Write("6411-threat-distance",$"id={id}; target 1; host tiles={hostDist}; guest tiles={guestDist}; HP={mob.life}; both display same name");
                qa6411ThreatStage=1;
            }
            if(qa6411ThreatStage==1 && QaSeen("6411-threat-guest-real-hit") && mob.life<qa6411ThreatBefore &&
                actual==2 && guestDist>=hostDist+2)
            {
                Qa644Write("6411-threat-burst",$"same mob {id}; target 1->2 with guest farther {guestDist}>{hostDist}; host HP {qa6411ThreatBefore}->{mob.life}");
                qa6411ThreatStage=2;
                qa6411KeepAt=now;
            }
            if(qa6411ThreatStage==2 && actual==2)qa6411GuestFocusUntil=now;
            if(qa6411ThreatStage==2 && qa6411GuestFocusUntil-qa6411KeepAt>450 && now-qa6411KeepAt>3850 &&
                actual==1 && guestDist>=hostDist+2 && mob.life<qa6411ThreatBefore)
            {
                Qa644Write("6411-threat-decay",$"same mob {id}; target 2->1 without more hits, elapsed {now-qa6411KeepAt} ms; target 2 observed through {qa6411GuestFocusUntil-qa6411KeepAt} ms");
                qa6411ThreatStage=4;
                qa6411ThreatMob=null;
                qa6411ThreatAt=qa6411KeepAt=0;
            }
            return true;
        }

        if(!n.IsHost)return true;
        var whom=MobSync.Qa6411ActualAttackTarget(mob);
        int h=System.Math.Abs(me.cx-mob.cx);
        int g=locations.TryGetValue(2,out var nearGuest)?System.Math.Abs(nearGuest.X-mob.cx):999;
        long chase=MobSync.Qa6411ChasedFor(mob);
        if(now-qa6411ThreatLog>1000)
        {
            qa6411ThreatLog=now;
            Logger.Information("[QA6411][THREAT] Boss {Id} actual target={Target} host={HostDist} guest={GuestDist} chaseMs={Time} nativeLock={Lock} bossxy={BX},{BY} heroxy={HX},{HY} rooms={BossRoom}/{HostRoom}",id,whom,h,g,chase,mob.aiLocked(),mob.cx,mob.cy,me.cx,me.cy,l.map.getRoomAt(mob.cx,mob.cy)?.id,l.map.getRoomAt(me.cx,me.cy)?.id);
            if(Qa645Scenario=="threat651")
                Logger.Information("[QA651][THREAT] boss #{Id} {Witness}",id,MobSync.Qa651TargetWitness(mob));
        }
        if(!QaSeen("6411-threat-boss-start") && whom==1 && g>=h+2 && g<=7)
        {
            qa6411KeepAt=now;
            Qa644Write("6411-threat-boss-start",$"{id}; target 1; distances {h},{g}; normal HP={mob.life}");
        }
        if(QaSeen("6411-threat-boss-start") && !QaSeen("6411-threat-boss-shift") && whom==2 &&
            now-qa6411KeepAt>=6500 && g>=h+2 && mob.life==int.Parse(System.IO.File.ReadAllText(QaBarrier("6411-threat-boss-start")).Split('=')[^1]))
        {
            Qa644Write("6411-threat-boss-shift",$"{id}; target 1->2; guest still farther ({g}>{h}); no damage; chase {now-qa6411KeepAt} ms");
        }
        return true;
    }

    internal static void Qa6411NativeBossAttack(Mob mob,int user,string skill,int id)
    {
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is not ("threat6411" or "threat651") || mob is not Boss || user is <1 or >2 ||
            !QaSeen("6411-threat-boss-start") || user==2 && !QaSeen("6411-threat-boss-shift"))return;
        if(skill.StartsWith("@oldprep:",StringComparison.Ordinal))
            Qa644Write("6411-threat-boss-prep-"+user,$"{id}/{skill[9..]}");
        int prefix=skill.StartsWith("@oldcc:",StringComparison.Ordinal)?7:
            skill.StartsWith("@oldexec:",StringComparison.Ordinal)?9:0;
        if(prefix>0 && QaSeen("6411-threat-boss-prep-"+user) &&
            System.IO.File.ReadAllText(QaBarrier("6411-threat-boss-prep-"+user))==$"{id}/{skill[prefix..]}")
            Qa644Write("6411-threat-boss-skill-"+user,$"{id}/{skill}");
    }

    private Level? qa6411BrokenWorld;
    private int qa6411Divergence;
    private long qa6411ChangedAt;
    private static readonly string[] Qa6411Divergences=["map","run"];

    private bool Qa6411ExerciseLiveRecovery(NetNode n,Level l,long now)
    {
        if(Environment.GetEnvironmentVariable("QA6411_LIVE")!="1")return true;
        if(n.IsHost)return QaSeen("6411-live-repaired-run");
        if(qa6411Divergence>=Qa6411Divergences.Length)return true;
        var kind=Qa6411Divergences[qa6411Divergence];
        if(qa6411BrokenWorld==null)
        {
            if(qa6411ChangedAt!=0 && now-qa6411ChangedAt<4200)return false;
            qa6411BrokenWorld=l;
            qa6411ChangedAt=now;
            if(kind=="map")l.map.seed=619024;
            else l.game.data.gameSeed=883844;
            Qa644Write("6411-live-perturbed-"+kind,CurrentNativeWorld(l).Summary());
            Logger.Information("[QA6411] Guest-only live {Kind} is now {Observed}",kind,CurrentNativeWorld(l).Summary());
            return false;
        }
        if(now-qa6411ChangedAt>34000){QaFail($"6411 {kind} divergence was not corrected");return false;}
        if(l==qa6411BrokenWorld || l.map.seed!=883827 || l.game.data.gameSeed!=883823 ||
            !TravelReady || following!=0 || !MayMergeNativeWorld(n))return false;
        Qa644Write("6411-live-repaired-"+kind,CurrentNativeWorld(l).Summary());
        Logger.Information("[QA6411] Guest native {Kind} recovery completed using a new actual level: {Observed}",kind,CurrentNativeWorld(l).Summary());
        qa6411BrokenWorld=null;
        qa6411ChangedAt=now;
        qa6411Divergence++;
        return qa6411Divergence==Qa6411Divergences.Length;
    }

    private void Qa6411CaptureNativeLore(Level level,string role)
    {
        if(Environment.GetEnvironmentVariable("QA6411_PERTURB")!="1" || level.map?.id?.ToString() is not {} name ||
            name is not ("T_Roof" or "PrisonRoof"))return;
        var map=level.map;
        var sb=new StringBuilder();
        sb.AppendLine(CurrentNativeWorld(level).Summary());
        for(int i=0;i<map.rooms.length;i++)
        {
            if(map.rooms.getDyn(i) is not Room r)continue;
            var isLore=(r.rType?.ToString()??"").Contains("lore",StringComparison.OrdinalIgnoreCase) ||
                (r.tplName?.ToString()??"").Contains("lore",StringComparison.OrdinalIgnoreCase);
            if(!isLore && r.npcs is not {length:>0})continue;
            sb.Append($"{r.id}:{r.rType}/{r.tplName}@{r.x},{r.y}");
            for(int j=0;r.npcs!=null && j<r.npcs.length;j++)sb.Append($"|{r.npcs.getDyn(j)}");
            sb.AppendLine();
        }
        sb.AppendLine($"nativeLoreManagers={level.loreManagers?.length??0}");
        Qa644Write("6411-lore-"+name+"-"+role,sb.ToString());
    }

    private void Qa6411PerturbGenerator(Game g,string map,ref int? seed)
    {
        if(Environment.GetEnvironmentVariable("QA6411_PERTURB")!="1" || map is not ("T_Roof" or "PrisonRoof") ||
            QaSeen("6411-perturb-"+map) || g.user is not {} u)return;
        seed=619024;
        var nativeKey="WallJumpKey".AsHaxeString();
        u.itemMeta?.addPermanentItem(nativeKey);
        if(u.story is {} story)
        {
            var lore=new ArrayBytes_Int();
            for(int depth=1;depth<=14;depth++)lore.push(depth);
            story.plannedLores=lore;
        }
        QaMark("6411-perturb-"+map);
        Logger.Information("[QA6411] Isolated guest input differs before native generation map={Map}: force={Seed}, rune={Rune}, lore={Lore}",
            map,seed,u.itemMeta?.hasPermanentItem(nativeKey),u.story?.plannedLores?.length);
    }
}
#endif
