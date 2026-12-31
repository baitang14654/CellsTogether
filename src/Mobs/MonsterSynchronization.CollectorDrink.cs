using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.en.inter;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #7677 calls #7671 outside OldSkill. #29210 starts a real Heal
    // 1.333 game seconds later. Only the simulator advances that power
    // and decides whether #7649 dislodges the flask.
    private sealed class DrinkAction(CollectorDrinkCue cue,NetNode net,CombatSeat? seat,long seq,int uid)
    {
        internal readonly CollectorDrinkCue Cue=cue;
        internal readonly NetNode Net=net;
        internal readonly CombatSeat? Seat=seat;
        internal readonly long Lease=seat==null?0:net.MobLease(seat.Owner);
        internal readonly long Seq=seq, Limit=Environment.TickCount64+25000;
        internal readonly int Uid=uid;
        internal bool Closed,Seen;
        internal int Side;
        internal double X,Y;
    }

    private static readonly ConditionalWeakTable<Collector,DrinkAction> drinks=new();
    [ThreadStatic] private static Collector? releasingFlask;
    [ThreadStatic] private static ItemDrop? releasedFlask;

    private static bool SameDrink(Collector c,DrinkAction sip,NetNode net,CombatSeat seat)=>
        c.__uid==sip.Uid && sip.Net==net && sip.Seat==seat && sip.Lease>0 && sip.Lease==net.MobLease(seat.Owner);

    private static void ReceiveDrink(Collector source,string key,int? word,int peer,bool area,long seq,double x,double y)
    {
        if(area || seq<=0 || !CollectorDrinkCue.Read(key,word,out var cue,out int side) ||
           !LiveCollector(source,out var net,out var seat) || peer!=seat.Owner)return;
        var c=CollectorKey(source);
        if(!IsSameNativeEntity(c,ApiTryGetMobBySyncId(ApiTryGetSyncId(c))) || !c.hasDrink ||
           c.phase!=cue.Room || c.phase==2 && c.isSafe)return;
        if(key==CollectorDrinkCue.Begin)
        {
            if(c.powerHeal!=null || c.drinkPhase!=cue.Before || drinks.TryGetValue(c,out _) ||
               HasCollectorWindup(c))return;
            RegisterClientNetworkAttackExecuted(c);
            TryWakeMobForForcedSimulation(c);
            drinks.Add(c,new(cue,net,seat,seq,c.__uid));
            try {c.prepareDrink();}
            catch {drinks.Remove(c);throw;}
            return;
        }
        if(!drinks.TryGetValue(c,out var sip) || sip.Closed || !SameDrink(c,sip,net,seat) ||
           !sip.Cue.CanFinish(cue,sip.Seq,seq))return;
        if(side!=0)
        {
            var map=c._level.map;
            if(!double.IsFinite(x+y) || x<24 || y<24 || x>=map.wid*24d || y>=map.hei*24d ||
               Math.Abs(x-GetWorldX(c))>480 || Math.Abs(y-GetWorldY(c))>288 ||
               map.getRoomAt(c.cx,c.cy) is not {} room ||
               map.getRoomAt((int)(x/24),(int)(y/24))?.id!=room.id)return;
            sip.X=x;sip.Y=y;
        }
        sip.Closed=true;
        sip.Side=side;
        TickDrink(c,sip);
    }

    private static void TickDrink(Collector c,DrinkAction sip)
    {
        if(c.destroyed || c.__uid!=sip.Uid || c.life<=0){drinks.Remove(c);return;}
        // #7672 dereferences powerHeal unless called from a save reload.
        // A close can precede #29210 on a slow replica. Never execute it
        // early or allow an old owner to create an item on a new lease.
        if(c.powerHeal is not {destroyed:false})return;
        if(!sip.Seen)
        {
            sip.Seen=true;
#if TOGETHER_QA
            ModEntry.Instance?.QaDrink(c,"power",sip.Cue.Before);
#endif
        }
        if(sip.Seat==null)return;
        bool current=sip.Net==LobbySession.NetRef && Environment.TickCount64<sip.Limit;
        if(!sip.Closed && current)return;
        if(sip.Side!=0 && current && c.hasDrink && c.phase==4 &&
           LiveCollector(c,out var net,out var seat) && SameDrink(c,sip,net,seat))
        {
            PlaceReplicaFeet(c,sip.X,sip.Y);
            c.loseDrink();
        }
        else c.endDrinkPhase(Ref<bool>.Null);
    }

    private static void InstallCollectorDrink()
    {
        Hook_Collector.prepareDrink+=(orig,boss)=>
        {
            var c=CollectorKey(boss);
            var net=LobbySession.NetRef;
            var cue=new CollectorDrinkCue(c.phase,c.drinkPhase);
            if(LiveCollector(c,out _,out _) && (!drinks.TryGetValue(c,out var replica) ||
               replica.Cue!=cue || replica.Seat==null || replica.Closed))return;
            orig(boss);
            if(net is {IsAlive:true,DrivesCombat:true,HasRemote:true,LeadsResidentMotion:false} &&
               IsCollectorRoomSkill(c,c.switchRoomSkill) && cue.Encode() is int word)
            {
                drinks.Remove(c);
                drinks.Add(c,new(cue,net,null,0,c.__uid));
                TrySendHostMobAttack(c,CollectorDrinkCue.Begin,false,word,null,net.id);
            }
#if TOGETHER_QA
            ModEntry.Instance?.QaDrink(c,"begin",cue.Before);
#endif
        };
        dc.pow.Hook_Heal.fixedUpdate+=(orig,power)=>
        {
            if(power.owner is Collector boss && ModEntry.SameNativeProxy(boss.powerHeal,power) &&
               drinks.TryGetValue(CollectorKey(boss),out var sip) && sip.Seat!=null)
            {
                TickDrink(CollectorKey(boss),sip);
                return;
            }
            orig(power);
        };
        Hook_Collector.endDrinkPhase+=(orig,boss,reload)=>
        {
            var c=CollectorKey(boss);
            // #7701 invokes #29212 synchronously inside #7672. Consume
            // once before re-entry. #7673 clears hasDrink before calling us.
            bool ending=drinks.TryGetValue(c,out var sip) && drinks.Remove(c) && c.hasDrink;
            orig(boss,reload);
            if(!ending)return;
            if(sip!.Seat==null && sip.Net==LobbySession.NetRef && sip.Cue.Encode() is int word)
                TrySendHostMobAttack(c,CollectorDrinkCue.Done,false,word,null,sip.Net.id);
#if TOGETHER_QA
            ModEntry.Instance?.QaDrink(c,"end",sip!.Cue.Before);
#endif
        };
        Hook_ItemDrop.init+=(orig,item)=>
        {
            orig(item);
            if(releasingFlask is {} boss && releasedFlask==null && !item.destroyed &&
               SameNativeMobLevel(boss._level,item._level) && item.item?.getItemKind()?.ToString()=="SpecialFlask")
                releasedFlask=item;
        };
        Hook_Collector.loseDrink+=(orig,boss)=>
        {
            var c=CollectorKey(boss);
            drinks.TryGetValue(c,out var sip);
            if(LiveCollector(c,out _,out _) && sip is not {Closed:true,Side:1 or -1})return;
            if(sip==null){orig(boss);return;}
            var lastBoss=releasingFlask;
            var lastItem=releasedFlask;
            releasingFlask=c;
            releasedFlask=null;
            try
            {
                orig(boss);
                if(c.hasDrink || releasedFlask is not {destroyed:false} flask)return;
                if(sip.Seat==null && sip.Net==LobbySession.NetRef &&
                   sip.Cue.Encode(Math.Sign(flask.dx)) is int word)
                    TrySendHostMobAttack(c,CollectorDrinkCue.Lost,false,word,null,sip.Net.id);
                else if(sip.Side!=0)flask.dx=Math.Abs(flask.dx)*sip.Side;
#if TOGETHER_QA
                ModEntry.Instance?.QaDrink(c,"drop",sip.Cue.Before,flask);
#endif
            }
            finally {releasingFlask=lastBoss;releasedFlask=lastItem;}
        };
    }
}
