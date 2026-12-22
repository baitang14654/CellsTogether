#if TOGETHER_QA
using System.Globalization;
using System.Text.RegularExpressions;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.inter;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Math=System.Math;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Bosses=DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record BossAuditFrame(string Map,string Tag,long Earliest,long Ends);
    private readonly Queue<BossAuditFrame> qa651Frames=[];
    private readonly Dictionary<string,int> qa651Seen=[];
    private readonly Dictionary<string,long> qa651FxAt=[];
    private readonly HashSet<string> qa651Described=[];
    private readonly Dictionary<int,(string State,long Last)> qa651Phase=[];
    private string[] qa651Maps=[];
    private int qa651Index;
    private long qa651Entered,qa651StepStarted,qa651DriveAt,qa651ActAt,qa651LastFrame,qa651CineAt,qa651ShockAt;
    private int qa651LastLife=-1,qa651PlayerSwings;
    private bool qa651SeenBattle;
    private bool qa651CatalogRecorded;
    private bool qa651RushTried,qa651SurvivorDone,qa651IntroListed,qa651AlternativeSceneTried;
    private readonly HashSet<string> qa651RushSurveyed=[];
    private long qa651ApproachAt,qa651BeastAt;
    private readonly HashSet<string> qa651NativeExitAttempts=[];
    private string? qa651RushArena;
    private GameCinematic? qa651SkippedNativeScene;
    private long qa651LastTrainingDoor;
    private readonly HashSet<string> qa651TrainingSurveyed=[];
    private long qa651RushDoorAt;
    private dc.ui.sel.BossSelector? qa651RushSelector;
    private bool qa651RushSelectionMade,qa651RushProgressPrepared;

    private string Qa651Phase(Mob m)
    {
        var n=m.GetType();
        var sb=new System.Text.StringBuilder();
        foreach(string k in new[]{"phase","phaseName","action","curAction","step","battlePhase","stage","bossRushModifier","mode","shouldScream","started","combatZoneCXMin","combatZoneCXMax"})
        {
            try
            {
                object? a=n.GetProperty(k)?.GetValue(m);
                if(a!=null)sb.Append(k).Append('=').Append(a.ToString()).Append(';');
            }
            catch { }
        }
        if(m is dc.en.mob.boss.Behemoth b)sb.Append("rushModifiers=").Append(b.bossRushModifiers?.enabled??false).Append(';');
        if(m.maxLife>0)sb.Append("hp=").Append(m.life).Append('/').Append(m.maxLife);
        return sb.ToString();
    }

    private bool Qa651Relevant(Mob? m)
    {
        if(m==null || m.destroyed || m._level!=me?._level)return false;
        if(Bosses.IsBossMob(m))return true;
        var kind=m.GetType().Name;
        return kind is "Hand" or "SecondaryHand" or "Eye" or "Arm" or "TickArm" or "TickEye" or "Tentacle" or "BeholderTtcl" or "Medusa" or "DeathScythe" or "DeathChain" or "DeathSickle" or "DookuHead" ||
            kind.StartsWith("Amazon",StringComparison.Ordinal);
    }

    private static string Qa651Tag(string input)=>Regex.Replace(input,"[^A-Za-z0-9_-]","_");

    private void Qa651Event(string kind,Mob? m,string skill,int peer,int dir,long seq,double x,double y,double w=0)
    {
        if(Qa645Scenario!="boss651" || me?._level is not {} here || qa651Entered==0 || qa651Index>=qa651Maps.Length)return;
        var map=Area;
        if(map!=qa651Maps[qa651Index])return;
        string actor=m?.GetType().Name??"area";
        int id=m==null?0:MobSync.ApiTryGetSyncId(m);
        long at=Environment.TickCount64;
        string stableTag=Qa651Tag(map+"-"+actor+"-"+skill+"-"+kind);
        if(m is dc.en.mob.boss.Dooku && map=="DookuArena" && skill=="@oldcc:shadowStep" &&
           kind is "host-native" or "guest-wire" && id>0 && seq>0 && qa660StepObservations.Count<8)
            qa660StepObservations.Add(new(m,here,id,seq,at));
        if(map=="Bridge" && ((skill=="shockWave" && kind=="native-execute-begin") ||
           (skill=="@oldcc:shockWave" && kind=="guest-wire")))qa651ShockAt=at;
        if(kind.StartsWith("fx-",StringComparison.Ordinal))
        {
            if(at-qa651FxAt.GetValueOrDefault(stableTag)<225)return;
            qa651FxAt[stableTag]=at;
        }
        Logger.Information("[QA651] {Kind} {Map} {Actor} #{Id} skill={Skill} seq={Seq} peer={Peer} dir={Dir} at={At} frame={Frame:F2} origin={X:F1},{Y:F1} span={Span:F1} hero={Hx},{Hy},{HP} phase={Phase}",
            kind,map,actor,id,skill,seq,peer,dir,at,here.ftime,x,y,w,me.cx,me.cy,me.life,m==null?"-":Qa651Phase(m));
        // Capture the later game surface for the exact natural shock cue,
        // even if the guest never actually executes it. Labels never call a packet a skill.
        if(kind=="guest-wire" && !(map=="Bridge" && skill=="@oldcc:shockWave"))return;
        string tag=stableTag;
        int count=qa651Seen.GetValueOrDefault(tag);
        qa651Seen[tag]=count+1;
        if(count>=2 || qa651Frames.Count>=30)return;
        string dst=tag+"-"+count;
        qa651Frames.Enqueue(new(map,dst+"-a",at+25,at+1300));
        qa651Frames.Enqueue(new(map,dst+"-b",at+160,at+1500));
    }

    // Socket-thread witnesses only read managed packet fields, never native Level or Mob.
    internal static readonly bool Qa660CollectorTrace = Environment.GetEnvironmentVariable("QA660_COLLECTOR_TRACE")=="1";
    internal static void Qa660Dispatch(NetNode.MobAttack a,string gate,int current,Mob? mob=null)
    {
        if(!Qa660CollectorTrace || a.AttackSeq<=0 || Instance is not {} v)return;
        bool same=mob!=null && v.Qa651Relevant(mob);
        v.Logger.Information("[QA660-Col] gate={Gate} id={Id} seq={Seq} skill={Skill} gen={Gen}/{Current} actor={Actor} witness={Same}",
            gate,a.Index,a.AttackSeq,a.SkillId,a.Generation,current,mob?.GetType().Name??"-",same);
    }

    internal static void Qa651Wire(Mob m,int id,string skill,int peer,int direction,long seq,bool host)
    {
        if(Instance is not {Qa645Scenario:"boss651"} v || !v.Qa651Relevant(m))return;
        v.Qa651Event(host?"host-native":"guest-wire",m,skill,peer,direction,seq,(m.cx+m.xr)*24,(m.cy+m.yr)*24);
    }

    internal static void Qa651NativeExecuted(Mob m,string skill)
    {
        if(Instance is not {Qa645Scenario:"boss651"} v || !v.Qa651Relevant(m))return;
        v.Qa651Event("actual-execute",m,skill,MobSync.Qa6411ActualAttackTarget(m),m.dir,0,(m.cx+m.xr)*24,(m.cy+m.yr)*24);
    }

    internal static void Qa651NativeDashApplied(Mob m,double x,double y,double speed)
    {
        if(Instance is not {Qa645Scenario:"boss651"} v || !v.Qa651Relevant(m))return;
        v.Qa651Event("native-dash-authoritative",m,"dash",MobSync.Qa6411ActualAttackTarget(m),m.dir,0,x,y,speed);
    }

    internal static void Qa651ConciergeRegistration(Mob m,bool available)
    {
        if(Instance is not {Qa645Scenario:"boss651"} v)return;
        v.Logger.Information("[QA651] Replica native Concierge phase registration skill available={Available}, id={Id}",
            available,MobSync.ApiTryGetSyncId(m));
    }

    private void PrepareQa651RushProgress(User isolated)
    {
        // Build prerequisite progress only in the new synthetic user's object, with
        // platform achievement writes disabled during both setup and the isolated bout.
        // Run only after the native game has initialized the temporary User. Does not set or force GameMode.
        var stats=isolated.userStats??new UserStats();
        isolated.userStats=stats;
        foreach(string k in new[]{"Behemoth","Beholder","MamaTick","TimeKeeper","Berserk","Giant","GardenerBoss","Gardener","KingsHand","Queen","AmazonSurvival","AmazonTactic","AmazonBrutal","Dooku","DookuBeast","Death","Collector"})
        {
            var native=k.AsHaxeString();
            try{stats.mobKilled(native,false);}
            catch(Exception ex){Logger.Information("[QA651][RUSH] Native prepared Boss stat not available {Id}: {Error}",k,ex.GetType().Name);}
        }
        if(stats.bossRushData is {} data)
        {
            for(int i=0;i<4;i++)
            {
                int level=i;
                try{data.unlockGameMode(Ref<int>.From(ref level));}
                catch(Exception ex){Logger.Information("[QA651][RUSH] Native prepared mode not available {Mode}: {Error}",level,ex.GetType().Name);}
            }
            data.unlockCustomMode=true;
            Logger.Information("[QA651][RUSH] Fresh isolated save has prerequisite boss history={History} short={Short} all={All}; Steam writes off in this test process only",
                stats.hasSeenMob("KingsHand".AsHaxeString()),data.hasSeenEnoughBoss(true),data.hasSeenEnoughBoss(false));
        }
    }

    private void Install651Witness()
    {
        string configured=Environment.GetEnvironmentVariable("QA651_BOSSES")??"Bridge,BeholderPit,SwampHeart,TopClockTower,Giant,GardenerStage,Throne,Lighthouse,QueenArena,DeathArena,DookuArena,Observatory";
        qa651Maps=configured.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(qa651Maps.Length is <1 or >20 || qa651Maps.Any(s=>!Regex.IsMatch(s,"^[A-Za-z0-9_]{1,56}$")))
            throw new InvalidOperationException("invalid QA651 arena list");
        if(Environment.GetEnvironmentVariable("QA651_RUSH_PROGRESS")=="1")
            dc.Hook__Achievements.setAchievement+=(_,achievement,notify)=>{};
        if(Environment.GetEnvironmentVariable("QA651_RUSH")=="1")
            dc.ui.sel.Hook__BossSelector.__constructor__+=(orig,self,door)=>
            {
                orig(self,door);
                qa651RushSelector=self;
                Logger.Information("[QA651][RUSH] Native DIY selector constructed via {Door}",door?.bossRushType);
            };
        dc.tool.skill.Hook__OldMobSkill.__constructor__+=(orig,skill,id,owner)=>
        {
            orig(skill,id,owner);
            if(owner is dc.en.mob.boss.Behemoth b && id?.ToString()=="shockWave")
                Qa651ConciergeRegistration(b,true);
        };
        dc.cine.Hook_EDBR_Any.onEnd+=(orig,cine)=>
        {
            string Before(Level? level) => level?.boss is dc.en.mob.boss.Dooku d?$"{MobSync.ApiTryGetSyncId(d)}/{d.started}/{d.life}":"-";
            var l=me?._level;string before=Before(l);
            orig(cine);
            if(Area=="DookuArena" && me is {} h)Logger.Information("[QA651] Native EDBR onEnd role={Role} boss before={Before} after={After} hero={X},{Y}",qaRole,before,Before(l),h.cx,h.cy);
        };
        Hook_Hero.onDamage+=(orig,h,a)=>
        {
            int before=h!=null?h.life:qa651LastLife;
            orig(h,a);
            if(h!=me || a==null)return;
            HhRecordHeroDamage(h,a,before);
            if(qa651Entered==0)return;
            var m=a.source as Mob;
            string carrier=a.carrier?.GetType().Name??"-";
            string src=a.source?.GetType().Name??"-";
            Qa651Event("native-hit",m,$"{src}:{carrier}",_net?.id??0,m?.dir??0,0,(h.cx+h.xr)*24,(h.cy+h.yr)*24,Math.Max(0,before-h.life));
            qa651LastLife=h.life;
        };
        dc.tool.skill.Hook_OldMobSkill.execute+=(orig,s,ratio)=>
        {
            if(s?.owner is Mob pre)
            {
                HhNoteMobSkill(pre,s.id?.ToString()??"-");
                if(Qa651Relevant(pre))
                    Qa651Event("native-execute-begin",pre,s.id?.ToString()??"-",MobSync.Qa6411ActualAttackTarget(pre),pre.dir,0,(pre.cx+pre.xr)*24,(pre.cy+pre.yr)*24);
            }
            orig(s,ratio);
            if(s?.owner is Mob m && Qa651Relevant(m))
                Qa651Event("native-execute",m,s.id?.ToString()??"-",MobSync.Qa6411ActualAttackTarget(m),m.dir,0,(m.cx+m.xr)*24,(m.cy+m.yr)*24);
        };
        dc.tool.skill.Hook_OldSkill.execute+=(orig,s,ratio)=>
        {
            if(s?.owner is Mob pre)HhNoteMobSkill(pre,s.id?.ToString()??"-");
            orig(s,ratio);
            if(s is not dc.tool.skill.OldMobSkill && s?.owner is Mob m && Qa651Relevant(m))
                Qa651Event("native-execute",m,s.id?.ToString()??"-",MobSync.Qa6411ActualAttackTarget(m),m.dir,0,(m.cx+m.xr)*24,(m.cy+m.yr)*24);
        };
        dc.tool.skill.Hook_MobSkill.execute+=(orig,s,ratio)=>
        {
            if(s?.owner is Mob pre)HhNoteMobSkill(pre,s.id?.ToString()??"-");
            orig(s,ratio);
            if(s?.owner is Mob m && Qa651Relevant(m))
                Qa651Event("native-execute",m,s.id?.ToString()??"-",MobSync.Qa6411ActualAttackTarget(m),m.dir,0,(m.cx+m.xr)*24,(m.cy+m.yr)*24);
        };
        InstallHhAuditWitness();
        Hook_Fx.playEnmAnim+=(orig,fx,id,x,y,d,scale,speed,back,opacity)=>
        {
            var p=orig(fx,id,x,y,d,scale,speed,back,opacity);
            Witness651ShockArt(fx,"enm",id,x,y,d,scale??1);
            return p;
        };
        Hook_Fx.playEnmAnimTop+=(orig,fx,id,x,y,d,scale,speed,back,slower)=>
        {
            var p=orig(fx,id,x,y,d,scale,speed,back,slower);
            Witness651ShockArt(fx,"enmTop",id,x,y,d,scale??1);
            return p;
        };
        Hook_Fx.playAnimOld+=(orig,fx,id,x,y,d,scale,speed,back,top)=>
        {
            var p=orig(fx,id,x,y,d,scale,speed,back,top);
            Witness651ShockArt(fx,"animOld",id,x,y,d,scale??1);
            return p;
        };
        Hook_Fx.playMobAnim+=(orig,fx,id,x,y,d,scale,speed,alpha,c,delay,add,rotation,layer)=>
        {
            var p=orig(fx,id,x,y,d,scale,speed,alpha,c,delay,add,rotation,layer);
            Witness651ShockArt(fx,"mobAnim",id,x,y,d,BossFxRef(scale,1.0));
            return p;
        };
        Hook_Fx.playAnim+=(orig,fx,id,x,y,d,scale,speed,alpha,c,delay,add,rotation)=>
        {
            var p=orig(fx,id,x,y,d,scale,speed,alpha,c,delay,add,rotation);
            Witness651ShockArt(fx,"anim",id,x,y,d,BossFxRef(scale,1.0));
            return p;
        };
        dc.libs.heaps.Hook_HParticle.playAnimAndKill+=(orig,p,lib,id,scale)=>
        {
            orig(p,lib,id,scale);
            if(Area=="Bridge" && qa651ShockAt>0 && Environment.TickCount64-qa651ShockAt<300 && me?._level?.boss is Mob b)
                Qa651Event("fx-native-particle",b,id?.ToString()??"-",0,b.dir,0,p.x,p.y,BossFxRef(scale,1.0));
        };
        dc.libs.heaps.Hook_HParticle.playAnimAndStop+=(orig,p,lib,id,scale)=>
        {
            orig(p,lib,id,scale);
            if(Area=="Bridge" && qa651ShockAt>0 && Environment.TickCount64-qa651ShockAt<450 && me?._level?.boss is Mob b)
                Qa651Event("fx-native-particle-hold",b,id?.ToString()??"-",0,b.dir,0,p.x,p.y,BossFxRef(scale,1.0));
        };
        dc.libs.heaps.Hook_HParticle.playAnimLoop+=(orig,p,lib,id,scale)=>
        {
            orig(p,lib,id,scale);
            if(Area=="Bridge" && qa651ShockAt>0 && Environment.TickCount64-qa651ShockAt<450 && me?._level?.boss is Mob b)
                Qa651Event("fx-native-particle-loop",b,id?.ToString()??"-",0,b.dir,0,p.x,p.y,BossFxRef(scale,1.0));
        };
        dc.libs.heaps.slib.Hook_AnimManager.play+=(orig,anim,id,loops,queue)=>
        {
            var x=orig(anim,id,loops,queue);
            if(Area=="Bridge" && qa651ShockAt>0 && Environment.TickCount64-qa651ShockAt<450 && me?._level?.boss is Mob b)
                Qa651Event("fx-native-sprite",b,id?.ToString()??"-",0,b.dir,0,(b.cx+b.xr)*24,(b.cy+b.yr)*24);
            return x;
        };
        Hook_Fx.playMobAttackAnim+=(orig,fx,e,a,d,z,f)=>
        {
            var particle=orig(fx,e,a,d,z,f);
            if(e is dc.en.mob.boss.Behemoth && Area=="Bridge")
                Qa651Event("fx-native-anim",e,a?.ToString()??"-",0,d??e.dir,0,(e.cx+e.xr)*24,(e.cy+e.yr)*24,z??0);
            return particle;
        };
        Hook_Fx.meleeAtkBlow+=(orig,fx,x,y,size,dir,color)=>
        {orig(fx,x,y,size,dir,color);if(Area=="Bridge" && qa651ShockAt>0 && Environment.TickCount64-qa651ShockAt<170 && fx.level?.boss is Mob m)
            Qa651Event("fx-native-melee",m,"meleeAtkBlow",0,dir,0,x,y,size);};
        dc.en.mob.boss.Hook_Beholder.dashTo+=(orig,b,x,y,spd,callback)=>
        {
            if(Qa651Relevant(b))Qa651Event("native-dash-path",b,"dash",MobSync.Qa6411ActualAttackTarget(b),b.dir,0,x,y,spd);
            orig(b,x,y,spd,callback);
        };
        Hook_Fx.chargeDashBeholder+=(orig,fx,b,x,y,f)=>
        {
            if(Qa651Relevant(b))Qa651Event("native-dash-warning",b,"dash",MobSync.Qa6411ActualAttackTarget(b),b.dir,0,b.angDash,y,x);
            orig(fx,b,x,y,f);
        };
        Hook_Fx.behemothAttack+=(orig,fx,x,y,k)=>
        {orig(fx,x,y,k);if(fx.level?.boss is Mob b)Qa651Event("fx-strike",b,"behemothAttack",0,b.dir,0,x,y,BossFxRef(k,1));};
        Hook_Fx.behemothBlazeArmor+=(orig,fx,e,r,c)=>
        {orig(fx,e,r,c);if(e is Mob m && (qaRole=="host" || playingAuthoritativeBossArt))Qa651Event("fx-ring",m,"blazeArmor",0,m.dir,0,(m.cx+m.xr)*24,(m.cy+m.yr)*24,r);};
        Hook_Fx.globalShield+=(orig,fx,e,c,a,ending,padding)=>
        {orig(fx,e,c,a,ending,padding);if(e is Mob m && Qa651Relevant(m) && (qaRole=="host" || playingAuthoritativeBossArt))Qa651Event("fx-shield",m,ending==true?"end":"start",0,m.dir,0,(m.cx+m.xr)*24,(m.cy+m.yr)*24,a);};
        Hook_Fx.shockwaveGroundSmoke+=(orig,fx,x,y,dir)=>
        {orig(fx,x,y,dir);if(fx.level?.boss is Mob b)Qa651Event("fx-ground",b,"shockwaveGroundSmoke",0,dir,0,x,y);};
        Hook_Fx.fireWall+=(orig,fx,w,r,h,c,width)=>
        {orig(fx,w,r,h,c,width);if(w?.mob is Mob b && Qa651Relevant(b))Qa651Event("fx-wall",b,"fireWall",0,w.dir,0,(w.cx+w.xr)*24,(w.cy+w.yr)*24,h);};
        Hook_Fx.queenCutLine+=(orig,fx,line)=>
        {
            orig(fx,line);
            if(line!=null && fx.level?.boss is dc.en.mob.boss.Queen q && (qaRole=="host" || playingAuthoritativeBossArt))
                Qa651Event("fx-cut",q,line.isActive?"activeCut":"warningCut",0,q.dir,0,line.centerX,line.centerY,line.angle);
        };
        Hook_Fx.fireEmber+=(orig,fx,x,y,dir,w,h)=>
        {orig(fx,x,y,dir,w,h);if(fx.level?.boss is Mob b)Qa651Event("fx-ember",b,"fireEmber",0,dir,0,x,y,h);};
        Hook_Fx.groundFire+=(orig,fx,x,y)=>
        {orig(fx,x,y);if(fx.level?.boss is Mob b)Qa651Event("fx-ground",b,"groundFire",0,b.dir,0,x,y);};
        Hook_Fx.aoeFire+=(orig,fx,x,y,oil)=>
        {orig(fx,x,y,oil);if(fx.level?.boss is Mob b)Qa651Event("fx-ground",b,"aoeFire",0,b.dir,0,x,y);};
        Hook_Fx.dispFire+=(orig,fx,x,y,back)=>
        {orig(fx,x,y,back);if(Area=="Bridge" && fx.level?.boss is Mob b)Qa651Event("fx-ground",b,"dispFire",0,b.dir,0,x,y);};
        Hook_Fx.fireSparks+=(orig,fx,x,y,top)=>
        {orig(fx,x,y,top);if(Area=="Bridge" && fx.level?.boss is Mob b)Qa651Event("fx-sparks",b,"fireSparks",0,b.dir,0,x,y);};
        Hook_Fx.fireNova+=(orig,fx,x,y,r)=>
        {orig(fx,x,y,r);if(Area=="Bridge" && fx.level?.boss is Mob b)Qa651Event("fx-ground",b,"fireNova",0,b.dir,0,x,y,r);};
        Hook_Fx.fireThrow+=(orig,fx,x,y,dir,range,source)=>
        {orig(fx,x,y,dir,range,source);if(Area=="Bridge" && fx.level?.boss is Mob b)Qa651Event("fx-ground",b,"fireThrow",0,dir,0,x,y,range);};
        Hook_Fx.shockwave+=(orig,fx,x,y,r)=>
        {orig(fx,x,y,r);if(Area=="Bridge" && fx.level?.boss is Mob b)Qa651Event("fx-shock",b,"shockwave",0,b.dir,0,x,y,r);};
        Hook_Fx.dispShockWaveDir+=(orig,fx,x,y,r,dir,a,d,spd)=>
        {orig(fx,x,y,r,dir,a,d,spd);if(Area=="Bridge" && fx.level?.boss is Mob b)Qa651Event("fx-shock",b,"dispShockWaveDir",0,dir,0,x,y,r);};
        Hook_Level.registerEntity+=(orig,l,e)=>
        {
            orig(l,e);
            if(l!=me?._level || l?.boss is not Mob b || !Qa651Relevant(b) || e==null)return;
            if(Area=="Bridge" && qa651ShockAt>0 && Environment.TickCount64-qa651ShockAt<700)
                Qa651Event("native-wave-near-spawn",b,e.GetType().Name,0,e.dir,0,(e.cx+e.xr)*24,(e.cy+e.yr)*24);
            if(e.destroyed)return;
            var owner=e is Bullet bullet?bullet.atk?.source as Mob:e is FireWall fw?fw.mob:e.parent as Mob;
            if(owner!=null && Qa651Relevant(owner))
                Qa651Event("native-spawn",owner,e.GetType().Name,0,e.dir,0,(e.cx+e.xr)*24,(e.cy+e.yr)*24);
        };
    }

    private void Witness651ShockArt(Fx fx,string entry,dc.String? id,double x,double y,int dir,double scale)
    {
        if(Area=="Bridge" && qa651ShockAt>0 && Environment.TickCount64-qa651ShockAt<300 && fx.level?.boss is Mob b)
            Qa651Event("fx-native-"+entry,b,id?.ToString()??"-",0,dir,0,x,y,scale);
    }

    private sealed record Qa660StepObservation(Mob Actor,Level Level,int Id,long Seq,long Started)
    {internal int Sample;}
    private readonly List<Qa660StepObservation> qa660StepObservations=[];
    private static readonly int[] Qa660StepTimes=[24,90,180,360,700];
    private void Qa660ReadPostStep(Level level,long now)
    {
        for(int j=qa660StepObservations.Count-1;j>=0;j--)
        {
            var o=qa660StepObservations[j];var m=o.Actor;long age=now-o.Started;
            if(o.Level!=level || m.destroyed || m._level!=level || MobSync.ApiTryGetSyncId(m)!=o.Id || age>1100)
            {qa660StepObservations.RemoveAt(j);continue;}
            if(age<Qa660StepTimes[o.Sample])continue;
            Logger.Information("[QA660][STEP] role={Role} id={Id} seq={Seq} sample={Sample} at={At} age={Age} frame={Frame:F2} x={X:F1} y={Y:F1} facing={Dir} scope={Scope}",
                qaRole,o.Id,o.Seq,o.Sample,now,age,level.ftime,(m.cx+m.xr)*24,(m.cy+m.yr)*24,m.dir,CurrentWorldScope);
            if(++o.Sample==Qa660StepTimes.Length)qa660StepObservations.RemoveAt(j);
        }
    }

    private void Qa651AfterRender(Level level)
    {
        long now=Environment.TickCount64;
        if(qa660StepObservations.Count>0)Qa660ReadPostStep(level,now);
        while(qa651Frames.TryPeek(out var f))
        {
            if(f.Map!=Area || now>f.Ends){qa651Frames.Dequeue();continue;}
            if(now<f.Earliest || now-qa651LastFrame<38)return;
            qa651Frames.Dequeue();qa651LastFrame=now;
            try
            {
                Qa645ReadWorldPng(level,QaBarrier("651-"+qaRole+"-"+f.Tag)+".png");
                Qa644Write("651-"+qaRole+"-"+f.Tag+"-facts",$"{now}|{level.ftime:F2}|{me.cx},{me.cy}|{me.life}");
            }
            catch(InvalidOperationException){ }
            return;
        }
    }

    private bool Qa651ArenaReady()
    {
        if(Environment.GetEnvironmentVariable("QA651_NATIVE_ENTRANCE")!="1")return Qa644Ready(false);
        if(_net is not {IsAlive:true,HasRemote:true} n || !LobbySession._inActualRun ||
           IsRemoteKingTransitionActive || me?._level is not {destroyed:false} l ||
           l.game.curCine is {destroyed:false} || !TravelReady ||
           !TryGetCurrentVisibilityContext(out var map,out int branch))return false;
        return locations.TryGetValue(n.IsHost?2:1,out var peer) && peer.Map==map && peer.Branch==branch &&
            peer.Ready && TeammateTravelPolicy.PositionFresh(Environment.TickCount64-peer.Seen);
    }

    private void Qa651Tick(long now)
    {
        if(!string.IsNullOrEmpty(QaHhAudit)){HhAuditTick(now);return;}
        if(QaSeen("651-done-"+qaRole))return;
        if(qa651Index==qa651Maps.Length)
        {
            QaMark("651-done-"+qaRole);Logger.Information("[QA6] Complete");return;
        }
        if(_net is not {IsAlive:true} n || !LobbySession._inActualRun || me?._level is not {destroyed:false} l || me.destroyed)return;
        if(!qa651CatalogRecorded)
        {
            qa651CatalogRecorded=true;
            var list=new List<string>();
            var books=dc.Data.Class.level.byId.keys();
            while(books!=null && books.hasNext() && list.Count<240)
            {
                string? k=books.next()?.ToString();
                if(!string.IsNullOrWhiteSpace(k))list.Add(k);
            }
            Logger.Information("[QA651] Installed native arena catalog ({Count}) {Maps}; actual cells={Cells}, native BossRush={Mode}",
                list.Count,string.Join(',',list.OrderBy(x=>x)),l.game.user.br_numActivated(),l.game.isBossRush());
        }
        string map=qa651Maps[qa651Index],mark="651-step-"+qa651Index;
        if(qa651StepStarted==0)qa651StepStarted=now;
        bool inRush=Environment.GetEnvironmentVariable("QA651_RUSH")=="1";
        bool inTraining=Environment.GetEnvironmentVariable("QA651_TRAINING_ENTRANCE")=="1";
        if((inRush || inTraining) && !qa651RushProgressPrepared && Environment.GetEnvironmentVariable("QA651_RUSH_PROGRESS")=="1" &&
            Area=="PrisonStart" && l.game.user is {} tested && Qa651ArenaReady() &&
            dc.tool.File.Class.PATH?.ToString().Contains("QA6",StringComparison.Ordinal)==true)
        {
            qa651RushProgressPrepared=true;
            PrepareQa651RushProgress(tested);
            try{Qa646WriteNative(tested,"practice-rush-profile.dat");}
            catch(Exception ex){Logger.Information("[QA651][RUSH] Could not export isolated native profile: {Error}",ex.GetType().Name);}
        }
        if(inTraining && Area!=map)
        {
            if(l.game.curCine==null && !IsRemoteKingTransitionActive && TravelReady && now>=qa651LastTrainingDoor)
            {
                qa651LastTrainingDoor=now+750;
                var allDoors=Qa648Entities(l).Where(e=>!e.destroyed && e is dc.en.Interactive).ToArray();
                dc.en.Interactive? open=null;
                if(Area=="PrisonStart" && !l.isSubLevel)
                {
                    if(n.IsHost && !Qa651ArenaReady() || !n.IsHost && !QaSeen("651-training-host-enters-basement"))return;
                    open=allDoors.OfType<ZDoor>().FirstOrDefault(d=>d.linkId==0 && d.destMap!=null &&
                        !d.lockZDoor && d.GetType().Name=="ZDoor" && l.map.getRoomAt(d.cx,d.cy)?.name?.ToString() is "start" or "tube");
                }
                else if(Area=="PrisonStart")
                {
                    if(!Qa651ArenaReady() && !QaSeen("651-training-host-enters-training"))return;
                    open=allDoors.OfType<TrainingDoor>().FirstOrDefault();
                }
                else if(l.game.isTraining())
                {
                    var bossDoors=allDoors.OfType<dc.en.inter.exit.TrainingBossDoor>().ToArray();
                    if(qa651TrainingSurveyed.Add(Area+":"+l.isSubLevel))
                        Logger.Information("[QA651][TRAINING] Original training mode role={Role} level={Map} doors={Doors}, wings={Wings}",
                            qaRole,Area,string.Join(',',bossDoors.Select(b=>$"{b.destLevel}/{b.bossKind}/{b.hasSeenBoss()}")),
                            string.Join(',',allDoors.OfType<dc.en.inter.zdoor.TrainingArenaZDoor>().Select(b=>$"{b.linkId}:{b.destMap?.id}")));
                    open=bossDoors.FirstOrDefault(b=>b.destLevel?.ToString()==map && b.hasSeenBoss());
                    if(open==null && bossDoors.Length==0)
                        open=allDoors.OfType<dc.en.inter.zdoor.TrainingArenaZDoor>().FirstOrDefault(b=>b.destMap!=null && !b.lockZDoor);
                }
                if(open!=null)
                {
                    me.cancelVelocities();me.setPosCase(open.cx,open.cy,null,null);
                    bool allowed=open.canBeActivated(me);
                    if(allowed)
                    {
                        if(n.IsHost && open is ZDoor && Area=="PrisonStart" && !l.isSubLevel)
                            QaMark("651-training-host-enters-basement");
                        if(n.IsHost && open is TrainingDoor)QaMark("651-training-host-enters-training");
                        qa651LastTrainingDoor=now+(open is TrainingDoor?15000:2400);
                    }
                    Logger.Information("[QA651][TRAINING] Role={Role}, original door {Door} map={Map} allowed={Open} target={Target}",
                        qaRole,open.GetType().Name,Area,allowed,map);
                    if(allowed)open.onActivate(me,false);
                }
            }
            if(now-qa651StepStarted>85000)
            {
                Qa644Write(mark+"-training-native-entry-incomplete-"+qaRole,$"stopped at {Area}, actual training={l.game.isTraining()}, desired={map}");
                Qa651Next();
            }
            return;
        }
        if(map=="BossRushHUB" && inRush && l.game.isBossRush() && Area!=map &&
           l.boss is Mob && Area!="PrisonStart")
        {
            qa651RushArena??=Area;
            if(qa651RushArena==Area)qa651Maps[qa651Index]=map=Area;
        }
        if(inRush && map=="BossRushHUB" && !l.game.isBossRush() && Area!="BossRushHUB")
        {
            if(!n.IsHost && !l.isSubLevel && QaSeen("651-rush-basement-link") && TravelReady &&
                qa651RushDoorAt==0 && int.TryParse(System.IO.File.ReadAllText(QaBarrier("651-rush-basement-link")),out int link))
            {
                var localDoor=Qa648Entities(l).OfType<ZDoor>().FirstOrDefault(z=>z.linkId==link && !z.lockZDoor);
                if(localDoor!=null)
                {
                    me.setPosCase(localDoor.cx,localDoor.cy,null,null);
                    if(localDoor.canBeActivated(me))
                    {localDoor.onActivate(me,false);qa651RushDoorAt=now;}
                }
                else if(TeammateAvailability(n,1,now,true)==TeammateTravelState.Ready && following==0)
                {Follow(1);qa651RushDoorAt=now;}
            }
            if(n.IsHost && (Qa651ArenaReady() || l.isSubLevel && TravelReady && l.game.curCine==null) &&
                qa651RushSurveyed.Add(Area+":"+l.isSubLevel))
            {
                var data=l.game.user.userStats?.bossRushData;
                var exits=Qa648Entities(l).Where(e=>!e.destroyed &&
                    (e is dc.en.inter.Exit or ZDoor or dc.en.inter.door.BossRushDoor ||
                     l.isSubLevel && e is dc.en.Interactive)).ToArray();
                Logger.Information("[QA651][RUSH] Genuine entrance survey map={Map} seen={Seen}/{All} native exits={Exits}",
                    Area,data?.hasSeenEnoughBoss(false),data?.hasSeenEnoughBoss(true),
                    string.Join(';',exits.Select(e=>$"{e.GetType().Name}@{e.cx},{e.cy}:{MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e)}:room={l.map.getRoomAt(e.cx,e.cy)?.name}"+(e is ZDoor z?$":link={z.linkId}:{z.destMap?.id}:locked={z.lockZDoor}":""))));
                static string RoomNames(dc.level.LevelMap? map)
                {
                    var rooms=map?.rooms;
                    return string.Join(',',Enumerable.Range(0,Math.Min(rooms?.length??0,36))
                        .Select(i=>(rooms?.getDyn(i) as dc.level.Room)?.name?.ToString()).Where(t=>!string.IsNullOrEmpty(t)));
                }
                foreach(var z in exits.OfType<ZDoor>())
                    Logger.Information("[QA651][RUSH] ZDoor {Type}@{X},{Y} link={Link} locked={Locked} destRooms={Rooms}",
                        z.GetType().Name,z.cx,z.cy,z.linkId,z.lockZDoor,RoomNames(z.destMap));
                var door=exits.OfType<dc.en.inter.Exit>().FirstOrDefault(e=>
                    MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e) is "BossRushHUB" or "BossRushZone");
                if(door!=null)
                {
                    me.setPosCase(door.cx,door.cy,null,null);
                    bool open=door.canBeActivated(me);
                    if(open)door.onActivate(me,false);
                    Logger.Information("[QA651][RUSH] Used actual BossRush entry? {Open}",open);
                }
                else if(l.isSubLevel && exits.FirstOrDefault(e=>e.GetType().Name.Contains("BossRush",StringComparison.OrdinalIgnoreCase) && e is not dc.en.inter.npc.BossRushNPC) is dc.en.Interactive rushEntrance)
                {
                    me.setPosCase(rushEntrance.cx,rushEntrance.cy,null,null);
                    bool open=rushEntrance.canBeActivated(me);
                    if(open)rushEntrance.onActivate(me,false);
                    Logger.Information("[QA651][RUSH] Used classified original Rush entrance {Door}? {Open}",rushEntrance.GetType().Name,open);
                }
                else if(!l.isSubLevel)
                {
                    var wing=exits.OfType<ZDoor>().FirstOrDefault(z=>z.destMap!=null && !z.lockZDoor &&
                        (z.GetType().Name.Contains("Training",StringComparison.OrdinalIgnoreCase) ||
                         z.GetType().Name.Contains("Basement",StringComparison.OrdinalIgnoreCase) ||
                         System.Text.RegularExpressions.Regex.IsMatch(RoomNames(z.destMap),"training|boss.?rush|basement|tailor",RegexOptions.IgnoreCase) ||
                         Area=="PrisonStart" && l.map.getRoomAt(z.cx,z.cy)?.name?.ToString() is "start" or "tube" &&
                         RoomNames(z.destMap).Split(',').Count(t=>t.StartsWith("Special",StringComparison.Ordinal))>=3));
                    if(wing!=null)
                    {
                        me.setPosCase(wing.cx,wing.cy,null,null);
                        bool open=wing.canBeActivated(me);
                        if(open)
                        {
                            Qa644Write("651-rush-basement-link",wing.linkId.ToString(CultureInfo.InvariantCulture));
                            wing.onActivate(me,false);
                        }
                        Logger.Information("[QA651][RUSH] Used legal basement native door {Door} open={Open}; no mode fabricated",wing.GetType().Name,open);
                    }
                }
            }
            if(now-qa651StepStarted>52000)
            {
                Qa644Write(mark+"-native-rush-required-"+qaRole,"Native map entrance was not reached; debug warp intentionally not used");
                Qa651Next();
            }
            return;
        }
        if(inRush && map=="BossRushHUB" && l.game.isBossRush() && Area!="BossRushHUB" && l.boss is not Mob)
        {
            if(n.IsHost && l.game.curCine==null && Qa651ArenaReady() && now-qa651RushDoorAt>2300)
            {
                qa651RushDoorAt=now;
                var candidates=Qa648Entities(l).Where(e=>!e.destroyed && e is dc.en.Interactive &&
                    (e is dc.en.inter.door.BossRushDoor or dc.en.inter.Exit or dc.en.inter.npc.BossRushNPC)).ToArray();
                if(qa651RushSurveyed.Add(Area+"/actual-mode"))
                    Logger.Information("[QA651][RUSH] Original mode prepared room={Map}, actual native choices={Choices}",Area,
                        string.Join(',',candidates.Select(e=>$"{e.GetType().Name}@{e.cx},{e.cy}")));
                if(candidates.FirstOrDefault(e=>e is dc.en.inter.door.BossRushDoor {locked:false} or dc.en.inter.Exit {locked:false}) is dc.en.Interactive gate)
                {
                    me.setPosCase(gate.cx,gate.cy,null,null);
                    if(gate.canBeActivated(me))gate.onActivate(me,false);
                }
            }
            if(now-qa651StepStarted>88000){QaMark(mark+"-native-rush-no-first-arena-"+qaRole);Qa651Next();}
            return;
        }
        if(Area!=map)
        {
            if(n.IsHost && qa651ActAt==0 && now-qa651StepStarted>1000 &&
               (Qa651ArenaReady() || now-qa651StepStarted>6500 && CanExecuteDebugWarp(n)))
            {
                qa651ActAt=now;
                bool via=Environment.GetEnvironmentVariable("QA651_NATIVE_ENTRANCE")=="1" &&
                    map is "DookuArena" or "Observatory" or "Giant" or "DeathArena" or "QueenArena";
                if(map=="BossRushHUB" && !l.game.isBossRush())
                {
                    ExecuteDebugWarp("BossRushHUB");
                    Qa644Write(mark+"-native-rush-required-"+qaRole,"Debug cannot enter Rush hub outside its actual game mode; correct refusal is not coverage");
                    Logger.Information("[QA651] Boss Rush requires native mode, no debug-forced attempt or attack counts");
                    Qa651Next();return;
                }
                string setup=via?map switch
                {
                    "DookuArena"=>"DookuCastleHard","Observatory"=>"T_Observatory","Giant"=>"T_Giant",
                    "DeathArena"=>"T_DeathArena","QueenArena"=>"T_Queen",_=>map
                }:map;
                Logger.Information("[QA651] Native arena fixture staging {Setup} toward {Map}: developer warp to setup only; no Boss skill invocation",setup,map);
                ExecuteDebugWarp(setup);
            }
            if(map=="BossRushHUB" && QaSeen(mark+"-native-rush-required-host"))
            {Qa651Next();return;}
            bool viaEntrance=Environment.GetEnvironmentVariable("QA651_NATIVE_ENTRANCE")=="1";
            if(viaEntrance && n.IsHost && qa651ActAt!=0 && Qa651ArenaReady() &&
               now-qa651ActAt>2400 && l.game.curCine==null && !qa651NativeExitAttempts.Contains(Area))
            {
                string? next=(map,Area) switch
                {
                    ("DookuArena","DookuCastleHard")=>"T_DookuArena",("DookuArena","T_DookuArena")=>"DookuArena",
                    ("Observatory","T_Observatory")=>"Observatory",("Giant","T_Giant")=>"Giant",
                    ("DeathArena","DookuCastle")=>"T_DeathArena",("DeathArena","T_DeathArena")=>"DeathArena",
                    ("QueenArena","T_Queen")=>"QueenArena",_=>null,
                };
                if(next!=null)
                {
                    var available=Qa648Entities(l).Where(e=>e is not dc.en.inter.exit.JumpDoor && e is not dc.en.inter.exit.SideDoor)
                        .Where(e=>MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e)==next).ToArray();
                    if(available.FirstOrDefault() is Entity exit)
                    {
                        qa651NativeExitAttempts.Add(Area);me.setPosCase(exit.cx,exit.cy,null,null);
                        bool used=false;
                        if(exit is dc.en.inter.ExitToDookuTrigger dk && !dk.used && dk.canBeActivated(me)){dk.trigger(me);used=true;}
                        else if(exit is dc.en.inter.ExitToDeathTrigger dt && !dt.used && dt.canBeActivated(me)){dt.trigger(me);used=true;}
                        else if(exit is dc.en.inter.ExitToQueenTrigger qt && !qt.used && qt.canBeActivated(me)){qt.trigger(me);used=true;}
                        else if(exit is dc.en.Interactive act && act.canBeActivated(me)){act.onActivate(me,false);used=true;}
                        Logger.Information("[QA651] Native entrance travel {From}->{Next} type={Type}; activation={Used}, tile={X},{Y}",Area,next,exit.GetType().Name,used,exit.cx,exit.cy);
                    }
                    else if(now-qa651ActAt>5400)
                    {
                        qa651NativeExitAttempts.Add(Area);
                        Logger.Information("[QA651] Native entrance not found {From}->{Next}; exits={Exits}",Area,next,
                            string.Join(',',Qa648Entities(l).Where(e=>e is dc.en.inter.Exit or dc.en.inter.ExitToDookuTrigger or dc.en.inter.ExitToDeathTrigger or dc.en.inter.ExitToQueenTrigger)
                                .Select(e=>e.GetType().Name+":"+MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e))));
                    }
                }
            }
            if(now-qa651StepStarted>(viaEntrance?62000:31000))
            {
                Logger.Information("[QA651] Native arena entry not reached role={Role} wanted={Map} actual={Now}",qaRole,map,Area);
                QaMark(mark+"-entry-timeout-"+qaRole);
                Qa651Next();
            }
            return;
        }

        if(map=="BossRushHUB" && inRush && Area=="BossRushHUB")
        {
            if(n.IsHost && !qa651RushSelectionMade && qa651RushSelector is {destroyed:false} selector &&
                selector.bossEntry is {} entries)
            {
                qa651RushSelectionMade=true;
                var eligible=new List<int>();
                var keys=entries.keys();
                while(keys.hasNext() && eligible.Count<30)
                {
                    int entry=keys.next();
                    if(!selector.isEntryLocked(entry))eligible.Add(entry);
                    Logger.Information("[QA651][RUSH] DIY choice={Id} locked={Lock} entry={Entry}",entry,selector.isEntryLocked(entry),entries.get(entry)?.ToString());
                }
                if(int.TryParse(Environment.GetEnvironmentVariable("QA651_RUSH_PICK"),out int selected) && eligible.Contains(selected))
                {
                    bool modified=Environment.GetEnvironmentVariable("QA651_RUSH_MODIFIED")=="1";
                    selector.pickBoss(selected,modified?2:1);
                    Logger.Information("[QA651][RUSH] Chose unlocked original DIY entry={Id}, requested modified={Modified}, native selectedState={State}",selected,modified,selector.getSelectedState(selected));
                    if(selector.pickedBoss is {length:>0})selector.confirm();
                }
            }
            if(n.IsHost && Qa651ArenaReady() && !qa651RushTried && now-qa651StepStarted>2100)
            {
                var choices=Qa648Entities(l).OfType<dc.en.inter.door.BossRushDoor>().Where(d=>!d.destroyed).ToArray();
                bool diy=Environment.GetEnvironmentVariable("QA651_RUSH_DIY")=="1";
                var pick=diy?choices.FirstOrDefault(d=>!d.locked &&
                    System.Text.RegularExpressions.Regex.IsMatch(d.bossRushType?.ToString()??"","custom|DIY",RegexOptions.IgnoreCase)):
                    choices.FirstOrDefault(d=>!d.locked && (d.bossRushType?.ToString()??"").Contains("hard",StringComparison.OrdinalIgnoreCase)) ??choices.FirstOrDefault(d=>!d.locked);
                Logger.Information("[QA651] Genuine BossRushHub native doors: {Doors}; hard candidate={Pick}",
                    string.Join(',',choices.Select(d=>$"{d.bossRushType}:{d.locked}")),pick?.bossRushType);
                qa651RushTried=true;
                if(pick!=null)
                {
                    me.setPosCase(pick.cx,pick.cy,null,null);
                    if(pick.canBeActivated(me))pick.onActivate(me,false);
                }
            }
            if(now-qa651StepStarted>34500)
            {
                QaMark(mark+"-boss-rush-entry-not-verified-"+qaRole);
                Qa651Next();
            }
            return;
        }
        if(qa651Entered==0)
        {
            if(!Qa651ArenaReady() && now-qa651StepStarted<26000)return;
            qa651Entered=now;qa651DriveAt=now;qa651CineAt=now;
            me.maxLife=me.life=15000;qa651LastLife=me.life;
            Qa644Write(mark+"-entered-"+qaRole,CurrentNativeWorld(l).Summary());
            Logger.Information("[QA651] Native arena arrived role={Role} world={World} cells={Cells} rush={Rush}; HP-fixture applies only to player",
                qaRole,CurrentNativeWorld(l).Summary(),l.game.user.br_numActivated(),l.game.isBossRush());
        }
        int sampleMs=int.TryParse(Environment.GetEnvironmentVariable("QA651_BOSS_MS"),out var sample)?Math.Clamp(sample,18000,102000):52000;
        var all=Qa648Entities(l).OfType<Mob>().Where(Qa651Relevant).ToArray();
        var boss=all.FirstOrDefault(m=>Bosses.IsBossMob(m) && m.life>0)??all.FirstOrDefault(m=>m.life>0);
        if(boss!=null)qa651SeenBattle=true;
        if(!n.IsHost && map=="QueenArena" && now-qa651Entered>9000 && me.cy>36 && !QaSeen("651-queen-entry-stalled-"+qaRole))
        {
            QaMark("651-queen-entry-stalled-"+qaRole);
            Logger.Information("[QA651] Queen outside native combat floor x={X} y={Y} cine={Cine} cineDisposed={Disposed} locked={Locked} activityPaused={Paused} shift={Shift}",
                me.cx,me.cy,l.game.curCine?.GetType().Name,l.game.curCine?.destroyed,me.controlsLocked(Ref<bool>.Null),l.game.paused,IsRemoteKingTransitionActive);
        }
        if(boss is dc.en.mob.boss.DookuBeast && qa651BeastAt==0)
        {qa651BeastAt=now;qa651PlayerSwings=0;}
        long elapsed=now-qa651Entered;
        bool guestFirst=Environment.GetEnvironmentVariable("QA655_GUEST_FIRST")=="1";
        if(guestFirst && dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false} popup)
        {
            Logger.Information("[QA655] Closing isolated fixture modal in {Map}",map);
            popup.close();
            return;
        }
        if((guestFirst?!n.IsHost:n.IsHost) && !qa651IntroListed && elapsed>2900 && l.game.curCine==null &&
           (guestFirst || Environment.GetEnvironmentVariable("QA651_NATIVE_ENTRANCE")=="1"))
        {
            qa651IntroListed=true;
            var triggers=Qa648Entities(l).OfType<dc.en.inter.HiddenTrigger>().Where(t=>!t.used).ToArray();
            Logger.Information("[QA651] Native introductory triggers [{Map}]: {Triggers}",map,
                string.Join(',',triggers.Select(t=>$"{t.genericEventId}@{t.cx},{t.cy}")));
            var intro=triggers.FirstOrDefault(v=>BossRoomGenericEventIds.Contains(v.genericEventId?.ToString()??""));
            if(intro!=null)
            {
                me.setPosCase(intro.cx,intro.cy,null,null);
                bool enabled=intro.canBeActivated(me);
                bool fixtureOpener=!enabled && Environment.GetEnvironmentVariable("QA651_OPEN_STALLED_INTRO")=="1" &&
                    map is ("DookuArena" or "Observatory" or "Throne") && boss is {destroyed:false,life:>0};
                if(enabled || fixtureOpener)intro.trigger(me);
                qa651ApproachAt=now;
                Logger.Information("[QA651] Native scene marker {Map}/{Event} proximityOpen={Enabled}, isolatedFixtureOpener={Fixture}, cine={Cine}; no Boss move was invoked",
                    map,intro.genericEventId,enabled,fixtureOpener,l.game.curCine?.GetType().Name??"-");
            }
        }
        if(Environment.GetEnvironmentVariable("QA651_SKIP_LEGAL_INTO_BATTLE")=="1" && n.IsHost &&
            elapsed>14500 && map is ("Observatory" or "DookuArena") &&
            l.game.curCine is {destroyed:false,cancellable:true,cm:{} cm} opening && qa651SkippedNativeScene!=opening &&
            (opening is not dc.cine.EDBR_Any any || any.canSkip()))
        {
            qa651SkippedNativeScene=opening;
            Logger.Information("[QA651] Uses permitted native scene skip in isolated fixture: map={Map} scene={Scene}; no Boss move selected",map,opening.GetType().Name);
            cm.skip();
            return;
        }
        if(n.IsHost && !qa651AlternativeSceneTried && l.game.curCine==null && elapsed>43500 &&
            Environment.GetEnvironmentVariable("QA651_TRY_ALTERNATE_SCENE")=="1" &&
            (boss is dc.en.mob.boss.Dooku {started:false} ||
             boss is dc.en.mob.boss.Collector c && c.mode?.ToString()=="Idle" && !qa651Seen.Any(p=>p.Key.Contains("Collector-") && p.Key.Contains("actual-execute"))))
        {
            qa651AlternativeSceneTried=true;
            Logger.Information("[QA651] Isolated re-entry to native {Map} fight staging scene, no move invocation or game-data change",map);
            if(boss is dc.en.mob.boss.Dooku)
                _=new dc.cine.EnterDookuBossRoom(me);
            else
                _=new dc.cine.StartCollectorFightAlt(me);
        }
        foreach(var m in all)
        {
            int id=MobSync.ApiTryGetSyncId(m);
            string name=m.GetType().Name,phase=Qa651Phase(m).Split("hp=")[0];
            if(qa651Described.Add(map+":"+name))
            {
                var natives=m.oldSkills;var freshSkills=m.skills;
                string old=string.Join(',',Enumerable.Range(0,Math.Clamp(natives?.length??0,0,120))
                    .Select(i=>(natives?.getDyn(i) as dc.tool.skill.OldSkill)?.id?.ToString()).Where(v=>!string.IsNullOrEmpty(v)));
                string fresh=string.Join(',',Enumerable.Range(0,Math.Clamp(freshSkills?.length??0,0,120))
                    .Select(i=>(freshSkills?.getDyn(i) as dc.tool.skill.Skill)?.id?.ToString()).Where(v=>!string.IsNullOrEmpty(v)));
                var special=new List<string>();
                foreach(var prop in m.GetType().GetProperties().Where(k=>typeof(dc.tool.skill.OldSkill).IsAssignableFrom(k.PropertyType)))
                    try { if(prop.GetValue(m) is dc.tool.skill.OldSkill s && s.id is {} key)special.Add(key.ToString()); }catch{ }
                if(special.Count>0)old=string.Join(',',(old+","+string.Join(',',special)).Split(',').Where(k=>k.Length!=0).Distinct());
                Logger.Information("[QA651] Native encounter actor {Map}/{Type} id={Id} fullPhase={Phase} declaredOld={Old} declaredNew={New}",
                    map,m.GetType().FullName,id,Qa651Phase(m),old,fresh);
            }
            if(!qa651Phase.TryGetValue(id,out var prior) || phase!=prior.State && now-prior.Last>=500)
            {
                qa651Phase[id]=(phase,now);
                Qa651Event("native-phase",m,phase.Length==0?"initial":phase,_net.id,m.dir,0,(m.cx+m.xr)*24,(m.cy+m.yr)*24);
            }
        }

        // This fixture only drives actors' placements and native player hits for
        // phase access. All boss selection, charge, movement and damage run native.
        bool waitEntrance=guestFirst && elapsed<(n.IsHost?13000:3800) ||
            Environment.GetEnvironmentVariable("QA651_NATIVE_ENTRANCE")=="1" &&
            !n.IsHost && elapsed<8300 || qa651ApproachAt>0 && now-qa651ApproachAt<1800;
        bool passive=guestFirst && Environment.GetEnvironmentVariable("QA655_PASSIVE")=="1";
        if(passive && boss!=null && now-qa651DriveAt>=200)
        {
            qa651DriveAt=now;
            if(n.IsHost && Environment.GetEnvironmentVariable("QA655_OPPOSITE")=="1" &&
               elapsed>3650 && l.game.curCine==null && IsBossCineCompleted(map) && !QaSeen("655-opposite-"+map) &&
               l.map.getRoomAt(me.cx,me.cy) is {} arena)
            {
                // Move only the host, once. Leave the entrant untouched and never set boss targets.
                int otherX=Math.Min(arena.x+arena.wid-4,boss.cx+13);
                int floor=l.map.getGroundY(otherX,me.cy);
                if(otherX>boss.cx+4 && Math.Abs(floor-me.cy)<3 && l.map.getRoomAt(otherX,floor)?.id==arena.id)
                {
                    me.setPosCase(otherX,floor,null,null);
                    QaMark("655-opposite-"+map);
                    Logger.Information("[QA655] Opposite host {Map} at={X},{Y} boss={BX}",map,me.cx,me.cy,boss.cx);
                }
            }
            Entity? guest=n.IsHost?clients.FirstOrDefault(p=>p is {destroyed:false} && p._level==l):me;
            var target=boss.aTarget;
            Logger.Information("[QA655] passive {Map} t={Elapsed} cine={Scene} boss={BX},{BY} local={X},{Y} guest={GX},{GY} dx={DX} target={Target} peer={Peer} lock={Locked} life={Life}",
                map,elapsed,l.game.curCine?.GetType().Name??"-",boss.cx,boss.cy,me.cx,me.cy,guest?.cx,guest?.cy,
                guest==null?-1:Math.Abs(guest.cx-boss.cx),target?.GetType().Name??"-",
                !n.IsHost || target==null?0:target==guest?2:target==me?1:-1,boss.aiLocked(),me.life);
        }
        if(!passive && !waitEntrance && now-qa651DriveAt>1500 && !IsLocalBossIntroCineActive() && l.game.curCine==null && boss!=null && !_localFakeDead)
        {
            qa651DriveAt=now;
            var room=l.map.getRoomAt(boss.cx,boss.cy)??l.map.getRoomAt(me.cx,me.cy);
            if(room!=null)
            {
                int beat=(int)((now-qa651Entered)/4400)%6;
                bool bridgeGround=map=="Bridge" && Environment.GetEnvironmentVariable("QA651_GROUND")=="1";
                int offset=bridgeGround?(n.IsHost?-2:(beat%2==0?1:-1)*
                    (qa651PlayerSwings>=5?new[]{4,8,3,9,2,6}[beat]:3)):
                    (n.IsHost?-1:1)*new[]{2,5,8,3,7,4}[(beat+(n.IsHost?0:2))%6];
                if(map=="BeholderPit" && Environment.GetEnvironmentVariable("QA651_BEHOLDER_MIRROR")=="1")
                {
                    bool reverse=elapsed>26500;
                    int offsetMagnitude=n.IsHost?(reverse?7:3):(reverse?3:7);
                    offset=(n.IsHost==reverse?1:-1)*offsetMagnitude;
                    if(boss is dc.en.mob.boss.Beholder eb && eb.speedDash is >0.85)
                        return;
                    if(!QaSeen("651-eye-mirror-"+reverse.ToString()+"-"+qaRole))
                        Qa644Write("651-eye-mirror-"+reverse.ToString()+"-"+qaRole,$"relative signed tiles {offset}; natural aim");
                }
                int lo=room.x+1,hi=Math.Max(lo,room.x+room.wid-2),y=boss.cy;
                if(boss is dc.en.mob.boss.Giant giant && giant.combatZoneCXMin>0 && giant.combatZoneCXMax>giant.combatZoneCXMin+2)
                {
                    lo=giant.combatZoneCXMin+1;hi=giant.combatZoneCXMax-1;
                    y=all.FirstOrDefault(m=>m is dc.en.mob.boss.giant.HandBase && m.life>0)?.cy??me.cy;
                }
                int cx=Math.Clamp(boss.cx+offset,lo,hi);
                int floor=l.map.getGroundY(cx,Math.Clamp(y,room.y+1,Math.Max(room.y+1,room.y+room.hei-2)));
                if(floor>room.y && floor<room.y+room.hei-1 && l.map.getRoomAt(cx,floor)?.id==room.id &&
                   Math.Abs(me.cx-cx)>1 && !IsRecoveryBarrierBlocking(n))
                {
                    me.setPosCase(cx,floor,null,null);
                    Logger.Information("[QA651] Fixture actor placement role={Role} beat={Beat} tile={X},{Y} (not a Boss action)",qaRole,beat,cx,floor);
                }
                if(me.life>0 && me.life<3500)
                {me.life=me.maxLife;qa651LastLife=me.life;Logger.Information("[QA651] Fixture player endurance restored (not a combat event)");}
            }
        }

        long dwell=now-qa651Entered;
        bool groundSurvivor=map=="Bridge" && Environment.GetEnvironmentVariable("QA651_GROUND_SURVIVOR")=="1";
        long downDelay=Environment.GetEnvironmentVariable("QA651_GROUND")=="1"?8500:29000;
        if(groundSurvivor && n.IsHost && !qa651SurvivorDone && dwell>downDelay &&
           l.game.curCine==null && me.life>0)
        {
            qa651SurvivorDone=true;
            me.kill();
            Logger.Information("[QA651] Native host downed fixture={Down}; surviving guest still chooses ordinary placement",_localFakeDead);
        }
        bool phaseDriver=n.IsHost && !_localFakeDead || groundSurvivor && !n.IsHost && IsRemotePlayerDowned(1);
        if(boss!=null && phaseDriver && Environment.GetEnvironmentVariable("QA651_PHASES")=="1" &&
           dwell>=13200 && qa651PlayerSwings<12 && now-qa651CineAt>=3900 &&
           me.life>0 && l.game.curCine==null &&
           (boss.life>boss.maxLife/5 || boss is dc.en.mob.boss.Dooku &&
               dwell>32000 && Environment.GetEnvironmentVariable("QA651_NATIVE_ENTRANCE")=="1"))
        {
            Mob candidate=boss;
            if(map=="Giant")
            {
                // Damage an actually exposed native hand/eye rather than
                // editing the platform boss's phase or invoking any skill.
                candidate=all.Where(m=>m.life>0 && m!=boss && m._targetable)
                    .OrderByDescending(m=>m.GetType().Name=="Eye").ThenBy(m=>Math.Abs(m.cx-me.cx)).FirstOrDefault()??boss;
            }
            qa651PlayerSwings++;qa651CineAt=now;
            int before=candidate.life;
            int damage=Math.Max(1,candidate.maxLife/(map=="Giant"&&candidate!=boss?3:
                map=="Bridge" && Environment.GetEnvironmentVariable("QA651_GROUND")=="1"?10:8));
            if(map=="Bridge" && Environment.GetEnvironmentVariable("QA651_GROUND")=="1")
                me.setPosCase(candidate.cx+(candidate.dir==1?-1:1),candidate.cy,null,null);
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,damage,null,candidate);
            Logger.Information("[QA651] Phase fixture native player hit tick={Hit} target={Type}/{Id} enemyHP={Before}->{After}; no Boss skill forced",
                qa651PlayerSwings,candidate.GetType().Name,MobSync.ApiTryGetSyncId(candidate),before,candidate.life);
        }
        if(now-qa651Entered<sampleMs)return;
        Qa644Write(mark+"-sample-"+qaRole,$"{map}|actorsNative={qa651SeenBattle}|playerPhaseHits={qa651PlayerSwings}|scope={CurrentNativeWorld(l).Summary()}");
        if(!QaSeen(mark+"-sample-host") || !QaSeen(mark+"-sample-guest"))
        {
            if(dwell<sampleMs+10000)return;
        }
        Qa651Next();
    }

    private void Qa651Next()
    {
        qa651Index++;
        qa651Entered=qa651StepStarted=qa651DriveAt=qa651ActAt=qa651CineAt=qa651LastFrame=0;
        qa651PlayerSwings=0;qa651SeenBattle=qa651SurvivorDone=qa651IntroListed=qa651AlternativeSceneTried=false;qa651LastLife=-1;
        qa651ApproachAt=qa651BeastAt=0;qa651SkippedNativeScene=null;qa651NativeExitAttempts.Clear();
        qa651Frames.Clear();qa651Phase.Clear();
    }
    private readonly Dictionary<string,dc.h2d.Interactive> qa651Ui=[];
    private dc.ui.pause.DefaultPause? qa651Menu;
    private int qa651UiStage,qa651StartX,qa651StartY;
    private bool qa651PauseCaptureInstalled,qa651BranchEscReleased;
    private string? qa651PauseFrame;
    private long qa651UiAt,qa651BranchAt,qa651BranchClickAt;
    private ZDoor? qa651BranchDoor;
    private int? qa651BranchOutside;
    private readonly HashSet<int> qa651DoorsAttempted=[];
    private void Qa651UiControl(string key,dc.h2d.Interactive control)
    {
        if(Qa645Scenario=="travel651")qa651Ui[key]=control;
    }

    private bool Qa651Click(string key)
    {
        if(!qa651Ui.TryGetValue(key,out var hit) || hit.getScene() is not {} scene)return false;
        var win=scene.window??dc.hxd.Window.Class.getInstance();
        var p=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null){x=hit.width*0.5,y=hit.height*0.5};
        hit.localToGlobal(p);
        double x=p.x*win.get_width()/Math.Max(1,scene.width),y=p.y*win.get_height()/Math.Max(1,scene.height);
        foreach(var kind in new dc.hxd.EventKind[]{new dc.hxd.EventKind.EMove(),new dc.hxd.EventKind.EPush(),new dc.hxd.EventKind.ERelease()})
        {
            var e=new dc.hxd.Event(kind,Ref<double>.From(ref x),Ref<double>.From(ref y)){button=0};
            win.@event(e);
        }
        Logger.Information("[QA651][UI] Native game-window pointer move/press/release control={Control} x={X:F1},y={Y:F1}; no global cursor",key,x,y);
        return true;
    }

    private bool Qa651Key(int code,bool pressed)
    {
        var win=dc.hxd.Window.Class.getInstance();
        if(win==null)return false;
        var e=new dc.hxd.Event(pressed?new dc.hxd.EventKind.EKeyDown():new dc.hxd.EventKind.EKeyUp(),
            Ref<double>.Null,Ref<double>.Null){keyCode=code};
        win.@event(e);
        Logger.Information("[QA651][UI] Native game-window key event key={Key}, pressed={Pressed}",code,pressed);
        return true;
    }

    [System.Runtime.InteropServices.DllImport("opengl32.dll")]
    private static extern nint wglGetCurrentContext();
    [System.Runtime.InteropServices.DllImport("opengl32.dll")]
    private static extern void glGetIntegerv(uint name,out int value);
    [System.Runtime.InteropServices.DllImport("opengl32.dll")]
    private static extern void glReadPixels(int x,int y,int width,int height,uint format,uint type,nint buf);

    private void Qa651ReadPauseFrame(dc.h3d.Engine eng)
    {
        if(qa651PauseFrame is not {} tag)return;
        qa651PauseFrame=null;
        if(travelMenu is null || eng.driver is not dc.h3d.impl.GlDriver || wglGetCurrentContext()==0 ||
           eng.width is <320 or >4096 || eng.height is <240 or >2400)
        {
            Logger.Information("[QA651][UI] Native backbuffer capture unavailable driver={Driver} dimensions={W}x{H}",eng.driver?.GetType().Name,eng.width,eng.height);
            return;
        }
        try
        {
            // Native game-window framebuffer immediately before engine presentation.
            // No desktop pixels or other windows are ever read.
            glGetIntegerv(0x88ED,out int packBuffer); // GL_PIXEL_PACK_BUFFER_BINDING
            glGetIntegerv(0x8CAA,out int framebuffer); // GL_READ_FRAMEBUFFER_BINDING
            if(packBuffer!=0 || framebuffer!=0)return;
            int stride=checked(eng.width*4);
            var bytes=dc.haxe.io.Bytes.Class.alloc(checked(stride*eng.height));
            if(bytes==null || bytes.b==0)return;
            glReadPixels(0,0,eng.width,eng.height,0x1908,0x1401,bytes.b); // RGBA / UNSIGNED_BYTE
            var a=new byte[stride];var z=new byte[stride];
            int variation=0;
            for(int i=0;i<eng.height/2;i++)
            {
                var low=bytes.b+i*stride;var high=bytes.b+(eng.height-1-i)*stride;
                System.Runtime.InteropServices.Marshal.Copy(low,a,0,stride);
                System.Runtime.InteropServices.Marshal.Copy(high,z,0,stride);
                if(a[0]!=z[0] || a[stride/2]!=z[stride/2])variation++;
                for(int j=3;j<stride;j+=4){a[j]=255;z[j]=255;}
                System.Runtime.InteropServices.Marshal.Copy(a,0,high,stride);
                System.Runtime.InteropServices.Marshal.Copy(z,0,low,stride);
            }
            if(variation<2)return;
            var pa=new dc.hxd.Pixels(eng.width,eng.height,bytes,new dc.hxd.PixelFormat.RGBA(),Ref<int>.Null);
            var png=pa.toPNG(null);
            if(png!=null && png.length>128)
            {
                var data=new byte[png.length];
                System.Runtime.InteropServices.Marshal.Copy(png.b,data,0,data.Length);
                System.IO.File.WriteAllBytes(QaBarrier("651-ui-"+qaRole+"-"+tag)+".png",data);
            }
        }
        catch(Exception e){Logger.Information("[QA651][UI] Native backbuffer capture unavailable: {Error}",e.Message);}
    }

    private void Qa651UiBranchTick(NetNode n,Level l,long now)
    {
        if(Area!="ClockTower")
        {
            if(n.IsHost && !QaSeen("651-ui-branch-warp") && Qa644Ready(false) && CanExecuteDebugWarp(n))
            {QaMark("651-ui-branch-warp");ExecuteDebugWarp("ClockTower");}
            return;
        }
        if(qa651BranchAt==0){qa651BranchAt=now;me.life=me.maxLife=15000;}
        if(!n.IsHost && !l.isSubLevel && !QaSeen("651-ui-branch-outside"))
        {
            if(following!=0 || !TravelReady || IsRemoteKingTransitionActive || now-qa651BranchAt<2200)return;
            QaMark("651-ui-branch-outside");qa651BranchOutside=0;
        }
        if(n.IsHost && !l.isSubLevel && now-qa651BranchAt>3000 && QaSeen("651-ui-branch-outside") &&
           l.game.curCine==null && !IsRecoveryBarrierBlocking(n))
        {
            if(qa651BranchDoor==null)
            {
                qa651BranchDoor=Qa648Entities(l).OfType<ZDoor>().FirstOrDefault(z=>
                    z.destMap!=null && !z.lockZDoor && z.GetType().Name=="ZDoor" && !qa651DoorsAttempted.Contains(z.linkId));
                if(qa651BranchDoor==null)return;
                qa651BranchClickAt=now;me.cancelVelocities();me.setPosCase(qa651BranchDoor.cx,qa651BranchDoor.cy,null,null);
            }
            else if(now-qa651BranchClickAt>500)
            {
                var door=qa651BranchDoor;qa651BranchDoor=null;qa651DoorsAttempted.Add(door.linkId);
                me.cancelVelocities();me.setPosCase(door.cx,door.cy,null,null);
                if(door.canBeActivated(me))
                {
                    door.onActivate(me,false);qa651BranchAt=now;
                    Logger.Information("[QA651][UI] Host only enters open native ClockTower room door at {X},{Y}",door.cx,door.cy);
                }
            }
            return;
        }
        if(n.IsHost && l.isSubLevel && l.game.curCine==null)
        {
            if(!QaSeen("651-ui-branch-inside") && IsNativeTeammateStand(l,me.cx,me.cy,null) && Math.Abs(me.dy)<0.32)
                Qa644Write("651-ui-branch-inside",$"{ComputeCanonicalBranchToken(l)}|{me.cx},{me.cy}");
            if(!QaSeen("651-ui-branch-landed-guest"))return;
            string prepared=System.IO.File.ReadAllText(QaBarrier("651-ui-branch-inside"));
            string result=$"{ComputeCanonicalBranchToken(l)}|{me.cx},{me.cy}";
            if(result!=prepared){QaFail("host moved when only guest used teammate travel");return;}
            Qa644Write("651-ui-branch-host-kept",result);
            QaMark("651-ui-finished-"+qaRole);Logger.Information("[QA6] Complete");return;
        }
        if(n.IsHost || !QaSeen("651-ui-branch-inside"))return;
        if(!l.isSubLevel && qa651BranchOutside==0 &&
           TryGetRemoteLocationBranch(1,out var map,out var branch) && map=="ClockTower" && branch!=0 &&
           locations.TryGetValue(1,out var host) && host.Standing && host.Ready)
        {
            Qa644Write("651-ui-branch-separated",$"still guest outside on branch 0; host is standing in branch {branch}");
            qa651BranchOutside=branch;qa651UiAt=now;
            Qa651Key(27,true);
            return;
        }
        if(!l.isSubLevel && qa651BranchOutside is >0 && qa651UiStage==0 &&
           now-qa651UiAt>440 && travelMenu is {destroyed:false})
        {
            if(!qa651BranchEscReleased){qa651BranchEscReleased=true;Qa651Key(27,false);}
            if(TeammateAvailability(n,1,now,true)!=TeammateTravelState.Ready)
            {
                if(!QaSeen("651-ui-branch-unavailable"))
                    Qa644Write("651-ui-branch-unavailable",TeammateTravelPolicy.Text(TeammateAvailability(n,1,now,true)));
                return;
            }
            qa651UiStage=1;qa651PauseFrame="branch";qa651UiAt=now;return;
        }
        if(!l.isSubLevel && qa651UiStage==1 && now-qa651UiAt>430 && Qa651Click("teammate-1"))
        {qa651UiStage=2;return;}
        if(qa651UiStage==2 && l.isSubLevel && ComputeCanonicalBranchToken(l)==qa651BranchOutside &&
           locations.TryGetValue(1,out var t) && Math.Abs(me.cx-t.X)<=2 && me.cy==t.Y &&
           IsNativeTeammateStand(l,me.cx,me.cy,null) && following==0)
            Qa644Write("651-ui-branch-landed-guest",$"{ComputeCanonicalBranchToken(l)}|{me.cx},{me.cy}; real ESC button and normal door");
        if(QaSeen("651-ui-branch-host-kept") && QaSeen("651-ui-branch-landed-guest"))
        {QaMark("651-ui-finished-"+qaRole);Logger.Information("[QA6] Complete");}
    }

    private void Qa651UiTick(long now)
    {
        if(!qa651PauseCaptureInstalled && Environment.GetEnvironmentVariable("QA651_UI_FRAME")=="1")
        {
            qa651PauseCaptureInstalled=true;
            dc.h3d.Hook_Engine.end+=(orig,eng)=>{Qa651ReadPauseFrame(eng);orig(eng);};
        }
        if(QaSeen("651-ui-finished-"+qaRole) || _net is not {IsAlive:true} n ||
           me?._level is not {destroyed:false} l)return;
        if(Environment.GetEnvironmentVariable("QA651_UI_BRANCH")=="1")
        {Qa651UiBranchTick(n,l,now);return;}
        if(Area!="PrisonStart")return;
        if(qa651UiStage==0 && Qa644Ready(false))
        {
            var room=l.map.getRoomAt(me.cx,me.cy);
            if(room==null)return;
            var stands=Enumerable.Range(2,Math.Max(0,room.wid-4)).Select(dx=>room.x+dx)
                .Where(x=>IsNativeTeammateStand(l,x,me.cy,room.id)).ToArray();
            if(stands.Length<2)
            {
                if(!QaSeen("651-ui-floor-unavailable-"+qaRole))
                {
                    Logger.Information("[QA651][UI] No tested native floor at spawn tile {X},{Y}: dist={Dist}, ground={Ground}, ceil={Ceil}, clear={Clear}",
                        me.cx,me.cy,me.distToGroundCase(),l.map.getGroundY(me.cx,me.cy),l.map.getCeilY(me.cx,me.cy,true,true),l.map.checkCollRect(me.cx,me.cy-1,1,2,false));
                    QaMark("651-ui-floor-unavailable-"+qaRole);
                }
                return;
            }
            qa651StartX=n.IsHost?stands[0]:stands[^1];qa651StartY=me.cy;
            me.setPosCase(qa651StartX,qa651StartY,null,null);
            Qa644Write("651-ui-stand-"+qaRole,$"{qa651StartX},{qa651StartY}");
            qa651UiStage=1;qa651UiAt=now;
            return;
        }
        int mate=n.IsHost?2:1;
        bool first=Environment.GetEnvironmentVariable("QA651_UI_HOST")=="1"?n.IsHost:!n.IsHost;
        if(qa651UiStage==1 && now-qa651UiAt>2250 && QaSeen("651-ui-stand-host") && QaSeen("651-ui-stand-guest"))
        {
            if(first)
            {
                // First try the same native Esc events as an SDL window.
                if(Environment.GetEnvironmentVariable("QA651_UI_KEY")=="1")Qa651Key(27,true);
                else qa651Menu=new dc.ui.pause.DefaultPause();
                qa651UiStage=2;qa651UiAt=now;
            }
            else qa651UiStage=6;
            return;
        }
        if(qa651UiStage==2 && now-qa651UiAt>900)
        {
            if(Environment.GetEnvironmentVariable("QA651_UI_KEY")=="1" && qa651Menu==null)
            {
                Qa651Key(27,false);
                qa651Menu=travelMenu;
                if(qa651Menu==null)
                {
                    Logger.Information("[QA651][UI] Native Escape event did not create pause; using native pause fixture but still testing actual 1 key");
                    qa651Menu=new dc.ui.pause.DefaultPause();
                    qa651UiAt=now;return;
                }
                Qa644Write("651-ui-escaped-"+qaRole,"native ESC opened native menu");
            }
            if(!QaSeen("651-ui-layout-"+qaRole))
            {
                QaMark("651-ui-layout-"+qaRole);qa651PauseFrame="closed";qa651UiAt=now;return;
            }
            if(TeammateAvailability(n,mate,now,true)!=TeammateTravelState.Ready)
            {
                if(!QaSeen("651-ui-blocked-"+qaRole))
                    Qa644Write("651-ui-blocked-"+qaRole,TeammateTravelPolicy.Text(TeammateAvailability(n,mate,now,true)));
                return;
            }
            if(Environment.GetEnvironmentVariable("QA651_UI_KEY")=="1")
                Qa651Key(49,true);
            else if(!Qa651Click("teammate-"+mate))return;
            qa651UiStage=3;qa651UiAt=now;
        }
        if(qa651UiStage==3 && now-qa651UiAt>150)
        {
            if(Environment.GetEnvironmentVariable("QA651_UI_KEY")=="1")Qa651Key(49,false);
            qa651UiStage=4;
        }
        if(qa651UiStage==4 && (Math.Abs(me.cx-qa651StartX)>1 || Math.Abs(me.cy-qa651StartY)>1))
        {
            if(!IsNativeTeammateStand(l,me.cx,me.cy,null))return;
            var target=locations.GetValueOrDefault(mate);
            if(target==null || Math.Abs(me.cx-target.X)>2 || me.cy!=target.Y)return;
            Qa644Write("651-ui-travel-"+qaRole,$"native game input; tile {qa651StartX},{qa651StartY} -> {me.cx},{me.cy}; landed on verified native floor");
            qa651UiStage=6;
        }
        if(qa651UiStage==6)
        {
            if(!QaSeen("651-ui-travel-"+(first?qaRole:n.IsHost?"guest":"host")))return;
            if(!first && (me.cx!=qa651StartX || me.cy!=qa651StartY)){QaFail("selected teammate was moved");return;}
            if(!n.IsHost)
            {QaMark("651-ui-finished-"+qaRole);Logger.Information("[QA6] Complete");return;}
            qa651Menu=new dc.ui.pause.DefaultPause();
            qa651UiStage=7;qa651UiAt=now;
        }
        if(qa651UiStage==7 && now-qa651UiAt>900 && Qa651Click("debug-toggle"))
        {qa651UiStage=8;qa651UiAt=now;return;}
        if(qa651UiStage==8 && debugPanelExpanded && now-qa651UiAt>400)
        {
            if(!QaSeen("651-ui-drawer-"+qaRole))
            {QaMark("651-ui-drawer-"+qaRole);qa651PauseFrame="debug";qa651UiAt=now;return;}
            if(Qa651Click("debug-select")){qa651UiStage=9;qa651UiAt=now;return;}
        }
        if(qa651UiStage==9 && debugConfirmMap!=null && now-qa651UiAt>400)
        {
            if(!QaSeen("651-ui-confirm-shot-"+qaRole))
            {QaMark("651-ui-confirm-shot-"+qaRole);qa651PauseFrame="debug-confirm";qa651UiAt=now;return;}
            if(Qa651Click("debug-cancel")){qa651UiStage=10;qa651UiAt=now;return;}
        }
        if(qa651UiStage==10 && debugConfirmMap==null && Area=="PrisonStart")
        {
            Qa644Write("651-ui-debug-"+qaRole,"actual host Debug pointer toggle, selection and cancel; no LevelTransition");
            if(qa651Menu!=null)qa651Menu.shouldClose=true;
            QaMark("651-ui-finished-"+qaRole);Logger.Information("[QA6] Complete");
        }
    }

    private string QaHhAudit => Environment.GetEnvironmentVariable("QA_HH_AUDIT") ?? "";
    private readonly Dictionary<nint,(string Skill,long At)> hhLastSkill=[];
    private readonly Dictionary<string,int> hhHitShots=[];
    private readonly HashSet<string> hhMarked=[];
    private int hhStage,hhAngerCalls,hhAngerPassed,hhSwings,hhUgIndex,hhBeat,hhOutsideCount,hhDoorIdx;
    private long hhStarted,hhAt,hhLogAt,hhActAt,hhPhaseAt,hhShotAt,hhMoveAt,hhDoorAt;
    private (int X,int Y) hhHostSpawn=(-1,-1);
    private bool hhHostMoved,hhDone,hhHostKilled,hhCineSkipped,hhAltTried,hhIntroTriggered;
    private readonly List<(string Kind,int Id,int X,int Y)> hhUgTargets=[];
    private int hhEliteId;
    private string hhEliteMap="";

    private void HhNoteMobSkill(Mob m,string skill)
    {
        if(string.IsNullOrEmpty(QaHhAudit) || m==null || string.IsNullOrEmpty(skill))return;
        var ptr=((HaxeProxyBase)m).HashlinkPointer;
        if(ptr!=0)hhLastSkill[ptr]=(skill,Environment.TickCount64);
    }

    private string HhGuessSkill(dc.Entity? src,dc.Entity? carrier)
    {
        long now=Environment.TickCount64;
        foreach(var e in new[]{src,carrier,me?._level?.boss})
        {
            if(e is Mob m)
            {
                var ptr=((HaxeProxyBase)m).HashlinkPointer;
                if(ptr!=0 && hhLastSkill.TryGetValue(ptr,out var s) && now-s.At<4500)return s.Skill;
                try
                {
                    foreach(var k in new[]{"action","curAction","currentAction"})
                        if(m.GetType().GetProperty(k)?.GetValue(m) is {} val && !string.IsNullOrEmpty(val.ToString()))
                            return val.ToString()!;
                }
                catch { }
            }
        }
        return "-";
    }

    private void HhEnqueueShot(string tag,long delayMs=0)
    {
        if(qa651Frames.Count>=80 || string.IsNullOrEmpty(Area))return;
        long t=Environment.TickCount64+delayMs;
        qa651Frames.Enqueue(new(Area,Qa651Tag(tag),t,t+1800));
    }

    private void HhRecordHeroDamage(Hero h,dc.tool.atk.AttackData a,int before)
    {
        if(string.IsNullOrEmpty(QaHhAudit))return;
        int dmg=Math.Max(0,before-h.life);
        string src=a.source?.GetType().Name??"-";
        string carrier=a.carrier?.GetType().Name??"-";
        string skill=HhGuessSkill(a.source,a.carrier);
        long now=Environment.TickCount64;
        Logger.Information("[HH-DMG] role={Role} map={Map} src={Src} carrier={Carrier} skill={Skill} at={T} HP={Before}->{After} dmg={Dmg} hero={HX},{HY}",
            qaRole,Area,src,carrier,skill,now,before,h.life,dmg,h.cx,h.cy);
        if(qaRole=="guest" && dmg>0)
        {
            string key=$"{Area}-{src}-{carrier}-{skill}";
            int n=hhHitShots.GetValueOrDefault(key);
            if(n<2)
            {
                hhHitShots[key]=n+1;
                HhEnqueueShot($"dmg-{Area}-{src}-{carrier}-{skill}-{n}",0);
            }
        }
    }

    private void InstallHhAuditWitness()
    {
        if(string.IsNullOrEmpty(QaHhAudit))return;
        dc.tool.atk.Hook__AttackUtils.hit+=(orig,attack,victim)=>
        {
            if(victim!=me || attack==null){orig(attack,victim);return;}
            int before=victim.life;
            orig(attack,victim);
            int dmg=Math.Max(0,before-victim.life);
            string src=attack.source?.GetType().Name??"-";
            string carrier=attack.carrier?.GetType().Name??"-";
            string skill=HhGuessSkill(attack.source,attack.carrier);
            long now=Environment.TickCount64;
            Logger.Information("[HH-HIT] role={Role} map={Map} src={Src} carrier={Carrier} skill={Skill} at={T} HP={Before}->{After} dmg={Dmg} hero={HX},{HY}",
                qaRole,Area,src,carrier,skill,now,before,victim.life,dmg,victim.cx,victim.cy);
            if(qaRole=="guest" && dmg>0)
            {
                string key=$"hit-{Area}-{src}-{carrier}-{skill}";
                int n=hhHitShots.GetValueOrDefault(key);
                if(n<2)
                {
                    hhHitShots[key]=n+1;
                    HhEnqueueShot($"hit-{Area}-{src}-{carrier}-{skill}-{n}",0);
                }
            }
        };
        if(QaHhAudit.StartsWith("elite",StringComparison.Ordinal))
        {
            Hook_Mob.eliteAnger+=(orig,self,enableBump)=>
            {
                hhAngerCalls++;
                double sx0=self.sprScaleX,sy0=self.sprScaleY;
                bool a34Before=self.hasAffect(34),a8Before=self.hasAffect(8);
                orig(self,enableBump);
                bool grew=self.sprScaleX>sx0+0.01 || self.sprScaleY>sy0+0.01;
                if(grew)hhAngerPassed++;
                Logger.Information("[HH-ELITE] ANGER_HOOK role={Role} calls={Calls} grew={Grew} passed={Passed} type={Type} id={Id} hp={Hp}/{Max} scale={SX0:F3},{SY0:F3}->{SX1:F3},{SY1:F3} aff34={A34B}->{A34A} aff8={A8B}->{A8A}",
                    qaRole,hhAngerCalls,grew,hhAngerPassed,self.GetType().Name,MobSync.ApiTryGetSyncId(self),self.life,self.maxLife,sx0,sy0,self.sprScaleX,self.sprScaleY,a34Before,self.hasAffect(34),a8Before,self.hasAffect(8));
                if(qaRole=="guest" && hhAngerCalls<=3)HhEnqueueShot($"elite-anger-{hhAngerCalls}",60);
            };
        }
        if(QaHhAudit=="underground")
        {
            Hook_Mob.canBeRevealedBy+=(orig,self,h)=>
            {
                bool r=orig(self,h);
                if(r)Logger.Information("[HH-UG] canBeRevealedBy=true role={Role} mob={Type}#{Id} hero={HX},{HY} mobPos={MX},{MY}",
                    qaRole,self.GetType().Name,MobSync.ApiTryGetSyncId(self),h?.cx,h?.cy,self.cx,self.cy);
                return r;
            };
            Hook_Mob.onDetectRevealer+=(orig,self,h)=>
            {
                Logger.Information("[HH-UG] onDetectRevealer role={Role} mob={Type}#{Id} hero={HX},{HY} mobPos={MX},{MY}",
                    qaRole,self.GetType().Name,MobSync.ApiTryGetSyncId(self),h?.cx,h?.cy,self.cx,self.cy);
                orig(self,h);
            };
            Hook_Mob.reveal+=(orig,self)=>
            {
                Logger.Information("[HH-UG] Mob.reveal role={Role} mob={Type}#{Id} hiddenBefore={H} pos={MX},{MY}",
                    qaRole,self.GetType().Name,MobSync.ApiTryGetSyncId(self),self.hidden,self.cx,self.cy);
                orig(self);
            };
            dc.en.mob.Hook_Scorpio.reveal+=(orig,self)=>
            {
                Logger.Information("[HH-UG] Scorpio.reveal role={Role} id={Id} hiddenBefore={H} pos={MX},{MY}",
                    qaRole,MobSync.ApiTryGetSyncId(self),self.hidden,self.cx,self.cy);
                orig(self);
            };
            dc.en.mob.Hook_WormZombie.reveal+=(orig,self)=>
            {
                Logger.Information("[HH-UG] WormZombie.reveal role={Role} id={Id} hiddenBefore={H} pos={MX},{MY}",
                    qaRole,MobSync.ApiTryGetSyncId(self),self.hidden,self.cx,self.cy);
                orig(self);
            };
            dc.en.mob.Hook_SewerTtcl.fixedUpdate+=(orig,self)=>
            {
                bool was=self.isInGround;
                orig(self);
                if(was && !self.destroyed && !self.isInGround)
                    Logger.Information("[HH-UG] SewerTtcl.emerged role={Role} id={Id} pos={MX},{MY} target={Tgt}",
                        qaRole,MobSync.ApiTryGetSyncId(self),self.cx,self.cy,self.aTarget?.GetType().Name??"-");
            };
        }
    }

    private void HhAuditTick(long now)
    {
        if(hhDone || QaSeen("hh-done-"+qaRole))return;
        if(_net is not {IsAlive:true} n || !LobbySession._inActualRun || me?._level is not {destroyed:false} l || me.destroyed)return;
        if(dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false} popup){popup.close();return;}
        if(QaHhAudit=="elite"){HhAuditEliteBranch(now,n,l);return;}
        if(QaHhAudit=="elite_same"){HhAuditEliteSame(now,n,l);return;}
        if(QaHhAudit=="underground"){HhAuditUnderground(now,n,l);return;}
        if(QaHhAudit=="boss"){HhAuditBoss(now,n,l);return;}
        if(QaHhAudit=="throne_barrier"){HhAuditThroneBarrier(now,n,l);return;}
        if(QaHhAudit=="cross_space" && Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")=="trade"){HhTrade(now,n,l);return;}
        if(QaHhAudit=="cross_space" && Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")=="win"){HhWin(now,n,l);return;}
        if(QaHhAudit=="cross_space" && Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")=="shop"){HhShop(now,n,l);return;}
        if(QaHhAudit=="cross_space" && Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")=="cells"){HhCells(now,n,l);return;}
        if(QaHhAudit=="cross_space" && qa651Maps.FirstOrDefault()=="PrisonStart"){HhItems(now,n,l);return;}
        if(QaHhAudit=="cross_space"){HhAuditCrossSpace(now,n,l);return;}
    }

    private void HhTrade(long now,NetNode n,Level l)
    {
        string own=n.IsHost?"StartSword":"DualBow",other=n.IsHost?"DualBow":"StartSword";
        if(hhItemsStage==0)
        {
            if(!Qa644Ready(false) || !CanTradeLocal(n))return;
            var meta=l.game.user.itemMeta;
            meta.unlockItem("BackpackUnlock".AsHaxeString());
            var bag=me.inventory;
            foreach(var id in new[]{"Talisman1","P_SpeedBuff"})
            {
                var native=dc.tool.InventItem.Class.fromItem(id.AsHaxeString(),null);
                if(native?._itemData==null)continue;
                native.setItemLevel(1);
                bag.items.pushDyn(native);
            }
            var orig=CapturePersonalRun()!;
            var kit=orig with {Cells=n.IsHost?5:23,Gear=[
                new("StartShield",1,0,false,[]),new("RootTrap",1,0,false,[]),new(own,1,2,true,[])]};
            var success=RestorePersonalRun(kit);
            Logger.Information("[HH-TRADE] restored={R} packSlot={Slot} pack={Pack} perk={Perk} tal={Tal} items={G}",
                success,bag.hasBackpackSlot(),Kind(bag.getBackpackWeapon()),bag.hasPerk(),bag.hasTalisman(),string.Join(",",CapturePersonalRun()!.Gear.Select(g=>g.Id)));
            if(!success){QaFail("failed to restore original backpack");return;}
            personalNextSend=0;
            hhItemsStage++;hhAt=now;QaMark("hh-ready-"+qaRole);
        }
        if(!QaSeen("hh-ready-host") || !QaSeen("hh-ready-guest") || now-hhAt<2300)return;
        var run=CapturePersonalRun()!;
        if(now-hhLogAt>=1800)
        {
            hhLogAt=now;
            Logger.Information("[HH-TRADE] stage={Stage} can={Can} phase={Phase} mark={Mark}",hhItemsStage,CanTradeLocal(n),tradeUi?.Phase,run.TradeMark);
        }
        if(hhItemsStage==1 && (n.IsHost || tradeUi?.Phase=="invite"))
        {
            hhItemsStage++;
            var token=GearToken(run.Gear.First(g=>g.Id==own));
            if(n.IsHost)
            {
                if(personalPeers.TryGetValue(2,out var peer))
                {
                    bool shared=peer.Key==LobbySession.GetRoomPersonalKey(personalRoomWorld);
                    // Both isolated processes can inherit a single installation id.
                    if(shared)LobbySession._playerId=Guid.NewGuid().ToString("N");
                    var gear=personalProfiles.GetValueOrDefault(peer.Key)?.Gear.FirstOrDefault(g=>g.Backpack);
                    Logger.Information("[HH-TRADE] sharedInstallation={Shared} peerOffer={Peer} hostOffer={Host}",
                        shared,gear!=null && GetTradeOffer(n,2,GearToken(gear))!=null,GetTradeOffer(n,1,token)!=null);
                }
                TradeRequest(n,"start","2",token);
            }
            else TradeRequest(n,"join",tradeUi!.Id,token);
        }
        if(tradeUi is {Phase:"confirm"} show && tradeSealId!=show.Id)
        {
            tradeSealId=show.Id;tradeLocalSealUntil=now+30000;
            TradeRequest(n,"accept",show.Id,show.Hash,GearHash(run.Gear));
        }
        if(run.TradeMark==null || hhItemsStage<2)return;
        if(hhItemsStage==2)
        {
            var bag=me.inventory;
            Logger.Information("[HH-TRADE] post pack={Pack} perk={Perk} tal={Tal} wallet={Cells} hud={Hud}",
                Kind(bag.getBackpackWeapon()),bag.hasPerk(),bag.hasTalisman(),me.cells,dc.ui.HUD.Class.ME?.skillBackpack!=null);
            if(Kind(bag.getBackpackWeapon())!=other || !bag.hasPerk() || !bag.hasTalisman() ||
                me.cells!=(n.IsHost?5:23) || run.Gear.Length!=3){QaFail("bad trade result");return;}
            var hud=dc.ui.HUD.Class.ME;
            var weapon=hud?.skillWeapons.getDyn(0) as dc.ui.hud.Skill;
            var power=hud?.skillPowers.getDyn(0) as dc.ui.hud.Skill;
            var pack=hud?.skillBackpack;
            Logger.Information("[HH-TRADE] rendered slots weapon={Weapon} skill={Power} backpack={Pack} icons={Icons}",
                Kind(weapon?.ii),Kind(power?.ii),Kind(pack?.ii),weapon?.icon?.tile!=null && power?.icon?.tile!=null && pack?.icon?.tile!=null);
            if(Kind(weapon?.ii)!="StartShield" || Kind(power?.ii)!="RootTrap" || Kind(pack?.ii)!=other)
            {QaFail("wrong native HUD item");return;}
            qa651Frames.Enqueue(new(Area,"trade",now+200,now+1700));
            hhDoorAt=now+2300;hhItemsStage++;
        }
        if(now>=hhDoorAt)HhFinish("backpack "+other);
    }

    private int hhPreviousRun;
    private void HhWin(long now,NetNode n,Level l)
    {
        if(!Qa644Ready(false) || Area!="PrisonStart")return;
        var grid=CurrentNativeWorld(l);
        if(hhItemsStage==0)
        {
            hhPreviousRun=grid.Run;
            hhCellSerial=n.IsHost?n.NativeWorldRecipeHighWater:localWorldRecipe?.Recipe.Serial??0;
            QaMark("win-ready-"+qaRole);hhItemsStage++;hhAt=now;
        }
        if(hhItemsStage==1 && QaSeen("win-ready-host") && QaSeen("win-ready-guest") && now-hhAt>(n.IsHost?2400:800))
        {
            hhItemsStage++;
            Logger.Information("[HH-WIN] end {Grid} serial={Serial}",grid.Summary(),hhCellSerial);
            l.game.user.endMainGame();
            dc.Main.Class.ME.launchGame(new dc.LaunchMode.NewGame(false,false),true,0.2);
            return;
        }
        if(hhItemsStage==2 && grid.Run>0 && grid.Run!=hhPreviousRun &&
            (n.IsHost?n.NativeWorldRecipeHighWater:localWorldRecipe?.Recipe.Serial??0)>hhCellSerial)
        {
            QaMark("win-return-"+qaRole);hhItemsStage++;
            Logger.Information("[HH-WIN] returned {Grid}",grid.Summary());
        }
        if(hhItemsStage==3 && QaSeen("win-return-host") && QaSeen("win-return-guest"))HhFinish(grid.Summary());
    }

    private void HhShop(long now,NetNode n,Level l)
    {
        if(Area!="T_Courtyard")
        {
            if(n.IsHost && hhActAt==0 && Qa644Ready(false) && CanExecuteDebugWarp(n))
            {hhActAt=now;ExecuteDebugWarp("T_Courtyard");}
            return;
        }
        var meta=l.game.user.itemMeta;
        var npc=Qa648Entities(l).OfType<dc.en.inter.npc.CollectorPanelNpc>().FirstOrDefault(x=>!x.destroyed);
        if(npc==null)return;
        if(hhItemsStage==0)
        {
            if(!Qa644Ready(false))return;
            me.cells=n.IsHost?5:23;me.hudSetCells(me.cells);
            me.setPosCase(npc.cx,npc.cy,null,null);npc.onGreet(me);
            if(n.IsHost)MarkSharedResourcesChanged();
            hhStarted=now;hhItemsStage++;
            QaMark("shop-"+qaRole);
            Logger.Information("[HH-SHOP] greet cells={C}",me.cells);
            return;
        }
        if(!QaSeen("shop-host") || !QaSeen("shop-guest") || now-hhStarted<1600)return;
        var row=meta.getItemProgress("Flask1".AsHaxeString());
        if(now-hhLogAt>=1200)
        {
            hhLogAt=now;
            Logger.Information("[HH-SHOP] cells={C} flask={F} panel={P} can={Can} serial={Serial}",me.cells,row?.investedCells,UsingCollector,npc.canBeActivated(me),pendingShopInvest?.Id);
        }
        if(!n.IsHost && hhItemsStage==1)
        {
            if(!UsingCollector){OpenLocalCollector(npc,me);return;}
            if(panel?.metaList?.isBatchProcessingDone!=true)return;
            if(hhAt==0){hhAt=now;return;}
            if(now-hhAt<1500)return;
            if(me.cells!=23){QaFail("guest overwritten");return;}
            var id=SelectedProject(panel);
            Logger.Information("[HH-SHOP] id={Id} result={Res}",id,panel.tryInvest());
            hhItemsStage++;hhAt=now;
            HhEnqueueShot("shop",1100);
        }
        if(n.IsHost && QaSeen("hh-shop-spent"))
        {
            if(me.cells!=5 || row?.investedCells!=1){QaFail("host progress or wallet");return;}
            HhFinish("host wallet=5 flask=1");
        }
        if(!n.IsHost && hhItemsStage==2 && now-hhAt>=2000 && me.cells==22 && row?.investedCells==1)
        {
            QaMark("hh-shop-spent");HhFinish("guest wallet=22 flask=1");
        }
    }

    private long hhCellSerial;
    private void HhCells(long now,NetNode n,Level l)
    {
        if(!Qa644Ready(false) || Area!="PrisonStart" || l.game.curCine!=null)return;
        var user=l.game.user;
        long serial=n.IsHost?n.NativeWorldRecipeHighWater:localWorldRecipe?.Recipe.Serial??0;
        int bc=user.br_numActivated();
        if(hhItemsStage is 0 or 2 or 4)
        {
            if(serial<=hhCellSerial || bc!=(hhItemsStage==2?1:0))return;
            hhCellSerial=serial;
            Logger.Information("[HH-BC] stage={Stage} cells={Cells} serial={Serial} layout={Layout}",hhItemsStage,bc,serial,CurrentNativeWorld(l).Summary());
            QaMark("cells-"+hhItemsStage+"-"+qaRole);
            hhItemsStage++;hhStarted=now;
            return;
        }
        if(now-hhStarted<1600 || !QaSeen("cells-"+(hhItemsStage-1)+"-"+(n.IsHost?"guest":"host")))return;
        if(hhItemsStage==5){HhFinish("0-1-0");return;}
        hhItemsStage++;
        if(!n.IsHost)return;
        int target=hhItemsStage==2?1:0;
        if(target==1)user.itemMeta.addPermanentItem("BossRune1".AsHaxeString());
        var tube=Enumerable.Range(0,l.entities.length).Select(i=>l.entities.getDyn(i)).OfType<dc.en.inter.SwitchBossRune>().FirstOrDefault();
        Logger.Information("[HH-BC] switching {Target} tube={Tube}",target,tube!=null);
        if(tube!=null)
        {
            me.setPosCase(tube.cx,tube.cy,null,null);
            tube.onActivate(me,false);tube.updateCells(true);
            user.br_setActivated(target);tube.close();return;
        }
        user.br_setActivated(target);
        GameDataSync.SendBossRune(user,n);
        PrepareAndDisposeRemoteKingsForBossCellReload("qa");
        var reload=dc.cine.LevelTransition.Class.reloadAfterBossRuneModif;
        _=reload("PrisonStart".AsHaxeString(),0,0);
    }

    private Active? hhTestDevice;
    private int hhItemsStage;
    private void HhItems(long now,NetNode n,Level l)
    {
        if(hhItemsStage==0)
        {
            if(!Qa644Ready(false) || actorEpoch<=0 || Area!="PrisonStart")return;
            hhItemsStage=1;
            hhStarted=now;
            me.cells=n.IsHost?5:23;
            me.hudSetCells(me.cells);
            var kind=n.IsHost?"HorizontalTurret":"RootTrap";
            var gear=dc.tool.InventItem.Class.fromItem(kind.AsHaxeString(),null);
            if(gear?._itemData==null){QaFail("Missing "+kind);return;}
            var cx=me.cx+(n.IsHost?3:-3);
            hhTestDevice=n.IsHost?new dc.en.active.HorizontalTurret(me,cx,me.cy,gear):new dc.en.active.RootTrap(me,cx,me.cy,gear);
            hhTestDevice.init();
            QaMark("items-"+qaRole);
            Logger.Information("[HH-ITEMS] spawn {Kind} {X},{Y} hero={HX} scope={Scope}",kind,cx,me.cy,me.cx,CurrentWorldScope);
        }
        if(!QaSeen("items-host") || !QaSeen("items-guest"))return;
        if(hhItemsStage==1 && now-hhStarted>2300)
        {
            foreach(var (obj,dev) in devices)
                Logger.Information("[HH-ITEMS] local {Kind} wire={Wire} visible={Visible} alpha={Alpha} icon={Icon} last={Last}",
                    obj.GetType().Name,CaptureVisual(dev.Id,dev.Icon,obj).Wire,obj.spr?.visible,obj.spr?.alpha,dev.Icon,dev.Last?.Wire);
            foreach(var v in displays.Values.Where(v=>v.State.Id>0))
                Logger.Information("[HH-ITEMS] remote {State} parent={Parent} alpha={Alpha} visible={Visible} type={Type}",v.State.Wire,
                    SameNativeProxy(v.Image?.parent,l.scroller),v.Image?.alpha,v.Image?.visible,v.Image?.GetType().Name);
            var profile=CapturePersonalRun();
            var restored=profile!=null && RestorePersonalRun(profile);
            var art=displays.Values.Where(x=>x.State.Id>0 && x.Image!=null).Select(x=>$"{x.State.Group}/{x.Layer}/{x.State.PivotX},{x.State.PivotY}@{x.State.X},{x.State.Y}");
            Logger.Information("[HH-ITEMS] restore={Restore} cells={Cells} views={Views}",restored,me.cells,string.Join(";",art));
            qa651Frames.Enqueue(new(Area,"items",now+80,now+1700));
            hhItemsStage=2;
        }
        if(hhItemsStage==2 && now-hhStarted>5000)
        {
            hhTestDevice?.destroy();
            hhItemsStage=3;
        }
        if(hhItemsStage==3 && now-hhStarted>7500)
        {
            Logger.Information("[HH-ITEMS] cleanup cells={Cells} remaining={Count}",me.cells,displays.Values.Count(x=>x.State.Id>0));
            qa654BeforeTiers=CapturePersonalRun()?.Tiers;
            qa654Scroll=Qa654Drop(l,"AnyUp",me.cx+(n.IsHost?2:-7),me.cy);
            if(n.IsHost)qa654Key=Qa654Drop(l,Qa654Key,me.cx+1,me.cy);
            hhItemsStage=4;
            hhActAt=now+2600;
        }
        if(hhItemsStage==4 && now>=hhActAt)
        {
            if(!n.IsHost && qa654Scroll is {destroyed:false} drop && choice==null)
            {
                Logger.Information("[HH-ITEMS] activate scroll at {X} hero={Hero} tokens={Tokens}",drop.cx,me.cx,replicaDrops.Count);
                me.setPosCase(drop.cx,drop.cy,null,null);
                drop.onActivate(me,false);hhActAt=now+750;
            }
            if(choice!=null && ticket>0 && !voted)
            {
                Logger.Information("[HH-ITEMS] select kind={Kind} ticket={Id}",Kind(choice.ii),ticket);
                choice.curTierId=0;
                choice.validate();
            }
            if(worldPickups.InScope(CurrentWorldScope).Any(r=>r.Type=="scroll"))
            {hhItemsStage=5;hhActAt=now+1200;}
        }
        if(hhItemsStage==5 && now>=hhActAt)
        {
            if(!n.IsHost && Qa654KeyStock()==0)
            {
                var key=Qa648Entities(l).OfType<ItemDrop>().FirstOrDefault(k=>!k.destroyed && Kind(k.item)==Qa654Key);
                if(key==null)return;
                me.setPosCase(key.cx,key.cy,null,null);
                key.onActivate(me,false);hhActAt=now+700;return;
            }
            if(Qa654KeyStock()!=1)return;
            var stats=CapturePersonalRun()?.Tiers;
            Logger.Information("[HH-ITEMS] scroll before={Before} after={After} destroyed={Destroyed} keys={Keys}",qa654BeforeTiers,stats,qa654Scroll?.destroyed,Qa654KeyStock());
            if(stats==null || qa654BeforeTiers==null || stats.Brutality+stats.Survival+stats.Tactics!=qa654BeforeTiers.Brutality+qa654BeforeTiers.Survival+qa654BeforeTiers.Tactics+1 || qa654Scroll?.destroyed!=true)
            {QaFail("dynamic scroll did not settle");return;}
            HhFinish($"cells={me.cells} scroll=1 key=1");
        }
    }

    private bool HhLootAxe=>Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")=="lootaxe";
    private bool hhAxeCreated;
    private void HhSpawnAxe(Level side)
    {
        if(hhAxeCreated || !side.isSubLevel || Qa648Entities(side).OfType<ZDoor>().FirstOrDefault(z=>!z.destroyed) is not {} door)return;
        hhAxeCreated=true;
        int tier=1;
        int x=door.cx+3;
        if(!IsNativeTeammateStand(side,x,door.cy,side.map.getRoomAt(door.cx,door.cy)?.id))x=door.cx;
        var m=Mob.Class.create("AxeStatue".AsHaxeString(),side,x,door.cy,1,Ref<int>.From(ref tier));
        if(HhLootAxe && _net?.IsHost==true)
        {
            m.addToLoot(new LootType.InvItem(dc.tool.InventItem.Class.fromItem("AnyUp".AsHaxeString(),null)),Ref<bool>.Null);
            Logger.Information("[HH-AXE] Host loot={Loot} important={Star}",m.loots?.length,m.hasImportantLoot());
        }
        Logger.Information("[HH-AXE] spawned={M} pos={X},{Y} side={Side}",m?.GetType().Name,x,door.cy,CurrentNativeWorld(side).Summary());
    }

    private int hhCsTargetId,hhCsGuestHits,hhCsGuestKills,hhCsInitialHp;
    private double hhCsOriginX,hhCsOriginY;
    private bool hhCsKitedTested;
    private void HhAuditCrossSpace(long now,NetNode n,Level l)
    {
        string targetMap=qa651Maps.Length>0?qa651Maps[0]:"PrisonCourtyard";
        bool axe=targetMap=="Tumulus" && (HhLootAxe || Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")=="axe");
        bool temple=targetMap=="Tumulus" && Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")=="temple";
        if(temple && Area!=targetMap && !QaSeen("hh-sword"))
        {
            if(!n.IsHost && Qa644Ready(false))
            {
                l.game.user.itemMeta.itemProgress.pushDyn(new dc.tool.ItemProgress("FlyingSword".AsHaxeString()));
                Logger.Information("[HH-T] Guest revealed FlyingSword");
                QaMark("hh-sword");
            }
            return;
        }
        if(Area!=targetMap)
        {
            if(n.IsHost && hhActAt==0 && Qa644Ready(false) && CanExecuteDebugWarp(n))
            {hhActAt=now;ExecuteDebugWarp(targetMap);}
            return;
        }
        if(hhStarted==0)
        {
            if(!Qa644Ready(false))return;
            hhStarted=now;hhAt=now;hhLogAt=now;hhDoorAt=now+400;
            me.maxLife=me.life=15000;
            hhHostSpawn=(me.cx,me.cy);
            Logger.Information("[HH-CS] arrived map={Map} role={Role} pos={X},{Y} sub={Sub}",targetMap,qaRole,me.cx,me.cy,l.isSubLevel);
            QaMark("hh-cs-ready-"+qaRole);
        }
        if(!QaSeen("hh-cs-ready-host") || !QaSeen("hh-cs-ready-guest"))return;
        if(n.IsHost)
        {
            if(me.cx!=hhHostSpawn.X || me.cy!=hhHostSpawn.Y)hhHostMoved=true;
            if(TryGetHostResidentCombatBranch(n,2,out var side,out var w,out int gx,out int gy,requireReady:false))
            {
                if(axe)HhSpawnAxe(side);
                var hostMobs=Qa648Entities(side).OfType<Mob>().Where(m=>!m.destroyed && m.life>0 && m.maxLife>0).ToArray();
                if(now-hhLogAt>=600)
                {
                    hhLogAt=now;
                    string sample=string.Join(";",hostMobs.Take(4).Select(m=>$"{m.GetType().Name}({m.life}/{m.maxLife},e={m.elite},a33={m.hasAffect(33)})"));
                    Logger.Information("[HH-CS] HOST_OBS t={T} branch={B} live={Cnt} hostPos={HX},{HY} moved={M} guest={GX},{GY} mobs=[{S}]",
                        now-hhStarted,w.Branch,hostMobs.Length,me.cx,me.cy,hhHostMoved,gx,gy,sample);
                }
            }
            if(QaSeen("hh-cs-guest-done") || now-hhStarted>=55000)
                HhFinish($"hostMoved={hhHostMoved}");
            return;
        }
        if(temple && hhItemsStage<4)
        {
            if(now<hhDoorAt)return;
            if(hhItemsStage==0)
            {
                me.onFatalFallStart(Ref<double>.Null);
                Logger.Information("[HH-T] Pre-down falling={Flag}",me.cd.fastCheck.exists(Falling));
                EnterLocalFakeDeath(me,n);hhDoorAt=now+1200;
            }
            else if(hhItemsStage==1)
            {
                ReviveLocalPlayer(n);hhDoorAt=now+3300;
                Logger.Information("[HH-T] Revived falling={Flag}",me.cd.fastCheck.exists(Falling));
            }
            else if(hhItemsStage==2)
            {
                me.life=me.maxLife=15000;
                me.lastStablePt=new dc.tool.CPoint(me.cx,me.cy);
                me.onFatalFallStart(Ref<double>.Null);
                Logger.Information("[HH-T] Falling={Flag} hp={Life} at={X},{Y}",me.cd.fastCheck.exists(Falling),me.life,me.cx,me.cy);
                me.setPosCase(me.cx,l.map.hei+8,null,null);
                hhDoorAt=now+2900;
            }
            else
            {
                Logger.Information("[HH-T] Respawn falling={Flag} hp={Life}/{Max} at={X},{Y} height={Height}",me.cd.fastCheck.exists(Falling),me.life,me.maxLife,me.cx,me.cy,l.map.hei);
                if(me.life>=me.maxLife || me.cy>=l.map.hei || me.cd.fastCheck.exists(Falling)){QaFail("No fall recovery");return;}
            }
            hhItemsStage++;return;
        }
        me.maxLife=15000;if(me.life>0 && me.life<5000)me.life=15000;
        if(!temple && !l.isSubLevel)
        {
            if(now<hhDoorAt || !TravelReady || IsRemoteKingTransitionActive)return;
            var doors=Qa648Entities(l).OfType<ZDoor>().Where(z=>!z.destroyed && !z.lockZDoor && z.destMap!=null)
                .OrderByDescending(z=>{
                    var subs=l.game?.subLevels;
                    if(subs!=null)
                    {
                        for(int i=0;i<subs.length;i++)
                        {
                            if(subs.getDyn(i) is Level sub && !sub.destroyed && sub.map==z.destMap)
                                return Qa648Entities(sub).OfType<Mob>().Count(m=>!m.destroyed && m.life>0 && m.maxLife>0);
                        }
                    }
                    return 0;
                }).ToArray();
            if(doors.Length==0){if(now-hhStarted>15000){QaMark("hh-cs-guest-done");HhFinish("noZDoor");}return;}
            var door=doors[hhDoorIdx%doors.Length];
            me.cancelVelocities();me.setPosCase(door.cx,door.cy,null,null);
            if(door.canBeActivated(me))
            {
                hhDoorIdx++;hhDoorAt=now+2500;
                Logger.Information("[HH-CS] GUEST_ENTER_DOOR idx={Idx} at={X},{Y} dest={Dest}",hhDoorIdx,door.cx,door.cy,door.destMap?.id);
                door.onActivate(me,false);
            }
            return;
        }
        if(HhLootAxe && hhStage==2)
        {
            if(now<hhActAt)return;
            var loot=Qa648Entities(l).OfType<ItemDrop>().FirstOrDefault(e=>!e.destroyed && Kind(e.item)=="AnyUp");
            if(worldPickups.InScope(CurrentWorldScope).Any(r=>r.Type=="scroll") && loot==null &&
               me.brutalityTier==qa654BeforeTiers!.Brutality+1)
            {
                QaMark("hh-cs-guest-done");HhFinish("AxeStatue dropped AnyUp, confirmed +1");return;
            }
            if(choice!=null && ticket>0 && !voted)
            {
                Logger.Information("[HH-AXE] Scroll UI kind={K} ticket={Count}",Kind(choice.ii),ticket);
                choice.curTierId=0;choice.validate();
            }
            else if(loot!=null && choice==null)
            {
                me.setPosCase(loot.cx,loot.cy,null,null);
                loot.onActivate(me,false);
            }
            Logger.Information("[HH-AXE] drop={Drop} bindings={N} stat={Stat}",loot!=null,replicaDrops.Count,me.brutalityTier);
            hhActAt=now+600;
            return;
        }
        if(axe)
        {
            HhSpawnAxe(l);
            var statue=Qa648Entities(l).OfType<AxeStatue>().FirstOrDefault(m=>!m.destroyed);
            if(statue!=null && !statue.isRevealed && MobSync.ApiTryGetSyncId(statue)>0)statue.reveal();
        }
        var mobs=Qa648Entities(l).OfType<Mob>().Where(m=>!m.destroyed && m.life>0 && m.maxLife>0 && !m.hidden).ToArray();
        if(axe && hhStage==0)
        {
            mobs=mobs.Where(m=>m is AxeStatue {isAwake:true}).ToArray();
            if(mobs.Length==0)return;
        }
        if(mobs.Length==0 && hhCsGuestHits==0)
        {
            if(now>=hhDoorAt && TravelReady && !IsRemoteKingTransitionActive)
            {
                var back=Qa648Entities(l).OfType<ZDoor>().FirstOrDefault(z=>!z.destroyed && !z.lockZDoor);
                if(back!=null){me.cancelVelocities();me.setPosCase(back.cx,back.cy,null,null);if(back.canBeActivated(me)){hhDoorAt=now+2500;back.onActivate(me,false);}}
            }
            return;
        }
        if(hhStage==0)
        {
            var first=mobs.OrderByDescending(m=>temple && m is AxeStatue).FirstOrDefault(m=>MobSync.ApiTryGetSyncId(m)>0);
            if(first==null)
            {
                if(now-hhLogAt>=500){hhLogAt=now;Logger.Information("[HH-CS] GUEST_WAIT_BIND t={T} mobs={M}",now-hhStarted,mobs.Length);}
                return;
            }
            hhStage=1;hhAt=now;hhActAt=now;
            hhCsTargetId=MobSync.ApiTryGetSyncId(first);
            hhCsInitialHp=first.life;
            hhCsOriginX=(first.cx+first.xr)*24.0;hhCsOriginY=(first.cy+first.yr)*24.0;
            Logger.Information("[HH-CS] GUEST_BOUND t={T} id={Id} type={Type} hp={Hp}/{Max} pos={X},{Y} elite={E} aff33={A33}",
                now-hhStarted,hhCsTargetId,first.GetType().Name,first.life,first.maxLife,first.cx,first.cy,first.elite,first.hasAffect(33));
            HhEnqueueShot("cs-bound",80);
        }
        var target=MobSync.ApiTryGetMobBySyncId(hhCsTargetId);
        if(target!=null && !target.destroyed && target.life>0 && now-hhActAt>=1100)
        {
            hhActAt=now;
            // After first hit confirms normal sublevel damage, displace mob >20 tiles away from origin
            // to explicitly verify our kited-mob fix (previously dropped at >17 tiles from OriginX)!
            if(!temple && !axe && hhCsGuestHits==1 && !hhCsKitedTested)
            {
                hhCsKitedTested=true;
                var room=l.map?.getRoomAt(target.cx,target.cy);
                int shift=target.cx+20<(l.map?.wid??0)-3?20:-20;
                int nx=Math.Clamp(target.cx+shift,3,Math.Max(4,(l.map?.wid??40)-4));
                int gy=l.map?.getGroundY(nx,target.cy)??target.cy;
                if(gy<=0)gy=target.cy;
                target.setPosCase(nx,gy,null,null);
                Logger.Information("[HH-CS] GUEST_KITE_SHIFT id={Id} origin={OX:F0},{OY:F0} shifted={NX},{NY} deltaTiles={D}",
                    hhCsTargetId,hhCsOriginX/24.0,hhCsOriginY/24.0,target.cx,target.cy,Math.Abs(target.cx-hhCsOriginX/24.0));
            }
            me.cancelVelocities();me.setPosCase(Math.Max(2,target.cx-2),target.cy,null,null);
            int before=target.life;
            int dmg=Math.Max(1,target.maxLife/3+10);
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,dmg,null,target);
            hhCsGuestHits++;
            Logger.Information("[HH-CS] GUEST_HIT #{H} id={Id} type={Type} pos={MX},{MY} dmg={D} hpBefore={B} hpImmediate={A}/{Max} kited={K}",
                hhCsGuestHits,hhCsTargetId,target.GetType().Name,target.cx,target.cy,dmg,before,target.life,target.maxLife,hhCsKitedTested);
            if(hhCsGuestHits==1)HhEnqueueShot("cs-hit1",150);
            if(hhCsGuestHits==2)HhEnqueueShot("cs-hit2-kited",150);
        }
        if(now-hhLogAt>=900)
        {
            hhLogAt=now;
            Logger.Information("[HH-CS] GUEST_OBS t={T} id={Id} alive={Alive} hp={Hp}/{Max} hits={Hits} kited={K}",
                now-hhStarted,hhCsTargetId,target!=null && !target.destroyed && target.life>0,target?.life??0,target?.maxLife??0,hhCsGuestHits,hhCsKitedTested);
        }
        if(hhStage>=1 && (target==null || target.destroyed || target.life<=0))
        {
            hhCsGuestKills++;
            Logger.Information("[HH-CS] GUEST_KILLED id={Id} hits={Hits} kited={K} initialHp={Init}",hhCsTargetId,hhCsGuestHits,hhCsKitedTested,hhCsInitialHp);
            HhEnqueueShot("cs-killed",80);
            if(HhLootAxe)
            {
                hhStage=2;hhActAt=now+1600;
                qa654BeforeTiers=CapturePersonalRun()?.Tiers;
                return;
            }
            QaMark("hh-cs-guest-done");
            HhFinish($"targetId={hhCsTargetId} initialHp={hhCsInitialHp} hits={hhCsGuestHits} kited={hhCsKitedTested} killed={hhCsGuestKills}");
            return;
        }
        if(now-hhStarted>=48000)
        {
            QaMark("hh-cs-guest-done");
            HhFinish($"timeout targetId={hhCsTargetId} initialHp={hhCsInitialHp} curHp={target?.life??-1} hits={hhCsGuestHits} kited={hhCsKitedTested}");
        }
    }

    private void HhFinish(string summary)
    {
        Logger.Information("[HH-AUDIT] COMPLETE role={Role} mode={Mode} {Summary}",qaRole,QaHhAudit,summary);
        QaMark("hh-done-"+qaRole);
        hhDone=true;
        Logger.Information("[QA6] Complete");
    }

    private void HhAuditEliteBranch(long now,NetNode n,Level l)
    {
        if(Area!="PrisonCourtyard")
        {
            if(n.IsHost && hhActAt==0 && Qa644Ready(false) && CanExecuteDebugWarp(n))
            {hhActAt=now;ExecuteDebugWarp("PrisonCourtyard");}
            return;
        }
        if(hhStarted==0)
        {
            if(!Qa644Ready(false))return;
            hhStarted=now;hhAt=now;
            me.maxLife=me.life=15000;
            hhHostSpawn=(me.cx,me.cy);
            Logger.Information("[HH-ELITE] arrived PrisonCourtyard role={Role} pos={X},{Y} sub={Sub} ladderKey={K}",
                qaRole,me.cx,me.cy,l.isSubLevel,l.game.user?.itemMeta?.hasPermanentItem("LadderKey".AsHaxeString())==true);
            QaMark("hh-elite-courtyard-"+qaRole);
        }
        if(!QaSeen("hh-elite-courtyard-host") || !QaSeen("hh-elite-courtyard-guest"))return;
        if(n.IsHost)
        {
            if(me.cx!=hhHostSpawn.X || me.cy!=hhHostSpawn.Y)hhHostMoved=true;
            if(TryGetHostResidentCombatBranch(n,2,out var side,out var w,out int gx,out int gy))
            {
                var elite=Qa648Entities(side).OfType<Mob>().FirstOrDefault(m=>!m.destroyed && m.elite && m.life>0);
                if(elite!=null && now-hhLogAt>=900)
                {
                    hhLogAt=now;
                    Logger.Information("[HH-ELITE] STATE role=host t={T} type={Type} hp={Hp}/{Max} scale={SX:F3},{SY:F3} aff34={A34} aff8={A8} aff5={A5} hostPos={HX},{HY} moved={M} guest={GX},{GY} angerCalls={Calls}",
                        now-hhStarted,elite.GetType().Name,elite.life,elite.maxLife,elite.sprScaleX,elite.sprScaleY,
                        elite.hasAffect(34),elite.hasAffect(8),elite.hasAffect(5),me.cx,me.cy,hhHostMoved,gx,gy,hhAngerCalls);
                }
            }
            if(QaSeen("hh-elite-guest-finished"))
                HhFinish($"hostMoved={hhHostMoved} angerCalls={hhAngerCalls}");
            return;
        }
        // Guest: find sublevel with EliteShrine
        me.maxLife=15000;if(me.life>0 && me.life<5000)me.life=15000;
        if(!l.isSubLevel)
        {
            if(now<hhDoorAt || !TravelReady || IsRemoteKingTransitionActive)return;
            var doors=Qa648Entities(l).OfType<ZDoor>().Where(z=>!z.destroyed && !z.lockZDoor && z.destMap!=null && z.GetType().Name=="ZDoor")
                .OrderByDescending(z=>{
                    var rooms=z.destMap?.rooms;
                    string names=string.Join(",",Enumerable.Range(0,Math.Min(rooms?.length??0,20)).Select(i=>(rooms?.getDyn(i) as dc.level.Room)?.name?.ToString()??""));
                    return names.Contains("Elite",StringComparison.OrdinalIgnoreCase)||names.Contains("Rune",StringComparison.OrdinalIgnoreCase)||names.Contains("Vine",StringComparison.OrdinalIgnoreCase)||names.Contains("Ladder",StringComparison.OrdinalIgnoreCase)?2:
                        names.Contains("Special",StringComparison.OrdinalIgnoreCase)?1:0;
                }).ToArray();
            if(doors.Length==0)return;
            var door=doors[hhDoorIdx%doors.Length];
            me.cancelVelocities();me.setPosCase(door.cx,door.cy,null,null);
            if(door.canBeActivated(me))
            {
                hhDoorIdx++;hhDoorAt=now+2500;
                Logger.Information("[HH-ELITE] guest trying ZDoor #{Idx} at {X},{Y} link={Link}",hhDoorIdx,door.cx,door.cy,door.linkId);
                door.onActivate(me,false);
            }
            return;
        }
        var shrine=Qa648Entities(l).OfType<EliteShrine>().FirstOrDefault(s=>!s.destroyed);
        if(shrine==null)
        {
            // Wrong sublevel, go back out through return ZDoor
            if(now>=hhDoorAt && TravelReady && !IsRemoteKingTransitionActive)
            {
                var back=Qa648Entities(l).OfType<ZDoor>().FirstOrDefault(z=>!z.destroyed && !z.lockZDoor);
                if(back!=null)
                {
                    me.cancelVelocities();me.setPosCase(back.cx,back.cy,null,null);
                    if(back.canBeActivated(me)){hhDoorAt=now+2500;back.onActivate(me,false);}
                }
            }
            return;
        }
        if(!shrine.used)
        {
            if(now-hhActAt>=800)
            {
                hhActAt=now;
                me.cancelVelocities();me.setPosCase(shrine.cx-1,shrine.cy,null,null);
                shrine.trigger(me);
                Logger.Information("[HH-ELITE] guest triggered EliteShrine at {X},{Y} used={U}",shrine.cx,shrine.cy,shrine.used);
            }
            return;
        }
        var mob=Qa648Entities(l).OfType<Mob>().FirstOrDefault(m=>!m.destroyed && m.elite && m.life>0);
        if(mob==null)return;
        if(hhStage==0)
        {
            if(mob.hasAffect(5) || MobSync.ApiTryGetSyncId(mob)<=0)return;
            hhStage=1;hhAt=now;
            HhEnqueueShot("elite-born",0);
            Logger.Information("[HH-ELITE] BORN guest type={Type} id={Id} hp={Hp}/{Max} scale={SX:F3},{SY:F3} aff34={A34}",
                mob.GetType().Name,MobSync.ApiTryGetSyncId(mob),mob.life,mob.maxLife,mob.sprScaleX,mob.sprScaleY,mob.hasAffect(34));
        }
        if(hhStage==1 && now-hhAt>=1200)
        {
            hhStage=2;hhPhaseAt=now;hhActAt=now;
            int dmg=Math.Max(1,(int)(mob.maxLife*0.72));
            me.cancelVelocities();me.setPosCase(Math.Max(2,mob.cx-2),mob.cy,null,null);
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,dmg,null,mob);
            Logger.Information("[HH-ELITE] PHASE2_PUSH guest dmg={Dmg} hpAfter={Hp}/{Max} scale={SX:F3},{SY:F3} aff34={A34}",
                dmg,mob.life,mob.maxLife,mob.sprScaleX,mob.sprScaleY,mob.hasAffect(34));
            HhEnqueueShot("elite-p2-0s",250);
        }
        if(hhStage>=2)
        {
            long elapsed=now-hhPhaseAt;
            if(now-hhLogAt>=1000)
            {
                hhLogAt=now;
                Logger.Information("[HH-ELITE] STATE role=guest t={T} type={Type} id={Id} hp={Hp}/{Max} scale={SX:F3},{SY:F3} aff34={A34} aff8={A8} aff5={A5} angerCalls={Calls} angerPassed={Passed}",
                    elapsed,mob.GetType().Name,MobSync.ApiTryGetSyncId(mob),mob.life,mob.maxLife,mob.sprScaleX,mob.sprScaleY,
                    mob.hasAffect(34),mob.hasAffect(8),mob.hasAffect(5),hhAngerCalls,hhAngerPassed);
            }
            if(elapsed>=5000 && hhSwings<3 && now-hhActAt>=4500 && mob.life>200)
            {
                hhSwings++;hhActAt=now;
                me.cancelVelocities();me.setPosCase(Math.Max(2,mob.cx-2),mob.cy,null,null);
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,25,null,mob);
            }
            if(elapsed>=10000 && hhMarked.Add("shot-10s"))HhEnqueueShot("elite-p2-10s",0);
            if(elapsed>=20000 && hhMarked.Add("shot-20s"))HhEnqueueShot("elite-p2-20s",0);
            if(elapsed>=22500)
            {
                QaMark("hh-elite-guest-finished");
                HhFinish($"finalScale={mob.sprScaleX:F3},{mob.sprScaleY:F3} aff34={mob.hasAffect(34)} angerCalls={hhAngerCalls} angerPassed={hhAngerPassed} hp={mob.life}/{mob.maxLife}");
            }
        }
    }

    private void HhAuditEliteSame(long now,NetNode n,Level l)
    {
        if(Area!="PrisonStart")return;
        if(hhStarted==0)
        {
            if(!Qa644Ready(false))return;
            hhStarted=now;me.maxLife=me.life=15000;
            hhHostSpawn=(me.cx,me.cy);
            QaMark("hh-es-ready-"+qaRole);
        }
        if(!QaSeen("hh-es-ready-host") || !QaSeen("hh-es-ready-guest"))return;
        if(n.IsHost)
        {
            if(me.cx!=hhHostSpawn.X || me.cy!=hhHostSpawn.Y)hhHostMoved=true;
            if(!QaSeen("hh-es-spawned"))
            {
                var far=Qa648Entities(l).OfType<Mob>().Where(m=>!m.destroyed && m.life>0 && Math.Abs(m.cx-me.cx)>35)
                    .OrderByDescending(m=>Math.Abs(m.cx-me.cx)).FirstOrDefault();
                if(far==null)return;
                int safe=1;
                if(Mob.Class.create("Archer".AsHaxeString(),l,far.cx,far.cy,1,Ref<int>.From(ref safe)) is not Mob elite)return;
                elite.setElite(true);
                elite.maxLife=elite.life=3000;
                int id=MobSync.ApiTryGetSyncId(elite);
                if(id<=0)return;
                hhEliteId=id;
                Qa644Write("hh-es-spawned",$"{id},{elite.cx},{elite.cy}");
                Logger.Information("[HH-ELITE-SAME] host spawned Archer elite id={Id} at {X},{Y} (host spawn={HX},{HY})",id,elite.cx,elite.cy,me.cx,me.cy);
            }
            var hostMob=MobSync.ApiTryGetMobBySyncId(hhEliteId);
            if(hostMob!=null && now-hhLogAt>=1000)
            {
                hhLogAt=now;
                Logger.Information("[HH-ELITE-SAME] STATE role=host t={T} hp={Hp}/{Max} scale={SX:F3},{SY:F3} aff34={A34} aff8={A8} angerCalls={Calls} hostMoved={M}",
                    now-hhStarted,hostMob.life,hostMob.maxLife,hostMob.sprScaleX,hostMob.sprScaleY,hostMob.hasAffect(34),hostMob.hasAffect(8),hhAngerCalls,hhHostMoved);
            }
            if(QaSeen("hh-es-guest-done"))HhFinish($"hostMoved={hhHostMoved} angerCalls={hhAngerCalls}");
            return;
        }
        me.maxLife=15000;if(me.life>0 && me.life<5000)me.life=15000;
        if(!QaSeen("hh-es-spawned"))return;
        var p=System.IO.File.ReadAllText(QaBarrier("hh-es-spawned")).Split(',').Select(int.Parse).ToArray();
        int eid=p[0],ex=p[1],ey=p[2];
        if(hhStage==0)
        {
            me.cancelVelocities();me.setPosCase(Math.Max(2,ex-2),ey,null,null);
            hhStage=1;hhAt=now;
            return;
        }
        var gm=MobSync.ApiTryGetMobBySyncId(eid);
        if(gm==null || gm.destroyed)return;
        if(hhStage==1 && now-hhAt>=2200)
        {
            hhStage=2;hhPhaseAt=now;hhActAt=now;
            HhEnqueueShot("es-born",0);
            int dmg=Math.Max(1,(int)(gm.maxLife*0.72));
            me.cancelVelocities();me.setPosCase(Math.Max(2,gm.cx-2),gm.cy,null,null);
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,dmg,null,gm);
            Logger.Information("[HH-ELITE-SAME] PHASE2_PUSH guest dmg={Dmg} hpAfter={Hp}/{Max} scale={SX:F3},{SY:F3}",dmg,gm.life,gm.maxLife,gm.sprScaleX,gm.sprScaleY);
            HhEnqueueShot("es-p2-0s",300);
        }
        if(hhStage>=2)
        {
            long el=now-hhPhaseAt;
            if(now-hhLogAt>=1000)
            {
                hhLogAt=now;
                Logger.Information("[HH-ELITE-SAME] STATE role=guest t={T} hp={Hp}/{Max} scale={SX:F3},{SY:F3} aff34={A34} aff8={A8} angerCalls={Calls} angerPassed={Passed}",
                    el,gm.life,gm.maxLife,gm.sprScaleX,gm.sprScaleY,gm.hasAffect(34),gm.hasAffect(8),hhAngerCalls,hhAngerPassed);
            }
            if(el>=4500 && hhSwings<3 && now-hhActAt>=4000 && gm.life>200)
            {
                hhSwings++;hhActAt=now;
                me.cancelVelocities();me.setPosCase(Math.Max(2,gm.cx-2),gm.cy,null,null);
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,25,null,gm);
            }
            if(el>=14000 && hhMarked.Add("es-shot-14s"))HhEnqueueShot("es-p2-14s",0);
            if(el>=16500)
            {
                QaMark("hh-es-guest-done");
                HhFinish($"finalScale={gm.sprScaleX:F3},{gm.sprScaleY:F3} aff34={gm.hasAffect(34)} angerCalls={hhAngerCalls} angerPassed={hhAngerPassed}");
            }
        }
    }

    private void HhAuditUnderground(long now,NetNode n,Level l)
    {
        string targetMap=qa651Maps.Length>0?qa651Maps[0]:"SewerShort";
        if(Area!=targetMap)
        {
            if(n.IsHost && hhActAt==0 && Qa644Ready(false) && CanExecuteDebugWarp(n))
            {hhActAt=now;ExecuteDebugWarp(targetMap);}
            return;
        }
        if(hhStarted==0)
        {
            if(!Qa644Ready(false))return;
            hhStarted=now;me.maxLife=me.life=15000;
            hhHostSpawn=(me.cx,me.cy);
            Logger.Information("[HH-UG] ARRIVED map={Map} role={Role} spawn={X},{Y} hybridEnv={Env}",
                Area,qaRole,me.cx,me.cy,Environment.GetEnvironmentVariable("CELLS_HYBRID_HERO")??"(default:apply)");
            QaMark("hh-ug-arrived-"+qaRole);
        }
        if(!QaSeen("hh-ug-arrived-host") || !QaSeen("hh-ug-arrived-guest"))return;
        if(n.IsHost)
        {
            if(me.cx!=hhHostSpawn.X || me.cy!=hhHostSpawn.Y)hhHostMoved=true;
            if(!QaSeen("hh-ug-targets"))
            {
                var mobs=Qa648Entities(l).OfType<Mob>().Where(m=>!m.destroyed && m.life>0 && MobSync.ApiTryGetSyncId(m)>0).ToArray();
                int hx=hhHostSpawn.X,hy=hhHostSpawn.Y;
                var hiddenList=mobs.Where(m=>m.hidden || m is dc.en.mob.SewerTtcl {isInGround:true}).ToArray();
                Logger.Information("[HH-UG] HOST_INVENTORY total={Total} underground={Ug} list={List}",
                    mobs.Length,hiddenList.Length,
                    string.Join(";",hiddenList.Take(25).Select(m=>$"{m.GetType().Name}#{MobSync.ApiTryGetSyncId(m)}@{m.cx},{m.cy}(h={m.hidden},g={(m is dc.en.mob.SewerTtcl st?st.isInGround:false)},d={Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)})")));
                var picks=new List<(string Kind,Mob Mob)>();
                var scorpio=mobs.Where(m=>m is dc.en.mob.Scorpio && m.hidden && Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)>30)
                    .OrderBy(m=>Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)).FirstOrDefault();
                if(scorpio!=null)picks.Add(("Scorpio",scorpio));
                var ttcl=mobs.Where(m=>m is dc.en.mob.SewerTtcl {isInGround:true} && Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)>30)
                    .OrderBy(m=>Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)).FirstOrDefault();
                if(ttcl!=null)picks.Add(("SewerTtcl",ttcl));
                var worm=mobs.Where(m=>m is dc.en.mob.WormZombie && m.hidden && Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)>30)
                    .OrderBy(m=>Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)).FirstOrDefault();
                if(worm!=null)picks.Add(("WormZombie",worm));
                var ctrl=mobs.Where(m=>m is (dc.en.mob.Zombie or dc.en.mob.Archer or dc.en.mob.Bat or dc.en.mob.Fly) && !m.hidden && Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)>30)
                    .OrderBy(m=>Math.Abs(m.cx-hx)+Math.Abs(m.cy-hy)).FirstOrDefault();
                if(ctrl!=null)picks.Add(("SurfaceControl_"+ctrl.GetType().Name,ctrl));
                foreach(var (k,m) in picks)hhUgTargets.Add((k,MobSync.ApiTryGetSyncId(m),m.cx,m.cy));
                Qa644Write("hh-ug-targets",string.Join("\n",hhUgTargets.Select(t=>$"{t.Kind}|{t.Id}|{t.X}|{t.Y}")));
                HhEnqueueShot("ug-host-spawn",0);
            }
            if(now-hhLogAt>=600 && hhUgTargets.Count>0)
            {
                hhLogAt=now;
                var guest=clients.FirstOrDefault(c=>c is {destroyed:false} && c._level==l);
                foreach(var t in hhUgTargets)
                {
                    var m=MobSync.ApiTryGetMobBySyncId(t.Id);
                    if(m==null)continue;
                    bool inG=m is dc.en.mob.SewerTtcl st && st.isInGround;
                    Logger.Information("[HH-UG] HOST_OBS case={Case} mob={Type}#{Id} pos={MX},{MY} hidden={H} inGround={IG} vis={V} target={Tgt} nem={Nem} outOfGame={OOG} host={HX},{HY} moved={Moved} guest={GX},{GY}",
                        t.Kind,m.GetType().Name,t.Id,m.cx,m.cy,m.hidden,inG,m.visible,m.aTarget?.GetType().Name??"-",m.nemesisTarget?.GetType().Name??"-",
                        m.isOutOfGame,me.cx,me.cy,hhHostMoved,guest?.cx??-1,guest?.cy??-1);
                }
            }
            if(QaSeen("hh-ug-guest-done"))
                HhFinish($"hostSpawn={hhHostSpawn.X},{hhHostSpawn.Y} hostEnd={me.cx},{me.cy} hostMoved={hhHostMoved}");
            return;
        }
        // Guest
        me.maxLife=15000;if(me.life>0 && me.life<5000)me.life=15000;
        if(!QaSeen("hh-ug-targets"))return;
        if(hhUgTargets.Count==0)
        {
            foreach(var line in System.IO.File.ReadAllLines(QaBarrier("hh-ug-targets")))
            {
                var p=line.Split('|');
                if(p.Length==4)hhUgTargets.Add((p[0],int.Parse(p[1]),int.Parse(p[2]),int.Parse(p[3])));
            }
        }
        if(hhUgIndex>=hhUgTargets.Count)
        {
            QaMark("hh-ug-guest-done");
            HhFinish($"tested={hhUgTargets.Count}");
            return;
        }
        var cur=hhUgTargets[hhUgIndex];
        if(hhAt==0)
        {
            hhAt=now;hhMoveAt=now;hhBeat=0;
            int gy=l.map.getGroundY(cur.X,cur.Y);
            if(gy<=0 || Math.Abs(gy-cur.Y)>4)gy=cur.Y;
            me.cancelVelocities();me.setPosCase(Math.Max(2,cur.X-2),gy,null,null);
            Logger.Information("[HH-UG] GUEST_START case={Case} id={Id} mobTile={MX},{MY} guestTile={GX},{GY} guestHP={HP}",
                cur.Kind,cur.Id,cur.X,cur.Y,me.cx,me.cy,me.life);
            HhEnqueueShot($"ug-{cur.Kind}-start",120);
        }
        var gm=MobSync.ApiTryGetMobBySyncId(cur.Id);
        long caseElapsed=now-hhAt;
        if(now-hhMoveAt>=1400)
        {
            hhMoveAt=now;hhBeat++;
            int[] offs=[-2,-1,0,1,2,1,0,-1];
            int dx=offs[hhBeat%offs.Length];
            int nx=cur.X+dx;
            int gy=l.map.getGroundY(nx,cur.Y);
            if(gy>0 && Math.Abs(gy-cur.Y)<=3 && l.map.getRoomAt(nx,gy)?.id==l.map.getRoomAt(cur.X,cur.Y)?.id)
            {
                me.cancelVelocities();me.setPosCase(nx,gy,null,null);
                me.dir=dx<=0?1:-1;
            }
        }
        if(now-hhLogAt>=600)
        {
            hhLogAt=now;
            bool inG=gm is dc.en.mob.SewerTtcl st && st.isInGround;
            Logger.Information("[HH-UG] GUEST_OBS case={Case} t={T} mob={Type}#{Id} pos={MX},{MY} hidden={H} inGround={IG} scaleY={SY:F2} aff5={A5} vis={V} sprVis={SV} target={Tgt} anim={Anim} guest={GX},{GY} guestHP={HP}",
                cur.Kind,caseElapsed,gm?.GetType().Name??"-",cur.Id,gm?.cx??-1,gm?.cy??-1,gm?.hidden??true,inG,gm?.sprScaleY??-1,gm?.hasAffect(5)??false,gm?.visible??false,gm?.spr?.visible??false,
                gm?.aTarget?.GetType().Name??"-",gm?.spr?.groupName?.ToString()??"-",me.cx,me.cy,me.life);
        }
        if(caseElapsed>=5000 && hhMarked.Add($"ug-{hhUgIndex}-mid"))HhEnqueueShot($"ug-{cur.Kind}-mid",0);
        if(caseElapsed>=9500 && hhMarked.Add($"ug-{hhUgIndex}-end"))HhEnqueueShot($"ug-{cur.Kind}-end",0);
        if(caseElapsed>=10500)
        {
            hhUgIndex++;hhAt=0;
        }
    }

    private void HhAuditBoss(long now,NetNode n,Level l)
    {
        if(qa651Index>=qa651Maps.Length){HhFinish($"maps={string.Join(',',qa651Maps)}");return;}
        string map=qa651Maps[qa651Index];
        if(qa651StepStarted==0)qa651StepStarted=now;
        if(Area!=map)
        {
            bool via=Environment.GetEnvironmentVariable("QA651_NATIVE_ENTRANCE")=="1" &&
                map is "DookuArena" or "Observatory" or "Giant" or "DeathArena" or "QueenArena";
            if(n.IsHost && qa651ActAt==0 && now-qa651StepStarted>1000 && (Qa651ArenaReady() || now-qa651StepStarted>6500 && CanExecuteDebugWarp(n)))
            {
                qa651ActAt=now;
                string setup=via?map switch{"DookuArena"=>"DookuCastleHard","Observatory"=>"T_Observatory","Giant"=>"T_Giant","DeathArena"=>"T_DeathArena","QueenArena"=>"T_Queen",_=>map}:map;
                Logger.Information("[HH-BOSS] warp setup={Setup} target={Map}",setup,map);
                ExecuteDebugWarp(setup);
            }
            if(via && n.IsHost && qa651ActAt!=0 && Qa651ArenaReady() && now-qa651ActAt>2200 && l.game.curCine==null && !qa651NativeExitAttempts.Contains(Area))
            {
                string? next=(map,Area) switch
                {
                    ("DookuArena","DookuCastleHard")=>"T_DookuArena",("DookuArena","T_DookuArena")=>"DookuArena",
                    ("Observatory","T_Observatory")=>"Observatory",("Giant","T_Giant")=>"Giant",
                    ("DeathArena","T_DeathArena")=>"DeathArena",("QueenArena","T_Queen")=>"QueenArena",_=>null
                };
                if(next!=null)
                {
                    var exit=Qa648Entities(l).Where(e=>e is not dc.en.inter.exit.JumpDoor && e is not dc.en.inter.exit.SideDoor)
                        .FirstOrDefault(e=>MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e)==next);
                    if(exit!=null)
                    {
                        qa651NativeExitAttempts.Add(Area);me.setPosCase(exit.cx,exit.cy,null,null);
                        if(exit is dc.en.inter.ExitToDookuTrigger dk && !dk.used)dk.trigger(me);
                        else if(exit is dc.en.inter.ExitToDeathTrigger dt && !dt.used)dt.trigger(me);
                        else if(exit is dc.en.inter.ExitToQueenTrigger qt && !qt.used)qt.trigger(me);
                        else if(exit is dc.en.Interactive act && act.canBeActivated(me))act.onActivate(me,false);
                    }
                }
            }
            if(now-qa651StepStarted>(via?65000:32000))
            {
                Logger.Information("[HH-BOSS] ENTRY_TIMEOUT role={Role} map={Map} actual={Area}",qaRole,map,Area);
                HhBossNextMap();
            }
            return;
        }
        if(qa651Entered==0)
        {
            if(!Qa651ArenaReady() && now-qa651StepStarted<25000)return;
            qa651Entered=now;qa651DriveAt=now;qa651CineAt=now;hhShotAt=now;hhLogAt=now;
            me.maxLife=me.life=15000;qa651LastLife=me.life;
            Logger.Information("[HH-BOSS] ARRIVED role={Role} map={Map} cells={C} pos={X},{Y}",qaRole,map,l.game.user.br_numActivated(),me.cx,me.cy);
        }
        long dwell=now-qa651Entered;
        int sampleMs=int.TryParse(Environment.GetEnvironmentVariable("QA651_BOSS_MS"),out var s)?Math.Clamp(s,25000,115000):68000;
        var all=Qa648Entities(l).OfType<Mob>().Where(Qa651Relevant).ToArray();
        var boss=all.FirstOrDefault(m=>Bosses.IsBossMob(m) && m.life>0)??all.FirstOrDefault(m=>m.life>0);

        // Trigger boss room intro naturally (guest triggers if QA655_GUEST_FIRST=1, else host)
        bool guestFirst=Environment.GetEnvironmentVariable("QA655_GUEST_FIRST")=="1";
        if((guestFirst?!n.IsHost:n.IsHost) && !hhIntroTriggered && dwell>2200 && l.game.curCine==null)
        {
            var triggers=Qa648Entities(l).OfType<dc.en.inter.HiddenTrigger>().Where(t=>!t.used).ToArray();
            var intro=triggers.FirstOrDefault(v=>BossRoomGenericEventIds.Contains(v.genericEventId?.ToString()??""))??triggers.FirstOrDefault();
            if(intro!=null)
            {
                hhIntroTriggered=true;
                me.setPosCase(intro.cx,intro.cy,null,null);
                intro.trigger(me);
                Logger.Information("[HH-BOSS] TRIGGERED_INTRO role={Role} map={Map} event={Ev} cine={Cine}",qaRole,map,intro.genericEventId,l.game.curCine?.GetType().Name??"-");
            }
        }
        // Skip long intro cine if still playing > 12s
        if(n.IsHost && !hhCineSkipped && dwell>12000 && l.game.curCine is {destroyed:false,cm:{} cm} opening)
        {
            hhCineSkipped=true;
            Logger.Information("[HH-BOSS] SKIP_CINE map={Map} cine={Cine}",map,opening.GetType().Name);
            try{cm.skip();}catch{}
            return;
        }
        // Alternate scene starter if Dooku or Collector is still idle
        if(n.IsHost && !hhAltTried && dwell>15000 && l.game.curCine==null &&
           (boss is dc.en.mob.boss.Dooku {started:false} || boss is dc.en.mob.boss.Collector c && c.mode?.ToString()=="Idle"))
        {
            hhAltTried=true;
            Logger.Information("[HH-BOSS] ALT_START map={Map} boss={Type}",map,boss.GetType().Name);
            if(boss is dc.en.mob.boss.Dooku)_=new dc.cine.EnterDookuBossRoom(me);
            else _=new dc.cine.StartCollectorFightAlt(me);
        }
        // Describe all actors
        foreach(var m in all)
        {
            string name=m.GetType().Name;
            if(qa651Described.Add(map+":"+name))
            {
                var natives=m.oldSkills;var freshSkills=m.skills;
                string old=string.Join(',',Enumerable.Range(0,Math.Clamp(natives?.length??0,0,120))
                    .Select(i=>(natives?.getDyn(i) as dc.tool.skill.OldSkill)?.id?.ToString()).Where(v=>!string.IsNullOrEmpty(v)));
                string fresh=string.Join(',',Enumerable.Range(0,Math.Clamp(freshSkills?.length??0,0,120))
                    .Select(i=>(freshSkills?.getDyn(i) as dc.tool.skill.Skill)?.id?.ToString()).Where(v=>!string.IsNullOrEmpty(v)));
                Logger.Information("[QA651] Native encounter actor {Map}/{Type} id={Id} fullPhase={Phase} declaredOld={Old} declaredNew={New}",
                    map,m.GetType().FullName,MobSync.ApiTryGetSyncId(m),Qa651Phase(m),old,fresh);
            }
        }
        // Kill host first once fight is active!
        if(n.IsHost && !hhHostKilled && dwell>6500 && l.game.curCine==null && boss!=null &&
           (boss is not dc.en.mob.boss.Dooku dk2 || dk2.started) &&
           (boss is not dc.en.mob.boss.Collector col2 || col2.mode?.ToString()!="Idle"))
        {
            hhHostKilled=true;
            me.kill();
            QaMark($"hh-boss-host-dead-{map}");
            Logger.Information("[HH-BOSS] HOST_KILLED map={Map} dwell={D} life={L} fakeDead={FD}",map,dwell,me.life,_localFakeDead);
        }
        // If host died before fight really started, fallback kill at 18s
        if(n.IsHost && !hhHostKilled && dwell>18000 && l.game.curCine==null)
        {
            hhHostKilled=true;
            me.kill();
            QaMark($"hh-boss-host-dead-{map}");
            Logger.Information("[HH-BOSS] HOST_KILLED_FALLBACK map={Map} dwell={D} life={L} fakeDead={FD}",map,dwell,me.life,_localFakeDead);
        }
        // Guest combat driver after host is dead (or after 10s)
        if(!n.IsHost && boss!=null && l.game.curCine==null && (QaSeen($"hh-boss-host-dead-{map}") || dwell>10000))
        {
            if(me.life>0 && me.life<4000){me.life=me.maxLife;qa651LastLife=me.life;}
            if(now-qa651DriveAt>=1800)
            {
                qa651DriveAt=now;hhBeat++;
                var room=l.map.getRoomAt(boss.cx,boss.cy)??l.map.getRoomAt(me.cx,me.cy);
                if(room!=null)
                {
                    int[] offsets=[2,-3,5,-6,3,-2,8,-8,1,-4];
                    int off=offsets[hhBeat%offsets.Length];
                    int lo=room.x+2,hi=Math.Max(lo,room.x+room.wid-3),y=boss.cy;
                    if(boss is dc.en.mob.boss.Giant g && g.combatZoneCXMin>0 && g.combatZoneCXMax>g.combatZoneCXMin+2)
                    {
                        lo=g.combatZoneCXMin+1;hi=g.combatZoneCXMax-1;
                        y=all.FirstOrDefault(m=>m is dc.en.mob.boss.giant.HandBase && m.life>0)?.cy??me.cy;
                    }
                    int cx=Math.Clamp(boss.cx+off,lo,hi);
                    int floor=l.map.getGroundY(cx,Math.Clamp(y,room.y+1,Math.Max(room.y+1,room.y+room.hei-2)));
                    if(floor>room.y && floor<room.y+room.hei-1 && l.map.getRoomAt(cx,floor)?.id==room.id && !IsRecoveryBarrierBlocking(n))
                    {
                        me.cancelVelocities();me.setPosCase(cx,floor,null,null);
                    }
                }
            }
            // Push phases via native player damage
            if(now-qa651CineAt>=4200 && hhSwings<16 && me.life>0)
            {
                Mob? target=null;
                if(map=="Giant")
                    target=all.Where(m=>m.life>0 && m!=boss && m._targetable)
                        .OrderByDescending(m=>m.GetType().Name=="Eye").FirstOrDefault();
                else if(map=="BeholderPit" && (boss.hasAffect(5) || !boss.canBeHit()))
                    target=Qa648Entities(l).OfType<Mob>().FirstOrDefault(m=>!m.destroyed && m.life>0 && m is dc.en.mob.boss.BeholderTtcl);
                else if(map=="Throne" && boss.hasAffect(5))
                    target=Qa648Entities(l).OfType<Mob>().FirstOrDefault(m=>!m.destroyed && m.life>0 && m!=boss && !Bosses.IsBossMob(m));
                else if(boss is dc.en.mob.boss.Dooku || boss.life>boss.maxLife/6)
                    target=boss;
                if(target!=null && target.life>0)
                {
                    hhSwings++;qa651CineAt=now;
                    int div=map=="Giant"&&target!=boss?3:(target is dc.en.mob.boss.Dooku?4:(target!=boss?2:7));
                    int dmg=Math.Max(1,target.maxLife/div);
                    int before=target.life;
                    _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,dmg,null,target);
                    Logger.Information("[HH-BOSS] GUEST_PUSH map={Map} swing={S} target={T} hp={B}->{A}/{Max}",map,hhSwings,target.GetType().Name,before,target.life,target.maxLife);
                }
            }
            if(now-hhShotAt>=8000)
            {
                hhShotAt=now;
                HhEnqueueShot($"boss-{map}-t{dwell/1000}",0);
            }
        }
        if(now-hhLogAt>=3000)
        {
            hhLogAt=now;
            string extra="";
            if(boss is dc.en.mob.boss.death.Death dd)
            {
                var mv=dd.move as dc.tool.mv.MvFly;
                extra=$" dLvl={dd.bossLevel} cur={dd.currentAction} nxt={dd.nextAction} frc={dd.forcedAction} dst={(dd.moveDest!=null?$"{dd.moveDest.x:F1},{dd.moveDest.y:F1}":"-")} mv={(mv!=null?$"{mv.hasTarget()}:{mv.tx:F1},{mv.ty:F1}":"-")} aL={(dd.arenaLeft!=null?$"{dd.arenaLeft.cx},{dd.arenaLeft.cy}":"-")} aR={(dd.arenaRight!=null?$"{dd.arenaRight.cx},{dd.arenaRight.cy}":"-")} posPx={(dd.cx+dd.xr)*24:F1},{(dd.cy+dd.yr)*24:F1} gY={dd.groundY:F1} aiL={dd.aiLocked()} mvB={dd.moveBlocked()} rdy={dd.scytheThrow?.isReady()},{dd.bigScytheAtkDown?.isReady()},{dd.soulShot?.isReady()}";
            }
            Logger.Information("[HH-BOSS] STATUS role={Role} map={Map} dwell={D} boss={B}({Hp}/{Max}) pos={BX},{BY} target={Tgt} hero={HX},{HY} life={L} fakeDead={FD} cine={C}{Extra}",
                qaRole,map,dwell,boss?.GetType().Name??"-",boss?.life??0,boss?.maxLife??0,boss?.cx??-1,boss?.cy??-1,
                boss?.aTarget?.GetType().Name??"-",me.cx,me.cy,me.life,_localFakeDead,l.game.curCine?.GetType().Name??"-",extra);
        }
        if(dwell>=sampleMs)
        {
            QaMark($"hh-boss-done-{qa651Index}-{qaRole}");
            if(QaSeen($"hh-boss-done-{qa651Index}-host") && QaSeen($"hh-boss-done-{qa651Index}-guest") || dwell>=sampleMs+8000)
                HhBossNextMap();
        }
    }

    private void HhBossNextMap()
    {
        hhHostKilled=hhCineSkipped=hhAltTried=hhIntroTriggered=false;
        hhSwings=hhBeat=0;
        Qa651Next();
    }

    private void HhAuditThroneBarrier(long now,NetNode n,Level l)
    {
        if(Area!="Throne")
        {
            if(n.IsHost && hhActAt==0 && Qa644Ready(false) && CanExecuteDebugWarp(n))
            {hhActAt=now;ExecuteDebugWarp("Throne");}
            return;
        }
        if(hhStarted==0)
        {
            if(!Qa644Ready(false))return;
            hhStarted=now;hhLogAt=now;hhMoveAt=now;qa651CineAt=now;
            me.maxLife=me.life=15000;
            HhEnqueueShot("throne-pre",200);
            Logger.Information("[HH-THRONE] ARRIVED role={Role} pos={X},{Y} who={Who}",
                qaRole,me.cx,me.cy,Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")??"guest");
        }
        long dwell=now-hhStarted;
        int sampleMs=int.TryParse(Environment.GetEnvironmentVariable("QA651_BOSS_MS"),out var s)?Math.Clamp(s,35000,115000):72000;
        var boss=Qa648Entities(l).OfType<dc.en.mob.boss.KingsHand>().FirstOrDefault(b=>!b.destroyed);
        var ffs=Qa648Entities(l).OfType<dc.en.inter.ForceField>().Where(f=>!f.destroyed).OrderBy(f=>f.cx).ToArray();
        var closedFfs=ffs.Where(f=>f.closed).ToArray();
        double minFF=closedFfs.Length>=2?closedFfs[0].cx:(closedFfs.Length==1?closedFfs[0].cx:double.NegativeInfinity);
        double maxFF=closedFfs.Length>=2?closedFfs[^1].cx:double.PositiveInfinity;
        bool outside=boss!=null && closedFfs.Length>=2 && (boss.cx+boss.xr<minFF-0.5 || boss.cx+boss.xr>maxFF+0.5);
        if(outside)
        {
            hhOutsideCount++;
            if(hhMarked.Add("throne-outside-shot-"+(hhOutsideCount<=3?hhOutsideCount:99)))
                HhEnqueueShot($"throne-OUTSIDE-{hhOutsideCount}",0);
        }
        if(now-hhLogAt>=250)
        {
            hhLogAt=now;
            string ffStr=string.Join(",",ffs.Select(f=>$"{f.cx},{f.cy}:c={f.closed}"));
            Logger.Information("[HH-THRONE] OBS role={Role} t={T} boss={BX:F1},{BY:F1} dir={D} phase={P} hp={Hp}/{Max} aff5={A5} cine={Cine} hero={HX},{HY} life={L} ff=[{FF}] outside={Out} outCnt={OC}",
                qaRole,dwell,boss!=null?boss.cx+boss.xr:-1,boss!=null?boss.cy+boss.yr:-1,boss?.dir??0,boss?.combatPhase??-1,
                boss?.life??0,boss?.maxLife??0,boss?.hasAffect(5)??false,l.game.curCine?.GetType().Name??"-",
                me.cx,me.cy,me.life,ffStr,outside,hhOutsideCount);
        }
        string who=Environment.GetEnvironmentVariable("QA_HH_THRONE_WHO")??"guest";
        bool isTriggerer=(who=="guest" && !n.IsHost) || (who=="host" && n.IsHost);
        if(isTriggerer && !hhIntroTriggered && dwell>2500 && l.game.curCine==null)
        {
            var intro=Qa648Entities(l).OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(t=>!t.used && BossRoomGenericEventIds.Contains(t.genericEventId?.ToString()??""));
            if(intro!=null)
            {
                hhIntroTriggered=true;
                me.setPosCase(intro.cx,intro.cy,null,null);
                intro.trigger(me);
                Logger.Information("[HH-THRONE] TRIGGER_INTRO role={Role} event={Ev} at={X},{Y} cine={Cine}",qaRole,intro.genericEventId,intro.cx,intro.cy,l.game.curCine?.GetType().Name??"-");
            }
        }
        if(hhIntroTriggered && l.game.curCine==null && dwell>6000 && hhMarked.Add("throne-post-intro"))
            HhEnqueueShot("throne-post-intro",150);
        if(n.IsHost && Environment.GetEnvironmentVariable("QA_HH_THRONE_KILL_HOST")=="1" && !hhHostKilled && dwell>11000 && l.game.curCine==null && closedFfs.Length>0)
        {
            hhHostKilled=true;me.kill();
            Logger.Information("[HH-THRONE] HOST_KILLED dwell={D} life={L}",dwell,me.life);
        }
        // Guest baits near right ForceField then left ForceField, and pushes through summon phase
        if(!n.IsHost && boss!=null && l.game.curCine==null && closedFfs.Length>=2)
        {
            if(me.life>0 && me.life<4000)me.life=me.maxLife;
            if(now-hhMoveAt>=2200)
            {
                hhMoveAt=now;hhBeat++;
                int leftX=(int)minFF+2,rightX=(int)maxFF-2,midX=(leftX+rightX)/2;
                int tx=dwell<28000?rightX:(dwell<46000?leftX:(hhBeat%2==0?rightX:leftX));
                if(boss.hasAffect(5))tx=midX;
                int floor=l.map.getGroundY(tx,boss.cy>0?boss.cy:me.cy);
                if(floor>0 && !IsRecoveryBarrierBlocking(n))
                {
                    me.cancelVelocities();me.setPosCase(tx,floor,null,null);
                    if(dwell>=18000 && dwell<28000 && hhMarked.Add("throne-right"))HhEnqueueShot("throne-right-edge",300);
                    if(dwell>=34000 && dwell<46000 && hhMarked.Add("throne-left"))HhEnqueueShot("throne-left-edge",300);
                }
            }
            if(boss.hasAffect(5) && hhMarked.Add("throne-elites"))HhEnqueueShot("throne-elites",300);
            if(!boss.hasAffect(5) && hhMarked.Contains("throne-elites") && hhMarked.Add("throne-post-elites"))HhEnqueueShot("throne-post-elites",300);
            if(now-qa651CineAt>=3800 && hhSwings<18 && me.life>0)
            {
                Mob? target=boss.hasAffect(5)
                    ? Qa648Entities(l).OfType<Mob>().FirstOrDefault(m=>!m.destroyed && m.life>0 && m!=boss && !Bosses.IsBossMob(m))
                    : (boss.life>boss.maxLife/5?boss:null);
                if(target!=null)
                {
                    hhSwings++;qa651CineAt=now;
                    int dmg=target!=boss?target.maxLife+100:Math.Max(1,boss.maxLife/6);
                    _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,dmg,null,target);
                }
            }
        }
        if(dwell>=sampleMs)
            HhFinish($"outsideCount={hhOutsideCount} bossFinal={(boss!=null?$"{boss.cx+boss.xr:F1},{boss.cy+boss.yr:F1}":"-")} closedFF={closedFfs.Length} [{minFF},{maxFF}]");
    }
}
#endif
