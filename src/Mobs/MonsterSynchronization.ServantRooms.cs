using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A servant downed before the final encounter remains alive. A life
    // snapshot alone cannot trigger #7081/#7266, the two potion animations,
    // #7019 or the native unlock. Send a fact only after the real callback.
    private const string ServantFirst="@twroom:first",ServantSecond="@twroom:second";
    private sealed record ServantDown(NetNode Net,CombatSeat Seat,long Lease,Hero Body,
        int Id,int Uid,int Room,string Event,long Seq,long Until);
    private static readonly ConditionalWeakTable<AmazonBase,ServantDown> servantDowns=new();
    [ThreadStatic] private static AmazonBase? replayingServantDown;

    private static AmazonBase ServantRoomKey(AmazonBase s) =>
        ApiTryGetSyncId(s) is >0 and var id && ApiTryGetMobBySyncId(id) is AmazonBase current &&
        IsSameNativeEntity(s,current)?current:s;

    private static string? ServantRoomEvent(AmazonBase s)
    {
        if(s is not (AmazonSurvival or AmazonTactic) || s.destroyed || !s.initDone ||
           !SameNativeMobLevel(s._level,currentLevel) || s._level?.map?.id?.ToString()!="Lighthouse" ||
           s._level.game.isBossRush() || !s.didIntroduce || s.inThirdBossFight ||
           s.currentBossRoom?.rType?.ToString()!="Boss" || s.manager is not {destroyed:false} manager ||
           !IsSameNativeEntity(s is AmazonSurvival?manager.amazonSurvival:manager.amazonTactic,s) ||
           HasResidentBranchPresentation(s))return null;
        return s.inSecondBossFight?ServantSecond:s is AmazonSurvival && s.inFirstBossFight?ServantFirst:null;
    }

    private static bool ServantPrevent(AmazonBase s,Func<bool> native)
    {
        var n=LobbySession.NetRef;
        if(n is not {IsAlive:true} || replayingServantDown is {} nested && IsSameNativeEntity(s,nested) ||
           ServantRoomEvent(s) is not {} key || !s.inBossRoom() || !IsSyncMob(s))return native();
        if(IsClient(n))return HandleClientBossTryToPreventDeath(native,s);
        int room=s.currentBossRoom.id;
        bool down=s.life<=0;
        bool result=native();
        // For the first sister to fall in battle two, #7081/#7266 can
        // return false while still leaving life=1 and removing the fight
        // flag. Snapshot the room and encounter *before* the call.
        if(down && IsHost(n) && !s.destroyed && s.life==1 && room is >=0 and <int.MaxValue &&
           SameNativeMobLevel(s._level,currentLevel))
        {
#if TOGETHER_QA
            TowerRecord(s,"room-native",key,data:new {room,result});
#endif
            TrySendHostMobAttack(s,key,false,room+1);
        }
        return result;
    }

    private static void InstallServantRooms()
    {
        dc.en.inter.Hook_HiddenTrigger.trigger+=(orig,t,by)=>
        {
            // #15766, #15870 and #15668 call #7177 synchronously. It
            // immediately dereferences bossRoomFireStop in the manager's
            // cached room. A co-op arrival can cross the threshold between
            // two manager ticks. Refresh through #7170 before that lookup.
            if(t is {destroyed:false,used:false} && by is Hero h && IsSameNativeEntity(h,ModEntry.me) &&
               t.genericEventId?.ToString() is ("startAmazonSurvivalBossFight" or
                 "startAmazonTacticBossFight" or "startAmazonBrutalBossFight") &&
               LobbySession.NetRef is {IsAlive:true,HasRemote:true} && LobbySession._inActualRun &&
               t._level is {destroyed:false,map:{} map} l && map.id?.ToString()=="Lighthouse" &&
               SameNativeMobLevel(h._level,l) && !l.game.isTraining() &&
               (!l.game.isBossRush() || t.genericEventId?.ToString()=="startAmazonBrutalBossFight"))
            {
                if(l.entities is not {} entities || !IsSameNativeEntity(l.game.hero,h) ||
                   map.getRoomAt(h.cx,h.cy) is not {} room || !HasServantFireStop(room))return;
                AmazonManager? m=null;
                for(int k=0;k<entities.length;k++)
                {
                    if(entities.getDyn(k) is not AmazonManager {destroyed:false} found)continue;
                    m=found;
                    break;
                }
                if(m==null || !SameNativeMobLevel(m._level,l) || !IsSameNativeEntity(m.hero,h))return;
                if(m.currentHeroRoom?.id!=room.id)m.updateCurrentRoom();
                if(m.currentHeroRoom?.id!=room.id)return;
            }
            orig(t,by);
        };
        Hook_AmazonSurvival.tryToPreventDeath+=(orig,s,a,previous)=>
            ServantPrevent(s,()=>orig(s,a,previous));
        Hook_AmazonTactic.tryToPreventDeath+=(orig,s,a,previous)=>
            ServantPrevent(s,()=>orig(s,a,previous));
        Hook_AmazonManager.fixedUpdate+=(orig,m)=>
        {
            if(ModEntry.Instance?.ArenaHazardsHeld(m)==true)return;
            orig(m);
            if(m.destroyed || !IsClient(LobbySession.NetRef) || !SameNativeMobLevel(m._level,currentLevel) ||
               m._level?.map?.id?.ToString()!="Lighthouse")return;
            // In the second room a hidden, weakened actor can leave the
            // normal fixed-update list. The manager still owns both slots.
            if(m.amazonSurvival is {destroyed:false} s)CommitServantRoom(s);
            if(m.amazonTactic is {destroyed:false} t)CommitServantRoom(t);
            FinishVisibleWarp(m.amazonSurvival);
            FinishVisibleWarp(m.amazonTactic);
            FinishVisibleWarp(m.amazonBrutal);
        };
    }

    internal static bool HasServantFireStop(dc.level.Room room)
    {
        bool required=false;
        return room.getMarker("CustomSpot".AsHaxeString(),"bossRoomFireStop".AsHaxeString(),
            Ref<bool>.From(ref required))!=null;
    }

    private static bool ServantSeat(AmazonBase s,int room,out NetNode net,out CombatSeat seat)
    {
        net=LobbySession.NetRef!;
        seat=net?.LocalSeat!;
        return net is {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} &&
            seat is {Epoch:>0,Owner:>=1 and <=PartyLimits.MaxPlayers,Count:>=2} && seat.Owner!=net.id &&
            seat.Contains(net.id) && seat.Contains(seat.Owner) && net.MobLease(seat.Owner)>0 &&
            LobbySession._inActualRun && !ModEntry.IsRecoveryBarrierBlocking(net) &&
            s is {destroyed:false,life:>0,initDone:true,spr:not null,delayer:not null,_level:{destroyed:false} l} &&
            seat.World.Map=="Lighthouse" && seat.World.SameGrid(ModEntry.CurrentNativeWorld(l)) &&
            s.currentBossRoom?.id==room && l.map.getRoomAt(s.cx,s.cy)?.id==room &&
            ModEntry.me is {destroyed:false,life:>0} h && IsSameNativeEntity(l.game?.hero,h) &&
            !IsHybridHeroProbe(h) && SameNativeMobLevel(h._level,l) && l.map.getRoomAt(h.cx,h.cy)?.id==room;
    }

    private static bool ProcessServantRoom(Mob mob,ClientMobAttackIntent i,long seq)
    {
        if(i.SkillId is not (ServantFirst or ServantSecond))return false;
        int room=i.Data is >0?i.Data.Value-1:-1;
        if(mob is not AmazonBase s || seq<=0 || i.RequiresTargetInArea || room<0 ||
           ServantRoomEvent(s)!=i.SkillId || !ServantSeat(s,room,out var n,out var seat) ||
           !TryGetMobSyncId(s,out var id) || id<=0)return true;
        var actor=ServantRoomKey(s);
        if(servantDowns.TryGetValue(actor,out var prior) && prior.Net==n && prior.Seat==seat &&
           prior.Lease==n.MobLease(seat.Owner) &&
           (prior.Seq>=seq || prior.Event==i.SkillId && prior.Room==room))return true;
        servantDowns.AddOrUpdate(actor,new(n,seat,n.MobLease(seat.Owner),ModEntry.me,id,s.__uid,room,
            i.SkillId,seq,Environment.TickCount64+2800));
        return true;
    }

    private static void CommitServantRoom(AmazonBase s)
    {
        var actor=ServantRoomKey(s);
        if(!servantDowns.TryGetValue(actor,out var down) || down.Until==0)return;
        if(down.Net!=LobbySession.NetRef || down.Id!=ApiTryGetSyncId(s) || down.Uid!=s.__uid ||
           !IsSameNativeEntity(ApiTryGetMobBySyncId(down.Id),s) || !IsSameNativeEntity(ModEntry.me,down.Body) ||
           down.Until<Environment.TickCount64 || ServantRoomEvent(s)!=down.Event ||
           !ServantSeat(s,down.Room,out var n,out var seat) || seat!=down.Seat || n.MobLease(seat.Owner)!=down.Lease)
        {
            servantDowns.Remove(actor);
            return;
        }
        // Require the independent authoritative 1 HP snapshot too. Do not
        // replay a hit or make an absent teammate enter another room.
        if(s.life!=1 || !s.inBossRoom() || s._level.game.curCine is {destroyed:false})return;
        // #1070 reads AttackData.source and can never be called with null.
        // This zero-power context is not submitted to AttackUtils.hit.
        var context=dc.tool.atk.AttackUtils.Class.createFromHero(down.Body,0,null);
        if(context==null)return;
        servantDowns.AddOrUpdate(actor,down with {Until=0});
        var previous=replayingServantDown;
        replayingServantDown=s;
        try
        {
            bool outcome=s.tryToPreventDeath(context,s.life);
#if TOGETHER_QA
            TowerRecord(s,"room-applied",down.Event,down.Seq,new {room=down.Room,outcome,
                epoch=down.Seat.Epoch,lease=down.Lease,received=down.Until-2800});
#endif
        }
        catch(Exception e)
        {
            Log.Warning(e,"[MobsSync] Lighthouse room transition failed event={Event} seq={Seq}",down.Event,down.Seq);
        }
        finally {replayingServantDown=previous;}
    }
}
