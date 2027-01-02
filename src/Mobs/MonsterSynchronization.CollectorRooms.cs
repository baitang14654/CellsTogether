using System.Runtime.CompilerServices;
using dc.en;
using dc.en.deco;
using dc.en.mob.boss;
using dc.level;
using dc.tool.skill;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string CollectorRoomPrepare="@oldprep:switchRoom",CollectorRoomFinish="@oldexec:switchRoom";
    private const string CollectorDoors="@collector:doors",CollectorReturn="@collector:return";

    private sealed class CollectorTransfer(NetNode net,CombatSeat seat,Collector boss,Hero body,
        CollectorRoomCue cue,long seq,int id)
    {
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly long Lease=net.MobLease(seat.Owner),Until=Environment.TickCount64+15000;
        internal readonly Hero Body=body;
        internal readonly int Id=id,Uid=boss.__uid;
        internal readonly double HeroAlpha=body.sprAlpha,BossAlpha=boss.sprAlpha;
        internal readonly bool Protected=boss.hasAffect(28);
        internal readonly CollectorRoomCue Cue=cue;
        internal long Seq=seq;
        internal bool Moved,Opened;
    }
    private static readonly ConditionalWeakTable<Collector,CollectorTransfer> collectorMoves=new();
    private sealed class CollectorWave(Collector boss)
    {
        internal readonly Collector Boss=boss;
        internal int Mask;
    }
    [ThreadStatic] private static CollectorWave? nativeWave;

    private static bool IsCollectorRoomSkill(Collector c,OldSkill? skill) =>
        skill is not null and not OldMobSkill && skill.id?.ToString()=="switchRoom" &&
        SameOriginalSkill(c.switchRoomSkill,skill) && c._level?.map?.id?.ToString()=="Observatory";

    private static Collector CollectorKey(Collector c) =>
        ApiTryGetSyncId(c) is >0 and var id && ApiTryGetMobBySyncId(id) is Collector live &&
        IsSameNativeEntity(c,live)?live:c;

    private static bool HasCollectorWindup(Collector c) =>
        collectorMoves.TryGetValue(CollectorKey(c),out var move) && !move.Moved;

    private static bool LiveCollector(Collector c,out NetNode n,out CombatSeat seat)
    {
        n=LobbySession.NetRef!;
        seat=n?.LocalSeat!;
        return n is {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} &&
            seat is {Epoch:>0,Owner:>=1 and <=PartyLimits.MaxPlayers,Count:>=2} && seat.Owner!=n.id &&
            seat.Contains(n.id) && seat.Contains(seat.Owner) && n.MobLease(seat.Owner)>0 &&
            LobbySession._inActualRun && !ModEntry.IsRecoveryBarrierBlocking(n) &&
            c is {destroyed:false,life:>0,spr:not null,delayer:not null,_level:{destroyed:false} level} && SameNativeMobLevel(level,currentLevel) &&
            IsSameNativeEntity(level.boss,c) && ModEntry.me is {destroyed:false} me &&
            SameNativeMobLevel(level,me._level) && IsSameNativeEntity(level.game?.hero,me) &&
            !IsHybridHeroProbe(me) && seat.World.Map=="Observatory" &&
            seat.World.SameGrid(ModEntry.CurrentNativeWorld(level)) && IsCollectorRoomSkill(c,c.switchRoomSkill) &&
            c.switchRoomSkill.owner is Collector owner && IsSameNativeEntity(c,owner);
    }

    private static bool SameCollectorMove(Collector c,CollectorTransfer move,NetNode n,CombatSeat seat) =>
        move.Net==n && move.Seat==seat && move.Lease>0 && n.MobLease(seat.Owner)==move.Lease &&
        IsSameNativeEntity(move.Body,ModEntry.me) && move.Uid==c.__uid &&
        IsSameNativeEntity(ApiTryGetMobBySyncId(move.Id),c) &&
        (move.Moved ? c.phase==2 && c.isSafe : Environment.TickCount64<=move.Until);

    // #3131 throws if required is omitted. Validate all three local
    // markers before entering @29186, which would otherwise partially
    // reset the hero and phase before discovering an invalid marker.
    internal static Marker? CollectorMarker(Room room,string name)
    {
        bool required=false;
        return room.getMarker("CustomSpot".AsHaxeString(),name.AsHaxeString(),Ref<bool>.From(ref required));
    }

    private static bool CollectorDestination(Collector c,int phase)
    {
        if(c._level.map.getRoomAt(c.cx,c.cy) is not {} room)return false;
        bool Valid(string key)=>CollectorMarker(room,key+phase) is {cx:>=0,cy:>=0} mark &&
            mark.cx<room.wid && mark.cy<room.hei;
        return Valid("spawnBoss") && Valid("spawnHero") && Valid("battleZone");
    }

    private static void DropCollectorMove(Collector c,CollectorTransfer move)
    {
        collectorMoves.Remove(c);
        if(move.Moved)
        {
            if(!c.destroyed && c.__uid==move.Uid && SameNativeMobLevel(c._level,currentLevel))
                c.cameraTrackingDisabled=false;
            return;
        }
        if(!c.destroyed && SameNativeMobLevel(c._level,currentLevel) && c.__uid==move.Uid)
        {
            if(c.switchRoomSkill is {chargeF:>0} skill)skill.interrupt();
            c.sprAlpha=move.BossAlpha;
            if(!move.Protected && c.hasAffect(28))c.removeAllAffects(28);
        }
        if(move.Body is {destroyed:false} h && IsSameNativeEntity(h,ModEntry.me) &&
           SameNativeMobLevel(h._level,currentLevel))h.sprAlpha=move.HeroAlpha;
    }

    private static void ReceiveCollectorRoom(Collector source,string edge,int? data,bool area,int peer,long seq)
    {
        if(area || seq<=0 || !LiveCollector(source,out var n,out var seat) || !seat.Contains(peer))return;
        var c=CollectorKey(source);
        int id=ApiTryGetSyncId(c);
        if(id<=0 || !IsSameNativeEntity(ApiTryGetMobBySyncId(id),c))return;
        collectorMoves.TryGetValue(c,out var previous);
        if(previous!=null && !SameCollectorMove(c,previous,n,seat))
        {
            DropCollectorMove(c,previous);
            previous=null;
        }
        if(edge is CollectorDoors or CollectorReturn)
        {
            if(peer!=seat.Owner || previous is not {Moved:true,Cue.After:2} || c.phase!=2 || !c.isSafe ||
               previous.Seq>=seq || !CollectorRoomCue.ReadWave(data,c.stepPhase2,edge==CollectorReturn,out int mask))return;
            previous.Seq=seq;
            if(edge==CollectorReturn)
            {
                collectorMoves.Remove(c);
                c.backToFight();
            }
            else if(!previous.Opened)
            {
                previous.Opened=true;
                c.cameraTrackingDisabled=true;
                for(int i=0;i<3;i++)
                    if((mask&(1<<i))!=0 && CollectorDoor(c,i) is {} door)
                        // @22488 unconditionally calls this closure, then
                        // runs the native auto-close cooldown. MOBREG owns
                        // the real adds, so never call @29213/16/19 here.
                        door.open(new HlAction(()=>FinishCollectorDoor(c,previous)));
            }
            return;
        }
        if(!CollectorRoomCue.Read(data,out var cue) || !CollectorDestination(c,cue.After))return;
        var skill=c.switchRoomSkill;
        if(edge==CollectorRoomPrepare)
        {
            if(previous!=null || c.phase!=cue.Before && c.phase!=cue.After)return;
            var move=new CollectorTransfer(n,seat,c,ModEntry.me,cue,seq,id);
            RegisterClientNetworkAttackExecuted(c);
            TryWakeMobForForcedSimulation(c);
            collectorMoves.Add(c,move);
            try
            {
                if(!skill.prepare(null))DropCollectorMove(c,move);
            }
            catch(Exception ex)
            {
                DropCollectorMove(c,move);
                HandleClientSkillReplayException(c,skill,"Collector.switchRoom.prepare",ex);
            }
            return;
        }
        if(edge!=CollectorRoomFinish || previous is not {Moved:false} ||
           !previous.Cue.CanFinish(cue,c.phase,previous.Seq,seq))return;
        // BossStateSync may already have delivered the *next* phase. Run
        // @29186 with the exact pre-increment values it saw on the owner.
        c.phase=cue.Before;
        c.drinkPhase=cue.Drink;
        previous.Seq=seq;
        ReplayHostCommittedFinish(skill,()=>skill.execute(null));
        previous.Moved=c.phase==cue.After;
        if(!previous.Moved)DropCollectorMove(c,previous);
        else if(c.phase!=2)collectorMoves.Remove(c);
    }

    private static void FinishCollectorDoor(Collector c,CollectorTransfer move)
    {
        // @29213/16/19 each release the collector's script lock after
        // spawning. Keep its network decision lock under the mod's control,
        // so a later owner handoff can release it normally.
        if(!collectorMoves.TryGetValue(c,out var live) || live!=move || !LiveCollector(c,out var n,out var seat) ||
           !SameCollectorMove(c,move,n,seat))return;
        if(clientAiLockedMobs.TryGetValue(c,out _))TryUnlockClientMobAiAuthority(c);
        else c.unlockAi();
        TryLockClientMobAiAuthority(c);
    }

    private static CollectorAddDoor? CollectorDoor(Collector c,int index)
    {
        string suffix=index==0?"Left":index==1?"Middle":"Right";
        if(c._level.map.getRoomAt(c.cx,c.cy) is not {} room ||
           CollectorMarker(room,"spawnMob"+suffix) is not {} spot ||
           c._level.entitiesByClass?.get(33199) is not dc.hl.types.ArrayObj doors)return null;
        for(int j=0;j<doors.length;j++)
            if(doors.getDyn(j) is CollectorAddDoor {destroyed:false} door &&
               door.cx==room.x+spot.cx && door.cy==room.y+spot.cy && SameNativeMobLevel(c._level,door._level))
                return door;
        return null;
    }

    private static int CollectorDoorBit(Collector c,CollectorAddDoor door)
    {
        for(int i=0;i<3;i++)
            if(IsSameNativeEntity(door,CollectorDoor(c,i)))return 1<<i;
        return 0;
    }

    private static void InstallCollectorRooms()
    {
        InstallCollectorDrink();
        InstallCollectorSeries();
        InstallCollectorPortal();
        Hook_Collector.fixedUpdate+=(orig,boss)=>
        {
            var c=CollectorKey(boss);
            if(portals.TryGetValue(c,out var portal) && !portal.Valid)RetirePortal(c,portal);
            if(collectorMoves.TryGetValue(c,out var move) &&
               (!LiveCollector(c,out var n,out var seat) || !SameCollectorMove(c,move,n,seat)))
                DropCollectorMove(c,move);
            orig(boss);
            if(drinks.TryGetValue(c,out var sip))TickDrink(c,sip);
        };
        Hook_Collector.dispose+=(orig,boss)=>
        {
            var c=CollectorKey(boss);
            drinks.Remove(c);
            if(portals.TryGetValue(c,out var portal))RetirePortal(c,portal);
            if(collectorMoves.TryGetValue(c,out var move))DropCollectorMove(c,move);
            orig(boss);
        };
        Hook_Collector.spawnMob+=(orig,c)=>
        {
            if(IsClient(LobbySession.NetRef) && collectorMoves.TryGetValue(CollectorKey(c),out var move) &&
               move.Moved && move.Cue.After==2)return;
            if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} n ||
               c.destroyed || !c.isSafe || c.phase!=2 || !IsCollectorRoomSkill(c,c.switchRoomSkill))
            {orig(c);return;}
            // #22478 closes the tween but does not clear isOpen. Observe
            // only the doors that #7678 actually opened during this wave.
            var previous=nativeWave;
            var wave=nativeWave=new CollectorWave(c);
            try{orig(c);}
            finally{nativeWave=previous;}
            if(wave.Mask!=0 && CollectorRoomCue.Wave(c.stepPhase2,wave.Mask) is int data)
                TrySendHostMobAttack(c,CollectorDoors,false,data,null,n.id);
        };
        Hook_CollectorAddDoor.open+=(orig,door,done)=>
        {
            orig(door,done);
            if(nativeWave is {} wave && !door.destroyed && SameNativeMobLevel(wave.Boss._level,door._level))
                wave.Mask|=CollectorDoorBit(wave.Boss,door);
#if TOGETHER_QA
            if(!door.destroyed && door._level.boss is Collector boss)
                ModEntry.Instance?.QaCollectorDoor(boss,"open",CollectorDoorBit(boss,door),door);
#endif
        };
#if TOGETHER_QA
        Hook_CollectorAddDoor.close+=(orig,door)=>
        {
            orig(door);
            if(!door.destroyed && door._level.boss is Collector boss)
                ModEntry.Instance?.QaCollectorDoor(boss,"close",CollectorDoorBit(boss,door),door);
        };
#endif
        Hook_Collector.backToFight+=(orig,c)=>
        {
            bool leaving=c.phase==2 && c.isSafe && IsCollectorRoomSkill(c,c.switchRoomSkill);
            if(leaving && IsClient(LobbySession.NetRef) && collectorMoves.TryGetValue(CollectorKey(c),out var move) &&
               move.Moved && move.Cue.After==2)return;
            orig(c);
#if TOGETHER_QA
            if(leaving && !c.destroyed)ModEntry.Instance?.QaCollectorReturned(c);
#endif
            if(leaving && !c.destroyed && !c.isSafe && LobbySession.NetRef is {IsAlive:true,DrivesCombat:true} n &&
               CollectorRoomCue.Wave(c.stepPhase2,0) is int data)
                TrySendHostMobAttack(c,CollectorReturn,false,data,null,n.id);
        };
    }
}
