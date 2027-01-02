using dc.en;
using dc.en.gr;
using dc.tool;
using dc.tool.atk;
using ModCore.Utilities;
using W=dc.tool.weap;
using HostMobs=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using HaxeProxy.Runtime;
using AffixData=Hashlink.Virtuals.virtual_allowStacking_bonusItem_chance_color_commonProps_costImpact_desc_forbiddenAffixes_forbiddenItem_forbiddenTags_group_icon_id_index_itemRestriction_keepOnReroll_pickForTwitch_props_requiredTags_sortPriority_synergy_;
using DeadCellsMultiplayerMod.Ghost.GhostBase;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Dictionary<int,int> partyShotContacts=new();
    private long partyAttackWarningAt;
    private void ClearPartyShots()=>partyShotContacts.Clear();

    private void InstallPartyAttacks()
    {
        Hook_Weapon.doAreaEffect+=(orig,w,area)=>
        {
            if(fireInCombat && area!=null && w is not W.Spear && !w.destroyed && SameNativeProxy(w.owner,me))
                CheckPartyAttack(w,null,null,area,default);
            orig(w,area);
        };
        // #35830 calls the base method first, then resets n and counts
        // hittable mobs. Only the final n is valid for this swing (#35831).
        W.Hook_Spear.doAreaEffect+=(orig,w,area)=>
        {
            orig(w,area);
            if(fireInCombat && area!=null && !w.destroyed && SameNativeProxy(w.owner,me))
                CheckPartyAttack(w,null,null,area,default);
        };
        Hook_Bullet.dispose+=(orig,b)=>
        {
            if(partyShotContacts.Count!=0)partyShotContacts.Remove(b.__uid);
            orig(b);
        };
        Hook_Explosive.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_FastGrenade.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_FireBomb.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_HolyWater.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_Ice.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_OilBomb.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_RootBomb.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_Stunning.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_ClusterBomb.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
        Hook_ClusterBombSub.onTrigger+=(orig,g)=>{CheckPartyBlast(g);orig(g);};
    }

    private void CheckPartyBlast(GrenadeSkill grenade)
    {
        if(fireInCombat && !grenade.destroyed && SameNativeProxy(grenade.parent,me))
            CheckPartyAttack(null,null,grenade,null,default);
    }

    private static (double X,double Y) PartyShotPoint(Bullet b)=>
        ((b.cx+b.xr)*24,(b.cy+b.yr)*24-b.hei*.5);

    private bool TryPartyShot(Bullet b,out (double X,double Y) start)
    {
        start=default;
        if(b.destroyed || b.disabled || b.bulletDelayF>0 || b.atk is not {} a ||
           !SameNativeProxy(a.source,me) && !SameNativeProxy(a.sourceWeapon?.owner,me) ||
           a.baseDmg==null)return false;
        start=PartyShotPoint(b);
        return true;
    }

    private void CheckPartyShot(Bullet b,(double X,double Y) start)
    {
        if(!b.disabled && b.atk!=null)CheckPartyAttack(null,b,null,null,start);
    }

    private void CheckPartyAttack(Weapon? weapon,Bullet? bullet,GrenadeSkill? blast,Area? area,
        (double X,double Y) start)
    {
        try
        {
            long now=Environment.TickCount64;
            if(_net is not {} n || !FriendlyEnabled(n,now) || me is not {destroyed:false} hero ||
               LocalFireSeat(n,now) is not {} seat)return;
            if(weapon!=null && (weapon.item==null || !weapon.item.isGroup(4) && weapon is not W.AlucardShield ||
               weapon.get_curSkillInf()?.power==null))return;
            if(bullet!=null && !SameNativeProxy(bullet._level,hero._level))return;
            // #35943 checks a second, circular tip independently of the
            // shaft. Never overwrite the real weapon's perfectArea or r.
            Area? tip=null;
            if(weapon is W.Whip && area!=null && weapon.get_curSkillInf()?.props?.range is {} tipRadius && tipRadius>0)
            {
                tip=new Area(24*tipRadius,null);
                tip.setRelativePos(hero,area.widPx,0);
            }
            int mask=bullet==null?0:partyShotContacts.GetValueOrDefault(bullet.__uid);
            for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            {
                int bit=1<<id;
                if(id==n.id || (mask&bit)!=0 || !seat.Contains(id) ||
                   !TryGetClientIndex(n.id,id,out int slot) || clientIds[slot]!=id ||
                   clients[slot] is not {destroyed:false,life:>0} ghost ||
                   !SameNativeProxy(ghost._level,hero._level) || !TryGetGhostLogicalPixelPosition(ghost,out var x,out var y))continue;
                AttackData attack;
                FireKind kind;
                if(weapon!=null)
                {
                    bool inside,atTip;
                    ghost.TestingPartyArea=true;
                    try
                    {
                        inside=weapon.canHit(ghost,area);
                        atTip=tip!=null && weapon is W.Whip whip && whip.canHitWith(ghost,tip);
                    }
                    finally { ghost.TestingPartyArea=false; }
                    if(!inside && !atTip)continue;
                    kind=FireKind.Melee;
                    attack=AttackUtils.Class.createFromHeroWeapon(weapon,null);
                    ApplyPartyWeaponModifiers(weapon,attack,n,id,ghost,atTip);
                }
                else if(bullet!=null)
                {
                    if(bullet.atk is not {} original)continue;
                    var end=PartyShotPoint(bullet);
#if TOGETHER_QA
                    if(ffStart!=0 && ffSamples++<5)
                        Logger.Information("[FireFlight] id={Uid} r={R} pos={X},{Y} to={X2},{Y2} target={TX},{TY} size={Width},{Height} power={Base}",
                            bullet.__uid,bullet.radius,start.X,start.Y,end.X,end.Y,x,y,ghost.radius,ghost.hei,original.baseDmg);
#endif
                    if(!PartyTrajectory.Crosses(start.X,start.Y,end.X,end.Y,Math.Max(0,bullet.radius),
                        x,y,ghost.radius,ghost.hei))continue;
                    mask|=bit;
                    partyShotContacts[bullet.__uid]=mask;
                    // Never reuse or mutate the live projectile's data. It can
                    // continue into an enemy after crossing one or more peers.
                    attack=AttackUtils.Class.createFromHero(hero,original.baseDmg,original.sourceTier);
                    attack.sourceWeapon=original.sourceWeapon;
                    attack.sourceItem=original.sourceItem;
                    attack.carrier=bullet;
                    attack.dmgMultiplier=original.dmgMultiplier;
                    attack.critMul=original.critMul;
                    if(original.tags!=null)attack.tags=original.tags.copy();
                    if(original.affixes!=null)attack.affixes=original.affixes.copy();
                    if(original.hitResult is dc.HitResult.Critical)attack.setTag(2,true);
                    kind=FireKind.Projectile;
                }
                else if(blast!=null)
                {
                    if(blast.item?._itemData is not {} data || data.commonProps?.explosionRange is not >0 ||
                       data.props?.power is not {} power)return;
                    double range=data.commonProps.explosionRange.Value;
                    double dx=x-(blast.cx+blast.xr)*24,dy=y-ghost.hei*.5-((blast.cy+blast.yr)*24-blast.hei*.5);
                    if(dx*dx+dy*dy>Math.Pow(range*24+ghost.radius,2))continue;
                    attack=AttackUtils.Class.createFromHeroGrenade(blast,power);
                    attack.dmgMultiplier*=blast.getIntensityFromDist(ghost,range);
                    kind=FireKind.Blast;
                }
                else return;
                int amount=PartyAttackValue(attack,ghost);
#if TOGETHER_QA
                if(ffStart!=0 && weapon!=null)
                    Logger.Information("[FireRollQA] {Json:l}",System.Text.Json.JsonSerializer.Serialize(new {
                        weapon=Kind(weapon.item),cycle=weapon.get_cycle(),last=weapon.isLastCycle(),amount,
                        crit=attack.hitResult is dc.HitResult.Critical,tag=attack.hasTag(2),multi=attack.critMul,
                        rolled=attack.rawFinalDmg,tier=attack.sourceTier,scale=attack.dmgMultiplier,
                        rawCell=ghost.cy,foot=PartyFoot(ghost).Y,feet=y}));
#endif
                if(amount>0)SendFriendly(n,seat,id,kind,amount,x,y);
            }
        }
        catch(Exception error)
        {
            long now=Environment.TickCount64;
            if(now>=partyAttackWarningAt)
            {
                Logger.Warning("[Together] Friendly hit ignored: {Reason}",error.Message);
                partyAttackWarningAt=now+5000;
            }
        }
    }

    private static double RichDiggerBonus(Weapon w)
    {
        var key="FilthyRich".AsHaxeString();
        if(!w.item.hasAffix(key))return 1;
        int money=w.owner._level.game.data.money;
        var row=dc.Data.Class.affix.byId.get(key);
        if(row is Hashlink.Proxy.Objects.IHashlinkFieldObject fields &&
           fields.GetFieldValue("props") is Hashlink.Proxy.Objects.IHashlinkFieldObject props)
            return PartyWeaponRules.RichBonus(money,Convert.ToInt32(props.GetFieldValue("count")),
                Convert.ToDouble(props.GetFieldValue("prct")));
        if(row is HaxeProxyBase proxy && proxy.ToVirtual<AffixData>()?.props is {count:>0,prct:not null} v)
            return PartyWeaponRules.RichBonus(money,v.count.Value,v.prct.Value);
        return 1;
    }

    private static int? PartyCell(dc.level.LevelMap map,int x,int y)
    {
        if((uint)x>=(uint)map.wid || (uint)y>=(uint)map.hei)return 1; // native map edge
        int i=x+y*map.wid;
        return map.collisions is {} grid && (uint)i<(uint)grid.length && grid.getDyn(i) is int f?f:null;
    }

    // #860 puts y=3360 in (140,0) while a standing Hero is at
    // (139,1). CaptureHybridPosition normalizes the combat owner only.
    // Read the same cell for non-owners without moving the remote body.
    private static (int Y,double Yr) PartyFoot(GhostKing ghost)
    {
        int y=ghost.cy;
        double yr=ghost.yr;
        return yr==0 && y>0 && HostMobs.ReplicaFloor(ghost._level,ghost.cx,y,y*24.0)
            ?(y-1,1):(y,yr);
    }

    private static bool PartyWall(Weapon w,GhostKing ghost)
    {
        var map=w.owner._level.map;
        int dir=w.owner.dir,y=PartyFoot(ghost).Y;
        bool Solid(int x)=>(PartyCell(map,x,y)&1)==1 || (PartyCell(map,x,y-1)&1)==1;
        return PartyWeaponRules.AgainstWall(Solid(ghost.cx+dir),Solid(ghost.cx+dir*2),dir,ghost.xr);
    }

    private static bool PartyAir(GhostKing ghost)
    {
        var map=ghost._level.map;
        var (y,yr)=PartyFoot(ghost);
        int x=ghost.cx,i=x+y*map.wid;
        if((uint)x>=(uint)map.wid || (uint)y>=(uint)map.hei || map.groundYr is not {} floor ||
           (uint)i>=(uint)floor.length || floor.getDyn(i) is not double ground ||
           PartyCell(map,x,y) is not int cell || PartyCell(map,x,y+1) is not int below)return false;
        return PartyWeaponRules.Airborne(cell,below,ground,ghost.xr,yr,ghost.dy,ghost.ignoreSlopes);
    }

    // #18486 sets critMul, but weapon hitFromWeapon decides tag 2.
    // Read only pure owner/cycle conditions here. Running hitFromWeapon
    // on a party avatar can advance a combo or award resources twice.
    private static void ApplyPartyWeaponModifiers(Weapon w,AttackData attack,NetNode net,int target,GhostKing ghost,bool atTip)
    {
        var skill=w.get_curSkillInf();
        bool skillCrit=skill?.canCrit==true;
        if(w is W.BehemothHammer hammer && skill?.props?.threshold is >0)
        {
            var charge=PartyWeaponRules.HammerRatio(hammer.hammerChargeF,
                skill.props.threshold.Value,w.item.hasAffix("InstantCharge".AsHaxeString()));
            attack.dmgMultiplier*=1+charge;
            attack.setTag(2,charge>=1);
            return;
        }
        if(w is W.QuickSword sword && sword.itemInf?.props is {count:>0,prct:not null} bonus)
        {
            // #35713 uses the chain length BEFORE incrementing it.
            int threshold=bonus.count.Value;
            attack.dmgMultiplier+=bonus.prct.Value*Math.Clamp((double)sword.chainHits/threshold,0,1);
            attack.setTag(2,skillCrit && sword.chainHits>threshold);
            return;
        }
        if(w is W.GoldDigger pick)
        {
            attack.setTag(2,pick.evolved); // #35445 and #35447, including equality hysteresis
            attack.critMul*=RichDiggerBonus(w);
            return;
        }
        if(w is W.GiantKiller killer)
        {
            attack.setTag(2,false); // #35433, allies are neither elite nor boss
            if(w.isLastCycle() && w.item.hasAffix("GodSlayer".AsHaxeString()))
                attack.dmgMultiplier+=killer.godSlayerBuff;
            return;
        }
        if(w is W.AlucardShield)attack.addTag(30);
        if(w is W.Whip)attack.addTag(7);
        if(w is W.Comb)attack.setTag(15,true);
        bool? crit=w switch
        {
            W.DualDaggers or W.MachetePistol or W.SkulBone=>w.isLastCycle(), // #35785
            W.Spear spear=>spear.n>1,
            W.KingsSpear=>w.owner.cd.fastCheck.exists(1543503872), // #35552
            W.AlucardShield=>w.get_cycle()>=3 || w.owner.cd.fastCheck.exists(1346371584), // #35198–9
            W.ImpaleSpear=>PartyWall(w,ghost),
            W.Comb=>PartyAir(ghost),
            W.Whip=>atTip,
            W.Crowbar=>w.owner.cd.fastCheck.exists(1302331392), // #35347, ally is not a beast
            W.CupidityDagger=>skillCrit && w.owner.cd.fastCheck.exists(1306525696), // #35353
            W.DashSword=>w.get_cycle()==0, // #35367, no enemy-only mark on a player
            W.Misericord=>PartyWeaponRules.LowTarget(net.RemoteLifeRatio(target),.5,false),
            W.QuickFists=>skillCrit && PartyWeaponRules.LowTarget(net.RemoteLifeRatio(target),
                w.itemInf?.props?.prct??0,true),
            W.OilSword=>w.owner.cd.fastCheck.exists(1329594368|(w.item.permanentId&2097151)), // #35651
            W.ParryBlade=>w.owner.cd.fastCheck.exists(1453326336|(w.item.permanentId&2097151)), // #35662
            W.dual.SnakeSwordSwap=>true, // #35800
            W.dual.SnakeSwordBase=>w.owner.cd.fastCheck.exists(1312817152), // #35811
            W.BroadSword or W.EvilSword or W.PureNail or W.WreckingBall=>skillCrit,
            W.GiantStaff staff=>staff.shouldCrit,
            W.HeavyAxe axe=>skillCrit && axe.shouldCrit,
            W.RhythmicBlade blade=>blade.shouldCrit,
            W.Club club=>club._isFullCharge,
            W.SpeedBlade=>skillCrit && w.owner.hasAnySpeedBuff(),
            W.Trident=>w.get_cycle()==2,
            W.TPSword tp=>tp.isCrit,
            W.ElbowBlades elbow=>w.get_cycle()==0 || elbow.firstHitSuccess,
            W.LowHealth low=>low.checkCondition(),
            W.Rapier rapier=>rapier.canCrit || w.owner.cd.fastCheck.exists(1275068416) ||
                w.owner.cd.fastCheck.exists(1539309568), // #35722
            W.PerfectHalberd=>skillCrit && !w.owner.cd.fastCheck.exists(1296039936), // #35670
            W.RevengeSword=>w.owner.curseCounter>0 || w.cd.fastCheck.exists(1272971264), // #35730
            _=>null
        };
        if(crit.HasValue)attack.setTag(2,crit.Value);
    }

    private static int PartyAttackValue(AttackData attack,GhostKing target)
    {
        if(attack==null || attack.hasNoBaseDamage() || target.attackTarget==null)return 0;
        attack.lastHitTarget=target;
        // #6805 converts the initial Normal to the game's Critical singleton
        // on tag 2. #36019 compares that singleton by identity. Constructing a
        // proxy Critical here leaves the damage unmultiplied even on a crit.
        AttackUtils.Class.updateHitResult(attack,target);
        if(attack.hitResult is not (dc.HitResult.Normal or dc.HitResult.Critical))return 0;
        // Avoid hit()/preAttack(): no knockback, procs or rewards on the stand-in.
        AttackUtils.Class.updateDamages(attack,target);
        return attack.finalDmg;
    }
}
