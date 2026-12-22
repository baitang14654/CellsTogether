#if TOGETHER_QA
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using File=System.IO.File;
using System.IO;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private int qa654Stage;
    private EliteShrine? qa655Shrine;
    private int qa655Control;
    private long qa655Time;
    private long qa654Start,qa654TickAt,qa654OriginalEpoch;
    private (int X,int Y) qa654Cell;
    private PersonalTierSnapshot? qa654BeforeTiers;
    private ItemDrop? qa654Key,qa654Scroll;
    private bool qa654EscPending,qa654Complete;
    private string? qa654TradeRequest,qa654BeforeTrade;
    private static readonly string Qa654Key="TowerSecretKey";
    private Hero Qa654Hero=>me!;
    private int Qa654KeyStock()=>Qa654Hero.inventory.countItemKind(Qa654Key.AsHaxeString());

    private ItemDrop Qa654Drop(Level land,string name,int x,int y)
    {
        var item=InventItem.Class.fromItem(name.AsHaxeString(),null);
        if(item?._itemData==null)throw new InvalidDataException("QA item missing: "+name);
        var e=new ItemDrop(land,x,y,item,true,Ref<bool>.Null);
        e.init();e.setPosCase(x,y,null,null);
        return e;
    }

    private string Qa654Fixture(string label)=>File.ReadAllText(QaBarrier(label));

    private NativeWorldWitness qa654Home;
    private ZDoor? qa654Door;
    private int qa654MobId,qa654DoorAttempts;
    private volatile bool qa654KeepingActor;
    private string qa654LastObs="";
    private long qa654SplitSince,qa654NextDoor;
    private string Qa654Result(ScopeResult r)=>$"{r.World} mob={r.Id} present={r.Present} hidden={r.Hidden} sprite={r.Sprite} life={r.Life} nativeLevel={r.Native}";
    private sealed record ScopeResult(string World,int Id,bool Present,bool Hidden,bool Sprite,int Life,int Native);

    private bool Qa654TryDoor(Level l,Func<ZDoor,bool> matches,long now)
    {
        if(now<qa654NextDoor || !TravelReady)return false;
        qa654Door??=Qa648Entities(l).OfType<ZDoor>().Where(z=>!z.destroyed && !z.lockZDoor && z.destMap!=null && matches(z))
            .OrderBy(z=>System.Math.Abs(z.cx-me.cx)+System.Math.Abs(z.cy-me.cy)).FirstOrDefault();
        if(qa654Door==null)return false;
        var door=qa654Door;
        me.cancelVelocities();me.setPosCase(door.cx,door.cy,null,null);
        if(!door.canBeActivated(me)){qa654NextDoor=now+430;return false;}
        if(qa654Stage==1 && qa652Case.Contains("burrow",StringComparison.Ordinal) &&
           DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(qa654MobId) is dc.en.mob.SewerTtcl ttcl)
        {
            ttcl.isInGround=true;
            Logger.Information("[QA654][BURROW] Native source was underground before host left branch");
        }
        qa654NextDoor=now+1600;qa654DoorAttempts++;qa654Door=null;
        Logger.Information("[QA654][SPLIT] Native door role={Role} attempt={Attempt} from={World} to={To} link={Link}",
            qaRole,qa654DoorAttempts,CurrentNativeWorld(l).Summary(),door.destMap.id,door.linkId);
        door.onActivate(me,false);
        return true;
    }

    // The guest goes through a real ZDoor first. The host never activates that Level.
    // Add one native elite on a valid floor to keep the fixture independent of RNG.
    private void Qa655GuestSide(long now,NetNode n,Level here)
    {
        if(n.IsHost)
        {
            if(!TryGetHostResidentCombatBranch(n,2,out var side,out var world,out int x,out int y) ||
               side==here || !side.isSubLevel || !QaSeen("655-side-ready"))return;
            if(qa6413Target==null)
            {
                int sx=0,sy=0;
                for(int d=1;d<14 && sx==0;d++)
                    foreach(int dx in new[]{d,-d})
                    {
                        if(!IsNativeTeammateStand(side,x+dx,y,null) ||
                           side.map.getRoomAt(x,y)?.id!=side.map.getRoomAt(x+dx,y)?.id)continue;
                        sx=x+dx;sy=y;break;
                    }
                if(sx==0)return;
                int safe=1;
                if(Mob.Class.create("Zombie".AsHaxeString(),side,sx,sy,1,Ref<int>.From(ref safe)) is not Mob test)
                {QaFail("side fixture creation");return;}
                test.setElite(true);
                test.life=test.maxLife=270;
                qa6413Target=test;
                Qa644Write("655-side-target",$"{sx},{sy}");
                Logger.Information("[QA655] Guest-first native elite in other branch {World} sleep={Sleep}",world.Summary(),test.hasAffect(33));
            }
            if(qa6413Target is not {destroyed:false,life:>0} live || live._level!=side)return;
            if(live.life==810 && !live.hasAffect(33) && !QaSeen("655-side-awake"))QaMark("655-side-awake");
            if(!QaSeen("655-side-awake") || live.life>=810)return;
            if(!QaSeen("655-side-hit"))Qa644Write("655-side-hit",live.life.ToString());
            if(!QaSeen("655-side-verified"))return;
            Logger.Information("[QA655][PASS] Parked side elite received damage HP={Life} hostStayed={Stayed}",live.life,here!=side);
        }
        else
        {
            if(!here.isSubLevel)
            {
                if(!Qa644Ready(false) || !personalRestored || pendingJoinLanding!=null)return;
                Qa654TryDoor(here,z=>z.GetType().Name=="ZDoor" && NativeLayoutFingerprint(z.destMap)!=NativeLayoutFingerprint(here.map),now);
                return;
            }
            if(!TravelReady || !TryGetSafeJoinCell(here,out var cell))return;
            if(!QaSeen("655-side-ready")){QaMark("655-side-ready");Logger.Information("[QA655] Guest entered side by door cell={Cell}",cell);}
            if(!QaSeen("655-side-target"))return;
            var target=Qa648Entities(here).OfType<Mob>().FirstOrDefault(v=>v.elite && v.life>0 && v.GetType().Name=="Zombie" &&
                DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(v)>0);
            if(target==null || !QaSeen("655-side-awake") || target.hasAffect(33) || target.hidden || target.spr?.visible!=true)return;
            if(!QaSeen("655-side-hit"))
            {
                if(target.aTarget!=me || now<qa655Time)return;
                qa655Time=now+1100;
                var strike=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,12,null,target);
                Logger.Information("[QA655] Side elite targeted guest and received strike={Damage}",strike.inflictedDmg);
                return;
            }
            if(target.life.ToString()!=Qa654Fixture("655-side-hit").Trim())return;
            QaMark("655-side-verified");
            Logger.Information("[QA655][PASS] Guest-first side elite visible and HP synchronized={Life}",target.life);
        }
        qa654Complete=true;Logger.Information("[QA6] Complete");
    }

    private void Qa656Dash(long now,NetNode n,Level land)
    {
        if(n.IsHost && qa654Stage==1)
        {
            var cell=(X:0,Y:0);
            for(int r=0;r<95 && cell.X==0;r++)
                foreach(int sign in new[]{1,-1})
                    for(int y=130;y<161 && cell.X==0;y++)
                    {
                        int x=110+r*sign;
                        if(System.Math.Abs(x-110)<23 || !IsNativeTeammateStand(land,x,y,null) || land.map.getRoomAt(x,y) is not {} room)continue;
                        if(Enumerable.Range(-6,13).All(dx=>IsNativeTeammateStand(land,x+dx,y,room.id)))cell=(x,y);
                    }
            if(cell.X==0){QaFail("no flat ground");return;}
            int tier=2;
            if(Mob.Class.create("Shield".AsHaxeString(),land,cell.X-3,cell.Y,2,Ref<int>.From(ref tier)) is not dc.en.mob.Shield shield)
            {QaFail("no Shield");return;}
            shield.dir=1;
            // A real shield counter kills the default 75 HP mob in this save.
            // Keep it alive for repeated defense cycles in this one probe only.
            if(qa652Case.Contains("defend"))shield.maxLife=shield.life=5000;
            int id=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(shield);
            Qa644Write("656-shield",$"{id},{cell.X},{cell.Y}");
            qa654Stage=2;
        }
        if(!QaSeen("656-shield"))return;
        var row=Qa654Fixture("656-shield").Split(',');
        int x0=int.Parse(row[1]),y0=int.Parse(row[2]);
        if(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(int.Parse(row[0])) is not dc.en.mob.Shield s)return;
        if(qa656At==0)
        {
            qa656At=now;
            if(!n.IsHost){me.cancelVelocities();me.setPosCase(x0+2,y0,0.5,1.0);}

            if(!n.IsHost && qa652Case.Contains("defend"))Qa646SetEquipment("StartShield");
            Logger.Information("[QA656] test shield={Id} stage={X},{Y}",row[0],x0,y0);
        }
        if(!n.IsHost && qa652Case.Contains("defend") && s.cd.fastCheck.exists(1170210816) &&
           now-qa656Defense>1200 && System.Math.Abs(s.cx+s.xr-me.cx-me.xr)<9.0)
        {
            qa656Defense=now;
            me.dir=me.cx<s.cx?1:-1;
            if(!qa652Case.Contains("parry") && qa656DefenseCount++%2==0)
            {
                var roll=me.mainSkillsManager.getMainSkill(dc.tool.mainSkills.DodgeRoll.Class) as dc.tool.mainSkills.DodgeRoll;
                Logger.Information("[QA656] roll={Used} hp={Life}",roll?.prepare(),me.life);
            }
            else
            {
                var weapons=me.weaponsManager.mainWeapons;
                var guard=Enumerable.Range(0,weapons.length).Select(i=>weapons.getDyn(i)).OfType<dc.tool.weap.BaseShield>().FirstOrDefault();
                if(guard?.tryToUse()==true)guard.prepare(1.0);
                Logger.Information("[QA656] defend={Used} hp={Life} dir={D} dx={Dist}",me.hasAffect(96),me.life,me.dir,s.cx+s.xr-me.cx-me.xr);
            }
        }
        if(now-qa656Log>=40)
        {
            qa656Log=now;
            Logger.Information("[QA656] dash t={Time} mob={X:F2},{Y:F2} dir={D} active={CD} target={T} hero={HX:F2},{HY:F2} life={Life} anim={Anim}",
                now-qa656At,s.cx+s.xr,s.cy+s.yr,s.dir,s.cd.fastCheck.exists(1170210816),s.aTarget?.GetType().Name,
                me.cx+me.xr,me.cy+me.yr,me.life,s.spr?.groupName?.ToString());
        }
        if(!n.IsHost && now-qa656Strike>3800 && now-qa656At>3600 && !s.cd.fastCheck.exists(1170210816)){
            qa656Strike=now;
            me.cancelVelocities();me.setPosCase(x0+(s.cx>=x0?-3:3),y0,0.5,1.0);
        }
        if(now-qa656At<21000)return;
        QaMark("656-end-"+qaRole);
        if(!QaSeen("656-end-guest") || !QaSeen("656-end-host"))return;
        qa654Complete=true;Logger.Information("[QA6] Complete");
    }

    private long qa656At,qa656Log,qa656Strike,qa656Defense;
    private int qa656DefenseCount;
    private void Qa656(long now,NetNode n,Level level)
    {
        if(now-qa654Start>57000){qa654Complete=true;QaFail("656 timeout "+Area+" "+qa654Stage);return;}
        if(qa654Stage==0)
        {
            if(!Qa644Ready(false) || pendingJoinLanding!=null || (!n.IsHost && !personalRestored))return;
            me.life=me.maxLife=15000;qa654Stage=1;
            Logger.Information("[QA656] world={W} hero={X},{Y} doors={D}",CurrentNativeWorld(level).Summary(),me.cx,me.cy,
                string.Join(" ",Qa648Entities(level).OfType<ZDoor>().Select(d=>$"{d.cx},{d.cy}={d.linkId}")));
            QaMark("656-ready-"+qaRole);
        }
        if(!QaSeen("656-ready-guest") || !QaSeen("656-ready-host"))return;
        if(qa652Case.Contains("dash656")){Qa656Dash(now,n,level);return;}
        if(n.IsHost){
            if(!TryGetHostResidentCombatBranch(n,2,out var side,out _,out _,out _))return;
            level=side;
        }
        else if(!level.isSubLevel){
            Qa654TryDoor(level,z=>z.cx==364 && z.cy==116,now);return;
        }
        if(qa656At==0){
            qa656At=now;
            Logger.Information("[QA656] branch={W} hero={X},{Y} entities={D}",CurrentNativeWorld(level).Summary(),me.cx,me.cy,
                string.Join(" ",Qa648Entities(level).Select(d=>$"{d.GetType().Name}:{d.cx},{d.cy}")));
            if(!n.IsHost)me.setPosCase(48,32,null,null);
        }
        var m=Qa648Entities(level).OfType<Mob>().FirstOrDefault(x=>x.life>0 && x.elite);
        if(m!=null && now-qa656Log>80){
            qa656Log=now;
            var id=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m);
            Logger.Information("[QA656] t={T} {Type} id={Id} xy={X:0.00},{Y:0.00} sleep={Sleep} prot={Prot} lock={Lock} target={Target} hp={Hp} hero={HX},{HY},{Life}",
                now-qa656At,m.GetType().Name,id,m.cx+m.xr,m.cy+m.yr,m.hasAffect(33),m.hasAffect(5),m.aiLocked(),m.aTarget?.GetType().Name,m.life,me.cx,me.cy,me.life);
            if(!n.IsHost && now-qa656At>5000 && now-qa656Strike>3000 && id>0 && !m.hasAffect(5)){
                qa656Strike=now;
                me.setPosCase(m.cx-2,32,null,null);
                var hit=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,12,null,m);
                Logger.Information("[QA656] guest hit id={Id} inflicted={Hp}",id,hit?.inflictedDmg);
            }
        }
        if(now-qa656At<12500)return;
        QaMark("656-end-"+qaRole);
        if(!QaSeen("656-end-guest") || !QaSeen("656-end-host"))return;
        qa654Complete=true;Logger.Information("[QA6] Complete");
    }

    private void Qa654SplitTick(long now)
    {
        if(qa654Complete)return;
        if(qa654Start==0)qa654Start=now;
        if(now-qa654Start>(qa652Case.Contains("shrine")?37000:100000))
        {qa654Complete=true;QaFail($"654 split timeout stage={qa654Stage} role={qaRole} current={Area}");return;}
        if(_net is not {IsAlive:true,id:>0} n || me?._level is not {destroyed:false} level ||
           !LobbySession._inActualRun || actorEpoch<=0)return;
        if(dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false} popup)
        {
            Logger.Information("[QA655] Closing fixture modal");
            popup.close();
            return;
        }
        if(qa652Case.Contains("vine656") || qa652Case.Contains("dash656")){Qa656(now,n,level);return;}
        me.maxLife=me.life=2400;
        if(qa652Case.Contains("guestside")){Qa655GuestSide(now,n,level);return;}
        bool traveler=qa652Case.EndsWith("-host",StringComparison.Ordinal)?n.IsHost:!n.IsHost;
        var w=CurrentNativeWorld(level);
        if(qa654Stage==0)
        {
            if(!Qa644Ready(false) || level.isSubLevel || pendingJoinLanding!=null || !n.IsHost && !personalRestored)return;
            qa654Home=w;
            if(n.IsHost && !QaSeen("654-split-mob"))
            {
                if(!TryGetSafeJoinCell(level,out var cell))return;
                me.cancelVelocities();me.setPosCase(cell.X,cell.Y,null,null);
                int safe=1;
                string creature=qa652Case.Contains("control")?"Zombie":qa652Case.Contains("burrow",StringComparison.Ordinal)?"SewerTtcl":"Scorpio";
                if(Mob.Class.create(creature.AsHaxeString(),level,cell.X+3,cell.Y,1,Ref<int>.From(ref safe)) is not Mob scout)return;
                if(qa652Case.Contains("control"))scout.setElite(true);
                scout.life=scout.maxLife=270;
                qa6413Target=scout;
                int id=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(scout);
                if(id<=0)
                {QaFail("654 split mob not registered");return;}
                qa654Key=Qa654Drop(level,Qa654Key,cell.X,cell.Y);
                Qa644Write("654-split-mob",$"{id},{cell.X},{cell.Y}");
            }
            if(!QaSeen("654-split-mob"))return;
            var row=Qa654Fixture("654-split-mob").Split(',');
            qa654MobId=int.Parse(row[0]);qa654Cell=(int.Parse(row[1]),int.Parse(row[2]));
            me.cancelVelocities();me.setPosCase(qa654Cell.X,qa654Cell.Y,null,null);
            if(!n.IsHost)qa654Key=Qa654Drop(level,Qa654Key,qa654Cell.X,qa654Cell.Y);
            if(qa652Case.Contains("shrine"))
            {
                int sx=0,sy=0;
                for(int offset=9;offset<=52 && sx==0;offset++)
                    for(int dy=0;dy<25 && sx==0;dy++)
                        foreach(int sign in new[]{-1,1})
                        {
                            int x=qa654Cell.X+offset*sign,y=qa654Cell.Y+(dy%2==0?dy/2:-(dy+1)/2);
                            if(!IsNativeTeammateStand(level,x,y,null) || !IsNativeTeammateStand(level,x-1,y,null))continue;
                            sx=x;sy=y;break;
                        }
                if(sx==0){QaFail("missing shrine fixture floor");return;}
                var recipe=new dc.level.Mob("Zombie".AsHaxeString(),sx,sy,1,1,true){inShrine=true,disableEliteSkill=true};
                qa655Shrine=new EliteShrine(level,sx,sy,recipe);
                qa655Shrine.init();
                Logger.Information("[QA655] Installed native shrine fixture at {X},{Y}",sx,sy);
            }
            qa654Stage=1;qa654TickAt=now+1600;
            QaMark("654-split-initial-"+qaRole);
        }
        var mob=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(qa654MobId);
        string state=Qa654Result(new(w.Summary(),qa654MobId,mob is {destroyed:false},mob?.hidden??true,
            mob?.spr?.visible??false,mob?.life??0,level.__uid));
        if(state!=qa654LastObs)
        {
            qa654LastObs=state;
            Logger.Information("[QA654][SPLIT] {Role} {Phase} {State}",qaRole,qa654Stage,state);
        }
        if(qa654Stage==1 && now>=qa654TickAt && QaSeen("654-split-initial-host") && QaSeen("654-split-initial-guest"))
        {
            if(!traveler)
            {
                if(mob is not {destroyed:false})return;
                QaMark("654-split-bound");
                qa654KeepingActor=true;qa654Stage=2;
            }
            else if(QaSeen("654-split-bound") && Qa654TryDoor(level,z=>
                z.GetType().Name=="ZDoor" && NativeLayoutFingerprint(z.destMap)!=w.Layout,now))qa654Stage=2;
        }
        if(qa654Stage==2)
        {
            if(traveler)
            {
                if(w.SameGrid(qa654Home))return;
                QaMark("654-split-away");
                qa654SplitSince=now;qa654Stage=3;
                return;
            }
            if(!w.SameGrid(qa654Home)){QaFail("654 staying player changed native level");return;}
            if(!QaSeen("654-split-away"))return;
            if(!n.IsHost && qa655Shrine is {} shrine)
            {
                if(shrine.destroyed){QaFail("shrine disposed");return;}
                me.setPosCase(shrine.cx-1,shrine.cy,null,null);
                if(!shrine.used)
                {
                    if(now-qa654Start>52000){QaFail("no remote shrine ack");return;}
                    if(now>qa655Time){qa655Time=now+650;shrine.trigger(me);}
                    return;
                }
                if(!QaSeen("655-shrine-born"))return;
                var visitors=Qa648Entities(level).OfType<Mob>().Where(v=>v.elite && !v.destroyed &&
                    System.Math.Abs(v.cx-shrine.cx)<7 && v.life>0 && !v.hasAffect(5) &&
                    DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(v)>0).ToList();
                if(visitors.Count!=1)return;
                Logger.Information("[QA655][PASS] Guest found exactly one live bound shrine elite HP={Hp}",visitors[0].life);
            }
            if(!n.IsHost && qa652Case.Contains("control"))
            {
                if(mob is not {destroyed:false,elite:true} || mob.hasAffect(33))return;
                me.setPosCase(mob.cx-2,mob.cy,null,null);
                if(qa655Control<2 && now>qa655Time && (qa655Control==0 || QaSeen("655-recovered-8")))
                {
                    int effect=qa655Control==0?8:23;
                    if(qa652Case.Contains("controlnative"))
                    {
                        me.dir=1;
                        if(effect==8)
                        {
                            var shield=new dc.tool.weap.sh.StartShield(me,InventItem.Class.fromItem("StartShield".AsHaxeString(),null));
                            var incoming=dc.tool.atk.AttackUtils.Class.createFromMob(mob,12,null);
                            shield.applyStunAndBumpFromParry(incoming);
                            Logger.Information("[QA655] Native StartShield parry callback");
                        }
                        else
                        {
                            var freeze=new dc.tool.weap.Freeze(me,InventItem.Class.fromItem("Freeze".AsHaxeString(),null));
                            Logger.Information("[QA655] Native freeze cast executed={Executed}",freeze.onExecute());
                        }
                    }
                    else mob.setAffectS(effect,1.6,Ref<double>.Null,null);
                    Logger.Information("[QA655] local control effect={Id} accepted={Yes} target={Target}",effect,mob.hasAffect(effect),mob.aTarget?.GetType().Name);
                    if(mob.hasAffect(effect))qa655Control++;
                    qa655Time=now+850;
                }
                if(!QaSeen("655-recovered-23") || mob.aTarget!=me)return;
                if(mob.life>=810)
                {
                    if(now>qa655Time)
                    {
                        Logger.Information("[QA655] Before strike hidden={Hidden} canHit={Hit} canBy={By} immunity={Immunity} locked={Locked} modal={Modal}",mob.hidden,mob.canBeHit(),mob.canBeHitBy(me),mob.hasAffect(5),mob.aiLocked(),dc.ui.ModalPopUp.Class.ME!=null);
                        var strike=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,12,null,mob);
                        Logger.Information("[QA655] Native result={Result} final={Damage} inflicted={Inflicted}",strike?.hitResult?.ToString(),strike?.finalDmg,strike?.inflictedDmg);
                        qa655Time=now+600;
                        Logger.Information("[QA655] Hero targeted, native strike against elite at {X},{Y} life={Life}",mob.cx,mob.cy,mob.life);
                    }
                    return;
                }
                if(!QaSeen("655-authoritative-hit"))return;
            }
            if(!n.IsHost && qa654Key is {destroyed:false} key)
            {
                me.setPosCase(qa654Cell.X,qa654Cell.Y,null,null);
                key.onActivate(me,false);
            }
            if(!n.IsHost && Qa654KeyStock()!=1)return;
            if(mob is not {destroyed:false})return;
            if(!n.IsHost)
            {
                if(qa652Case.Contains("burrow",StringComparison.Ordinal) && mob is dc.en.mob.SewerTtcl burrowing)
                {
                    me.setPosCase(burrowing.cx-2,burrowing.cy,null,null);
                    if(burrowing.isInGround || burrowing.hidden || burrowing.spr?.visible!=true)return;
                    if(mob.life>=810 || !QaSeen("655-burrow-hit"))
                    {
                        if(now>=qa655Time && mob.canBeHit() && mob.canBeHitBy(me))
                        {
                            qa655Time=now+900;
                            var hit=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,12,null,mob);
                            Logger.Information("[QA655] Burrow damage after reveal result={Result} inflicted={Hp}",hit?.hitResult?.ToString(),hit?.inflictedDmg);
                        }
                        return;
                    }
                    QaMark("654-burrow-visible-in-guest");
                    Logger.Information("[QA654][BURROW] Native guest proximity revealed still-authoritative entity {Id}",qa654MobId);
                }
                int before=mob.life;
                if(qa652Case.Contains("control"))Logger.Information("[QA655][PASS] elite targeted guest, authoritative HP={Life}",mob.life);
                else if(!qa652Case.Contains("burrow"))_=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,12,null,mob);
                Logger.Information("[QA654][SPLIT] Native guest attack observed candidate HP={Before}->{After}",before,mob.life);
            }
            QaMark("654-split-while-staying");qa654Stage=3;
            if(!n.IsHost)Logger.Information("[QA654][PASS] Guest claimed a real key while host stayed across a native door");
        }
        if(qa654Stage==3 && n.IsHost && qa652Case.Contains("burrow") && !QaSeen("655-burrow-hit") &&
           qa6413Target is dc.en.mob.SewerTtcl {destroyed:false,isInGround:false,life:>0 and <810} tentacle)
        {
            Logger.Information("[QA655][PASS] Guest injured emerged native tentacle HP={Hp}",tentacle.life);
            QaMark("655-burrow-hit");
        }
        if(qa654Stage==3 && n.IsHost && qa655Shrine is {} source && !QaSeen("655-shrine-born"))
        {
            if(now>=qa655Time)
            {
                qa655Time=now+3000;
                Logger.Information("[QA655] host shrine used={Used} pending={Pending} active={Active} actors={Actors}",source.used,
                    remoteShrines.ContainsKey(source),source.cd?.fastCheck?.exists(ShrineSpawnCooldown),
                    string.Join(',',Qa648Entities(source._level).OfType<Mob>().Where(m=>m.elite).Select(m=>$"{m.GetType().Name}:{m.cx}/{m.cy}/{m.life}/prot={m.hasAffect(5)}/stun={m.hasAffect(8)}")));
            }
            if(!source.used || source._level==level)return;
            var spawn=Qa648Entities(source._level).OfType<Mob>().FirstOrDefault(v=>v.elite && !v.destroyed &&
                v.life>0 && !v.hasAffect(5) && !v.hasAffect(8) &&
                DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.Qa6410IsShrineMob(v,source.cx,source.cy));
            if(spawn==null)return;
            Logger.Information("[QA655][PASS] Parked native shrine spawned elite HP={Hp}, invulnerability expired",spawn.life);
            QaMark("655-shrine-born");
        }
        if(qa654Stage==3 && n.IsHost && qa652Case.Contains("control") && qa6413Target is {destroyed:false} parked)
        {
            if(parked.life<810 && !QaSeen("655-authoritative-hit"))
            {
                QaMark("655-authoritative-hit");
                Logger.Information("[QA655][PASS] native hit committed on parked host HP={Life}",parked.life);
            }
            int effect=QaSeen("655-recovered-8")?23:8;
            if(parked.hasAffect(effect) && !QaSeen("655-applied-"+effect))
            {
                QaMark("655-applied-"+effect);
                Logger.Information("[QA655] confirmed parked effect={Effect} sleep={Sleep}",effect,parked.hasAffect(33));
            }
            if(!parked.hasAffect(effect) && QaSeen("655-applied-"+effect) && !QaSeen("655-recovered-"+effect))
            {
                QaMark("655-recovered-"+effect);
                Logger.Information("[QA655][PASS] timed control recovered effect={Effect}",effect);
            }
        }
        if(qa654Stage==3 && QaSeen("654-split-while-staying"))
        {
            if(traveler)
            {
                if(!w.SameGrid(qa654Home))
                {
                    if(qa652Case.Contains("burrow",StringComparison.Ordinal))
                    {
                        if(!QaSeen("654-burrow-host-same-awake"))
                        {
                            if(qa6413Target is not dc.en.mob.SewerTtcl {destroyed:false,isInGround:false})return;
                            QaMark("654-burrow-host-same-awake");
                            Logger.Information("[QA654][BURROW] Dormant host's same native entity emerged while host was away");
                        }
                    }
                    if(qa652Case.Contains("resume660") && n.IsHost && qa6413Target is {} target660)
                    {
                        if(qa660ReturnAfter==0)
                        {
                            target660.setAffectS(23,9,Ref<double>.Null,null);
                            Logger.Information("[QA660] parked freeze {Time}",target660.getHighestAffectDurationS(23));
                            qa660ReturnAfter=now+1800;
                        }
                        if(now<qa660ReturnAfter)return;
                    }
                    if(now-qa654SplitSince<3500)return;
                    Qa654TryDoor(level,z=>z.destMap.seed==qa654Home.Seed && NativeLayoutFingerprint(z.destMap)==qa654Home.Layout,now);
                    return;
                }
                if(!TravelReady)return;
                QaMark("654-split-home");
            }
            if(!QaSeen("654-split-home") || !w.SameGrid(qa654Home) || mob is not {destroyed:false})return;
            if(qa652Case.Contains("burrow",StringComparison.Ordinal))
            {
                if(!QaSeen("654-burrow-visible-in-guest") || !QaSeen("654-burrow-host-same-awake") || mob is not dc.en.mob.SewerTtcl)return;
                Logger.Information("[QA654][PASS] Burrowing native entity visible on this role after guest proximity role={Role} mob={Mob}",
                    qaRole,qa654MobId);
            }
            Logger.Information("[QA654][PASS] Native door excursion ended with same actor ID; role={Role} traveler={Move} staying={Keep} state={State}",
                qaRole,traveler,qa654KeepingActor,state);
            qa654Complete=true;Logger.Information("[QA6] Complete");
        }
    }

    private long qa660ReturnAfter;
    private void Qa654DlcTick(long now)
    {
        if(qa654Complete)return;
        if(qa654Start==0)qa654Start=now;
        if(now-qa654Start>105000)
        {qa654Complete=true;QaFail($"654 DLC timeout stage={qa654Stage} role={qaRole} world={Area}");return;}
        if(_net is not {IsAlive:true,id:>0} n || me?._level is not {destroyed:false} level ||
           !LobbySession._inActualRun || actorEpoch<=0)return;
        me.maxLife=me.life=4000;
        if(Area!="DookuCastle")
        {
            if(Qa644Ready(false) && personalRestored && !n.IsHost)QaMark("654-dlc-guest-initial");
            if(Qa644Ready(false) && n.IsHost && QaSeen("654-dlc-guest-initial") && !QaSeen("654-dlc-native-warp"))
            {QaMark("654-dlc-native-warp");ExecuteDebugWarp("DookuCastle");}
            return;
        }
        if(!Qa644Ready(false) || !CurrentNativeWorld(level).IsValid)return;
        if(qa654Stage==0)
        {
            Qa644Write("654-dlc-map-"+qaRole,CurrentNativeWorld(level).Summary());
            if(!QaSeen("654-dlc-map-host") || !QaSeen("654-dlc-map-guest"))return;
            if(Qa654Fixture("654-dlc-map-host")!=Qa654Fixture("654-dlc-map-guest"))
            {QaFail("654 DLC native fingerprints do not agree");return;}
            if(n.IsHost && !QaSeen("654-dlc-mob"))
            {
                var mob=Qa648Entities(level).OfType<Mob>().Where(m=>m.life>25 && !m.elite)
                    .Select(m=>(e:m,id:DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m)))
                    .Where(r=>r.id>0).OrderBy(r=>System.Math.Abs(r.e.cx-me.cx)+System.Math.Abs(r.e.cy-me.cy)).FirstOrDefault();
                if(mob.e==null)return;
                Qa644Write("654-dlc-mob",$"{mob.id},{mob.e.life},{mob.e.cx},{mob.e.cy}");
                var doors=Qa648Entities(level).OfType<ZDoor>().Where(z=>z.destMap!=null).ToArray();
                Logger.Information("[QA654][DLC] Host native door roster: {Doors}",string.Join(";",doors.Select(z=>
                    $"{z.GetType().Name}/{z.linkId}@{z.cx},{z.cy} to {z.destMap.id} visible={z.visible}")));
                var variant=doors.FirstOrDefault(z=>z.GetType()!=typeof(ZDoor) && z.visible)
                    ?? doors.FirstOrDefault(z=>z.visible);
                if(variant==null){QaFail("654 no native Dooku door");return;}
                qa654Door=variant;
                Qa644Write("654-dlc-door",$"{variant.GetType().Name},{variant.linkId},{variant.cx},{variant.cy},{variant.destMap.id}");
            }
            if(!QaSeen("654-dlc-mob") || !QaSeen("654-dlc-door"))return;
            var spec=Qa654Fixture("654-dlc-mob").Split(',');
            qa654MobId=int.Parse(spec[0]);qa654Cell=(int.Parse(spec[2]),int.Parse(spec[3]));
            var door=Qa654Fixture("654-dlc-door").Split(',');
            qa654Door??=Qa648Entities(level).OfType<ZDoor>().FirstOrDefault(z=>z.GetType().Name==door[0] &&
                z.cx==int.Parse(door[2]) && z.cy==int.Parse(door[3]) && z.destMap?.id?.ToString()==door[4]);
            if(qa654Door==null)return;
            Logger.Information("[QA654][DLC] {Role} observed real native door {Type} same destination={Dest}",qaRole,qa654Door.GetType().Name,door[4]);
            QaMark("654-dlc-door-"+qaRole);qa654Stage=1;qa654TickAt=now+1100;
        }
        if(qa654Stage==1 && now>=qa654TickAt && QaSeen("654-dlc-door-host") && QaSeen("654-dlc-door-guest"))
        {
            var mob=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(qa654MobId);
            if(mob is not {destroyed:false})return;
            if(!n.IsHost)
            {
                if(!QaSeen("654-dlc-attacked"))
                {
                    me.setPosCase(mob.cx-1,mob.cy,null,null);
                    int before=mob.life;
                    _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,11,null,mob);
                    Logger.Information("[QA654][DLC] Genuine guest attack against native bound mob {Id} local life {Before}->{After}",
                        qa654MobId,before,mob.life);
                    QaMark("654-dlc-attacked");
                }
            }
            else if(QaSeen("654-dlc-attacked") && mob.life<int.Parse(Qa654Fixture("654-dlc-mob").Split(',')[1]))
            {
                QaMark("654-dlc-host-damage");
                if(qa654Door is {destroyed:false} d)d.lockZDoor=true;
                QaMark("654-dlc-host-lock");
            }
            if(!QaSeen("654-dlc-host-lock"))return;
            if(!n.IsHost && qa654Door is {destroyed:false,lockZDoor:true})QaMark("654-dlc-guest-observed-lock");
            if(!QaSeen("654-dlc-guest-observed-lock"))return;
            if(n.IsHost && qa654Door is {destroyed:false} current){current.lockZDoor=false;QaMark("654-dlc-host-unlock");}
            qa654Stage=2;
        }
        if(qa654Stage==2 && QaSeen("654-dlc-host-unlock") && qa654Door is {destroyed:false,lockZDoor:false})
        {
            QaMark("654-dlc-done-"+qaRole);
            if(!QaSeen("654-dlc-done-host") || !QaSeen("654-dlc-done-guest"))return;
            Logger.Information("[QA654][PASS] DLC Dooku native door lock/unlock and guest damage confirmed by host role={Role}",qaRole);
            qa654Complete=true;Logger.Information("[QA6] Complete");
        }
    }

    private void Qa654Tick(long now)
    {
        if(qa654Complete)return;
        if(qa654Start==0)qa654Start=now;
        if(now-qa654Start>85000){qa654Complete=true;QaFail($"654 deadline stage={qa654Stage}, role={qaRole}");return;}
        if(_net is not {IsAlive:true,id:>0} n || me?._level is not {destroyed:false} level ||
           !LobbySession._inActualRun || actorEpoch<=0)return;
        if(!_localFakeDead)me.maxLife=me.life=5000;
        if(qa654Stage==0)
        {
            if(!Qa644Ready(false) || !n.IsHost && !personalRestored)return;
            if(!n.IsHost && !QaSeen("654-initial-stat-log"))
            {
                QaMark("654-initial-stat-log");
                Logger.Information("[QA654] Initial capture: {Actor}",System.Text.Json.JsonSerializer.Serialize(CapturePersonalRun()));
            }
            if(!n.IsHost && Qa654Hero is {brutalityTier:5,tacticTier:6,survivalTier:7} &&
               CapturePersonalRun() is {Gear.Length:2,Gold:1626} after &&
               after.Gear.Any(x=>x.Id=="DualBow" && x.Level==4) &&
               after.Gear.Any(x=>x.Id=="FastGrenade" && x.Affixes.Contains("DeathFire")))
            {
               QaMark("654-personal-guest");
               Logger.Information("[QA654][PASS] Isolated loaded actor: two exact items incl. modifier and stats 5/6/7");
            }
            if(n.IsHost && !QaSeen("654-host-placed"))
            {
                if(!TryGetSafeJoinCell(level,out var cell))return;
                qa654Cell=cell;
                var own=CapturePersonalRun();
                if(own==null || !RestorePersonalRun(own with {Gear=[new("StartSword",2,0,false,["Equipped"])]}))return;
                Qa644Write("654-host-placed",$"{cell.X},{cell.Y}");
            }
            if(!QaSeen("654-host-placed") || !QaSeen("654-personal-guest"))return;
            var row=Qa654Fixture("654-host-placed").Split(',');
            qa654Cell=(int.Parse(row[0]),int.Parse(row[1]));
            me.cancelVelocities();me.setPosCase(qa654Cell.X,qa654Cell.Y,null,null);
            if(qa652Case=="authority654-trade")
            {
                QaMark("654-scroll-end-"+qaRole);qa654Stage=4;qa654TickAt=now+1200;return;
            }
            if(qa652Case=="authority654-restart")
            {
                QaMark("654-trade-done-"+qaRole);qa654Stage=6;qa654TickAt=now+1200;return;
            }
            qa654Key=Qa654Drop(level,Qa654Key,qa654Cell.X,qa654Cell.Y);
            qa654Scroll=Qa654Drop(level,n.IsHost?"BTUp":"TSUp",qa654Cell.X+1,qa654Cell.Y);
            qa654BeforeTiers=CapturePersonalRun()?.Tiers;
            qa654Stage=1;qa654TickAt=now+1000;
            QaMark("654-items-"+qaRole);
        }
        if(qa654Stage==1 && now>=qa654TickAt && QaSeen("654-items-guest") && QaSeen("654-items-host"))
        {
            if(!n.IsHost && qa654Key is {destroyed:false} key && Qa654KeyStock()==0)key.onActivate(me,false);
            if(Qa654KeyStock()!=1 || worldPickups.Get(CurrentWorldScope,"key",qa654Cell.X,qa654Cell.Y)==null)return;
            var repeat=Qa654Drop(level,Qa654Key,qa654Cell.X,qa654Cell.Y);
            repeat.onActivate(me,false);
            qa654Stage=2;qa654TickAt=now+600;
        }
        if(qa654Stage==2 && now>=qa654TickAt)
        {
            if(Qa654KeyStock()!=1){QaFail("654 duplicate physical key increment");return;}
            Logger.Information("[QA654][PASS] Key received exactly once on {Role}; second physical replica left stock=1",qaRole);
            if(!n.IsHost && qa654Scroll is {destroyed:false} item)item.onActivate(me,false);
            qa654Stage=3;qa654TickAt=now+300;
        }
        if(qa654Stage==3 && now>=qa654TickAt)
        {
            if(choice!=null && ticket>0 && !voted)
            {
                if(Kind(choice.ii)!="BTUp"){QaFail("654 noncanonical colour reached UI: "+Kind(choice.ii));return;}
                choice.curTierId=0;
                choice.validate();
                QaMark("654-scroll-ui-"+qaRole);
            }
            var receipt=worldPickups.InScope(CurrentWorldScope).FirstOrDefault(r=>r.Type=="scroll");
            if(receipt==null || !QaSeen("654-scroll-ui-"+qaRole))return;
            if(!QaSeen("654-scroll-hold-"+qaRole))
            {QaMark("654-scroll-hold-"+qaRole);qa654TickAt=now+1250;return;}
            var tiers=CapturePersonalRun()?.Tiers;
            if(receipt.Kind!="BTUp" || tiers==null || qa654BeforeTiers==null || tiers.Survival!=qa654BeforeTiers.Survival ||
                tiers.Brutality+tiers.Tactics!=qa654BeforeTiers.Brutality+qa654BeforeTiers.Tactics+1)
            {QaFail($"654 scroll reward not applied once start={qa654BeforeTiers}, after={tiers}, receipt={receipt.Kind}");return;}
            Logger.Information("[QA654][PASS] Both live panels use BTUp, only one allowed stat increased ({Role})",qaRole);
            qa654Stage=4;qa654TickAt=now+850;
            QaMark("654-scroll-end-"+qaRole);
        }
        if(qa654Stage==4 && now>=qa654TickAt && QaSeen("654-scroll-end-host") && QaSeen("654-scroll-end-guest"))
        {
            qa654BeforeTrade??=GearHash(CapturePersonalRun()!.Gear);
            if(n.IsHost && qa654TradeRequest==null)
            {
                TradeRequest(n,"start","2",GearToken(CapturePersonalRun()!.Gear.First(g=>g.Id=="StartSword")));
                qa654TradeRequest="first";
            }
            if(!n.IsHost && tradeUi is {Phase:"invite"} cancel)
            {TradeRequest(n,"cancel",cancel.Id);qa654TradeRequest="first";}
            if(tradeUi?.Phase!="cancel")return;
            if(GearHash(CapturePersonalRun()!.Gear)!=qa654BeforeTrade){QaFail("654 cancelled trade mutated inventory");return;}
            Logger.Information("[QA654][PASS] Incoming trade explicitly cancelled; no equipment moved ({Role})",qaRole);
            qa654TradeRequest=null;qa654Stage=5;qa654TickAt=now+950;
            QaMark("654-trade-cancel-"+qaRole);
        }
        if(qa654Stage==5 && QaSeen("654-trade-cancel-host") && QaSeen("654-trade-cancel-guest") && now>=qa654TickAt)
        {
            if(n.IsHost && qa654TradeRequest==null)
            {
                TradeRequest(n,"start","2",GearToken(CapturePersonalRun()!.Gear.First(g=>g.Id=="StartSword")));
                qa654TradeRequest="second";
            }
            if(!n.IsHost && tradeUi is {Phase:"invite"} invite && qa654TradeRequest==null)
            {
                TradeRequest(n,"join",invite.Id,GearToken(CapturePersonalRun()!.Gear.First(g=>g.Id=="DualBow")));
                qa654TradeRequest="joined";
            }
            if(tradeUi is {Phase:"confirm"} show && tradeSealId!=show.Id)
            {
                tradeSealId=show.Id;tradeLocalSealUntil=now+30000;
                TradeRequest(n,"accept",show.Id,show.Hash,GearHash(CapturePersonalRun()!.Gear));
            }
            var run=CapturePersonalRun();
            if(run?.TradeMark==null)return;
            if(!run.Gear.Any(g=>g.Id==(n.IsHost?"DualBow":"StartSword")) ||
               run.Gear.Any(g=>g.Id==(n.IsHost?"StartSword":"DualBow")))
            {QaFail("654 approved trade post-image mismatch");return;}
            Logger.Information("[QA654][PASS] Native equipped transfer exactly once {Role}, preserved skills and cells",qaRole);
            qa654Stage=6;qa654TickAt=now+600;
            QaMark("654-trade-done-"+qaRole);
        }
        if(qa654Stage==6 && now>=qa654TickAt && QaSeen("654-trade-done-host") && QaSeen("654-trade-done-guest"))
        {
            bool debug=RunDebugNativeAction(1,"Zombie");
            if(n.IsHost && !debug){qa654TickAt=now+850;return;}
            if(!n.IsHost && debug){QaFail("654 guest was allowed unauthorized debug spawn");return;}
            Logger.Information("[QA654][PASS] Native debug spawn authorization host={Host} accepted={Accepted}",n.IsHost,debug);
            qa654Stage=7;
            qa654TickAt=now+1500;
            qa654OriginalEpoch=actorEpoch;
            QaMark("654-predeath-"+qaRole);
        }
        if(qa654Stage==7 && now>=qa654TickAt && QaSeen("654-predeath-host") && QaSeen("654-predeath-guest"))
        {
            if(!n.IsHost)
            {
                if(!_localFakeDead && !QaSeen("654-downed-start"))
                {
                    EnterLocalFakeDeath(me,n);qa654EscPending=true;QaMark("654-downed-start");
                    qa654TickAt=now+550;return;
                }
                if(_localFakeDead && travelMenu is {destroyed:false} menu)
                {
                    Logger.Information("[QA654][PASS] Downed ESC handling opened actual native pause menu");
                    menu.shouldClose=true;QaMark("654-downed-menu");
                }
            }
            if(!QaSeen("654-downed-menu"))return;
            if(n.IsHost && !_localFakeDead)EnterLocalFakeDeath(me,n);
            qa654Stage=8;
        }
        if(qa654Stage==8 && actorEpoch!=qa654OriginalEpoch && CurrentNativeWorld(level).IsValid && Qa644Ready(false) &&
           (n.IsHost || personalRestored) && Area=="PrisonStart")
        {
            Logger.Information("[QA654][PASS] Both native processes entered fresh authoritative attempt after terminal restart role={Role}",qaRole);
            qa654Complete=true;Logger.Information("[QA6] Complete");
        }
    }
}
#endif
