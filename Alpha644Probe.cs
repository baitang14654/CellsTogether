using System.Globalization;
using ModCore.Utilities;
using HaxeProxy.Runtime;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using BossScale = DeadCellsMultiplayerMod.Mobs.Bosses.BossHpScaling;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private dc.en.inter.door.MoneyDoor? qa644NaturalPay,qa644NaturalBreak;
    private int qa644NaturalGold,qa644NaturalPrice,qa644NaturalCurse;
    private string qa644MoneyInspected="";

    private bool Qa660DismissInitialProbePrompt()
    {
        // A clean isolated slot shows a native onboarding popup. Dismiss only
        // at the starting map before the fixture, never a shop/confirmation.
        if(Area!="PrisonStart" || me?._level is not {} level || level.game.curCine!=null ||
           dc.ui.ModalPopUp.Class.ME is not {destroyed:false,closing:false} popup)return false;
        Logger.Information("[QA660] Dismissing initial player-entry prompt for {Scenario}",Qa645Scenario);
        popup.close();return true;
    }

    private string Qa660MoneyGeneratorFacts(dc.pr.Level level)
    {
        var rooms=level.map.rooms;
        var lines=new List<string>();
        for(int i=0;i<rooms.length && i<512;i++)
        {
            if(rooms.getDyn(i) is not dc.level.Room r)continue;
            string type=r.rType?.ToString()??"",tmp=r.rTemplate?.ToString()??"";
            if(!(type.Contains("Buyable") || type=="ImmortalityShrine" || tmp.Contains("BankMoneyDoor") ||
                tmp.Contains("SpecializedShop") || tmp is "CryptEntrance" or "BankSpecial4"))continue;
            var marks=new List<string>();
            if(r.markers is {} markers)for(int j=0;j<markers.length && j<128;j++)
                if(markers.getDyn(j) is dc.level.Marker m)marks.Add($"{m.kind}@{r.x+m.cx},{r.y+m.cy}");
            lines.Add($"{type}/{tmp}=[{string.Join(';',marks)}]");
        }
        return $"chargedDisabled={level.game.data.cgData?.chargedObjectDisabled} genRooms={string.Join(' ',lines)}";
    }

    private dc.en.inter.button.ATSwitch? qa660TempleSwitch;
    private dc.en.inter.PressurePlate? qa660NeighborPlate;
    private int qa660LocalPlatePulses,qa660RemotePlatePulses;
    private long qa660PlateReadyAt,qa660SwitchAttemptAt,qa660CheckedAt;
    internal static void Qa660NativePlate(dc.en.inter.PressurePlate plate,dc.Entity by,bool remote)
    {
        if(Instance is not {Qa645Scenario:"activator660"} v || v.qa660NeighborPlate!=plate)return;
        if(remote)v.qa660RemotePlatePulses++;else v.qa660LocalPlatePulses++;
        v.Logger.Information("[QA660-Plate] original PressurePlate.trigger role={Role} remoteReplay={Remote} localCount={Local} remoteCount={Count} by={Type}",
            v.qaRole,remote,v.qa660LocalPlatePulses,v.qa660RemotePlatePulses,by?.GetType().Name);
    }
    private void ProbeActivator660(long now)
    {
        qaNext=now+120;
        if(qa644Deadline==0)qa644Deadline=now+93000;
        if(now>qa644Deadline || QaSeen("failed")){QaFail("Activator fixture timed out: "+Area);return;}
        if(Qa660DismissInitialProbePrompt() || !Qa644Ready())return;
        bool guest=qaRole=="guest"; string other=guest?"host":"guest";
        if(Area=="PrisonStart")
        {
            if(!guest && !QaSeen("temple-warp")){QaMark("temple-warp");ExecuteDebugWarp("AncientTemple");}
            return;
        }
        if(Area!="AncientTemple")return;
        var level=me._level;
        if(qa660TempleSwitch==null)
        {
            var objects=Qa644Entities();
            var choices=objects.OfType<dc.en.inter.button.ATSwitch>().Where(b=>!b.isActivated()).OrderBy(b=>b.cx).ThenBy(b=>b.cy).ToArray();
            if(choices.Length==0){QaFail("No natural unactivated ATSwitch on generated AncientTemple");return;}
            string ctx=Qa644Context(level);
            if(!guest && !QaSeen("temple-anchor"))
            {
                var b=choices.FirstOrDefault(o=>Math.Abs(o.cx-me.cx)+Math.Abs(o.cy-me.cy)>8 &&
                    !objects.OfType<dc.en.inter.PressurePlate>().Any(p=>Math.Abs(p.cx-o.cx)+Math.Abs(p.cy-o.cy)<3));
                if(b==null){QaFail("No distinct natural ATSwitch anchor separated from other native plates");return;}
                Qa644Write("temple-anchor",$"{b.cx},{b.cy},{ctx}");
            }
            if(!QaSeen("temple-anchor"))return;
            var bits=System.IO.File.ReadAllText(QaBarrier("temple-anchor")).Split(',');
            if(bits.Length!=3 || bits[2]!=ctx){QaFail("different original temple world");return;}
            var button=choices.SingleOrDefault(b=>b.cx==int.Parse(bits[0]) && b.cy==int.Parse(bits[1]));
            if(button==null || level.atManager==null){QaFail("natural switch/manager missing");return;}
            qa660TempleSwitch=button;
            var plate=new dc.en.inter.PressurePlate(level,button.cx,button.cy);
            plate.init();
            // Deliberate named test fixture: the ORIGINAL switch is map-generated;
            // only the nearby original pressure plate is planted in the private lab.
            plate.setPosCase(button.cx,button.cy,button.xr,button.yr);
            qa660NeighborPlate=plate;
            qa660PlateReadyAt=now;
            Logger.Information("[QA660-Plate] natural ATSwitch {X},{Y} plus assisted plate at same anchor on {Role} {Ctx}; player={Px},{Py} native switches={Count}",
                button.cx,button.cy,qaRole,ctx,me.cx,me.cy,choices.Length);
            QaMark("temple-ready-"+qaRole);return;
        }
        if(!QaSeen("temple-ready-"+other) || now-qa660PlateReadyAt<2000)return;
        if(!QaSeen("temple-activate"))
        {
            if(guest && !me.inDanger())
            {
                qa660TempleSwitch.onActivate(me,false);
                if(!qa660TempleSwitch.isActivated()){QaFail("original guest switch action did not latch");return;}
                QaMark("temple-activate");
            }
            return;
        }
        if(qa660SwitchAttemptAt==0)qa660SwitchAttemptAt=now;
        if(!QaSeen("temple-checked-"+qaRole))
        {
            if(now-qa660SwitchAttemptAt<5500)return; // > two normal 2 s heartbeat intervals
            Logger.Information("[QA660-Plate] after switch role={Role} latched={Latched} wrongPlateLocal={Local} wrongPlateRemote={Remote}",
                qaRole,qa660TempleSwitch.isActivated(),qa660LocalPlatePulses,qa660RemotePlatePulses);
            if(!qa660TempleSwitch.isActivated() || qa660LocalPlatePulses!=0 || qa660RemotePlatePulses!=0)
            {QaFail("remote activator did not latch exactly the switch (or pulsed neighboring plate)");return;}
            QaMark("temple-checked-"+qaRole);qa660CheckedAt=now;return;
        }
        if(!QaSeen("temple-checked-"+other))return;
        if(guest && !QaSeen("temple-plate-press"))
        {
            qa660NeighborPlate!.trigger(me); QaMark("temple-plate-press"); return;
        }
        if(!QaSeen("temple-plate-press") || now-qa660CheckedAt<3500)return;
        if(qa660LocalPlatePulses!=(guest?1:0) || qa660RemotePlatePulses!=(guest?0:1))
        {QaFail("explicit original pressure plate pulse was missing or duplicated");return;}
        Qa644Write("temple-pass-"+qaRole,$"switch={qa660TempleSwitch.isActivated()}|local={qa660LocalPlatePulses}|remote={qa660RemotePlatePulses}|{Qa644Context(level)}");
        if(!QaSeen("temple-pass-"+other))return;
        qaStep=0;Logger.Information("[QA6] Complete");
    }

    private dc.en.inter.BreakableGround? qa660FloorA,qa660FloorB,qa660FloorSentinel;
    private int qa660GroundAx,qa660GroundAy,qa660GroundBx,qa660GroundBy;
    private bool qa660RealGroundPair;
    private long qa660GroundGateStart,qa660GroundPairAt,qa660GroundChecked;
    internal static bool Qa660MayDrainGround()
    {
        if(Instance is not {Qa645Scenario:"ground660",qaRole:"host"} v || v.qa660FloorA==null || v.qa660RealGroundPair)return true;
        if(v.qa660GroundGateStart==0)v.qa660GroundGateStart=System.Environment.TickCount64;
        // Only delay the isolated QA terrain queue, never synthesize/modify an entry.
        // This deterministically models two legitimate actions arriving within a slower frame.
        if(!QaSeen("ground-pressed"))return System.Environment.TickCount64-v.qa660GroundGateStart>12000;
        if(v.qa660GroundPairAt==0)v.qa660GroundPairAt=System.Environment.TickCount64;
        return System.Environment.TickCount64-v.qa660GroundPairAt>=400;
    }
    internal static void Qa660ObserveGroundBatch(List<DeadCellsMultiplayerMod.Interaction.InterBreakableGroundEvent> events)
    {
        if(Instance is not {Qa645Scenario:"ground660",qaRole:"host"} v || v.qa660FloorA==null || v.qa660RealGroundPair)return;
        if(events.Any(e=>e.X==v.qa660GroundAx && e.Y==v.qa660GroundAy) && events.Any(e=>e.X==v.qa660GroundBx && e.Y==v.qa660GroundBy))
        {
            v.qa660RealGroundPair=true;
            v.Logger.Information("[QA660-Ground] production incoming paired original strikes in one real batch: {Ax},{Ay} + {Bx},{By} count={Count}",
                v.qa660GroundAx,v.qa660GroundAy,v.qa660GroundBx,v.qa660GroundBy,events.Count);
        }
    }

    private void ProbeGround660(long now)
    {
        qaNext=now+110;
        if(qa644Deadline==0)qa644Deadline=now+100000;
        if(now>qa644Deadline || QaSeen("failed")){QaFail("ground660 peer or timeout: "+Area);return;}
        if(Qa660DismissInitialProbePrompt() || !Qa644Ready())return;
        bool guest=qaRole=="guest";string other=guest?"host":"guest";
        if(Area=="PrisonStart")
        {
            if(!guest && !QaSeen("ground-warp")){QaMark("ground-warp");ExecuteDebugWarp("PrisonCourtyard");}
            return;
        }
        if(Area!="PrisonCourtyard")return;
        var level=me._level;
        bool Alive(dc.en.inter.BreakableGround? b)=>b!=null && !b.destroyed && b.life>0;
        var ctx=Qa644Context(level);
        if(qa660FloorA==null)
        {
            var stock=Qa644Entities().OfType<dc.en.inter.BreakableGround>().Where(Alive).OrderBy(o=>o.cx).ThenBy(o=>o.cy).ToArray();
            if(!guest && !QaSeen("ground-anchor"))
            {
                // The first surface is always authored by the original map. Keep all planted
                // neighbors inside this map and away from both the arrival point and another stock ground.
                var a=stock.FirstOrDefault(o=>o.cwid>0 && o.cwid<=14 && o.cx>=3 && o.cx+o.cwid+9<level.map.wid &&
                    o.cy>=3 && o.cy<level.map.hei-2 && Math.Abs(o.cx-me.cx)+Math.Abs(o.cy-me.cy)>6 &&
                    !stock.Any(k=>k!=o && Math.Abs(k.cy-o.cy)<=1 && k.cx<=o.cx+o.cwid+9 && k.cx+k.cwid>=o.cx-1));
                if(a==null){QaFail($"No separate authored Ram floor with safe neighbor anchors among {stock.Length}");return;}
                Qa644Write("ground-anchor",$"{ctx},{a.cx},{a.cy},{a.cwid}");
            }
            if(!QaSeen("ground-anchor"))return;
            var parts=System.IO.File.ReadAllText(QaBarrier("ground-anchor")).Split(',');
            if(parts.Length!=4 || parts[0]!=ctx){QaFail("Ram fixture map/seed mismatched");return;}
            int x=int.Parse(parts[1]),y=int.Parse(parts[2]),w=int.Parse(parts[3]);
            var authored=stock.SingleOrDefault(b=>b.cx==x && b.cy==y && b.cwid==w);
            if(authored==null || stock.Any(k=>k!=authored && Math.Abs(k.cy-y)<=1 && k.cx<=x+w+9 && k.cx+k.cwid>=x-1))
            {QaFail("Original Ram region did not match");return;}
            qa660FloorA=authored;qa660GroundAx=x+w;qa660GroundAy=y-1;
            qa660GroundBx=x+w+6;qa660GroundBy=y-1;
            qa660FloorB=new dc.en.inter.BreakableGround(level,qa660GroundBx,y,1,1);qa660FloorB.init();
            qa660FloorSentinel=new dc.en.inter.BreakableGround(level,qa660GroundAx+1,y,1,1);qa660FloorSentinel.init();
            if(!Alive(qa660FloorB) || !Alive(qa660FloorSentinel) || qa660FloorB.cx!=qa660GroundBx ||
                qa660FloorSentinel.cx!=qa660GroundAx+1 || qa660FloorSentinel.cy!=y)
            {QaFail("Original helper floor addresses do not match fixture");return;}
            // A QA-only original Ram rune on the private guest makes the normal gameplay action possible.
            if(guest)level.game.user.itemMeta.addPermanentItem("BreakableGroundKey".AsHaxeString());
            Logger.Information("[QA660-Ground] {Role} original authored A={X},{Y},w={W}; two original-class assisted neighboring surfaces: B={B}, safeguard C={C}; world={World} count={Count}",
                qaRole,x,y,w,qa660GroundBx,qa660GroundAx+1,ctx,stock.Length);
            QaMark("ground-ready-"+qaRole);return;
        }
        if(!QaSeen("ground-ready-"+other))return;
        if(!QaSeen("ground-pressed"))
        {
            if(!guest)return;
            me.breakBreakableGround(qa660GroundAx,qa660GroundAy);
            me.breakBreakableGround(qa660GroundBx,qa660GroundBy);
            if(Alive(qa660FloorA) || Alive(qa660FloorB) || !Alive(qa660FloorSentinel))
            {QaFail("Two genuine guest original f2048 actions failed locally or broke the unstruck neighbor");return;}
            QaMark("ground-pressed");return;
        }
        if(qa660GroundChecked==0)qa660GroundChecked=now;
        if(now-qa660GroundChecked<7500)return;
        if(!QaSeen("ground-result-"+qaRole))
        {
            bool a=Alive(qa660FloorA),b=Alive(qa660FloorB),c=Alive(qa660FloorSentinel);
            Qa644Write("ground-result-"+qaRole,$"AAlive={a}|BAlive={b}|untouchedCAlive={c}|hostSawPairedBatch={qa660RealGroundPair}|{ctx}");
            Logger.Information("[QA660-Ground] settled {Role} AAlive={A} BAlive={B} untouchedCAlive={C} hostPaired={Pair}",qaRole,a,b,c,qa660RealGroundPair);
            return;
        }
        if(!QaSeen("ground-result-"+other))return;
        if(Alive(qa660FloorA) || Alive(qa660FloorB) || !Alive(qa660FloorSentinel) || !guest&&!qa660RealGroundPair)
        {QaFail("Original two-strike terrain or unchanged neighbor disagreed (retain both receipts)");return;}
        qaStep=0;Logger.Information("[QA6] Complete");
    }

    private void ProbeMoney644(long now)
    {
        qaNext=now+150;
        if(qa644Deadline==0) qa644Deadline=now+92000;
        if(now>qa644Deadline || QaSeen("failed")) {QaFail("Native paid or broken door did not converge");return;}
        if(!_localFakeDead && me.life>0) me.maxLife=me.life=50000;
        if(qa644NaturalPay==null && Qa660DismissInitialProbePrompt())return;
        if(!Qa644Ready() && !QaSeen("native-paid")) return;
        var level=me._level;
        bool guest=qaRole=="guest";
        string other=guest?"host":"guest";
        if(qa644NaturalPay==null)
        {
            var candidates=Qa644Entities().OfType<dc.en.inter.door.MoneyDoor>().ToArray();
            var doors=candidates.Where(d=>!d.broken && d._closed && d.get_price() is >0)
                .OrderBy(d=>d.cx).ThenBy(d=>d.cy).ToArray();
            if(qa644MoneyInspected!=Area)
            {
                qa644MoneyInspected=Area;
                Logger.Information("[QA644][INTER] Native money doors role={Role} scope={Scope} candidates={Candidates} generation={Generation}",qaRole,
                    Qa644Context(level),string.Join(" ",candidates.Select(d=>$"{d.cx}:{d.cy}:price={d.get_price()}:closed={d._closed}:lock={d.locked}")),Qa660MoneyGeneratorFacts(level));
            }
            if(doors.Length==0)
            {
                // LootGen.generateMoneyDoor also configures BankMoneyDoor_Floor4 /
                // BankSpecial4. Probe this existing native instance, not a zero-price
                // constructor or manually overwritten room cost.
                bool bankRun=Environment.GetEnvironmentVariable("QA_MAPS")=="Bank";
                var next=bankRun ? (Area=="PrisonStart"?"Bank":"") :
                    Area switch {"PrisonStart"=>"PrisonCourtyard","PrisonCourtyard"=>"StiltVillage","StiltVillage"=>"ClockTower",_=>""};
                if(bankRun && Area=="Bank" && candidates.Length==0)
                {QaFail($"No actual original MoneyDoor after Bank generation: {Qa660MoneyGeneratorFacts(level)}");return;}
                if(!guest && next!="" && !QaSeen("money-search-"+Area))
                {
                    QaMark("money-search-"+Area);
                    ExecuteDebugWarp(next);
                }
                return;
            }
            qa644NaturalPay=doors[0];
            qa644NaturalBreak=doors.Length>1?doors[1]:null;
            qa644NaturalPrice=qa644NaturalPay.get_price()!.Value;
            bool ignoreStats=true;
            me.addMoney(qa644NaturalPrice+1000,ref ignoreStats);
            qa644NaturalGold=level.game.data.money;
            qa644NaturalCurse=me.curseCounter;
            string key=$"{Qa644Context(level)},{qa644NaturalPay.cx},{qa644NaturalPay.cy},{qa644NaturalPrice}";
            Qa644Write("money-fixture-"+qaRole,key);
            return;
        }
        if(!QaSeen("money-fixture-"+other)) return;
        if(System.IO.File.ReadAllText(QaBarrier("money-fixture-"+qaRole))!=System.IO.File.ReadAllText(QaBarrier("money-fixture-"+other)))
        { QaFail("Native door anchors or prices did not match");return; }
        if(guest && !QaSeen("native-paid"))
        {
            me.setPosCase(qa644NaturalPay.cx,qa644NaturalPay.cy,null,null);
            qa644NaturalPay.onActivate(me,false);
            if(!qa644NaturalPay._closed) QaMark("native-paid");
        }
        if(!QaSeen("native-paid") || qa644NaturalPay._closed) return;
        if(level.game.data.money!=qa644NaturalGold-(guest?qa644NaturalPrice:0))
        { QaFail($"Native price {qa644NaturalPrice} did not match gold delta {qa644NaturalGold-level.game.data.money}");return; }
        if(!QaSeen("native-paid-checked-"+qaRole))
        {
            Logger.Information("[QA644][INTER][PASS] Native paid door role={Role} {Scope} price={Price} gold={From}->{To}",
                qaRole,Qa644Context(level),qa644NaturalPrice,qa644NaturalGold,level.game.data.money);
            QaMark("native-paid-checked-"+qaRole);
        }
        if(!QaSeen("native-paid-checked-"+other)) return;
        if(qa644NaturalBreak!=null)
        {
            if(guest && !QaSeen("native-broken"))
            {
                me.setPosCase(qa644NaturalBreak.cx,qa644NaturalBreak.cy,null,null);
                // Invoke native break, not a synthetic packet. Verify the actual
                // local curse and the host's independently rendered broken door.
                qa644NaturalBreak.life=0;
                qa644NaturalBreak.onDie();
                QaMark("native-broken");
            }
            if(!QaSeen("native-broken") || !qa644NaturalBreak.broken) return;
            if(guest ? me.curseCounter<=qa644NaturalCurse : me.curseCounter!=qa644NaturalCurse)
            { QaFail("Broken-door curse did not remain isolated on the triggering player");return; }
            Logger.Information("[QA644][INTER][PASS] Native broken door role={Role} broken=True curse={From}->{To}",qaRole,qa644NaturalCurse,me.curseCounter);
        }
        else Logger.Information("[QA644][INTER] No second natural price door; break not tested in this seed");
        QaMark("native-money-final-"+qaRole);
        if(QaSeen("native-money-final-"+other))
        {
            qaStep=0;
            Logger.Information("[QA6] Complete");
        }
    }

    private dc.en.inter.TreasureChest? qa644Chest;
    private dc.en.inter.CursedChest? qa644CurseChest;
    private dc.en.inter.door.MoneyDoor? qa644PaidDoor;
    private dc.en.inter.door.LockedDoor? qa644LockedDoor;
    private dc.en.inter.door.LockedDoorButton? qa644DoorButton;
    private dc.en.inter.Teleport? qa644NativeTp;
    private dc.en.inter.ImpAltar? qa644Altar;
    private dc.en.inter.Elevator? qa644Lift;
    private int qa644MoneyBefore, qa644CurseBefore,qa644DoorPrice;
    private double qa644LiftTarget;
    private int qa644FixtureX,qa644FixtureY;
    private HashSet<int>? qa644Before;
    private long qa644InterAt,qa660KeyAt;

    private dc.Entity[] Qa644Entities() =>
        Enumerable.Range(0,me._level.entities.length).Select(i=>me._level.entities.getDyn(i)).OfType<dc.Entity>()
            .Where(e=>!e.destroyed && e._level==me._level).ToArray();

    private void ProbeInter644(long now)
    {
        qaNext=now+180;
        if(qa644Deadline==0) qa644Deadline=now+95000;
        if(now>qa644Deadline || QaSeen("failed")) { QaFail($"Interaction assertions timed out area={Area}");return; }
        if(!_localFakeDead && me.life>0) me.maxLife=me.life=50000;
        if(((Area=="PrisonStart" && (!QaSeen("inter644-fixture-"+qaRole) || QaSeen("inter-curse-opened"))) ||
            Area=="ClockTower") &&
           dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false} popup)
        {
            Logger.Information("[QA660] Dismissing native setup prompt {Type}",popup.GetType().Name);
            popup.close();
            return;
        }
        if(Qa644Ready(false) && me.controlsLocked(Ref<bool>.Null) &&
           !QaSeen("660-start-locked-"+Area+qaRole))
        {
            Logger.Information("[QA660] Locked initial hero role={Role} anim={Anim} cine={Cine}",qaRole,me.spr?.groupName?.ToString(),me._level.game.curCine?.GetType().Name);
            QaMark("660-start-locked-"+Area+qaRole);
        }
        if(!Qa644Ready() &&
           !(Area=="PrisonStart" && QaSeen("inter-curse-opened") &&
            _net is {IsAlive:true,HasRemote:true} && !IsRemoteKingTransitionActive)) return;
        bool guest=qaRole=="guest";
        var level=me._level;
        var all=Qa644Entities();
        var scope=Qa644Context(level);
        if(Area=="PrisonStart")
        {
            const string cfg="inter644-fixture";
            string other=guest?"host":"guest";
            if(!guest && !QaSeen(cfg)) Qa644Write(cfg,$"{me.cx},{me.cy},{scope}");
            if(!QaSeen(cfg)) return;
            var setup=System.IO.File.ReadAllText(QaBarrier(cfg)).Split(',');
            if(setup[2]!=scope){QaFail("Interaction fixture scope mismatch");return;}
            if(qa644Chest==null)
            {
                qa644FixtureX=int.Parse(setup[0]);qa644FixtureY=int.Parse(setup[1]);
                int x=qa644FixtureX,y=qa644FixtureY;
                qa644NativeTp=all.OfType<dc.en.inter.Teleport>().Where(o=>!o.opened).OrderBy(o=>Math.Abs(x-o.cx)).FirstOrDefault();
                if(qa644NativeTp==null){QaFail("No unopened native teleport fixture");return;}
                qa644Altar=new dc.en.inter.ImpAltar(level,x+3,y);qa644Altar.init();
                qa644Chest=new dc.en.inter.TreasureChest(level,x+6,y,null!);
                qa644Chest.init();
                qa644Chest.addMobContent("Zombie".AsHaxeString());
                qa644Chest.addContent(dc.tool.InventItem.Class.fromItem("StartSword".AsHaxeString(),null));
                qa644Chest.isTrapped=true;
                qa644PaidDoor=new dc.en.inter.door.MoneyDoor(level,x+10,y,0);qa644PaidDoor.init();
                qa644DoorPrice=qa644PaidDoor.get_price()??0;
                qa644LockedDoor=new dc.en.inter.door.LockedDoor(level,x+14,y,"CourtyardKey".AsHaxeString(),null!);qa644LockedDoor.init();
                qa644DoorButton=Qa644Entities().OfType<dc.en.inter.door.LockedDoorButton>().First(b=>b.door==qa644LockedDoor);
                qa644CurseChest=new dc.en.inter.CursedChest(level,x+19,y,null!);qa644CurseChest.init();
                qa644CurseChest.addContent(dc.tool.InventItem.Class.fromItem("AnyUp".AsHaxeString(),null));
                bool skipStats=true;
                me.addMoney(3000,ref skipStats);
                if(!guest) me.inventory.add(dc.tool.InventItem.Class.fromItem("CourtyardKey".AsHaxeString(),null));
                qa644MoneyBefore=level.game.data.money;
                qa644CurseBefore=me.curseCounter;
                qa644Before=all.OfType<dc.en.Mob>().Select(MobSync.ApiTryGetSyncId).Where(id=>id>0).ToHashSet();
                QaMark(cfg+"-"+qaRole);
                Logger.Information("[QA644][INTER] Same scope {Scope} teleport={X},{Y} initial gold={Gold} curse={Curse}",scope,qa644NativeTp.cx,qa644NativeTp.cy,qa644MoneyBefore,qa644CurseBefore);
                return;
            }
            if(!QaSeen(cfg+"-"+other)) return;
            if(guest && !QaSeen("inter-imp-press"))
            {
                me.setPosCase(qa644Altar!.cx,qa644Altar.cy,null,null);
                qa644Altar.onActivate(me,false);
                QaMark("inter-imp-press");
                return;
            }
            if(!QaSeen("inter-imp-press")) return;
            var mobs=all.OfType<dc.en.Mob>().Where(m=>m.life>0 && m._team==level.teamMob)
                .Select(m=>(M:m,Id:MobSync.ApiTryGetSyncId(m))).ToArray();
            var imps=mobs.Where(m=>m.M is dc.en.mob.Imp && m.Id>0).Select(m=>m.Id).Order().ToArray();
            if(qa644Altar!.isActivated && imps.Length>0 && !QaSeen("imp-observed-"+qaRole))
            {
                string ids=string.Join("-",imps);
                Logger.Information("[QA644][INTER][PASS] native altar role={Role} scope={Scope} imps={Ids}",qaRole,scope,ids);
                Qa644Write("imp-observed-"+qaRole,ids);
            }
            if(!QaSeen("imp-observed-host") || !QaSeen("imp-observed-guest")) return;
            if(System.IO.File.ReadAllText(QaBarrier("imp-observed-host"))!=System.IO.File.ReadAllText(QaBarrier("imp-observed-guest")))
            { QaFail("Enemy IDs from guest-triggered altar did not match");return; }

            if(guest && !QaSeen("inter-press"))
            {
                if(me.inventory.countItemKind("CourtyardKey".AsHaxeString())!=1) return;
                me.setPosCase(qa644DoorButton!.cx,qa644DoorButton.cy,null,null);
                if(qa660KeyAt==0)qa660KeyAt=now;
                if(now-qa660KeyAt<1200)return;
                QaMark("inter-press");
                me.setPosCase(qa644NativeTp!.cx,qa644NativeTp.cy,null,null);qa644NativeTp.open();
                me.setPosCase(qa644PaidDoor!.cx,qa644PaidDoor.cy,null,null);qa644PaidDoor.onActivate(me,false);
                me.setPosCase(qa644DoorButton!.cx,qa644DoorButton.cy,null,null);
                var keyKind="CourtyardKey".AsHaxeString();
                int preKey=me.inventory.countItemKind(keyKind);
                bool wasClosed=qa644LockedDoor!._closed,wasLocked=qa644LockedDoor.locked;
                qa644DoorButton.onActivate(me,false);
                Logger.Information("[QA660][KEY] Native press role={Role} closed={WasClosed}->{Closed} locked={WasLocked}->{Locked} bag={Before}->{After} rev={Rev} world={Scope}",
                    qaRole,wasClosed,qa644LockedDoor._closed,wasLocked,qa644LockedDoor.locked,
                    preKey,me.inventory.countItemKind(keyKind),keyStockRevision,scope);
                me.setPosCase(qa644Chest.cx,qa644Chest.cy,null,null);qa644Chest.open(me);
                me.setPosCase(qa644DoorButton.cx,qa644DoorButton.cy,null,null);
                Logger.Information("[QA644][INTER] Guest performed native actions; trap={Trap} paid={Paid} lock={L} tp={Tp} price={Price} gold={B}->{A}",
                    qa644Chest.isOpen,!qa644PaidDoor.locked,!qa644LockedDoor!.locked,qa644NativeTp.opened,qa644DoorPrice,qa644MoneyBefore,level.game.data.money);
                return;
            }
            if(!QaSeen("inter-press")) return;
            var newZombie=mobs.Where(m=>m.M is dc.en.mob.Zombie && m.Id>0 && !qa644Before!.Contains(m.Id))
                .Select(m=>m.Id).Order().ToArray();
            bool open=me.inventory.countItemKind("CourtyardKey".AsHaxeString())==0 && qa644Chest.isOpen && qa644NativeTp!.opened &&
                !qa644PaidDoor!.locked && !qa644LockedDoor!.locked;
            bool cost=level.game.data.money==qa644MoneyBefore-(guest?qa644DoorPrice:0);
            if(now>=qa644InterAt && !(open&&cost&&newZombie.Length>0))
            {
                qa644InterAt=now+2000;
                Logger.Information("[QA644][INTER] Waiting role={Role} tp={Tp} paidLock={Paid} buttonLock={L} trap={C} gold={Gold} expectedPrice={Price} z={Z} key={Key} expectedKey=0 rev={Rev}",
                    qaRole,qa644NativeTp!.opened,qa644PaidDoor!.locked,qa644LockedDoor!.locked,qa644Chest.isOpen,
                    level.game.data.money,qa644DoorPrice,string.Join(",",newZombie),me.inventory.countItemKind("CourtyardKey".AsHaxeString()),keyStockRevision);
            }
            if(!open||!cost||newZombie.Length!=1||mobs.Any(m=>m.Id<=0 && m.M is dc.en.mob.Zombie &&
                Math.Abs(m.M.cx-qa644Chest.cx)<3)) return;
            string key="inter-confirm-"+newZombie[0];
            if(!QaSeen(key+"-"+qaRole))
            {
                Logger.Information("[QA644][INTER][PASS] role={Role} shared=chest,trap,paid-door,key-button,teleport,imp-altar trapMob={Id} gold={Gold}",qaRole,newZombie[0],level.game.data.money);
                QaMark(key+"-"+qaRole);
            }
            if(!QaSeen(key+"-"+other)) return;
            if(guest && !QaSeen("inter-curse-opened"))
            {
                me.setPosCase(qa644CurseChest!.cx,qa644CurseChest.cy,null,null);
                qa644CurseChest.open(me);
                QaMark("inter-curse-opened");
            }
            if(!QaSeen("inter-curse-opened")) return;
            if(qa644CurseChest!.isOpen!=guest) return;
            // A map jump while the opening cinematic owns input strands its
            // exclusive controller. Wait for the actual curse and control release.
            if(guest && (!Qa644Ready() || me.curseCounter<=qa644CurseBefore))return;
            if(!guest && me.curseCounter!=qa644CurseBefore){QaFail("remote private curse leaked");return;}
            if(!QaSeen("inter-private-"+qaRole))
            {
                Logger.Information("[QA644][INTER][PASS] Cursed chest private role={Role} opened={Open} curseBefore={Before} curseNow={After}",
                    qaRole,qa644CurseChest.isOpen,qa644CurseBefore,me.curseCounter);
                QaMark("inter-private-"+qaRole);
            }
            if(!guest && QaSeen("inter-private-guest") && !QaSeen("inter-lift-warp"))
            {
                QaMark("inter-lift-warp");
                ExecuteDebugWarp("ClockTower");
            }
            return;
        }
        if(Area!="ClockTower") return;
        qa644Lift ??= all.OfType<dc.en.inter.elevator.SimpleElevator>().Where(e=>e.yBottom-e.yTop>=3)
            .OrderBy(e=>e.xLeft).ThenBy(e=>e.yTop).FirstOrDefault();
        if(qa644Lift is not dc.en.inter.elevator.SimpleElevator car)
        {
            QaFail("No matching native ClockTower two-stop lift in this seed");return;
        }
        var yActual=(car.cy+car.yr)*24;
        var anchor=$"lift-{scope}-{car.xLeft}-{car.yTop}";
        QaMark(anchor+"-"+qaRole);
        if(!QaSeen(anchor+(guest?"-host":"-guest"))) return;
        if(guest && !QaSeen("lift-guest-called"))
        {
            if(Math.Abs(yActual-car.ty)>0.5) return;
            me.setPosCase(car.xLeft,car.cy,null,null);
            var old=car.ty;
            car.onActivate(me,false);
            if(Math.Abs(old-car.ty)<1) return;
            Qa644Write("lift-guest-called",car.ty.ToString(CultureInfo.InvariantCulture));
            Logger.Information("[QA644][INTER] Guest called native lift from {From} target={Target}",old,car.ty);
        }
        if(!QaSeen("lift-guest-called")) return;
        qa644LiftTarget=double.Parse(System.IO.File.ReadAllText(QaBarrier("lift-guest-called")),CultureInfo.InvariantCulture);
        if(Math.Abs(car.ty-qa644LiftTarget)>0.5 || Math.Abs(yActual-qa644LiftTarget)>0.75) return;
        Logger.Information("[QA644][INTER][PASS] Lift physically reached new stop role={Role} shaft={Shaft} position={Y}",qaRole,anchor,yActual);
        QaMark("lift-"+qaRole+"-arrived");
        if(QaSeen("lift-host-arrived") && QaSeen("lift-guest-arrived"))
        {
            Logger.Information("[QA644][INTER] ALL_ASSERTIONS");
            qaStep=0;
            Logger.Information("[QA6] Complete");
        }
    }

    private dc.Entity? qaParryIncoming, qaParryReflected;
    private dc.en.Mob? qaParryMob;
    private long qaParryAt, qaParryRetryAt, qa648AirborneSince;
    private int qaParryCase;
    private (int Id,int X)? qaParryVisual;
    private int qa647FixtureIncomingDraws,qa647FixtureReflectedDraws;
    private long qa647FixtureTurnAt;

    private void ProbeParry644(long now)
    {
        qaNext=now+30;
        if (qa644Deadline==0) qa644Deadline=now+115000;
        if (now>qa644Deadline || QaSeen("failed")) { QaFail($"Parry did not converge case={qaParryCase}");return; }
        if(!_localFakeDead && me.life>0) me.maxLife=me.life=50000;
        if(!Qa644Ready() || Area!="PrisonStart") return;
        bool guest=qaRole=="guest";
        bool localOnly=Qa645Scenario=="parry647";
        bool winnerGuest=qaParryCase%2==0;
        bool grenade=qaParryCase>=2;
        bool winner=guest==winnerGuest;
        string tag=$"parry644-{qaParryCase}";
        if(QaSeen(tag+"-host") && QaSeen(tag+"-guest"))
        {
            if(!guest && qaParryMob is {destroyed:false}) qaParryMob.destroy();
            qaParryMob=null;
            qaParryIncoming=qaParryReflected=null;
            qaParryVisual=null;
            qa647FixtureIncomingDraws=qa647FixtureReflectedDraws=0;
            qa647FixtureTurnAt=0;
            qaParryAt=0;
            qa648AirborneSince=0;
            qaParryRetryAt=now+1500;
            qaParryCase++;
            if(qaParryCase>=4)
            {
                Logger.Information(localOnly?"[QA647][PROJECTILE] BOTH_ROLES_LOCAL_NATIVE_AND_NO_REMOTE_REFLECTION":"[QA644][PARRY] BOTH_ROLES_ARROWS_AND_GRENADES");
                qaStep=0;
                Logger.Information("[QA6] Complete");
            }
            return;
        }
        if(QaSeen(tag+"-"+qaRole) || now<qaParryRetryAt) return;
        var level=me._level;
        var ident=QaBarrier(tag+"-setup");
        if(!guest && !QaSeen(tag+"-setup"))
        {
            if(qaParryMob==null)
            {
                const int spacing=7;
                int tier=1;
                qaParryMob=dc.en.Mob.Class.create((grenade?"Grenader":"Archer").AsHaxeString(),level,
                    me.cx+spacing,me.cy,1,Ref<int>.From(ref tier));
                qaParryAt=now;
                Logger.Information("[QA644][PARRY] Native launcher fixture type={Type} x={X} y={Y}",
                    qaParryMob?.GetType().Name,qaParryMob?.cx,qaParryMob?.cy);
                return;
            }
            var id=MobSync.ApiTryGetSyncId(qaParryMob);
            if(id<=0 || now-qaParryAt<250) return;
            Qa644Write(tag+"-setup",$"{id},{qaParryMob.cx-7},{qaParryMob.cy}");
        }
        if(!QaSeen(tag+"-setup")) return;
        var fields=System.IO.File.ReadAllText(ident).Split(',');
        int sourceId=int.Parse(fields[0]);
        var origMob=MobSync.ApiTryGetMobBySyncId(sourceId);
        if((origMob==null || origMob.destroyed) && !QaSeen(tag+"-turn")) return;
        // Actual Archer/Grenader AI creates, initializes and launches the shot.
        // Position both test players in the path; never hand-build a Bullet.
        if(!QaSeen(tag+"-placed-"+qaRole))
        {
            me.setPosCase(int.Parse(fields[1]),int.Parse(fields[2]),null,null);
            me.dir=1;
            if(!guest && origMob!=null) origMob.aTarget=me;
            QaMark(tag+"-placed-"+qaRole);
        }
        if(!QaSeen(tag+"-placed-host") || !QaSeen(tag+"-placed-guest")) return;
        if(qaParryIncoming is null or {destroyed:true} && qaParryReflected==null && !QaSeen(tag+"-turn"))
        {
            qaParryIncoming = projectiles.Where(p=>!p.Key.destroyed && p.Value.Id>0 &&
                    (grenade?p.Key is dc.en.gr.EnemyGrenade:p.Key is dc.en.Bullet) &&
                    p.Value.Point(p.Key).Owner==sourceId)
                .OrderBy(p=>Math.Abs(p.Key.cx-me.cx)).Select(p=>p.Key).FirstOrDefault();
            if(qaParryIncoming!=null)
            {
                var shot=projectiles[qaParryIncoming];
                Logger.Information("[QA644][PARRY] Native incoming role={Role} test={Case} shot={Shot} ownerMob={Owner} dx={Dx} sprite={Sprite}",
                    qaRole,qaParryCase,shot.Id,sourceId,qaParryIncoming.dx,qaParryIncoming.spr?.groupName?.ToString());
            }
        }

        if(winner && qaParryReflected==null)
        {
            if(qaParryIncoming is not {destroyed:false} native || !projectiles.TryGetValue(native,out var shot) ||
                !QaSeen(tag+"-watching")) return;
            var original=shot.Point(native);
            if(grenade && Environment.GetEnvironmentVariable("QA_MAPS")=="flightpath")
            {
                if(Math.Abs(native.dx)+Math.Abs(native.dy)<0.12 && qa648AirborneSince==0)return;
                if(qa648AirborneSince==0)qa648AirborneSince=now;
                if(now-qa648AirborneSince<210)return;
            }
            // Let the real shot fly well clear of the shooter. An immediate hit
            // at the muzzle cannot prove that peers can see a return trajectory.
            if(!grenade && origMob!=null && Math.Abs(original.X-(origMob.cx+origMob.xr)*24)<80) return;
            var item=dc.tool.InventItem.Class.fromItem("StartShield".AsHaxeString(),null);
            var shield=new dc.tool.weap.sh.StartShield(me,item);
            if(grenade && native is dc.en.Grenade gr)
            {
                // Let the native counter method construct, initialize and launch
                // its grenade. The bare RepeledGrenade ctor is not a live entity.
                bool destroyIncoming=false;
                var returned=gr.counter(item,1,ref destroyIncoming);
                for(int i=0;returned!=null && i<returned.length;i++)
                    if(returned.getDyn(i) is dc.en.gr.RepeledGrenade r) {qaParryReflected=r;break;}
                if(qaParryReflected is dc.en.Grenade result) shield.counterGrenade(result);
                if(destroyIncoming && !gr.destroyed) gr.destroy();
            }
            else if(native is dc.en.Bullet b)
                qaParryReflected=shield.counterBullet(b.atk,b,true);
            if(qaParryReflected==null) { QaFail($"Native shield returned no projectile: {qaParryCase}");return; }
            var speed=qaParryReflected.dx;
            bool ownership=qaParryReflected is dc.en.Bullet rb?rb.atk?.source==me:qaParryReflected.parent==me;
            Logger.Information("[QA644][PARRY] Native return case={Case} id={Id} owner={Owned} dir={Before}->{After} dx={Dx} sprite={Sprite}",
                qaParryCase,shot.Id,ownership,original.Dir,Math.Sign(speed),speed,qaParryReflected.spr?.groupName?.ToString());
            if(!ownership || !grenade && original.Dir*Math.Sign(speed)>=0)
            { QaFail($"Native ownership or velocity was not reflected: {qaParryCase}");return; }
            Qa644Write(tag+"-turn",$"{shot.Id},{Math.Sign(speed)}");
        }
        if(!winner && qaParryIncoming is {destroyed:false} && (!localOnly || qa647FixtureIncomingDraws>0))
            QaMark(tag+"-watching");
        if(!QaSeen(tag+"-turn")) return;
        if(winner)
        {
            if(pendingParries.Count>0 || qaParryReflected==null ||
                localOnly && !QaSeen(tag+"-local-gpu")) return;
            QaMark(tag+"-"+qaRole);
            return;
        }
        int peer=winnerGuest?2:1;
        var turn=System.IO.File.ReadAllText(QaBarrier(tag+"-turn")).Split(',');
        var dir=int.Parse(turn[1]);
        int originalId=int.Parse(turn[0]);
        if(boundShots.TryGetValue(originalId,out var unturned) && !unturned.destroyed || displays.ContainsKey((1,-originalId))) return;
        if(localOnly)
        {
            if(qa647FixtureTurnAt==0) qa647FixtureTurnAt=now;
            if(displays.Values.Any(v=>v.ReflectedKind>0)) {QaFail("remote reflected art unexpectedly exists");return;}
            if(now-qa647FixtureTurnAt<450) return;
            long firstHost=QaSeen(tag+"-incoming-gpu-host") ?
                long.Parse(System.IO.File.ReadAllText(QaBarrier(tag+"-incoming-gpu-host"))):0;
            long firstGuest=QaSeen(tag+"-incoming-gpu-guest") ?
                long.Parse(System.IO.File.ReadAllText(QaBarrier(tag+"-incoming-gpu-guest"))):0;
            double delta=firstHost>0 && firstGuest>0?(firstGuest-firstHost)*1000.0/System.Diagnostics.Stopwatch.Frequency:double.NaN;
            Logger.Information("[QA647][PROJECTILE] Other player drew actual incoming shot and original left after the parry, no returned proxy role={Role} case={Case} renders={Count} localGpuDeltaMs={Lag:F1}",
                qaRole,qaParryCase,qa647FixtureIncomingDraws,delta);
            QaMark(tag+"-"+qaRole);
            return;
        }
        var captures=qa645FrameKinds.Where(p=>p.Key.Peer==peer && p.Value==(grenade?2:1) &&
            !QaSeen($"frame-consumed-{qaRole}-{p.Key.Peer}-{p.Key.Id}") && qa645RenderedFrames.GetValueOrDefault(p.Key)>=2).ToArray();
        foreach(var cap in captures)
        {
            var baseName=$"frame645-{qaRole}-{peer}-{cap.Key.Id}";
            if(!QaSeen(baseName+"-0-facts") || !QaSeen(baseName+"-1-facts")) continue;
            int first=int.Parse(System.IO.File.ReadAllText(QaBarrier(baseName+"-0-facts")).Split(',')[3]);
            int second=int.Parse(System.IO.File.ReadAllText(QaBarrier(baseName+"-1-facts")).Split(',')[3]);
            if(first==second || !grenade && Math.Sign(second-first)!=dir) continue;
            Logger.Information("[QA644][PARRY][PASS] rendered role={Role} case={Case} originGone=True owner={Peer} visual={Id} X={Before}->{After} GPU frame pairs",qaRole,qaParryCase,peer,cap.Key.Id,first,second);
            QaMark($"frame-consumed-{qaRole}-{peer}-{cap.Key.Id}");
            QaMark(tag+"-"+qaRole);
            return;
        }
    }

    private dc.en.Mob? qa644Ghost;
    private long qa644GhostAt;
    private int qa644GhostStage;

    private void ProbeGhost644(long now)
    {
        qaNext=now+240;
        if(qa644Deadline==0) qa644Deadline=now+55000;
        if(now>qa644Deadline || QaSeen("failed")) { QaFail($"Ghost regression timed out stage={qa644GhostStage}");return; }
        if(!_localFakeDead && me.life>0) me.maxLife=me.life=50000;
        if(!QaSeen("ghost-warp") && Qa660DismissInitialProbePrompt())return;
        if(!Qa644Ready()) return;
        bool guest=qaRole=="guest";
        bool old=Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="ghostold644";
        bool lifeOnly=Qa645Scenario=="rosterlife660"; // separate from the visual fixture
        var level=me._level;
        if(Area=="PrisonStart")
        {
            if(!guest && !QaSeen("ghost-warp"))
            {
                QaMark("ghost-warp");
                ExecuteDebugWarp("T_Courtyard");
            }
            return;
        }
        if(Area=="T_Courtyard")
        {
            var native=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<dc.en.Mob>()
                .Where(m=>!m.destroyed && m._team==level.teamMob && m.life>0).ToList();
            if(!guest)
            {
                if(native.Count!=0) { QaFail("The host test passage was not empty");return; }
                QaMark("ghost-host-empty");
                if(QaSeen("ghost-guest-passed") && !QaSeen("ghost-bound-warp"))
                {
                    QaMark("ghost-bound-warp");
                    ExecuteDebugWarp("PrisonCourtyard");
                }
                return;
            }
            if(!QaSeen("ghost-host-empty") || QaSeen("ghost-guest-passed")) return;
            if(qa644Ghost==null)
            {
                int tier=1;
                qa644Ghost=dc.en.Mob.Class.create("Zombie".AsHaxeString(),level,me.cx+3,me.cy,1,Ref<int>.From(ref tier));
                qa644GhostAt=now;
                if(!lifeOnly)return;
            }
            if(qa644Ghost==null)return;
            bool present=native.Any(m=>m==qa644Ghost);
            bool registered=lifeOnly && Enumerable.Range(0,level.entities.length).Any(i=>
                level.entities.getDyn(i) is dc.en.Mob row && row.__uid==qa644Ghost.__uid &&
                ((HaxeProxyBase)row).HashlinkPointer==((HaxeProxyBase)qa644Ghost).HashlinkPointer && !row.destroyed);
            if(lifeOnly && registered && !QaSeen("ghost-native-member"))
            {
                int registeredId=MobSync.ApiTryGetSyncId(qa644Ghost);
                if(registeredId>0){QaFail("Unbound native fixture has a positive host ID");return;}
                Qa644Write("ghost-native-member",$"{qa644Ghost.__uid},{registeredId},{qa644Ghost.life},{qa644Ghost.visible},{qa644Ghost.hidden}");
                Logger.Information("[QA660][ROSTER] real guest-only native uid={Uid} id={Id} registered=true visible={Visible} hidden={Hidden}",qa644Ghost.__uid,registeredId,qa644Ghost.visible,qa644Ghost.hidden);
            }
            int id=present?MobSync.ApiTryGetSyncId(qa644Ghost):0;
            if(present && id>0) { QaFail("Guest-only unbound fixture obtained host ID");return; }
            if(present && !QaSeen("ghost-seen") && qa644Ghost.spr is {destroyed:false,parent:not null,visible:true} &&
                qa644Ghost.visible && !qa644Ghost.hidden)
            {
                Logger.Information("[QA644][GHOST] Guest visible native orphan; host empty scope={Scope} id={Id} uid={Uid} hp={Life}/{Max}",
                    Qa644Context(level),id,qa644Ghost.__uid,qa644Ghost.life,qa644Ghost.maxLife);
                QaMark("ghost-seen");
            }
            if(now-qa644GhostAt<8200) return;
            if(lifeOnly)
            {
                if(!QaSeen("ghost-native-member") || registered || present)
                {QaFail($"Unbound native membership not retired: registered={registered} hostile={present}");return;}
                Logger.Information("[QA660][ROSTER][PASS] exact previously registered uid={Uid} no longer present; native membership only, no drawing claim",qa644Ghost.__uid);
            }
            else
            {
                if(!QaSeen("ghost-seen") || present!=old)
                {QaFail($"Empty roster ghost observation unexpected old={old} stillPresent={present}");return;}
                Logger.Information("[QA644][GHOST][PASS] empty host roster guest-only visible spawn; old={Old} stillPresent={Present}",old,present);
            }
            QaMark("ghost-guest-passed");
            qa644Ghost=null;
            return;
        }
        if(Area!="PrisonCourtyard") return;
        var file=QaBarrier("ghost-bound-target");
        if(!guest && !QaSeen("ghost-bound-target"))
        {
            var target=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<dc.en.mob.Zombie>()
                .Where(m=>!m.destroyed && m.life>0 && !m.elite && MobSync.ApiTryGetSyncId(m)>0)
                .OrderBy(m=>Math.Abs(m.cx-me.cx)).FirstOrDefault();
            if(target==null) return;
            qa644Ghost=target;
            Qa644Write("ghost-bound-target",MobSync.ApiTryGetSyncId(target).ToString(CultureInfo.InvariantCulture));
        }
        if(!QaSeen("ghost-bound-target") || !int.TryParse(System.IO.File.ReadAllText(file),out int boundId)) return;
        if(guest && !QaSeen("ghost-bound-seen"))
        {
            qa644Ghost=MobSync.ApiTryGetMobBySyncId(boundId);
            if(qa644Ghost is not {destroyed:false,life:>0,spr:not null}) return;
            var target=qa644Ghost;
            me.setPosCase(target.cx+1,target.cy,null,null);
            if(!lifeOnly && (!target.spr.visible || target.hidden))return;
            if(MobSync.ApiTryGetSyncId(target)!=boundId || target._level!=level)return;
            Logger.Information("[QA644][GHOST] Both sides started with a bound {Kind} #{Id} life={Hp}/{Max}",target.GetType().Name,boundId,target.life,target.maxLife);
            QaMark("ghost-bound-seen");
        }
        if(!guest && QaSeen("ghost-bound-seen") && !QaSeen("ghost-native-despawn"))
        {
            if(qa644Ghost==null || qa644Ghost.destroyed) { QaFail("Host mob disappeared before native despawn");return; }
            qa644Ghost.destroy(); // intentionally not kill(), onDie() or a spoofed packet
            QaMark("ghost-native-despawn");
            qa644GhostAt=now;
        }
        if(!QaSeen("ghost-native-despawn")) return;
        if(qa644GhostStage==0)
        {
            qa644GhostStage=1;
            qa644GhostAt=now;
        }
        if(now-qa644GhostAt<8200) return;
        var alive=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<dc.en.Mob>()
            .Any(m=>m==qa644Ghost && !m.destroyed && m.life>0);
        if(alive!=(guest && old) || (!old && MobSync.ApiTryGetMobBySyncId(boundId) is {destroyed:false,life:>0}))
        { QaFail($"Bound despawn mismatched old={old} stillPresent={alive} id={boundId}");return; }
        Logger.Information("[QA644][GHOST][PASS] bound native despawn role={Role} id={Id} old={Old} present={Present}",qaRole,boundId,old,alive);
        QaMark("ghost-bound-"+qaRole);
        if(QaSeen("ghost-bound-host") && QaSeen("ghost-bound-guest"))
        {
            Logger.Information("[QA644][GHOST] BOTH_REGRESSIONS_CHECKED");
            qaStep=0;
            Logger.Information("[QA6] Complete");
        }
    }

    private dc.en.inter.ImpAltar? qa644WrongBranchAltar;
    private long qa644SplitAt;

    private bool Qa644CheckSplitInteraction(long now)
    {
        if(QaSeen("split-check-passed"))
        {
            if(qa644WrongBranchAltar is {destroyed:false} doneFixture) doneFixture.destroy();
            return true;
        }
        bool guest=qaRole=="guest";
        var level=me._level;
        if(!guest && !level.isSubLevel && qaLastHostExit>0) QaMark("split-host-main");
        if(!QaSeen("split-host-main") || level.isSubLevel!=guest) return false;
        if(qa644WrongBranchAltar==null)
        {
            // The coordinates are intentionally identical; the room/seed must be
            // what stops an enemy-spawning action from touching the other fixture.
            const int x=3,y=4;
            qa644WrongBranchAltar=new dc.en.inter.ImpAltar(level,x,y);
            qa644WrongBranchAltar.init();
            Qa644Write("split-fixture-"+qaRole,$"{Qa644Context(level)},{x},{y}");
        }
        string other=guest?"host":"guest";
        if(!QaSeen("split-fixture-"+other)) return false;
        string here=System.IO.File.ReadAllText(QaBarrier("split-fixture-"+qaRole));
        string there=System.IO.File.ReadAllText(QaBarrier("split-fixture-"+other));
        if(here==there) {QaFail("Split branch fixtures have the same scope");return false;}
        if(guest && !QaSeen("split-activation-requested"))
        {
            QaMark("split-activation-requested");
            bypassImpAltarDangerCheck=true;
            try {qa644WrongBranchAltar.onActivate(me,false);}
            finally {bypassImpAltarDangerCheck=false;}
        }
        if(!QaSeen("split-activation-sent")) return false;
        if(qa644SplitAt==0) qa644SplitAt=now+1900;
        if(now<qa644SplitAt) return false;
        if(qa644WrongBranchAltar.isActivated)
        {QaFail($"A same-coordinate request activated a different branch: {here} vs {there}");return false;}
        QaMark("split-isolated-"+qaRole);
        if(!QaSeen("split-isolated-"+other)) return false;
        Logger.Information("[QA644][INTER][PASS] Same-coordinate altar kept isolated role={Role} self={Here} peer={There}",qaRole,here,there);
        QaMark("split-check-passed");
        if(qa644WrongBranchAltar is {destroyed:false} fixture) fixture.destroy();
        return true;
    }

    private bool qa644LateExitWatch, qa644Dropped, qa644AtTitle;
    private string? qa644ExitKey;

    private void ProbeLateExit644()
    {
        if (!qa644Dropped && (_net?.IsAlive!=true || LobbySession.CurrentRole!=NetRole.Client || !_net.HasRemote))
        {
            qa644Dropped=true;
            Logger.Information("[QA644][EXIT] Guest still running after host disconnect localWorld={Scope}",
                me?._level is {} l && !l.destroyed ? Qa644Context(l) : "none");
            QaMark("guest-after-host");
        }
        if (!qa644Dropped || qa644AtTitle || dc.pr.TitleScreen.Class.ME is not {destroyed:false}) return;
        qa644AtTitle=true;
        if (qa644ExitKey is not {} key)
        { Logger.Error("[QA644][EXIT][FAIL] No guest checkpoint identity"); return; }
        var path=LobbySession.GetAbsoluteSavePath(key);
        bool valid=System.IO.File.Exists(path) && System.IO.File.Exists(path+".sha256") &&
            SaveIdentity.IsGuestCheckpoint(System.IO.File.ReadAllBytes(path),System.IO.File.ReadAllText(path+".sha256"));
        Logger.Information("[QA644][EXIT] Guest reached title after host; checkpoint valid={Valid}",valid);
        if(valid) QaMark("guest-exited-world");
        else Logger.Error("[QA644][EXIT][FAIL] Guest persisted invalid checkpoint");
    }

    private string[]? qa644MapPlan;
    private int qa644MapIndex, qa644Sample;
    private long qa644Settled, qa644Deadline;
    private string qa644Scope="";
    private bool qa644Waiting;
    private long qa644PortalShown;

    private bool Qa644Ready(bool requireControls=true)
    {
        if (_net is not { IsAlive:true,HasRemote:true } || !LobbySession._inActualRun || IsRemoteKingTransitionActive ||
            me?._level is not {} level || level.destroyed || me.destroyed || _localFakeDead) return false;
        if (level.game?.curCine is {} cine)
        {
            if (cine is not (dc.cine.LevelTransition or dc.cine.ExitLevelStairs or dc.cine.ExitLevelWalk))
                try { cine.cm?.skip(); } catch { }
            return false;
        }
        if (!TravelReady || !TryGetCurrentVisibilityContext(out var map,out var branch)) return false;
        int other=qaRole=="host"?2:1;
        return locations.TryGetValue(other,out var loc) && loc.Map==map && loc.Branch==branch && loc.Ready &&
            Environment.TickCount64-loc.Seen<3000 && (!requireControls || !me.controlsLocked(Ref<bool>.Null));
    }

    private static string Qa644Context(dc.pr.Level level) =>
        FormattableString.Invariant($"{level.game.data.gameSeed}-{level.map.id}-{level.map.seed}-{ComputeCanonicalBranchToken(level)}");

    private static void Qa644Write(string name,string payload)
    {
        var dst=QaBarrier(name);
        if (System.IO.File.Exists(dst)) return;
        System.IO.File.WriteAllText(dst+".tmp",payload);
        System.IO.File.Move(dst+".tmp",dst);
    }

    private static string[] Qa644LiveSignature(string tag)
    {
        return System.IO.File.ReadLines(QaBarrier(tag)).Skip(1)
            .Where(s=>!string.IsNullOrWhiteSpace(s)).Select(l=>l.Split(','))
            .Where(p=>p.Length==12 && int.Parse(p[3],CultureInfo.InvariantCulture)>0)
            .Select(p=>$"{p[0]}:{p[2]}:{p[3]}/{p[4]}:elite={p[10]}")
            .OrderBy(s=>s,StringComparer.Ordinal).ToArray();
    }

    private void Qa644Snapshot(string tag,int step,int frame)
    {
        var level=me._level;
        var mobRows=new List<string>();
        var seen=new HashSet<nint>();
        var entities=level.entities;
        for(int i=0;i<entities.length;i++)
        {
            if(entities.getDyn(i) is not dc.en.Mob m || m.destroyed || m._level!=level ||
                m._team!=level.teamMob || m is dc.en.mob.MariaCat) continue;
            nint ptr=((HaxeProxy.Runtime.HaxeProxyBase)m).HashlinkPointer;
            if(ptr==0 || !seen.Add(ptr)) continue;
            var id=MobSync.ApiTryGetSyncId(m);
            bool rendered=m.visible && !m.hidden && m.spr is {destroyed:false,visible:true,parent:not null,alpha:>0.01};
            double mult=DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.GetHpMultiplierForMob(m,2);
            int baseHp=qaRole=="host"?BossScale.ProbeBase(m):0;
            mobRows.Add(FormattableString.Invariant($"{id},{m.__uid},{m.GetType().Name},{m.life},{m.maxLife},{baseHp},{mult:F3},{m.cx},{m.cy},{(rendered?1:0)},{(m.elite?1:0)},{(m.isOutOfGame?1:0)}"));
        }
        var scope=Qa644Context(level);
        var rows=$"{step},{frame},{scope},{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}\n"+string.Join("\n",mobRows);
        Qa644Write(tag,rows);
        Logger.Information("[QA644][ROSTER] role={Role} step={Step} scope={Scope} sample={Sample} hostiles={Count}",qaRole,step,scope,frame,mobRows.Count);
    }

    private void ProbeRoster644(long now)
    {
        qaNext=now+200;
        if (qa644MapPlan==null)
        {
            var raw=Environment.GetEnvironmentVariable("QA_MAPS")??"PrisonStart";
            qa644MapPlan=(raw.StartsWith("bc5,",StringComparison.Ordinal)?raw[4..]:raw).Split(',');
            var ids=new SortedSet<string>(StringComparer.Ordinal);
            var it=dc.Data.Class.level?.byId?.keys();
            while(it!=null && it.hasNext())
                if(it.next()?.ToString() is {Length:>0} id) ids.Add(id);
            Qa644Write("level-catalog-"+qaRole,string.Join("\n",ids));
        }
        if (qa644Deadline==0) qa644Deadline=now+41000;
        if (now>qa644Deadline || QaSeen("failed"))
        {
            QaFail($"Roster map not paired index={qa644MapIndex} wanted={qa644MapPlan[qa644MapIndex]} current={Area} samples={qa644Sample}");
            return;
        }
        if (LobbySession._inActualRun && !_localFakeDead && me.life>0)
            me.maxLife=me.life=50000; // Do not alter enemy HP or AI for these observations.
        if (qa644Waiting)
        {
            if (!QaSeen($"roster-next-{qa644MapIndex}")) return;
            qa644Waiting=false;
            qa644MapIndex++;
            qa644Sample=0;
            qa644Settled=0;
            qa644Scope="";
            qa644Deadline=now+41000;
            if (qa644MapIndex>=qa644MapPlan.Length)
            {
                Logger.Information("[QA644][ROSTER] BATCH_PAIRED role={Role} count={Count}",qaRole,qa644MapIndex);
                qaStep=0;
                Logger.Information("[QA6] Complete");
            }
            return;
        }
        var target=qa644MapPlan[qa644MapIndex];
        if (!Qa644Ready(requireControls:false)) return;
        if (Area!=target)
        {
            if (target=="Challenge")
            {
                // A rift is a native sublevel attached to a parent biome, not
                // a standalone biome that should be faked by a debug transition.
                var portal=Qa644Entities().OfType<dc.en.inter.Portal>()
                    .FirstOrDefault(p=>p.destMap?.id?.ToString()=="Challenge");
                if (qaRole=="guest" && portal!=null)
                {
                    if (qa644PortalShown==0)
                    {
                        me.setPosCase(portal.cx,portal.cy,null,null);
                        if(!portal.visible) portal.show();
                        qa644PortalShown=now+650;
                        return;
                    }
                    if (now>=qa644PortalShown && portal.visible && !QaSeen("qa644-native-rift"))
                    {
                        me.setPosCase(portal.cx,portal.cy,null,null);
                        portal.onActivate(me,false);
                        QaMark("qa644-native-rift");
                        Logger.Information("[QA644][ROSTER] Guest activated real Challenge portal at {X},{Y}",portal.cx,portal.cy);
                    }
                }
                return;
            }
            if (qaRole=="host" && !QaSeen($"roster-warp-{qa644MapIndex}"))
            {
                QaMark($"roster-warp-{qa644MapIndex}");
                Logger.Information("[QA644][ROSTER] Debug travel to {Target} (not a route clear)",target);
                ExecuteDebugWarp(target);
            }
            return;
        }
        var scope=Qa644Context(me._level);
        bool require5=Environment.GetEnvironmentVariable("QA_MAPS")?.StartsWith("bc5,",StringComparison.Ordinal)==true;
        if(require5 && me._level.game.user.br_numActivated()!=5) {QaFail("5BC fixture did not start at 5BC");return;}
        if (qa644Scope!=scope)
        {
            qa644Scope=scope;
            qa644Settled=now+(target.StartsWith("T_",StringComparison.Ordinal)?3200:5200);
            QaMark($"roster-ready-{qa644MapIndex}-{scope}-{qaRole}");
        }
        if (now<qa644Settled) return;
        var other=qaRole=="host"?"guest":"host";
        if (!QaSeen($"roster-ready-{qa644MapIndex}-{scope}-{other}")) return;
        if (qa644Sample<3)
        {
            int sample=qa644Sample;
            var tag=$"roster-snapshot-{qa644MapIndex}-{scope}-{sample}-";
            // Guest captures after this host marker; run/area/seed/branch are in the filename.
            if (qaRole=="guest" && !QaSeen(tag+"host")) return;
            if (!QaSeen(tag+qaRole)) Qa644Snapshot(tag+qaRole,qa644MapIndex,sample);
            if (!QaSeen(tag+other)) return;
            qa644Sample++;
            qa644Settled=now+850;
            return;
        }
        qa644Waiting=true;
        if (qaRole=="host") QaMark($"roster-next-{qa644MapIndex}");
    }
}
