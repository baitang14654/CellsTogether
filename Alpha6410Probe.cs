#if TOGETHER_QA
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.tool;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Math=System.Math;
using File=System.IO.File;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private static readonly (int HX,int HY,int GX,int GY)[] Roof6410Positions=[
        (40,71,72,50),(72,50,72,50),(110,49,125,77),(125,77,110,49),(110,49,110,49)];
    private readonly Dictionary<dc.h2d.Drawable,Mob> qaRoof6410Art=new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Mob> qaRoof6410Draws=new(ReferenceEqualityComparer.Instance);
    private int qaRoof6410Stage,qaRoof6410Reconnect;
    private long qaRoof6410Start,qaRoof6410Arrived,qaRoof6410RejoinAt;
    private string qaRoof6410FrameTag="";

    private bool Dispatch6410(long now)
    {
        if(Qa645Scenario=="roof6410"){QaRoof6410(now);return true;}
        if(Qa645Scenario=="rune6410"){QaRune6410(now);return true;}
        if(Qa645Scenario is "rune6410menu" or "rune6410reload" or "rune6410fresh") {Qa6410CheckPersistedRunes(now);return true;}
        return false;
    }

    private void QaRoof6410(long now)
    {
        if(qaStep<3 || QaSeen("failed") || QaSeen("6410-roof-pass-"+qaRole))return;
        if(qaRoof6410Start==0)qaRoof6410Start=now;
        if(now-qaRoof6410Start>140000){QaFail($"roof6410 time out map={Area} stage={qaRoof6410Stage} re={qaRoof6410Reconnect}");return;}
        if(qaRole=="guest" && qaRoof6410Reconnect==1 && TitleScreen.Class.ME!=null)
        {
            StartClientFromMenu("127.0.0.1",32451);
            qaRoof6410Reconnect=2;
            qaRoof6410RejoinAt=now;
        }
        else if(qaRole=="guest" && qaRoof6410Reconnect==2 && TitleScreen.Class.ME!=null && _net?.id>=2 && now-qaRoof6410RejoinAt>500)
        {
            LobbySession.SetLocalReady(true,true,true);
            qaRoof6410Reconnect=3;
        }
        if(!Qa644Ready(false) || _net is not {} n || me?._level is not {} level)return;
        if(!Qa648NaturalPath(now,level,n.IsHost,"PrisonRoof"))return;
        if(qaRoof6410Stage==4 && !Qa6411ExerciseLiveRecovery(n,level,now))return;
        if(level.game.data.gameSeed!=883823){QaFail("roof6410 needs exact user's game seed 883823");return;}
        if(ComputeCanonicalBranchToken(level)!=0)return;
        if(qaRoof6410Stage>=Roof6410Positions.Length)
        {
            if(level.map.seed!=883827){QaFail($"roof6410 wrong native map seed role={qaRole}: {level.map.seed} expected=883827");return;}
            if(Environment.GetEnvironmentVariable("QA6410_RECONNECT")=="1")
            {
                const string frame="6410-roof-4-gpu-";
                foreach(var player in new[]{"host","guest"})
                {
                    var gpu=File.ReadAllText(QaBarrier(frame+player));
                    if(!gpu.Contains("883823-PrisonRoof-883827-0",StringComparison.Ordinal) ||
                        !gpu.Split('\n').Any(l=>l.StartsWith("DRAWN ",StringComparison.Ordinal) && l.Length>6))
                    {QaFail($"roof6410 missing authoritative drawing after reconnect: {player}");return;}
                }
            }
            QaMark("6410-roof-pass-"+qaRole);
            Logger.Information("[QA6410][ROOF][PASS] Observed initial and split viewport/level positions, revisits and reconnect role={Role} map={Scope}",qaRole,Qa644Context(level));
            Logger.Information("[QA6] Complete");
            return;
        }
        int stage=qaRoof6410Stage;
        var place=Roof6410Positions[stage];
        string group=$"6410-roof-{stage}";
        if(stage==4 && !n.IsHost && qaRoof6410Reconnect==0 && Environment.GetEnvironmentVariable("QA6410_RECONNECT")=="1")
        {
            QaMark("6410-roof-rejoin-started");
            qaRoof6410Reconnect=1;
            LobbySession.ForceExitToMainMenu();
            return;
        }
        if(stage==4 && Environment.GetEnvironmentVariable("QA6410_RECONNECT")=="1")
        {
            if(!QaSeen("6410-roof-rejoin-started"))return;
            if(!n.IsHost && qaRoof6410Reconnect!=4)
            {
                // The hook can still see the old map for a frame after clearing
                // the lobby, or the new native map before the transition has
                // activated its camera. Start the witness only after re-entry.
                if(qaRoof6410Reconnect!=3 || !TravelReady || following!=0 || level.map.seed!=883827)return;
                qaRoof6410Reconnect=4;
                QaMark("6410-roof-rejoin-native-ready");
            }
            if(!QaSeen("6410-roof-rejoin-native-ready"))return;
        }
        if(!QaSeen(group+"-position-"+qaRole))
        {
            var (x,y)=n.IsHost?(place.HX,place.HY):(place.GX,place.GY);
            me.life=me.maxLife=5000;
            me.setPosCase(x,y,null,null);
            qaRoof6410Arrived=now;
            QaMark(group+"-position-"+qaRole);
            Logger.Information("[QA6410][ROOF] role={Role} at={X},{Y} stage={Stage} context={Scope}",qaRole,x,y,stage,Qa644Context(level));
            return;
        }
        if(!QaSeen(group+"-position-host") || !QaSeen(group+"-position-guest"))return;
        if(!QaSeen(group+"-gpu-"+qaRole) && now-qaRoof6410Arrived>(stage==4?4400:1450))
            qaRoof6410FrameTag=group+"-gpu-"+qaRole;
        if(QaSeen(group+"-gpu-host") && QaSeen(group+"-gpu-guest"))
        {
            qaRoof6410FrameTag="";
            qaRoof6410Stage++;
        }
    }

    private long qaRune6410Started,qaRune6410At,qaRune6410Action,qaRune6410After;
    private int qaRune6410Case,qaRune6410Rejoin;
    private Entity? qaRune6410Ground;
    private Mob? qaRune6410Elite;
    private VineLadder? qaRune6410Vine;

    private void QaRune6410(long now)
    {
        if(qaStep<3 || QaSeen("failed") || QaSeen("6410-rune-done-"+qaRole))return;
        if(qaRune6410Started==0)qaRune6410Started=now;
        if(now-qaRune6410Started>190000)
        {QaFail($"rune6410 timeout role={qaRole} step={qaRune6410Case} map={Area}, elite={qaRune6410Elite?.GetType().Name}, ground={qaRune6410Ground?.GetType().Name}");return;}
        if(qaRole=="guest" && qaRune6410Rejoin==1 && TitleScreen.Class.ME is {} soloTitle)
        {
            var can=soloTitle.user?.canPlayCustomGame()==true;
            Qa644Write("6410-rune-local-title",can.ToString());
            Logger.Information("[QA6410][RUNE] guest left: independent native title custom={Can}",can);
            StartClientFromMenu("127.0.0.1",32451);
            qaRune6410Rejoin=2;
            qaRune6410Action=now;
        }
        else if(qaRole=="guest" && qaRune6410Rejoin==2 && TitleScreen.Class.ME!=null && _net?.id>=2 && now-qaRune6410Action>550)
        {
            LobbySession.SetLocalReady(true,true,true);
            qaRune6410Rejoin=3;
        }
        if(!Qa644Ready(false) || me?._level is not {} level || _net is not {} n || level.game?.user is not {} user)return;
        if(qaRune6410Case>=2)
        {
            if(!QaSeen("6410-rune-rejoined"))
            {
                if(!n.IsHost && qaRune6410Rejoin==0)
                {
                    qaRune6410Rejoin=1;
                    LobbySession.ForceExitToMainMenu();
                }
                else if(!n.IsHost && qaRune6410Rejoin==3 && Area=="PrisonRoof" && QaSeen("6410-rune-local-title"))
                {
                    var m=user.itemMeta;
                    bool vine=m?.hasPermanentItem("LadderKey".AsHaxeString())==true;
                    bool custom=user.canPlayCustomGame();
                    Qa644Write("6410-rune-rejoined",$"{vine}|{custom}");
                    Logger.Information("[QA6410][RUNE] new guest Hero entered host save; vine={Vine}, native custom menu eligible={Custom}, context={Map}",vine,custom,Qa644Context(level));
                }
                return;
            }
            QaMark("6410-rune-done-"+qaRole);
            Logger.Information("[QA6] Complete");
            return;
        }
        if(qaRune6410Case==0 && Area=="PrisonCourtyard" && ComputeCanonicalBranchToken(level)==0 &&
            QaSeen("6410-rune-0-facts-host") && QaSeen("6410-rune-0-facts-guest"))
        {
            qaRune6410Case=1; qaRune6410Ground=null; qaRune6410Elite=null;
            qaRune6410At=qaRune6410After=qaRune6410Action=0;
            return;
        }
        string key=qaRune6410Case==0?"LadderKey":"CustomKey";
        string area=qaRune6410Case==0?"PrisonCourtyard":"PrisonRoof";
        if(!Qa648NaturalPath(now,level,n.IsHost,area))return;
        int branch=ComputeCanonicalBranchToken(level);
        if(qaRune6410Case==0 && branch==0)
        {
            if(now-qaRune6410Action<3700)return;
            var door=Qa648Entities(level).OfType<ZDoor>().FirstOrDefault(d=>d.cx==286 && d.cy==151 && d.destMap?.id?.ToString()==area);
            if(door==null){QaFail("rune6410 the user's native PrisonCourtyard door was not found");return;}
            if(!QaSeen("6410-vine-door-near-"+qaRole))
            {
                me.setPosCase(door.cx,door.cy,null,null);
                QaMark("6410-vine-door-near-"+qaRole);
                return;
            }
            if(!QaSeen("6410-vine-door-near-host") || !QaSeen("6410-vine-door-near-guest") || n.IsHost && !QaSeen("6410-vine-door-called-guest"))return;
            qaRune6410Action=now;
            me.setPosCase(door.cx,door.cy,null,null);
            door.onActivate(me,false);
            QaMark("6410-vine-door-called-"+qaRole);
            return;
        }
        string stage=$"6410-rune-{qaRune6410Case}";
        if(qaRune6410At==0)
        {
            qaRune6410At=now;
            if(!n.IsHost)Qa646SetEquipment("StartSword");
            me.life=me.maxLife=5000;
            Logger.Information("[QA6410][RUNE] exact original combat map {Map}, pickup {Rune}, role={Role}",Qa644Context(level),key,qaRole);
        }
        if(n.IsHost && !QaSeen(stage+"-elite"))
        {
            var shrine=Qa648Entities(level).OfType<EliteShrine>().OrderBy(e=>Math.Abs(e.cx-(qaRune6410Case==0?52:75))+Math.Abs(e.cy-(qaRune6410Case==0?32:50))).FirstOrDefault();
            if(shrine==null){QaFail("rune6410 no native shrine on the user's seed");return;}
            if(!shrine.used)
            {
                if(now-qaRune6410Action<900)return;
                qaRune6410Action=now;
                me.setPosCase(shrine.cx,shrine.cy,null,null);
                shrine.trigger(me);
                Logger.Information("[QA6410][RUNE] native shrine {X},{Y}, used={Used}, scope={Scope}",shrine.cx,shrine.cy,shrine.used,Qa644Context(level));
                return;
            }
            var mob=Qa648Entities(level).OfType<Mob>().FirstOrDefault(m=>m.elite && m.life>0 && MobSync.ApiTryGetSyncId(m)>0 && MobSync.Qa6410IsShrineMob(m,shrine.cx,shrine.cy));
            if(mob!=null)Qa644Write(stage+"-elite",$"{MobSync.ApiTryGetSyncId(mob)},{mob.cx},{mob.cy},{mob.GetType().Name}");
        }
        if(!QaSeen(stage+"-elite"))return;
        int id=int.Parse(File.ReadAllText(QaBarrier(stage+"-elite")).Split(',')[0]);
        qaRune6410Elite??=MobSync.ApiTryGetMobBySyncId(id);
        if(n.IsHost && now-qaRune6410Action>850 && qaRune6410Elite is {destroyed:false,life:>0} target)
        {
            qaRune6410Action=now;
            me.setPosPixel((target.cx+target.xr)*24-18,(target.cy+target.yr)*24);
            me.dir=1;
            var before=target.life;
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,target.life+35,null,target);
            Logger.Information("[QA6410][RUNE] real host attack id={Id} hp={Before}->{After}",id,before,target.life);
            QaMark(stage+"-attack");
        }
        if(!n.IsHost && user.itemMeta?.hasPermanentItem(key.AsHaxeString())!=true && qaRune6410After==0)
        {
            qaRune6410Ground??=Qa648Entities(level).FirstOrDefault(e=>NativeRuneGroundKey(e)==key);
            if(qaRune6410Ground is not {} drop)return;
            if(!QaSeen(stage+"-align"))
            {
                me.setPosCase(drop.cx,drop.cy,null,null);
                qaRune6410Action=now;
                QaMark(stage+"-align");
                return;
            }
            if(drop.destroyed && QaSeen(stage+"-pick"))qaRune6410After=now;
            if(now-qaRune6410Action<850 || drop.destroyed)return;
            qaRune6410Action=now;
            me.setPosCase(drop.cx,drop.cy,null,null);
            if(drop is PreciousItem precious) precious.pickUp(me);
            else if(drop is ItemDrop item) item.onActivate(me,false);
            else return;
            QaMark(stage+"-pick");
        }
        if(!QaSeen(stage+"-pick"))return;
        if(qaRune6410After==0)
        {
            if(user.itemMeta?.hasPermanentItem(key.AsHaxeString())!=true)return;
            qaRune6410After=now;
        }
        if(now-qaRune6410After<2700)return;
        if(!QaSeen(stage+"-facts-"+qaRole))
        {
            bool permanent=user.itemMeta?.hasPermanentItem(key.AsHaxeString())==true;
            if(qaRune6410Case==0)
            {
                qaRune6410Vine??=Qa648Entities(level).OfType<VineLadder>().OrderBy(v=>Math.Abs(v.cx-30)+Math.Abs(v.cy-32)).FirstOrDefault();
                if(qaRune6410Vine is not {} vine){QaFail("rune6410 no native vine ladder in original side room");return;}
                if(!QaSeen(stage+"-vine-near-"+qaRole))
                {
                    me.setPosCase(vine.cx,vine.cy,null,null);qaRune6410Action=now;
                    QaMark(stage+"-vine-near-"+qaRole);return;
                }
                if(now-qaRune6410Action<550)return;
                bool before=vine.used;
                bool can=vine.canBeActivated(me);
                bool inv=me.inventory.hasItem(key.AsHaxeString());
                if(can)vine.onActivate(me,false);
                int parts=vine.parts?.length??0;
                if(!vine.used || parts==0)
                {
                    if(now-qaRune6410Action>5300)
                        QaFail($"rune6410 real vine did not grow: role={qaRole}, tile={vine.cx},{vine.cy}, key={permanent}, nativeInventory={inv}, can={can}, used={vine.used}, segments={parts}");
                    return;
                }
                Qa644Write(stage+"-facts-"+qaRole,$"permanent={permanent}|nativeInventory={inv}|can={can}|nativeVineUsed={before}->{vine.used}|parts={parts}");
                Logger.Information("[QA6410][RUNE] {Role} LadderKey permanent={Permanent}, native inventory={Inventory}; actual vine {X},{Y} can={Can} used={Before}->{After} parts={Parts}",qaRole,permanent,inv,vine.cx,vine.cy,can,before,vine.used,parts);
            }
            else
            {
                bool can=user.canPlayCustomGame();
                bool saveCan=false,saveHas=false;
                if(n.IsHost && ReadSelectedHostCoopUser() is {} persisted)
                {
                    saveCan=persisted.canPlayCustomGame();
                    saveHas=persisted.itemMeta?.hasPermanentItem(key.AsHaxeString())==true;
                }
                if(!permanent || !can || n.IsHost && (!saveCan || !saveHas))return;
                Qa644Write(stage+"-facts-"+qaRole,$"permanent={permanent}|nativeCustom={can}|hostDiskCustom={saveCan}|hostDiskKey={saveHas}");
                Logger.Information("[QA6410][RUNE] {Role} CustomKey permanent={Permanent}, native custom={Can}, selected host saved custom={Saved} key={SavedKey}",qaRole,permanent,can,saveCan,saveHas);
            }
        }
        if(!QaSeen(stage+"-facts-host") || !QaSeen(stage+"-facts-guest"))return;
        if(qaRune6410Case==0 && branch!=0)
        {
            if(!n.IsHost || now-qaRune6410Action<2500)return;
            var exit=Qa648Entities(level).OfType<ZDoor>().FirstOrDefault(d=>d.destMap?.id?.ToString()==area);
            if(exit!=null){qaRune6410Action=now;me.setPosCase(exit.cx,exit.cy,null,null);exit.onActivate(me,false);}
            return;
        }
        qaRune6410Case++;
        qaRune6410Ground=null;qaRune6410Elite=null;qaRune6410At=qaRune6410After=qaRune6410Action=0;
    }

    private bool qa6410NativeMenuLaunched;
    private int qa6410NativeMenuFrames;
    private void Qa6410InstallNativeMenuWitness()
    {
        if(Qa645Scenario!="rune6410menu")return;
        dc.ui.Hook_CustomGame.update+=(orig,menu)=>
        {
            orig(menu);
            if(!qa6410NativeMenuLaunched || menu.user?.canPlayCustomGame()!=true ||
                ++qa6410NativeMenuFrames<4 || QaSeen("6410-native-custom-menu"))return;
            Qa644Write("6410-native-custom-menu",$"native updates={qa6410NativeMenuFrames}, host native CustomKey=true");
            Logger.Information("[QA6410][RUNE] Host native CustomGame actually open and ticking; selected host room User canPlayCustomGame=true");
        };
    }

    private void Qa6410CheckPersistedRunes(long now)
    {
        if(qaStep<3 || QaSeen("failed") || QaSeen("6410-persist-pass-"+qaRole))return;
        if(qaRune6410Started==0)qaRune6410Started=now;
        if(now-qaRune6410Started>88000){QaFail($"6410 restart/test title timeout role={qaRole}, map={Area}, mode={Qa645Scenario}");return;}
        if(Qa645Scenario=="rune6410menu")
        {
            if(!QaSeen("6410-native-custom-menu"))
            {
                if(TitleScreen.Class.ME is not {} title || _net is not {IsAlive:true} n)return;
                if(!n.IsHost && !QaSeen("6410-native-custom-guest-title"))
                {
                    bool local=title.user?.canPlayCustomGame()==true;
                    if(local){QaFail("guest local title unexpectedly inherits host CustomKey");return;}
                    Qa644Write("6410-native-custom-guest-title",$"own title Custom Mode enabled={local}");
                }
                if(n.IsHost && now-qaRune6410Action>1000 && QaSeen("6410-native-custom-guest-title"))
                {
                    if(!qa6410NativeMenuLaunched)
                    {
                        var persisted=ReadSelectedHostCoopUser();
                        if(persisted?.itemMeta?.hasPermanentItem("CustomKey".AsHaxeString())!=true || !persisted.canPlayCustomGame())
                        {QaFail("native CustomKey missing on the restored host's selected co-op slot");return;}
                    }
                    qaRune6410Action=now;
                    qa6410NativeMenuLaunched=true;
                    if(qa6410NativeMenuFrames==0)LobbySession.OpenHostCustomMode(title);
                }
                return;
            }
        }
        else
        {
            if(!Qa644Ready(false) || me?._level?.game is not {} g || g.user?.itemMeta is not {} m)return;
            var need=Qa645Scenario=="rune6410reload"?"PrisonRoof":"PrisonStart";
            if(Area!=need || !m.hasPermanentItem("LadderKey".AsHaxeString()) || !g.user.canPlayCustomGame())return;
            Logger.Information("[QA6410][RUNE] Native {Mode} using persisted selected host slot; role={Role} map={Map} seed={Seed} vine=true custom=true",
                Qa645Scenario,qaRole,Area,g.data.gameSeed);
        }
        QaMark("6410-persist-pass-"+qaRole);
        Logger.Information("[QA6] Complete");
    }

    private void Qa6410PrepareArt()
    {
        if(Qa645Scenario!="roof6410" || qaRoof6410FrameTag.Length==0 || me?._level is not {} l)return;
        qaRoof6410Draws.Clear();
        qaRoof6410Art.Clear();
        foreach(var m in Qa648Entities(l).OfType<Mob>())
            if(!m.destroyed && m.life>0 && m.spr is {} s) qaRoof6410Art.TryAdd(s,m);
    }

    private void Qa6410Draw(dc.h2d.Drawable drawable)
    {
        if(qaRoof6410FrameTag.Length>0 && qaRoof6410Art.TryGetValue(drawable,out var mob))qaRoof6410Draws.Add(mob);
    }

    private void Qa6410AfterRender(Level level)
    {
        var tag=qaRoof6410FrameTag;
        if(tag.Length==0 || QaSeen(tag) || me==null)return;
        string folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
        static string Fact(Mob m)=>
            $"{MobSync.ApiTryGetSyncId(m)}:{m.GetType().Name}@{m.cx},{m.cy}:{m.life}/{m.maxLife}:hidden={m.hidden}:mobVis={m.visible}:vis={m.spr?.visible}:alpha={m.spr?.alpha}:cam={m._isOnScreen()}:out={m.isOutOfGame}:anim={m.spr?.groupName}";
        var drawn=qaRoof6410Draws.OrderBy(m=>MobSync.ApiTryGetSyncId(m)).Select(Fact).ToArray();
        var candidates=qaRoof6410Art.Values.Where(m=>Math.Abs(m.cx-me.cx)<=14 && Math.Abs(m.cy-me.cy)<=8).Distinct().OrderBy(m=>MobSync.ApiTryGetSyncId(m)).Select(Fact).ToArray();
        Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,tag+".png"));
        Qa644Write(tag,$"player={me.cx},{me.cy} context={Qa644Context(level)}\nDRAWN {string.Join(";",drawn)}\nNEAR {string.Join(";",candidates)}\n");
        Logger.Information("[QA6410][ROOF] tag={Tag} nativeGpu={Drawn} candidates={Near} me={X},{Y}",tag,drawn.Length,candidates.Length,me.cx,me.cy);
        qaRoof6410FrameTag="";
    }
}
#endif
