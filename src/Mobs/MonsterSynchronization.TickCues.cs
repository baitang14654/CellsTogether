using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using dc.hl.types;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static bool EarlyArenaLive(Mob b,NetNode? n) =>
        n is {IsAlive:true,CombatPartySize:>1,LeadsResidentMotion:false} &&
        LobbySession._inActualRun && !IsResidentFollower(n) &&
        b is {destroyed:false,life:>0,_level:{destroyed:false,map:not null} level} &&
        b is (MamaTick or Beholder or BeholderTtcl or Behemoth) &&
        SameNativeMobLevel(level,currentLevel) && IsSyncMob(b) &&
        !HasResidentBranchPresentation(b) && SameNativeMobLevel(level,ModEntry.me?._level) &&
        (n.DrivesCombat || ModEntry.Instance?.CombatSourceOnThisFloor()==true);

    // Timers can run after the scene ceases to be a combat source (even
    // before disposal). Keep a bounded marker only on actual remote actors.
    // A new solo boss or another connected encounter has no such marker.
    private static readonly ConditionalWeakTable<Mob,StrongBox<double>> recentArenaReplica=new();
    private static void RememberArenaReplica(Mob b) =>
        recentArenaReplica.GetOrCreateValue(b).Value=GetCurrentFrame(b)+900;
    private static bool RecentlyRemoteArena(Mob b) =>
        recentArenaReplica.TryGetValue(b,out var until) && !IsHost(LobbySession.NetRef) &&
        GetCurrentFrame(b)<=until.Value;

    private static bool ArenaWire(Mob b,string wire,int? key) =>
        key is not (null or 0) && (b switch
        {
            MamaTick=>wire is "@oldcc:spit" or "@oldcc:change position" or "@oldprep:impale" or "@oldcc:impale",
            Beholder=>wire is "@oldprep:dash" or EyeVolleyCue.Ring or EyeVolleyCue.Mega,
            BeholderTtcl=>wire=="@oldcc:sweep",
            _=>false
        });

    private sealed class TickBook
    {
        internal OldMobSkill? Random, Prepared, Swipe;
        internal int SwipeDir,WakeDir;
        internal double SwipeUntil,WakeSince,WakeUntil;
        internal NetNode? WakeSession;
        internal long WakeSeat;
        internal ArrayBytes_Float? Delays;
        internal int Key, SeedKey;
        internal NetNode? Session;
        internal TickEffect? Windup,Fury,Salvo;
        internal bool Interrupted;
    }
    private static readonly ConditionalWeakTable<MamaTick,TickBook> tickSkills=new();
    private static MamaTick TickActor(MamaTick b) =>
        b._level?.boss is MamaTick live && IsSameNativeEntity(live,b) ? live : b;
    private static TickBook TickState(MamaTick b) =>tickSkills.GetOrCreateValue(TickActor(b));

    // #20535 calls #20530 exactly once, after the last splice. Capture the
    // very same delay array captured by the four native callbacks.
    private sealed record TickShuffle(MamaTick Boss,int Key);
    [ThreadStatic] private static TickShuffle? tickShuffle;
    private sealed record TickCast(MamaTick Boss,int Key,int Kind,int Value,long Seq,OldMobSkill? Skill);
    [ThreadStatic] private static TickCast? playingTick;
    [ThreadStatic] private static SpatialProbe? tickAim;

    private static bool TickDelays(MamaTick b,TickBook book,int seed,bool bind)
    {
        if(b.battleground==null || b.furyArms==null || book.Delays is not {} delays ||
           EarlyArenaCue.FuryDelays(seed,b.battleground.length,b.furyArms.length) is not {} schedule ||
           delays.length!=schedule.Length)return false;
        for(int i=0;i<schedule.Length;i++)
        {
            if(bind)delays.setDyn(i,schedule[i]);
            if(delays.getDyn(i) is not double got || got!=schedule[i])return false;
        }
        return true;
    }

    private static int TickSelection(MamaTick b,OldMobSkill skill)
    {
        if(b.bossLevel is 2 or 4)
        {
            var book=TickState(b);
            int key=book.SeedKey;
            if(key<0 && ModEntry.SameNativeProxy(book.Random,skill) && TickDelays(b,book,-(key+1),false))
                return key;
            return 0;
        }
        if(b.furiesAtk is {length:4} list)
            for(int i=0;i<4;i++)
                if(list.getDyn(i) is OldMobSkill slot && ModEntry.SameNativeProxy(slot,skill))
                    return EarlyArenaCue.Pack(EarlyArenaCue.Rush,b.bossLevel,i);
        // @29797 uses the Hero in the current host probe scope and CDB
        // impale.props.x. Send its final clamped cell, including lead.
        if(b.bossLevel!=1 || b._level.game.hero is not {} hero || b.battleZone is not {} zone ||
           b.bossRoom is not {} room || b.impaleInf?.props?.x is not double lead ||
           !ModEntry.SameNativeProxy(b.getOldSkill("impale".AsHaxeString()),skill))return 0;
        int aim=EarlyArenaCue.Project(hero.cx,hero.dx,(int)lead,room.x+zone.cx,zone.width);
        return EarlyArenaCue.Pack(EarlyArenaCue.Aim,1,aim);
    }

    private static bool PrepareTick(MamaTick b,OldMobSkill skill,Func<bool> prepare)
    {
        var net=LobbySession.NetRef;
        if(!EarlyArenaLive(b,net))return prepare();
        if(IsHost(net))
        {
            int key=0;
            try{key=TickSelection(b,skill);}
            catch(Exception ex){Log.Warning(ex,"[MobsSync] Cannot read native impale selection");}
            if(!prepare())return false;
            var book=TickState(b);
            book.Session=net;
            book.Prepared=skill;
            book.Key=key;
#if TOGETHER_QA
            QaTickCast("impalePrepare",b,key,0,skill);
#endif
            // #20512 enters OldMobSkill.prepare directly, skipping #4959.
            // Publish this windup here. The other two go through #4959.
            if((key&0xff000000)==EarlyArenaCue.Rush)
                TrySendHostMobAttack(b,"@oldprep:impale",false,key,b.aTarget);
            return true;
        }
        if(playingTick is not {} cast || !IsSameNativeEntity(cast.Boss,b) ||
           !ModEntry.SameNativeProxy(cast.Skill,skill))return false;
        bool ready;
        if(cast.Kind!=EarlyArenaCue.Aim)ready=prepare();
        else
        {
            // The sole hardcoded position read in #1504 is @29797. Keep
            // both live players intact. This detached body exists only as
            // game.hero during that synchronous windup, never at contact.
            var game=b._level.game;
            var previous=game.hero;
            if(previous==null || s_scopedGameHeroDepth!=0)return false;
            var probe=GetSpatialBody(tickAim??=new SpatialProbe());
            probe._level=b._level;
            probe.cx=cast.Value;
            probe.cy=previous.cy;
            probe.xr=.5;
            probe.yr=previous.yr;
            probe.dx=0;
            s_scopedGameHeroDepth++;
            try{game.hero=probe;ready=prepare();}
            finally{game.hero=previous;s_scopedGameHeroDepth--;probe._level=null!;}
        }
#if TOGETHER_QA
        if(ready)QaTickCast("impalePrepare",b,cast.Key,cast.Seq,skill);
#endif
        return ready;
    }

    private static int? CaptureEarlyChargeKey(Mob owner,OldSkill? skill,string name)
    {
        if(!EarlyArenaLive(owner,LobbySession.NetRef))return null;
        if(owner is BeholderTtcl t && name=="sweep")return CaptureEyeSweep(t);
        if(owner is not MamaTick b)return null;
        if(name=="change position")
            return EarlyArenaCue.Pack(EarlyArenaCue.Position,1,b.cx);
        if(name=="spit")
            return EarlyArenaCue.Pack(EarlyArenaCue.Spit,b.bossLevel,0);
        if(name!="impale")return null;
        var book=TickState(b);
        return book.Session==LobbySession.NetRef && book.Key!=0 &&
            ModEntry.SameNativeProxy(book.Prepared,skill) ? book.Key : null;
    }

    private static OldMobSkill? SelectedImpale(MamaTick b,int kind,int value)
    {
        if(kind==EarlyArenaCue.Rush)
            return b.furiesAtk is {length:4} list ? list.getDyn(value) as OldMobSkill : null;
        var id="impale".AsHaxeString();
        if(!b.hasOldSkill(id) || b.getOldSkill(id) is not OldMobSkill live)return null;
        var book=TickState(b);
        return (kind==-1)==ModEntry.SameNativeProxy(book.Random,live) ? live : null;
    }

    private static bool TickRegistered(MamaTick b,int phase,int kind,int value,OldMobSkill? expected,out OldMobSkill? selected)
    {
        selected=SelectedImpale(b,kind,value);
        if(expected!=null && !ModEntry.SameNativeProxy(expected,selected))return false;
        if(selected==null)
        {
            // The event can precede the phase snapshot. Register the exact
            // native table without driving bossLevelUp on a replica.
            int original=b.bossLevel;
            try
            {
                b.bossLevel=phase;
                b.initSkills();
                s_dynamicBossSkillBuiltLevel.GetOrCreateValue(b).Value=phase;
            }
            finally{b.bossLevel=original;}
            selected=SelectedImpale(b,kind,value);
        }
        if(selected?.owner is not Mob owner || !IsSameNativeEntity(owner,b) ||
           selected.id?.ToString()!="impale")return false;
        if(kind==-1 && !TickDelays(b,TickState(b),value,true))return false;
        return true;
    }

    private static bool UsingTickSkill(Mob b,string id,out OldSkill skill)
    {
        skill=null!;
        if(id!="impale" || playingTick is not {Skill:{} chosen} cast ||
           !IsSameNativeEntity(cast.Boss,b))return false;
        skill=chosen;
        return true;
    }

    private static bool DirectRushPrepare(OldSkill s) =>
        playingTick is {Kind:EarlyArenaCue.Rush,Skill:{} chosen} && ModEntry.SameNativeProxy(s,chosen);

    private static void ReplayTick(MamaTick b,ClientMobAttackIntent intent,long seq,double x,double y,
        Action<ClientMobAttackIntent> replay)
    {
        if(seq<=0 || intent.RequiresTargetInArea || intent.TargetUserId is <1 or >PartyLimits.MaxPlayers ||
           !IsClient(LobbySession.NetRef) || IsMobCulledLocally(b))return;
        BossStateSync.TryGetLastSyncedBossPhase(b,out int hostPhase);
        if(!EarlyArenaCue.Read(intent.SkillId,intent.Data,hostPhase,out int kind,out int phase,out int value) ||
           hostPhase>phase)return;
        if(kind==EarlyArenaCue.Position &&
           (value<b.leftSide || value>b.rightSide || value>=b._level.map.wid))return;
        if(kind==EarlyArenaCue.Aim && (b.battleZone is not {} zone || b.bossRoom is not {} room ||
           value>=b._level.map.wid || value!=EarlyArenaCue.Project(value,0,0,room.x+zone.cx,zone.width)))return;
        if(kind==EarlyArenaCue.Rush && b.bossRushModifiers?.furiesOnEveryPhase!=true)return;
        if(kind==EarlyArenaCue.Spit)
        {
            var map=b._level.map;
            if(!double.IsFinite(x) || !double.IsFinite(y) || x<24 || y<24 ||
               x>=map.wid*24.0 || y>=map.hei*24.0 || intent.AttackDir is not (-1 or 1) ||
               !EarlyArenaCue.SpitOrigin(b.leftSide,b.rightSide,intent.AttackDir,x,map.wid) ||
               Math.Abs(GetWorldY(b)-y)>24*3)return;
            PlaceReplicaFeet(b,x,y);
            b.dir=intent.AttackDir;
        }
        int original=b.bossLevel;
        var prior=playingTick;
        try
        {
            OldMobSkill? selected=null;
            if(kind==-1 || kind is EarlyArenaCue.Aim or EarlyArenaCue.Rush)
            {
                var book=TickState(b);
                bool preparing=intent.SkillId=="@oldprep:impale";
                // Registering can rebuild the native table and writes directly into
                // the live delay array. Reject a stale finish before either effect.
                OldMobSkill? expected=null;
                if(!preparing && book.Session==LobbySession.NetRef)
                {
                    if(book.Interrupted)return;
                    if(book.Windup is {} charge)
                    {
                        if(seq<=charge.Seq || !charge.Current(b) || charge.Key!=intent.Data)return;
                        expected=charge.Skill;
                    }
                }
                if(!TickRegistered(b,phase,kind,value,expected,out selected))return;
                if(preparing)
                {
                    // #20515 clears this on the host's phase change. A
                    // client has no local bossLevelUp to clear the latch.
                    if(kind!=EarlyArenaCue.Aim)b.furryDone=false;
                    book.Key=intent.Data!.Value;
                    book.Prepared=selected;
                    book.Session=LobbySession.NetRef;
                    selected!.resetCoolDown();
                    ArmTickEffects(b,selected,intent.SkillId,book.Key,seq);
                }
            }
            playingTick=new(b,intent.Data!.Value,kind,value,seq,selected);
            RememberArenaReplica(TickActor(b));
            b.bossLevel=phase;
            replay(new(intent.SkillId,false,null,intent.TargetUserId,intent.AttackDir));
#if TOGETHER_QA
            if(kind==EarlyArenaCue.Position)
                QaNativeArena("position",b,b.cx==value,new {target=value},intent.Data.Value,seq);
#endif
        }
        finally{b.bossLevel=original;playingTick=prior;}
    }

    private static void InstallEarlyArenaCues()
    {
        Hook_MamaTick.initSkills+=(orig,b)=>
        {
            if(LobbySession.NetRef is {IsAlive:true,CombatPartySize:>1})
            {
                var book=TickState(b);
                book.Delays=null;
                book.Random=book.Prepared=book.Swipe=null;
                book.SeedKey=book.Key=0;
                book.Windup=null;
                book.Interrupted=false;
            }
            orig(b);
        };
        Hook_MamaTick.initRandomFury+=(orig,b)=>
        {
            if(LobbySession.NetRef is not {IsAlive:true,CombatPartySize:>1} || b.rseed==null)
            {orig(b);return;}
            var prior=tickShuffle;
            tickShuffle=new(b,EarlyArenaCue.ShuffleKey(b.rseed.seed));
            try{orig(b);}
            finally{tickShuffle=prior;}
        };
        Hook_MamaTick.initFury+=(orig,b,duration,delays)=>
        {
            var skill=orig(b,duration,delays);
            if(duration==5 && tickShuffle is {} shuffle && IsSameNativeEntity(shuffle.Boss,b))
            {
                var book=TickState(b);
                book.Random=skill;
                book.Delays=delays;
                book.SeedKey=shuffle.Key;
            }
            return skill;
        };
        dc.Hook_Entity.setPosCase+=(orig,actor,cx,cy,xr,yr)=>
        {
            // @29787 has already evaluated its local DecisionHelper. Keep
            // its FX and the single .4s emerge callback on the chosen cell.
            if(playingTick is {Kind:EarlyArenaCue.Position} cast && IsSameNativeEntity(cast.Boss,actor))
                cx=cast.Value;
            orig(actor,cx,cy,xr,yr);
        };
        InstallTickEffects();
        InstallEyeCues();
        InstallArenaImpacts();
        InstallTickBlade();
#if TOGETHER_QA
        InstallEarlyArenaEvidence();
        InstallArenaImpactEvidence();
#endif
    }
}
