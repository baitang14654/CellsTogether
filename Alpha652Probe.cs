#if TOGETHER_QA
using dc.en;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Diagnostics;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private string qa652Case="";
    private int qa652Phase;
    private long qa652Start,qa652Log,qa652Prev,qa652Last;
    private long qa652FrameAlloc;
    private readonly List<double> qa652Times=[];
    private string qa652Equipment="";
    private int qa652Gold,qa652Hp;
    private Level? qa652Before;
    private bool qa652Clicked,qa652GoldTest;
    private long qa652MoveAt;
    private int qa652Move;
    private (int X,int Y)[] qa652Route=[];
    private void Stress652(Level level,long elapsed)
    {
        if(!qa652Case.Contains("stress") || elapsed<qa652MoveAt)return;
        qa652MoveAt=elapsed+2800;
        if(qa652Route.Length==0)
        {
            qa652Route=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i))
                 .OfType<Mob>().Where(x=>x.life>0 && !x.destroyed && x.cx>0 && x.cy>0)
                 .Select(x=>(x.cx,x.cy)).OrderBy(x=>x.cx).ToArray();
            Logger.Information("[QA652] exercising natural combat at {Count} spawn points",qa652Route.Length);
            if(qa652Route.Length==0){QaFail("no combat route");return;}
        }
        var point=qa652Route[(qa652Move++*11+5)%qa652Route.Length];
        me.maxLife=me.life=5000;
        me.setPosCase(point.X+(qaRole=="host"?1:-1),point.Y,null,null);
    }
    private void Prepare652(string dir)
    {
        qa652Case=Environment.GetEnvironmentVariable("QA652_CASE")??"empty";
        if(!dir.Contains("QA6",StringComparison.Ordinal))throw new InvalidOperationException("QA root missing");
        LobbySession._playerId=qaRole=="host"?"isolated-652-authority":"isolated-652-guest";
        LobbySession._username=qaRole=="host"?"host":qa652Case.Contains("rename")?"consumer-renamed":"cosumer";
        if(qaRole=="guest")return;
        string fixture=Environment.GetEnvironmentVariable("QA652_FIXTURE")??"a6411-fly-new-b";
        if(!System.Text.RegularExpressions.Regex.IsMatch(fixture,"^a[0-9a-z-]+$"))throw new InvalidOperationException("invalid QA fixture");
        var src=Path.GetFullPath($"Together/QA6/{fixture}/host/MSave");
        var dst=Path.Combine(dir,"MSave");Directory.CreateDirectory(dst);
        foreach(var p in Directory.GetFiles(src))
        {
            var name=Path.GetFileName(p);
            if(name.StartsWith("layout_2_") || name=="room_2.json" || name=="user_2.coop.json" || name=="user_2.dat")
                File.Copy(p,Path.Combine(dst,name));
        }
        var actual=JsonSerializer.Deserialize<RoomState>(File.ReadAllBytes(Path.Combine(dst,"room_2.json")))!;
        var token=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(actual.World+"|isolated-652-guest")))[..40];
        PersonalRun sample=qa652Case.Contains("full") ?
            new(1872,[new("DualBow",2,0,false,["FireDamage","Equipped"]),new("FastGrenade",4,0,false,["DeathFire","Equipped"]),
                      new("StandardTurret",1,1,false,["Equipped"]),new("Shield",4,1,false,["QualityUp","BleedShield","DeathFire","Equipped"])]) :
            new(1626,qa652Case.Contains("empty")?[]:[new("FastGrenade",4,0,false,["DeathFire","Equipped"])]);
        if(qa652Case.StartsWith("authority654",StringComparison.Ordinal) || qa652Case=="join-tiers")
            sample=new(1626,[new("DualBow",4,0,false,["Equipped"]),new("FastGrenade",3,0,false,["DeathFire","Equipped"])],
                Tiers:new(5,6,7));
        if(qa652Case=="join-legacy")
        {
            // Use only the single authenticated actor from a local isolated copy.
            // Remap its identity inside the QA copy; never edit or export the source.
            var history=JsonSerializer.Deserialize<PersonalRoomFile>(File.ReadAllBytes(Path.Combine(src,"player_states_2.json")))!;
            if(history.World!=actual.World || history.Seed!=actual.RunSeed || history.Players.Count!=1)
                throw new InvalidDataException("legacy QA fixture did not match the exact prior actor");
            var retained=history.Players.Values.Single();
            File.WriteAllBytes(Path.Combine(dst,"player_states_2.json"),JsonSerializer.SerializeToUtf8Bytes(
                new PersonalRoomFile(1,actual.World,actual.RunSeed,new(StringComparer.Ordinal){[token]=retained})));
            return;
        }
        var profiles=new Dictionary<string,PersonalRun>{[new string('C',40)]=new(972,[new("StartShield",1,1,false,["Equipped"])])};
        if(!qa652Case.Contains("newcomer"))profiles.Add(token,sample);
        File.WriteAllBytes(Path.Combine(dst,"player_states_2.json"),JsonSerializer.SerializeToUtf8Bytes(new PersonalRoomFile(1,actual.World,actual.RunSeed,profiles)));
    }

    private bool Qa652PreventCheckpoint()
    {
        if(Qa645Scenario!="guest652" || !qa652Case.Contains("timeout"))return false;
        if(!QaSeen("652-refuse-checkpoint"))QaMark("652-refuse-checkpoint");
        return true;
    }

    private void Qa652Bench()
    {
        var bag=me.inventory;
        var item=Enumerable.Range(0,bag.items.length).Select(i=>bag.items.getDyn(i)).OfType<dc.tool.InventItem>().First(i=>i.affixes?.length>0);
        var tests=new (string Key,Action Call)[] {
           ("backpack",()=>bag.getBackpackWeapon()),
           ("equipped",()=>bag.isEquiped(item)),
           ("id",()=>item.getItemKind()?.ToString()),
           ("data",()=>item._itemData?.id?.ToString()),
           ("level",()=>item.getRawItemLevel()),
           ("field",()=>GC.KeepAlive(item._itemLevel)),
           ("slot",()=>GC.KeepAlive(item.posID)),
           ("affix",()=>((object?)item.affixes.getDyn(0))?.ToString()),
           ("items",()=>bag.items.getDyn(0)),
           ("full",()=>CapturePersonalRun())
        };
        foreach(var test in tests)
        {
            test.Call();var ts=Stopwatch.GetTimestamp();int count=12;
            long bytes=GC.GetAllocatedBytesForCurrentThread();
            for(int x=0;x<count;x++)test.Call();
            Logger.Information("[QA652MICRO] {Key} us={Us:0.0} bytes={Bytes}",test.Key,Stopwatch.GetElapsedTime(ts).TotalMicroseconds/count,(GC.GetAllocatedBytesForCurrentThread()-bytes)/count);
        }
        Logger.Information("[QA652MICRO] level={Field} raw={Raw} weapons={Weapons} skills={Skills} slots={Slots}",item._itemLevel,item.getRawItemLevel(),bag.nbWeapons,bag.nbActives,bag.items.length);
    }

    private void Qa652Tick(long now)
    {
        if(Qa653){Qa653Tick(now);return;}
        if(qa652Case.StartsWith("authority654-split-",StringComparison.Ordinal)){Qa654SplitTick(now);return;}
        if(qa652Case=="authority654-dlc"){Qa654DlcTick(now);return;}
        if(qa652Case.StartsWith("authority654",StringComparison.Ordinal)){Qa654Tick(now);return;}
        if(qa652Phase>=5)return;
        if(_net is not {IsAlive:true} n || me?._level is not {} level || level.destroyed || !LobbySession._inActualRun)
        {
            if(qa652Phase>0 && TitleScreen.Class.ME is {destroyed:false})QaFail($"652 returned to title phase={qa652Phase}");
            return;
        }
        if(qa652Phase==0)
        {
            if((Area!="PrisonRoof" && Area!="T_Bridge") || !Qa644Ready(false) || (!n.IsHost && !personalRestored))return;
            if(!n.IsHost)
            {
                if(qa652Case.Contains("bench"))Qa652Bench();
                var saved=CapturePersonalRun();
                bool full=qa652Case.Contains("full");
                bool newcomer=qa652Case.Contains("newcomer");
                bool grenade=!qa652Case.Contains("empty") && !newcomer;
                if(saved==null || !newcomer && saved.Gold!=(full?1872:1626) ||
                   full && (!me.hasWeaponEquipped("DualBow".AsHaxeString()) || !me.hasWeaponEquipped("Shield".AsHaxeString()) || saved.Gear.Length!=4) ||
                   !full && !me.hasWeaponEquipped("StartSword".AsHaxeString()) ||
                   grenade && !saved.Gear.Any(x=>x.Id=="FastGrenade" && x.Level==4 && x.Affixes.Contains("DeathFire")))
                {QaFail("652 bad personal actor after native join: "+JsonSerializer.Serialize(saved));return;}
            }
            if(me.inventory.nbWeapons>8 || me.inventory.nbActives>8)
            {QaFail("652 leaked staging slot limits into the hero inventory");return;}
            qa652Before=level;
            qa652Equipment=Qa646Inventory();
            qa652Gold=level.game.data.money;
            qa652Hp=me.life;
            Qa644Write("652-init-"+qaRole,$"world={CurrentNativeWorld(level).Summary()} gear={qa652Equipment},gold={qa652Gold},hp={qa652Hp},phase={qa652Case}");
            Logger.Information("[QA652] Ready {Role} world={World} bag={Gear} own={State}",qaRole,CurrentNativeWorld(level).Summary(),qa652Equipment,JsonSerializer.Serialize(CapturePersonalRun()));
            Logger.Information("[QA652] live limits {Role} W={Weapons}, A={Skills}",qaRole,me.inventory.nbWeapons,me.inventory.nbActives);
            qa652Phase=1;
        }
        if(qa652Start==0 && (!QaSeen("652-init-host") || !QaSeen("652-init-guest")))return;
        if(qa652Start==0) {qa652Start=qa652Log=now;qa652FrameAlloc=GC.GetAllocatedBytesForCurrentThread();}
        var tick=Stopwatch.GetTimestamp();
        if(qa652Prev!=0)qa652Times.Add(Stopwatch.GetElapsedTime(qa652Prev,tick).TotalMilliseconds);
        qa652Prev=tick;
        var elapsed=now-qa652Start;
        Stress652(level,elapsed);
        if(now-qa652Log>=2500 && qa652Times.Count>0)
        {
            qa652Times.Sort();var count=qa652Times.Count;
            double P(double percentile)=>qa652Times[(int)((count-1)*percentile)];
            Logger.Information("[QA652] {Role} t={Elapsed} phase={Phase} fps={Fps:0.0} p50={Med:0.00} p95={P95:0.00} p99={P99:0.00} max={Max:0.00} B/frame={Bytes} gamePaused={Paused} ready={Ready} barrier={Barrier} load={Load} payload={Payload} actor={Actor} attempts={Attempts}",
                qaRole,elapsed,qa652Phase,count*1000.0/(now-qa652Log),P(.5),P(.95),P(.99),P(1),
                (GC.GetAllocatedBytesForCurrentThread()-qa652FrameAlloc)/count,level.game.paused,TravelReady,IsRecoveryBarrierBlocking(n),guestBarrier?.RebuiltParent,guestBarrier?.Payload?.Length,guestBarrier?.Actor!=null,guestBarrier?.Attempts);
            qa652Log=now;qa652FrameAlloc=GC.GetAllocatedBytesForCurrentThread();qa652Times.Clear();
        }
        if(!n.IsHost && !qa652GoldTest && qa652Case.Contains("wallet") && elapsed>1500)
        {
            // A gold-only save after recovering an incomplete bag must not rotate out the backup.
            qa652GoldTest=true;
            level.game.data.money+=7;
            qa652Gold+=7;
            me.hudSetMoney(qa652Gold);
        }
        bool requester=qa652Case.Contains("host")?n.IsHost:!n.IsHost;
        if(qa652Phase==1 && elapsed>=3500 && !qa652Case.Contains("perf"))
        {
            if(requester || qa652Case.Contains("paused") && !n.IsHost)
            {
                if(qa6413NativePause==null){qa6413NativePause=new dc.ui.pause.DefaultPause();qa652Last=now;return;}
                if(now-qa652Last<800 || qa6413RecoveryButton==null)return;
                if(requester)
                {
                    if(qa6413RecoveryDisabled)return;
                    qa6413RecoveryButton.onClick?.Invoke(null!);
                    qa652Clicked=true;
                    QaMark("652-native-click-"+qaRole);
                }
            }
            qa652Phase=2;
        }
        if(qa652Phase==2 && IsRecoveryBarrierBlocking(n)){qa652Phase=3;qa652Last=now;QaMark("652-barrier-"+qaRole);}
        if(qa652Phase==3)
        {
            if(IsRecoveryBarrierBlocking(n))return;
            if(following!=0 || n.IsHost && hostBarrier!=null || !MayMergeNativeWorld(n))return;
            if(!n.IsHost && qa6413NativePause!=null && qa652Case.Contains("paused"))qa6413NativePause.shouldClose=true;
            qa652Phase=4;qa652Last=now;
        }
        if(qa652Phase==4 && now-qa652Last>2300 && TravelReady || qa652Case.Contains("perf") && elapsed>42000)
        {
            bool hpOk=qa652Hp==me.life;
            Logger.Information("[QA652] observed end {Role} world={World} gear={Gear} own={State} hpEqual={Hp} nativeNew={New} clicked={Clicked}",qaRole,CurrentNativeWorld(level).Summary(),Qa646Inventory(),JsonSerializer.Serialize(CapturePersonalRun()),hpOk,qa652Before!=level,qa652Clicked);
            if(!qa652Case.Contains("perf") && (qa652Equipment!=Qa646Inventory() || qa652Gold!=level.game.data.money || !hpOk || qa652Before!=level)) {QaFail("652 personal inventory, gold, HP or host world changed");return;}
            if(qa652Case.Contains("timeout") && !QaSeen("652-refuse-checkpoint")){QaFail("timeout injection never fired");return;}
            if(!qa652Case.Contains("perf") && requester && !qa652Clicked){QaFail("native click did not fire");return;}
            Qa644Write("652-result-"+qaRole,$"world={CurrentNativeWorld(level).Summary()} gear={Qa646Inventory()} gold={level.game.data.money} hp={me.life} nativeReplaced={qa652Before!=level} click={qa652Clicked}");
            qa652Phase=5;
            QaMark("6413-finished-"+qaRole);
            Logger.Information("[QA6] Complete");
        }
    }
}
#endif
