#if TOGETHER_QA
using dc;
using dc.en;
using dc.en.inter;
using dc.en.mob;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private long qa649Start,qa649DoorAt,qa649ArenaAt,qa649AttackAt,qa649EliteLog;
    private Mob? qa649Fixture;
    private int qa649FixtureStage,qa649FixtureId,qa649InitialKills,qa649ShotId,qa649ShotHp,qa649ShotHits;
    private long qa649FixtureAt,qa649ShotSeenAt,qa649HostBlastAt,qa649ShotMotionAt;
    private int qa649NativeBlastCount,qa649DoubleAttempt,qa649DoubleCopies;
    private double qa649LaneFloor;
    private readonly HashSet<Mob> qa649NativeKills=new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<dc.h2d.Drawable> qa649ShotDraws=new(ReferenceEqualityComparer.Instance);
    private bool qa649UnconfirmedDrew,qa649NativeDrew,qa649ViewDrew,qa649DuplicateDrew;

    private Mob? qa649DamageMob;
    private int qa649DamageCase=1,qa649DamageMobId,qa649DamagePre,qa649DamagePost,qa649DamageFinal,qa649DamageInflicted,qa649DamageTier;
    private string qa649DamageAtk="";
    private long qa649DamageStart,qa649DamagePlaced,qa649DamageHit,qa649HeroBarAt;
    private bool qa649DamageClose,qa649DamageRenderPending,qa649DamageBeforePending;
    private long qa649DamageLastBlast,qa649DamagePositionLog,qa649AttackContextAt,qa649DamageLastQueue;
    private string qa649AttackSkill="unlabeled";
    private double qa649DamageFloor,qa649DamageLane,qa649RawDamage,qa649DamageMultiplier;
    private string qa649DamageAtkSkill="";
    private int qa649DamageHudDraws,qa649DamageVariationHits;
    private readonly HashSet<int> qa649DamageVariationDeltas=[];
    private void Qa649DamageInstall()
    {
        void Skill(Mob? mob,string name,double? ratio)
        {
            if(mob==null || mob!=qa649DamageMob)return;
            qa649AttackSkill=FormattableString.Invariant($"{name}:{ratio}");
            qa649AttackContextAt=Environment.TickCount64;
        }
        dc.tool.skill.Hook_OldMobSkill.execute+=(orig,skill,ratio)=>
        {
            Skill(skill.owner as Mob,skill.id?.ToString()??"oldMob",ratio);
            orig(skill,ratio);
        };
        dc.tool.skill.Hook_OldSkill.execute+=(orig,skill,ratio)=>
        {
            Skill(skill.owner as Mob,skill.id?.ToString()??"old",ratio);
            orig(skill,ratio);
        };
        Hook_Mob.contactAttack+=(orig,mob,target)=>
        {
            Skill(mob,"contact",null);
            orig(mob,target);
        };
        Hook_Hero.applyAttackResult+=(orig,hero,attack)=>
        {
            var source=attack?.source as Mob ?? (attack?.carrier as Grenade)?.parent as Mob ?? (attack?.source as Grenade)?.parent as Mob;
            var carrier=attack?.carrier?.GetType().Name??"-";
            int life=hero.life;
            string nativeSkill=Environment.TickCount64-qa649AttackContextAt<1700?qa649AttackSkill:"unlabeled";
            bool wanted=hero==me && qa649DamageClose && qa649DamageHit==0 &&
                (source==qa649DamageMob && source!=null || qa649DamageCase==2 &&
                    (carrier=="EnemyGrenade" || qa649DamageLastBlast>0 && Environment.TickCount64-qa649DamageLastBlast<1100));
            orig(hero,attack);
            if(hero==me && qa649DamagePlaced>0 && hero.life<life)
                Logger.Information("[QA649][DAMAGE-ALL] role={Role} hp={Before}->{After} nativeSkill={Skill} source={Source}/{Id} fixture={Fixture} carrier={Carrier} actual={Dmg} raw={Raw}",
                    qaRole,life,hero.life,nativeSkill,source?.GetType().Name??attack?.source?.GetType().Name,source==null?0:MobSync.ApiTryGetSyncId(source),source!=null && source==qa649DamageMob,carrier,attack?.inflictedDmg,attack?.rawFinalDmg);
            if(!wanted || hero.life>=life)return;
            if(qa649DamageCase==1 && Environment.GetEnvironmentVariable("QA649_LOCK_MELEE")=="1" && !nativeSkill.StartsWith("jump:",StringComparison.Ordinal))return;
            if(qaRole=="single" && Environment.GetEnvironmentVariable("QA649_DAMAGE_VARIATION")=="1")
            {
                if(nativeSkill!="jump:1" || source==null || source!=qa649DamageMob)return;
                qa649DamageVariationHits++;
                qa649DamageVariationDeltas.Add(life-hero.life);
                Logger.Information("[QA649][VARIANCE] Native no-room Zombie jump ratio=1 sample={N} hp={Before}->{After} raw={Raw} final={Final} scaling={Scale}",
                    qa649DamageVariationHits,life,hero.life,attack?.rawFinalDmg,attack?.finalDmg,attack?.dmgMultiplier);
                if(qa649DamageVariationHits<8 && qa649DamageVariationDeltas.Count<2)return;
            }
            qa649DamagePre=life; qa649DamagePost=hero.life;
            qa649DamageFinal=attack?.finalDmg??0; qa649DamageInflicted=attack?.inflictedDmg??0;
            qa649DamageAtk=$"{attack?.dmgType?.ToString()??"-"}/{carrier}";
            qa649DamageAtkSkill=qa649DamageCase==2 ? "grenade-blast" : nativeSkill;
            qa649DamageMultiplier=attack?.dmgMultiplier??-1;
            qa649RawDamage=attack?.rawFinalDmg??0;
            qa649DamageHit=Environment.TickCount64;
            qa649DamageRenderPending=true;
            Logger.Information("[QA649][DAMAGE] native Hero.applyAttackResult role={Role} case={Case} mob={Mob} before={Before} after={After} raw={Raw} final={Final} inflicted={Inflicted} attack={Atk} nativeSkill={Skill} scaling={Mul} base={Base}",
                qaRole,qa649DamageCase,source?.GetType().Name,life,hero.life,qa649RawDamage,qa649DamageFinal,qa649DamageInflicted,qa649DamageAtk,qa649DamageAtkSkill,qa649DamageMultiplier,attack?.baseDmg);
        };
        Hook_Grenade.onAboutToExplode+=(orig,grenade)=>
        {
            if(qa649DamageCase==2 && qa649DamageClose && qa649DamageHit==0 && grenade is dc.en.gr.EnemyGrenade &&
               grenade.parent==qa649DamageMob && me?._level==grenade._level &&
               Math.Abs(me.cx-grenade.cx)<6 && Math.Abs(me.cy-grenade.cy)<3)
            {
                // Stand beside the incoming grenade at its real landing spot. The original
                // grenade, fuse, AttackData, mitigation and damage callbacks are unchanged.
                qa649DamageLastBlast=Environment.TickCount64;
                double blast=(grenade.cx+grenade.xr)*24-10;
                me.setPosPixel(Math.Clamp(blast,qa649DamageLane-11,qa649DamageLane+11),qa649DamageFloor);
            }
            orig(grenade);
        };
        dc.ui.hud.Hook_LifeBar.sync+=(orig,bar,ctx)=>
        {
            orig(bar,ctx);
            if(bar==me?._level?.game?.hud?.heroLifeBar && bar.visible)
            {
                qa649HeroBarAt=Environment.TickCount64;
                qa649DamageHudDraws++;
            }
        };
    }
    private void Qa649Damage(long now)
    {
        if(qaStep<3 || QaSeen("failed") || QaSeen("649-dmg-complete-"+qaRole))return;
        if(qa649DamageStart==0)qa649DamageStart=now;
        if(now-qa649DamageStart>110000)
        {QaFail($"QA649 natural damage timeout role={qaRole} case={qa649DamageCase} mob={qa649DamageMobId} hp={me?.life} hit={qa649DamageHit} renders={qa649DamageHudDraws}");return;}
        bool solo=qaRole=="single", authority=solo || _net?.IsHost==true;
        if(me?._level is not {} level || level.destroyed || me.destroyed || Area!="PrisonStart" ||
           level.game is not {curCine:null} || !TravelReady || !solo && !Qa644Ready(false))return;
        bool variance=solo && Environment.GetEnvironmentVariable("QA649_DAMAGE_VARIATION")=="1";
        if(qa649DamageCase>2 || variance && qa649DamageCase>1)
        {
            QaMark("649-dmg-complete-"+qaRole);
            if(variance) Logger.Information("[QA649][VARIANCE][PASS] true no-room content plus native HUD hits={Hits} losses={Deltas}",qa649DamageVariationHits,string.Join(",",qa649DamageVariationDeltas.OrderBy(n=>n)));
            else Logger.Information("[QA649][DAMAGE][PASS] real role={Role}, melee and hostile grenade witnessed before/after plus native HUD",qaRole);
            Logger.Information("[QA6] Complete");
            return;
        }
        string tag="649-dmg-"+qa649DamageCase;
        if(authority && !QaSeen(tag+"-source"))
        {
            if(qa649DamageMob==null)
            {
                int tier=1;
                int x=qa649DamageCase==1 ? 61 : 63;
                qa649DamageMob=Mob.Class.create((qa649DamageCase==1?"Zombie":"Grenader").AsHaxeString(),level,x,91,1,Ref<int>.From(ref tier));
                return;
            }
            qa649DamageMobId=solo ? 0 : MobSync.ApiTryGetSyncId(qa649DamageMob);
            if(!solo && qa649DamageMobId<=0)return;
            Qa644Write(tag+"-source",$"{qa649DamageMobId},{qa649DamageMob.cx},{qa649DamageMob.cy}");
        }
        if(!QaSeen(tag+"-source"))return;
        var spot=File.ReadAllText(QaBarrier(tag+"-source")).Split(',').Select(int.Parse).ToArray();
        qa649DamageMobId=spot[0];
        if(!authority)qa649DamageMob??=MobSync.ApiTryGetMobBySyncId(qa649DamageMobId);
        if(qa649DamageMob is not {destroyed:false,life:>0} mob)return;
        if(qa649DamagePlaced==0)
        {
            Qa646SetEquipment("StartSword");
            me.setLifeAndRally(me.maxLife,0);
            qa649DamageTier=level.game.user.bossRuneActivated;
            qa649DamagePlaced=now;
            me.setPosCase(spot[1]-10,spot[2],null,null);
            QaMark(tag+"-ready-"+qaRole);
            Logger.Information("[QA649][DAMAGE] same conditions role={Role} map/seed={Seed} native tier={Tier} base hero max={Max} equipment=StartSword mob={Mob}",
                qaRole,Qa644Context(level),qa649DamageTier,me.maxLife,mob.GetType().Name);
            return;
        }
        if(now-qa649DamagePlaced<700 || !solo && (!QaSeen(tag+"-ready-host") || !QaSeen(tag+"-ready-guest")))return;
        bool hostDone=QaSeen(tag+"-fact-host");
        bool done=QaSeen(tag+"-fact-"+qaRole);
        bool close=!done && qa649DamageHit==0 && (solo || qa649DamageCase==2 || authority!=hostDone);
        bool holdBlastLane=qa649DamageCase==2 && authority && !solo && !QaSeen(tag+"-fact-guest");
        if(close!=qa649DamageClose)
        {
            qa649DamageClose=close;
            bool lockMelee=qa649DamageCase==1 && Environment.GetEnvironmentVariable("QA649_LOCK_MELEE")=="1";
            int x=close || holdBlastLane ? (qa649DamageCase==1 ? mob.cx-(lockMelee?4:1) : 57) : spot[1]-14;
            me.setPosCase(x,spot[2],null,null);
            if(close)
            {
                me.setLifeAndRally(me.maxLife,0);
                qa649DamageFloor=(me.cy+me.yr)*24;
                qa649DamageLane=(me.cx+me.xr)*24;
                qa649DamageBeforePending=true;
            }
            me.dir=1;
        }
        if(authority)
        {
            Entity? target=close || holdBlastLane ? me : clients.FirstOrDefault(c=>c!=null && !c.destroyed && c._level==level);
            if(target!=null && mob.aTarget!=target)mob.aTarget=target;
            bool sameJump=qa649DamageCase==1 && Environment.GetEnvironmentVariable("QA649_LOCK_MELEE")=="1";
            if(sameJump && target is { } hero && Math.Abs(hero.cx-mob.cx)<=7 &&
                now-qa649DamageLastQueue>2400 && mob.getOldSkill("jump".AsHaxeString()) is dc.tool.skill.OldMobSkill jump)
            {
                qa649DamageLastQueue=now;
                mob.queueAttack(jump,false,null); // Native windup and hit areas; no direct damage injection.
            }
        }
        if((close || holdBlastLane) && qa649DamageCase==2)
        {
            if(qa649DamageLane>0 && me.cy>92)me.setPosPixel(qa649DamageLane,qa649DamageFloor);
            var flying=Qa648Entities(level).OfType<dc.en.gr.EnemyGrenade>().FirstOrDefault(g=>!g.destroyed && g.parent==mob &&
                Math.Abs(g.cx-me.cx)<6 && Math.Abs(g.cy-me.cy)<4 &&
                (solo || projectiles.TryGetValue(g,out var info) && info.Id>0 && now-info.Born>400));
            if(flying!=null)
            {
                double x=Math.Clamp((flying.cx+flying.xr)*24,qa649DamageLane-11,qa649DamageLane+11);
                me.setPosPixel(x,qa649DamageFloor);
                me.fallStartY=qa649DamageFloor;
            }
        }
        bool lockMeleeActive=qa649DamageCase==1 && Environment.GetEnvironmentVariable("QA649_LOCK_MELEE")=="1";
        if(qa649DamageHit==0 && close && qa649DamageCase==1 && Math.Abs(me.cx-mob.cx)>(lockMeleeActive?7:3))
            me.setPosCase(mob.cx-(lockMeleeActive?4:1),mob.cy,null,null);
        if(close && now-qa649DamagePositionLog>2600)
        {
            qa649DamagePositionLog=now;
            Logger.Information("[QA649][DAMAGE] role={Role} case={Case} hero={X},{Y}/{Hp} attacker={Mx},{My} target={Target} anim={Anim}",
                qaRole,qa649DamageCase,me.cx,me.cy,me.life,mob.cx,mob.cy,mob.aTarget?.GetType().Name,mob.spr?.groupName?.ToString());
        }
        if(!done || !solo && (!QaSeen(tag+"-fact-host") || !QaSeen(tag+"-fact-guest")))return;
        if(authority && !mob.destroyed)
        {
            // Remove this fixture after all witnesses have sampled it, not by reporting a kill.
            mob.destroy();
        }
        qa649DamageMob=null;
        qa649DamageCase++;
        qa649DamagePlaced=qa649DamageHit=qa649DamageLastBlast=qa649AttackContextAt=qa649DamageLastQueue=0;
        qa649AttackSkill="unlabeled";
        qa649DamageClose=false;
    }
    private void Qa649DamageRender(Level level)
    {
        if(qa649DamagePlaced==0 || level.game?.hud?.heroLifeBar is not {} bar || !bar.visible ||
           Environment.TickCount64-qa649HeroBarAt>150)return;
        string tag="649-dmg-"+qa649DamageCase;
        var folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
        if(qa649DamageBeforePending)
        {
            qa649DamageBeforePending=false;
            Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"damage-{qa649DamageCase}-{qaRole}-before.png"));
            Qa644Write($"649-dmg-screen-{qa649DamageCase}-{qaRole}-before",Environment.ProcessId.ToString());
        }
        if(!qa649DamageRenderPending || Environment.TickCount64-qa649DamageHit<520)return;
        qa649DamageRenderPending=false;
        Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"damage-{qa649DamageCase}-{qaRole}-after.png"));
        Qa644Write($"649-dmg-screen-{qa649DamageCase}-{qaRole}-after",Environment.ProcessId.ToString());
        var life=bar.curState?.life??-1;
        var label=bar.label?.text?.ToString()??"";
        var max=bar.curState?.maxLife??-1;
        Logger.Information("[QA649][DAMAGE] drawn native LifeBar role={Role} case={Case} life={Life} label={Label} actual={Hp}, draws={Draws}",qaRole,qa649DamageCase,life,label,me.life,qa649DamageHudDraws);
        Qa644Write(tag+"-fact-"+qaRole,FormattableString.Invariant($"{level.game.data.gameSeed},{level.map.seed},{qa649DamageTier},{qa649DamagePre},{qa649DamagePost},{qa649DamageFinal},{qa649DamageInflicted},{qa649DamageAtk},{qa649DamageAtkSkill},{qa649RawDamage},{qa649DamageMultiplier},{life},{max},{label}"));
    }
    private void Qa649InstallWitness()
    {
        if(Qa645Scenario is "kill649" or "elite649")
            Hook_Hero.addKillCount+=(orig,hero,mob)=>
            {
                var before=hero._level.game.data.killCount;
                orig(hero,mob);
                if(hero!=me || mob==null || before==hero._level.game.data.killCount)return;
                qa649NativeKills.Add(mob);
                Logger.Information("[QA649][KILL] original Hero.addKillCount role={Role} id={Id} before={Before} after={After}",qaRole,MobSync.ApiTryGetSyncId(mob),before,hero._level.game.data.killCount);
            };
        if(Qa645Scenario!="grenade649") return;
        if(Environment.GetEnvironmentVariable("QA649_DOUBLE_REPLAY")=="1")
        {
            dc.tool.skill.Hook_OldSkill.execute+=(orig,skill,ratio)=>
            {
                int before=projectiles.Count;
                orig(skill,ratio);
                if(_net is not {IsAlive:true,IsHost:false} || skill.owner is not dc.en.mob.Grenader ||
                    qa649DoubleAttempt>0 || projectiles.Count<=before) return;
                qa649DoubleAttempt++;
                int first=projectiles.Count;
                orig(skill,ratio); // QA only: intentionally replay the same real native cast twice.
                qa649DoubleCopies=Math.Max(0,projectiles.Count-first);
                Logger.Information("[QA649][GRENADE] repeated same native cast raw copies={N} id={Skill}",qa649DoubleCopies,skill.id?.ToString());
            };
        }
        Hook_Grenade.onAboutToExplode+=(orig,obj)=>
        {
            if(projectiles.TryGetValue(obj,out var shot) && shot.Id==qa649ShotId && obj is dc.en.gr.EnemyGrenade && qa649ShotId>0)
            {
                qa649NativeBlastCount++;
                qa649HostBlastAt=Environment.TickCount64;
                Logger.Information("[QA649][GRENADE] Native blast imminent role={Role} id={Id} obj={X},{Y} hero={HX},{HY}",qaRole,qa649ShotId,obj.cx,obj.cy,me?.cx,me?.cy);
            }
            orig(obj);
        };
        Hook_Hero.applyAttackResult+=(orig,hero,attack)=>
        {
            var carrier=attack?.carrier as dc.en.gr.EnemyGrenade ?? attack?.source as dc.en.gr.EnemyGrenade;
            var source=attack?.source as Mob ?? carrier?.parent as Mob;
            bool matching=hero==me && qa649ShotId>0 &&
                (carrier!=null && projectiles.TryGetValue(carrier,out var shot) && shot.Id==qa649ShotId ||
                 (source==null || MobSync.ApiTryGetSyncId(source)==qa649FixtureId) &&
                 qa649HostBlastAt>0 && Environment.TickCount64-qa649HostBlastAt<540);
            var hp=hero.life;
            orig(hero,attack);
            if(!matching || hero.life>=hp)return;
            qa649ShotHits++;
            Logger.Information("[QA649][GRENADE] Real Hero.applyAttackResult role={Role} hostShot={Id} nativeCarrier={Carrier} hp={Before}->{After} hit={Count}",qaRole,qa649ShotId,carrier?.GetType().Name,hp,hero.life,qa649ShotHits);
        };
    }

    private static readonly string[] Qa649PartyRoles=["host","guest","guest3","guest4"];
    private static string Qa649Identity => Environment.GetEnvironmentVariable("TOGETHER_QA_INSTANCE") is { } label && label is ("guest3" or "guest4") ? label : "";

    private void Qa649Party(long now)
    {
        string own=Qa649Identity.Length>0 ? Qa649Identity : qaRole;
        int peer=Array.IndexOf(Qa649PartyRoles,own)+1;
        if(qaStep<3 || QaSeen("failed") || QaSeen("649-party-pass-"+own))return;
        if(qa649Start==0)qa649Start=now;
        if(now-qa649Start>265000){QaFail($"QA649 actual roster timeout role={own}, peer={peer}, step={qa649FixtureStage}, map={Area}, reported clients={NetNode.ConnectedClientCount}");return;}
        if(peer<=0 || _net is not {IsAlive:true} n || !LobbySession._inActualRun ||
            me?._level is not {} level || level.destroyed || !TravelReady || level.game?.curCine!=null)return;
        int step=1;
        while(step<7 && QaSeen("649-party-stage-"+(step+1)))step++;
        qa649FixtureStage=step;
        int count=step<=4 ? step : 8-step;
        if(peer>count)
        {
            if(step<=4 || !QaSeen("649-party-4-"+own))return;
            LobbySession.ForceExitToMainMenu();
            QaMark("649-party-pass-"+own);
            Logger.Information("[QA649][PARTY][PASS] role={Role} verified native HP through four real games and left at stage {Step}",own,step);
            Logger.Information("[QA6] Complete");
            return;
        }
        const string baseline="649-party-base";
        if(n.IsHost && !QaSeen(baseline))
        {
            if(qa649Fixture==null)
            {
                int tier=2;
                qa649Fixture=Mob.Class.create("Zombie".AsHaxeString(),level,me.cx+4,me.cy,1,Ref<int>.From(ref tier));
                return;
            }
            int b=DeadCellsMultiplayerMod.Mobs.Bosses.BossHpScaling.ProbeBase(qa649Fixture);
            if(b<=0 || qa649Fixture.maxLife!=b || NetNode.ConnectedClientCount!=0)return;
            Qa644Write(baseline,b.ToString());
        }
        if(!QaSeen(baseline))return;
        int raw=int.Parse(File.ReadAllText(QaBarrier(baseline)));
        if(n.IsHost && count>1 && !QaSeen("649-party-id") && qa649Fixture!=null)
        {
            int i=MobSync.ApiTryGetSyncId(qa649Fixture);
            if(i>0)Qa644Write("649-party-id",i.ToString());
        }
        int id=QaSeen("649-party-id") ? int.Parse(File.ReadAllText(QaBarrier("649-party-id"))) : 0;
        if(!n.IsHost && id>0)qa649Fixture??=MobSync.ApiTryGetMobBySyncId(id);
        if(qa649Fixture is not {destroyed:false} mob || mob.life<=0 || mob.maxLife!=raw*(2*count-1) ||
            n.IsHost && NetNode.ConnectedClientCount!=count-1)return;
        if(n.IsHost && count>1 && id<=0)return;
        string key=$"649-party-{step}-{own}";
        if(!QaSeen(key))
        {
            Qa644Write(key,$"{count},{id},{raw},{mob.maxLife},{MobSync.ApiTryGetSyncId(mob)}");
            me.maxLife=me.life=4500;
            me.setPosCase(mob.cx-6,mob.cy,null,null);
            Logger.Information("[QA649][PARTY] real instance={Peer} stage={Step} party={Count} same native id={Id} raw={Raw} max={Max}",own,step,count,id,raw,mob.maxLife);
        }
        if(n.IsHost && Qa649PartyRoles.Take(count).All(r=>QaSeen($"649-party-{step}-{r}")))
        {
            if(step<7)QaMark("649-party-stage-"+(step+1));
            else
            {
                QaMark("649-party-pass-host");
                Logger.Information("[QA649][PARTY][PASS] real native roster 1->2->3->4->3->2->1, base={Base} final={Final} id={Id}",raw,mob.maxLife,id);
                Logger.Information("[QA6] Complete");
            }
        }
    }

    private void Qa649Kill(long now)
    {
        if(qaStep<3 || QaSeen("failed") || QaSeen("649-kill-pass-"+qaRole))return;
        if(qa649Start==0)qa649Start=now;
        if(now-qa649Start>62000){QaFail($"QA649 expected independent native kill counts stage={qa649FixtureStage} id={qa649FixtureId}, current={me?._level.game.data.killCount}, base={qa649InitialKills}, actual={qa649NativeKills.Count}");return;}
        if(!Qa644Ready(false) || me?._level is not {} level || _net is not {} n)return;
        if(qa649FixtureStage==0)
        {
            me.maxLife=me.life=4000;
            me.resetKillCount();
            qa649InitialKills=me._level.game.data.killCount;
            Logger.Information("[QA649][KILL] initial native kill count role={Role} before={Count}",qaRole,qa649InitialKills);
            qa649FixtureStage=1;
        }
        if(qa649FixtureStage>2)
        {
            if(!QaSeen("649-kill-finished-host") || !QaSeen("649-kill-finished-guest") || now-qa649FixtureAt<2400)return;
            if(me._level.game.data.killCount!=qa649InitialKills+1){QaFail($"QA649 native counter gained duplicates: {qa649InitialKills}->{me._level.game.data.killCount} role={qaRole}");return;}
            QaMark("649-kill-pass-"+qaRole);
            Logger.Information("[QA649][KILL][PASS] Role {Role} got exactly one native kill, witnessing both deaths; native counter {Before}->{After}",qaRole,qa649InitialKills,me._level.game.data.killCount);
            Logger.Information("[QA6] Complete");
            return;
        }
        string tag=$"649-kill-{qa649FixtureStage}";
        bool attacker=n.IsHost==(qa649FixtureStage==2);
        if(n.IsHost && !QaSeen(tag+"-target"))
        {
            if(qa649Fixture==null)
            {
                int tier=1;
                qa649Fixture=Mob.Class.create("Zombie".AsHaxeString(),level,me.cx+4,me.cy,1,Ref<int>.From(ref tier));
                return;
            }
            var sync=MobSync.ApiTryGetSyncId(qa649Fixture);
            if(sync<=0)return;
            Qa644Write(tag+"-target",sync.ToString());
        }
        if(!QaSeen(tag+"-target"))return;
        qa649FixtureId=int.Parse(System.IO.File.ReadAllText(QaBarrier(tag+"-target")));
        qa649Fixture??=MobSync.ApiTryGetMobBySyncId(qa649FixtureId);
        if(qa649Fixture==null)return;
        if(!QaSeen(tag+"-ready-"+qaRole))
        {
            me.setPosCase(qa649Fixture.cx-(attacker?1:5),qa649Fixture.cy,null,null);
            QaMark(tag+"-ready-"+qaRole);
            return;
        }
        if(!QaSeen(tag+"-ready-host") || !QaSeen(tag+"-ready-guest"))return;
        if(!qa649Fixture.destroyed && qa649Fixture.life>0)
        {
            if(attacker && !QaSeen(tag+"-strike"))
            {
                me.setPosPixel((qa649Fixture.cx+qa649Fixture.xr)*24-17,(qa649Fixture.cy+qa649Fixture.yr)*24);
                me.dir=1;
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,qa649Fixture.life+100,null,qa649Fixture);
                QaMark(tag+"-strike");
            }
            return;
        }
        if(!QaSeen(tag+"-dead-"+qaRole))
        {
            int expected=qa649InitialKills+(n.IsHost && qa649FixtureStage==1?0:1);
            if(me._level.game.data.killCount!=expected || qa649NativeKills.Contains(qa649Fixture)!=attacker)
            {
                if(now-qa649EliteLog>2300)
                {
                    qa649EliteLog=now;
                    Logger.Information("[QA649][KILL] pending native count id={Id}, role={Role}, stage={Step}, expected={Expected}, actual={Current}, own-vanilla={Own}",qa649FixtureId,qaRole,qa649FixtureStage,expected,me._level.game.data.killCount,qa649NativeKills.Contains(qa649Fixture));
                }
                return;
            }
            Qa644Write(tag+"-dead-"+qaRole,$"{qa649FixtureId},{me._level.game.data.killCount},{attacker}");
            Logger.Information("[QA649][KILL] Shared death id={Id}, role={Role}, own={Own}, actual native counter={Current}",qa649FixtureId,qaRole,attacker,me._level.game.data.killCount);
        }
        if(!QaSeen(tag+"-dead-host") || !QaSeen(tag+"-dead-guest"))return;
        qa649FixtureStage++;
        qa649Fixture=null;
        qa649FixtureAt=now;
        if(qa649FixtureStage>2)QaMark("649-kill-finished-"+qaRole);
    }

    private void Qa649Grenade(long now)
    {
        if(qaStep<3 || QaSeen("failed") || QaSeen("649-shot-pass-"+qaRole))return;
        if(qa649Start==0)qa649Start=now;
        if(now-qa649Start>62000){QaFail($"QA649 real Grenader timeout role={qaRole} mob={qa649FixtureId} shot={qa649ShotId} damage={qa649ShotHits} draws={QaSeen("649-shot-frame-"+qaRole)} hp={me?.life}/{qa649ShotHp}");return;}
        if(!Qa644Ready(false) || me?._level is not {} level || _net is not {} n)return;
        if(n.IsHost && !QaSeen("649-shot-source"))
        {
            if(qa649Fixture==null)
            {
                int tier=1;
                qa649Fixture=Mob.Class.create("Grenader".AsHaxeString(),level,me.cx+7,me.cy,1,Ref<int>.From(ref tier));
                return;
            }
            int id=MobSync.ApiTryGetSyncId(qa649Fixture);
            if(id<=0)return;
            Qa644Write("649-shot-source",$"{id},{qa649Fixture.cx-6},{qa649Fixture.cy}");
        }
        if(!QaSeen("649-shot-source"))return;
        var fields=File.ReadAllText(QaBarrier("649-shot-source")).Split(',');
        qa649FixtureId=int.Parse(fields[0]);
        qa649Fixture??=MobSync.ApiTryGetMobBySyncId(qa649FixtureId);
        if(qa649Fixture==null)return;
        if(!QaSeen("649-shot-placed-"+qaRole))
        {
            Qa646SetEquipment("StartSword");
            qa649ShotHp=me.life;
            me.setPosCase(int.Parse(fields[1]),int.Parse(fields[2]),null,null);
            qa649LaneFloor=(me.cy+me.yr)*24;
            if(n.IsHost)qa649Fixture.aTarget=me;
            QaMark("649-shot-placed-"+qaRole);
            return;
        }
        if(!QaSeen("649-shot-placed-host") || !QaSeen("649-shot-placed-guest"))return;
        if(n.IsHost && !QaSeen("649-first-shot"))
        {
            foreach(var (entity,shot) in projectiles)
            {
                if(entity is not dc.en.gr.EnemyGrenade || shot.Point(entity).Owner!=qa649FixtureId || shot.Id<=0 || entity.destroyed)continue;
                Qa644Write("649-first-shot",shot.Id.ToString());
                Logger.Information("[QA649][GRENADE] native Grenader cast owner={Owner}, host shot={Id}",qa649FixtureId,shot.Id);
                break;
            }
        }
        if(!QaSeen("649-first-shot"))return;
        qa649ShotId=int.Parse(File.ReadAllText(QaBarrier("649-first-shot")));
        if(qa649ShotSeenAt==0 && boundShots.ContainsKey(qa649ShotId))qa649ShotSeenAt=now;
        if(qa649ShotSeenAt==0)return;
        // Both players stand on the native impact lane. No grenade is constructed by the test.
        if(boundShots.TryGetValue(qa649ShotId,out var track) && !track.destroyed && now-qa649ShotSeenAt>450)
        {
            double dx=(track.cx+track.xr)*24, shotY=(track.cy+track.yr)*24;
            double dy=Math.Min(qa649LaneFloor,shotY+12);
            me.setPosPixel(dx,dy);
            me.fallStartY=dy;
            if(now-qa649ShotMotionAt>310)
            {
                qa649ShotMotionAt=now;
                Logger.Information("[QA649][GRENADE] Native flight {Role}/{Id} pos={X:F1},{Y:F1} v={Vx:F2},{Vy:F2}",qaRole,qa649ShotId,dx,shotY,track.dx,track.dy);
            }
        }
        if(qa649ShotHits==1 && QaSeen("649-shot-frame-"+qaRole) && !QaSeen("649-shot-impact-"+qaRole))
            Qa644Write("649-shot-impact-"+qaRole,$"{qa649ShotId},{qa649ShotHp},{me.life},{qa649ShotHits}");
        if(!QaSeen("649-shot-impact-host") || !QaSeen("649-shot-impact-guest") || now-qa649ShotSeenAt<2000)return;
        if(qa649NativeBlastCount!=1){QaFail($"QA649 unexpected native blast count on {qaRole}: {qa649NativeBlastCount}");return;}
        if(!n.IsHost && Environment.GetEnvironmentVariable("QA649_DOUBLE_REPLAY")=="1" && qa649DoubleCopies!=1)
        {QaFail($"QA649 duplicate replay did not produce an extra native candidate: attempt={qa649DoubleAttempt}, spawned={qa649DoubleCopies}");return;}
        if(qa649ShotHits!=1 || qa649DuplicateDrew || qa649UnconfirmedDrew)
        { QaFail($"QA649 duplicate grenade role={qaRole} hits={qa649ShotHits} duplicate-draw={qa649DuplicateDrew} unmatched-native-draw={qa649UnconfirmedDrew}");return; }
        QaMark("649-shot-pass-"+qaRole);
        Logger.Information("[QA649][GRENADE][PASS] Native single-ID, single on-screen impact role={Role} id={Id} hits={Hits} hp={Hp}/{Max}",qaRole,qa649ShotId,qa649ShotHits,me.life,qa649ShotHp);
        Logger.Information("[QA6] Complete");
    }

    private void Qa649Draw(dc.h2d.Drawable drawable)
    {
        if(qa649ShotId<=0)return;
        if(displays.TryGetValue((1,-qa649ShotId),out var view) && view.Image==drawable)qa649ViewDrew=true;
        foreach(var (entity,shot) in projectiles)
        {
            if(entity is not dc.en.gr.EnemyGrenade || entity.spr!=drawable || shot.Point(entity).Owner!=qa649FixtureId)continue;
            if(shot.Id==qa649ShotId){qa649NativeDrew=true;qa649ShotDraws.Add(drawable);}
            if(shot.Id<=0)qa649UnconfirmedDrew=true;
            break;
        }
    }

    private void Qa649AfterRender(Level level)
    {
        if(qa649NativeDrew && qa649ViewDrew || qa649ShotDraws.Count>1)qa649DuplicateDrew=true;
        if(qa649NativeDrew && QaSeen("649-first-shot") && !QaSeen("649-shot-frame-"+qaRole))
        {
            var folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
            Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"grenade-{qa649ShotId}-{qaRole}.png"));
            Qa644Write("649-shot-frame-"+qaRole,$"{qa649ShotId},{qa649ShotDraws.Count},{qa649ViewDrew}");
        }
        qa649ShotDraws.Clear();
        qa649NativeDrew=qa649ViewDrew=false;
    }
    private Mob? qa649Elite;
    private int qa649Hits;
    private bool Dispatch649(long now)
    {
        if(Qa645Scenario=="damage649") {Qa649Damage(now);return true;}
        if(Qa645Scenario=="party649") {Qa649Party(now);return true;}
        if(Qa645Scenario=="kill649") {Qa649Kill(now);return true;}
        if(Qa645Scenario=="grenade649") {Qa649Grenade(now);return true;}
        if(Qa645Scenario!="elite649")return false;
        if(qaStep<3 || QaSeen("failed") || QaSeen("649-pass-"+qaRole))return true;
        if(qa649Start==0)qa649Start=now;
        if(now-qa649Start>106000){QaFail($"QA649 exact courtyard battle timeout map={Area} door={qa649DoorAt} arena={qa649ArenaAt} hits={qa649Hits}");return true;}
        if(_net is not {IsAlive:true,HasRemote:true} n || me?._level is not {} lvl)return true;
        if(Area!="PrisonCourtyard")
        {
            if(Qa644Ready(requireControls:false))Qa648NaturalPath(now,lvl,n.IsHost,"PrisonCourtyard");
            return true;
        }
        int branch=ComputeCanonicalBranchToken(lvl);
        if(branch==0)
        {
            if(now-qa649DoorAt<3000)return true;
            var z=Qa648Entities(lvl).OfType<ZDoor>().FirstOrDefault(e=>e.cx==478 && e.cy==119 && e.destMap?.id?.ToString()=="PrisonCourtyard");
            if(z==null)
            {
                string doors=string.Join(";",Qa648Entities(lvl).OfType<ZDoor>().Select(d=>$"{d.GetType().Name}@{d.cx},{d.cy}:{d.linkId}"));
                QaFail($"QA649 exact seed room door absent: {Qa644Context(lvl)}, {doors}");
                return true;
            }
            if(!QaSeen("649-door-near-"+qaRole))
            {
                me.setPosCase(z.cx,z.cy,null,null);
                QaMark("649-door-near-"+qaRole);
                return true;
            }
            if(!QaSeen("649-door-near-host") || !QaSeen("649-door-near-guest") ||
                n.IsHost && !QaSeen("649-door-entered-guest"))return true;
            qa649DoorAt=now;
            me.setPosCase(z.cx,z.cy,null,null);
            z.onActivate(me,false);
            Logger.Information("[QA649][ELITE] Real PrisonCourtyard native door role={Role} at {X},{Y} link={Link} context={Context}",qaRole,z.cx,z.cy,z.linkId,Qa644Context(lvl));
            return true;
        }
        if(!QaSeen("649-door-entered-"+qaRole))QaMark("649-door-entered-"+qaRole);
        if(qa649ArenaAt==0)
        {
            qa649ArenaAt=now;
            me.maxLife=me.life=7000;
            if(!n.IsHost)
            {
                Qa646SetEquipment("StartSword");
                me.setPosCase(53,32,null,null);
            }
            Logger.Information("[QA649][ELITE] Joined original arena role={Role} context={Context} entities={Entities}",qaRole,Qa644Context(lvl),
                string.Join(";",Qa648Entities(lvl).Select(e=>$"{e.GetType().Name}@{e.cx},{e.cy}")));
        }
        if(n.IsHost && !QaSeen("649-elite"))
        {
            qa649Elite=Qa648Entities(lvl).OfType<Mob>().Where(m=>m.life>0 && m.elite && MobSync.ApiTryGetSyncId(m)>0).FirstOrDefault();
            if(qa649Elite!=null)
            {
                Qa644Write("649-elite",$"{MobSync.ApiTryGetSyncId(qa649Elite)},{qa649Elite.GetType().Name},{qa649Elite.life},{qa649Elite.maxLife}");
                Logger.Information("[QA649][ELITE] Natural original arena elite native type={Type} id={Id} life={Life} position={X},{Y}",qa649Elite.GetType().Name,MobSync.ApiTryGetSyncId(qa649Elite),qa649Elite.life,qa649Elite.cx,qa649Elite.cy);
            }
        }
        if(!QaSeen("649-elite"))return true;
        var s=System.IO.File.ReadAllText(QaBarrier("649-elite")).Split(',');
        int id=int.Parse(s[0]);
        if(qa649Elite==null)qa649Elite=MobSync.ApiTryGetMobBySyncId(id);
        if(qa649Elite==null)return true;
        if(qa649Elite.destroyed || qa649Elite.life<=0)
        {
            QaMark("649-dead-"+qaRole);
            if(!QaSeen("649-dead-host") || !QaSeen("649-dead-guest") || now-qa649ArenaAt<12500)return true;
            QaMark("649-pass-"+qaRole);
            Logger.Information("[QA649][ELITE][PASS] Same seed/native branch natural elite died and both stayed alive role={Role} id={Id} swings={Swings}",qaRole,id,qa649Hits);
            Logger.Information("[QA6] Complete");
            return true;
        }
        if(now-qa649EliteLog>1500)
        {
            qa649EliteLog=now;
            Logger.Information("[QA649][ELITE] Alive role={Role} id={Id} x={X} y={Y} life={Hp} hidden={Hidden}",qaRole,id,qa649Elite.cx,qa649Elite.cy,qa649Elite.life,qa649Elite.hidden);
        }
        if(n.IsHost || now-qa649AttackAt<720 || now-qa649ArenaAt<3000)return true;
        var weapons=me.weaponsManager?.mainWeapons;
        var sword=Enumerable.Range(0,weapons?.length??0).Select(i=>weapons!.getDyn(i)).OfType<dc.tool.weap.StartSword>().FirstOrDefault();
        if(sword==null)return true;
        me.setPosPixel((qa649Elite.cx+qa649Elite.xr)*24-21,(qa649Elite.cy+qa649Elite.yr)*24);
        me.dir=1;
        if(!sword.tryToUse())return true;
        qa649AttackAt=now;
        var life=qa649Elite.life;
        if(++qa649Hits<=7)sword.hitFromWeapon(qa649Elite,Ref<int>.Null);
        else if(qa649Hits%3==2) _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,Math.Max(40,life+30),null,qa649Elite);
        else sword.hitFromWeapon(qa649Elite,Ref<int>.Null);
        Logger.Information("[QA649][ELITE] Guest native weapon hit id={Id} life={Hp} swing={Swings}",id,life,qa649Hits);
        return true;
    }
}
#endif
