using dc.en;
using dc.en.mob.boss;
using dc.en.mob.boss.gardener;
using dc.tool.skill;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // No action clock or local RNG replica. These bodies are born outside
    // both OldSkill and Bullet. Reuse the ordered boss attack stream.
    private static bool EarlyBossLive(Mob boss,NetNode? n) =>
        n is {IsAlive:true,CombatPartySize:>1,LeadsResidentMotion:false} &&
        LobbySession._inActualRun && !IsResidentFollower(n) &&
        boss is {destroyed:false,life:>0,_level:{destroyed:false,map:not null} level} &&
        (boss is TimeKeeper {isBeaten:false} or GardenerBoss {isBeaten:false}) &&
        SameNativeMobLevel(level,currentLevel) && IsSyncMob(boss) &&
        !HasResidentBranchPresentation(boss) &&
        SameNativeMobLevel(level,ModEntry.me?._level) &&
        (n.DrivesCombat || ModEntry.Instance?.CombatSourceOnThisFloor()==true);

    private static void PublishEarlyBody(Mob boss,string skill,int payload,double x,double y)
    {
        if(payload<=0 || LobbySession.NetRef is not {DrivesCombat:true} n || !EarlyBossLive(boss,n) ||
           !TryGetMobSyncId(boss,out int id) || !TryGetCurrentLevelIdentityToken(out int identity))return;
        PublishHostMobAttack(n,boss,skill,false,payload,id,identity,n.id,x,y,NormalizeDir(boss.dir));
    }

    private static void ReceiveEarlyBody(Mob boss,string skill,int? payload,bool area,int peer,long seq,double x,double y)
    {
        var n=LobbySession.NetRef;
        if(!IsClient(n) || area || seq<=0 || peer!=(n?.LocalSeat?.Owner??1) ||
           !EarlyBossLive(boss,n) || !TryGetMobSyncId(boss,out _) || IsMobCulledLocally(boss))return;
        try
        {
            if(skill==EarlyBossCue.Rain && boss is TimeKeeper clock)
                ReplayRain(clock,payload,seq);
            else if(skill==EarlyBossCue.Seed && boss is GardenerBoss gardener)
                ReplaySeed(gardener,payload,seq,x,y);
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobsSync] Could not initialise {Skill} body for turn {Seq}",skill,seq);
        }
    }

    [ThreadStatic] private static TimeKeeperSword? replayingRain;

    // #7468 PC1212: unlike the random spread, this branch follows the
    // nemesis even past the edge of the room raster (e.g. 87 vs 53..79).
    // A recent position in this same combat seat is the extra witness.
    private static bool RainAtPlayer(TimeKeeper boss,int cx,int walkY)
    {
        if(LobbySession.NetRef?.LocalSeat is not {} seat)return false;
        for(int peer=1;peer<=PartyLimits.MaxPlayers;peer++)
            if(seat.Contains(peer) && TryResolveClientDirectPlayerCombatTarget(boss,peer,out var hero) &&
               SameNativeMobLevel(boss._level,hero._level) &&
               EarlyBossCue.NearRainTarget(cx,walkY,hero.cx,hero.cy))return true;
        return false;
    }

    private static void ReplayRain(TimeKeeper b,int? payload,long seq)
    {
        // #7468, PCs 1210 and 1329. Both branches use walkY-10. The first
        // follows nemesisTarget, which can be on either edge of the arena.
        var level=b._level;
        var map=level.map;
        if(!EarlyBossCue.ReadCell(EarlyBossCue.Rain,payload,map.wid,map.hei,out int cx,out int cy) ||
           cy+10>=map.hei || b.bossRoom is not {} room ||
           Math.Abs(cy+10-b.cy)>12)return;
        // The arena marker can extend beyond the room ID raster, notably
        // along the east side. #7468 pc1311..1328 draws in 1..width-1.
        bool inBattle=b.battleZone is {} z &&
            EarlyBossCue.InRainZone(cx,room.x,z.cx,z.width);
        if(!inBattle && map.getRoomAt(cx,cy+10)?.id!=room.id && !RainAtPlayer(b,cx,cy+10))
        {
#if TOGETHER_QA
            Log.Information("[KeeperRainQA] rejected {Seq} at {X}/{Y}, origin={RoomX} offset={Cx} width={W}",
                seq,cx,cy,room.x,b.battleZone?.cx,b.battleZone?.width);
#endif
            return;
        }
        var sword=new TimeKeeperSword(b,level,cx,cy);
        var saved=replayingRain;
        replayingRain=sword;
        try
        {
            sword.init();
#if TOGETHER_QA
            QaEarlyBody("rainInit",b,sword,payload??0,seq,active:sword.area!=null && !sword.hasGravity);
#endif
        }
        finally{replayingRain=saved;}
        // The original audio call lives in #7468, outside the sword.
        var resource=b.getOldSkillInfos("swordRain".AsHaxeString())?.sfxRelease;
        var loader=dc.hxd.Res.Class.get_loader();
        if(resource!=null && loader!=null && loader.exists(resource) && loader.load(resource)?.toSound() is {} clip)
            level.lAudio?.playEventOn(clip,sword,null,null,null);
    }

    private static void ReplaySeed(GardenerBoss b,int? payload,long seq,double x,double y)
    {
        var map=b._level.map;
        if(!EarlyBossCue.ReadLaunch(payload,x,y,map.wid,map.hei,b.mainRoomLeftX,b.mainRoomRightX,
               out int cx,out int cy,out int target,out double impulse) ||
           b.bossRoom is not {} room || map.getRoomAt(cx,cy+3)?.id!=room.id ||
           b.seeds==null || b.mushesCx==null)return;
        // #9413 PCs 24..80. #9444 only chooses the vertical impulse,
        // calls bump and assigns pickedCx. Keep the original physics,
        // collisions, destroy, onTouchGround and initMushroom callbacks.
        var seed=new GardenerSeed(b,cx,cy);
        // #9455 -> #859 draws an independent xr. #9443 uses this
        // fraction on every flight step, including its .05 dead zone.
        seed.xr=x/24-cx;
        seed.updateLastSprPos();
        seed.init();
        seed.bump(0,impulse,true);
        seed.pickedCx=target;
        b.mushesCx.push(target-1);
        b.mushesCx.push(target);
        b.mushesCx.push(target+1);
        b.seeds.push(seed);
#if TOGETHER_QA
        QaEarlyBody("seedLaunch",b,seed,payload??0,seq,target,seed.bdy,!seed.done);
#endif
    }

    private sealed class KeeperMove(TimeKeeper b,string skill,int key,long seq)
    {
        internal readonly TimeKeeper Boss=b;
        internal readonly string Skill=skill;
        internal readonly long Seq=seq;
        internal int Key=key;
        internal bool Used;
    }
    [ThreadStatic] private static KeeperMove? keeperMove;

    private static int? CaptureKeeperMove(TimeKeeper b,string skill,Action original)
    {
        if(!EarlyBossLive(b,LobbySession.NetRef)){original();return null;}
        var old=keeperMove;
        var turn=new KeeperMove(b,skill,0,0);
        keeperMove=turn;
        try
        {
            original();
            int key=skill==EarlyBossCue.Smoke ? FinishKeeperSmoke(turn) : turn.Key;
            return key>0 ? key : null;
        }
        finally{keeperMove=old;}
    }

    private static bool PlaceKeeperDash(TimeKeeper b,string skill,int? key,int dir,long seq,double x,double y)
    {
        if(!EarlyBossLive(b,LobbySession.NetRef))return true;
        var map=b._level.map;
        if(seq<=0 || dir is not (-1 or 1) || !double.IsFinite(x) || !double.IsFinite(y) ||
           x<24 || x>=map.wid*24.0 || y<24 || y>=map.hei*24.0 ||
           Math.Abs(y-GetWorldY(b))>12*24 || IsMobCulledLocally(b) || b.bossRoom is not {} room)return false;
        int cx=(int)(x/24),cy=(int)(y/24);
        bool grounded=ReplicaFloor(b._level,cx,cy,y);
        if(grounded)cy--;
        if(map.getRoomAt(cx,cy)?.id!=room.id || skill==EarlyBossCue.Dash &&
           (!EarlyBossCue.ReadJump(key,dir,out int dx,out _) || cx+dx<0 || cx+dx>=map.wid ||
            map.getRoomAt(cx+dx,cy)?.id!=room.id))return false;
        PlaceReplicaFeet(b,x,y);
        if(grounded)FinishPriorKeeperDash(b,seq,skill,y);
        return true;
    }

    private static void PrepareKeeperDash(TimeKeeper b,OldSkill skill,int dir)
    {
        if(dir is not (-1 or 1) || !EarlyBossLive(b,LobbySession.NetRef))return;
        // @30080 reverses facing during prepare. The host publishes AFTER
        // that reversal. #7452 on this seat must stop after this stroke.
        b.dir=-dir;
        b.curDashAttk=1;
        skill.resetCoolDown();
    }

    private static void ReplayKeeperMove(TimeKeeper b,OldSkill skill,ClientMobAttackIntent intent,long seq)
    {
        if(!EarlyBossLive(b,LobbySession.NetRef))
        {
            ReplayHostCommittedFinish(skill,()=>skill.execute(null));
            return;
        }
        if(seq<=0 || intent.RequiresTargetInArea || b._level.map is not {} map)return;
        if(intent.SkillId==EarlyBossCue.Dash)
        {
            if(!EarlyBossCue.ReadJump(intent.Data,intent.AttackDir,out int dx,out _) ||
               b.cx+dx<0 || b.cx+dx>=map.wid)return;
            b.curDashAttk=1;
            b.dir=intent.AttackDir;
        }
        else if(intent.SkillId!=EarlyBossCue.Smoke ||
                !EarlyBossCue.ReadCell(intent.SkillId,intent.Data,map.wid,map.hei,out int cx,out int cy) ||
                b.get_pf() is not {} pf || cy!=pf.walkY || cx<pf.left || cx>=pf.left+pf.wid)return;
        var old=keeperMove;
        keeperMove=new KeeperMove(b,intent.SkillId,intent.Data??0,seq);
        try
        {
            ReplayHostCommittedFinish(skill,()=>skill.execute(null));
            if(intent.SkillId==EarlyBossCue.Smoke)FinishKeeperSmoke(keeperMove);
        }
        finally{keeperMove=old;}
    }

    private static void InstallEarlyBossCues()
    {
        InstallKeeperProjectiles();
        InstallGardenerCasts();
        InstallKeeperHook();
        InstallKeeperStages();
        InstallKeeperDashes();
        Hook_TimeKeeperSword.init+=(orig,sword)=>
        {
            orig(sword);
            if(sword.be is not {} b || sword.destroyed || IsSameNativeEntity(sword,replayingRain) ||
               !EarlyBossLive(b,LobbySession.NetRef))return;
            if(IsClient(LobbySession.NetRef))
            {
                // A native local phase-3 timer can also tick on a restored
                // replica. It never gets a second hitbox or a physics step.
                sword.destroy();
#if TOGETHER_QA
                QaEarlyBody("rainSuppressed",b,sword,0,active:false);
#endif
                return;
            }
            if(b.bossLevel!=3)return;
            int key=EarlyBossCue.Cell(EarlyBossCue.Rain,sword.cx,sword.cy);
#if TOGETHER_QA
            QaEarlyBody("rainInit",b,sword,key,active:sword.area!=null && !sword.hasGravity);
#endif
            PublishEarlyBody(b,EarlyBossCue.Rain,key,GetWorldX(b),GetWorldY(b));
        };
        Hook_GardenerBoss.createSpores+=(orig,b)=>
        {
            if(IsClient(LobbySession.NetRef) && EarlyBossLive(b,LobbySession.NetRef))return;
            orig(b);
        };
        Hook_GardenerSeed.startLaunch+=(orig,seed,cx)=>
        {
            orig(seed,cx);
            if(seed.coll is not {} b || !EarlyBossLive(b,LobbySession.NetRef) || seed.destroyed)return;
            int key=EarlyBossCue.Launch(seed.pickedCx,seed.bdy);
#if TOGETHER_QA
            QaEarlyBody("seedLaunch",b,seed,key,target:seed.pickedCx,speed:seed.bdy,active:!seed.done);
#endif
            PublishEarlyBody(b,EarlyBossCue.Seed,key,GetWorldX(seed),(seed.cy+3)*24.0+12);
        };

        // Scope to the exact synchronous native execute and exact proxy.
        // Never change Std.random, the global movement model or other jumps.
        dc.Hook_Entity.setPosCase+=(orig,entity,cx,cy,xr,yr)=>
        {
            if(keeperMove is not {Used:false,Skill:EarlyBossCue.Smoke} m || !IsSameNativeEntity(m.Boss,entity))
            {orig(entity,cx,cy,xr,yr);return;}
            m.Used=true;
            if(m.Seq>0)
            {
                var map=m.Boss._level.map;
                if(!EarlyBossCue.ReadCell(m.Skill,m.Key,map.wid,map.hei,out cx,out cy))return;
            }
            orig(entity,cx,cy,xr,yr);
            if(m.Seq==0)m.Key=EarlyBossCue.Cell(m.Skill,entity.cx,entity.cy);
            else if(keeperTrajectory is {Placed:false} route && route.Seq==m.Seq &&
                    route.Owns(m.Boss,m.Boss.smokeBombAttk) && route.Smoke.Cell==m.Key &&
                    entity.cx==cx && entity.cy==cy)
            {
                // #859 normally randomizes the fraction within this cell.
                // Keep its original draw, then restore the actual fraction.
                entity.xr=route.Smoke.Xr;
                entity.yr=route.Smoke.Yr;
                entity.updateLastSprPos();
                route.Placed=true;
            }
        };
        dc.tool.mv.Hook_MvWalk.hJump+=(orig,move,dx,dy,speed,through)=>
        {
            if(keeperMove is not {Used:false,Skill:EarlyBossCue.Dash} m ||
               !ModEntry.SameNativeProxy(move,m.Boss.get_mvWalk()))return orig(move,dx,dy,speed,through);
            m.Used=true;
            if(m.Seq==0)m.Key=EarlyBossCue.Jump(dx,dy,speed,through);
            else
            {
                if(!EarlyBossCue.ReadJump(m.Key,m.Boss.dir,out int distance,out speed))return false;
                dx=distance;
                if(dx!=0 && dy==0 && !through)GroundKeeperRelease(m.Boss,move);
            }
            bool ok=orig(move,dx,dy,speed,through);
            if(ok && m.Seq>0)TrackKeeperDash(m.Boss,move,m.Seq);
#if TOGETHER_QA
            QaEarlyBody("dashJump",m.Boss,m.Boss,m.Key,m.Seq,(int)dx,speed,ok);
#endif
            return ok;
        };
#if TOGETHER_QA
        InstallEarlyBodyEvidence();
#endif
    }
}
