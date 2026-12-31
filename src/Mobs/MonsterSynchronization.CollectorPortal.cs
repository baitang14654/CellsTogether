using dc.en.mob.boss;
using dc.en.mob.boss.collector;
using System.Runtime.CompilerServices;
using Math=System.Math;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class SpikePortal(Collector c,NetNode n,CombatSeat seat,long actor,CollectorSpikeCue opening)
    {
        internal readonly Collector Boss=c;
        internal readonly int Id=ApiTryGetSyncId(c),Uid=c.__uid;
        internal readonly NetNode Net=n;
        internal readonly CombatSeat Seat=seat;
        internal readonly long Actor=actor,Lease=n.MobLease(seat.Owner);
        internal readonly CollectorSpikeCue Opening=opening;
        internal readonly CollectorSpikeOrder Order=new();
        internal readonly bool Replay=!n.DrivesCombat;
        internal readonly double Start=c._level.ftime;
        internal readonly List<CollectorSpikeBall> Balls=[];
        internal bool Valid=>!Boss.destroyed && Uid==Boss.__uid && Boss.life>0 && Boss.phase==1 &&
            Boss.stepPhase1==Opening.Step && Id>0 && Net==LobbySession.NetRef && Net.IsAlive &&
            Replay!=Net.DrivesCombat && ModEntry.Instance is {} mod && Actor==mod.PassageRoom &&
            // Consult the live assignment on both the publishing host and the receiving party.
            mod.CollectorSeriesSeat(Net,Boss)==Seat &&
            (!Replay || Lease>0 && Lease==Net.MobLease(Seat.Owner)) &&
            IsSameNativeEntity(ApiTryGetMobBySyncId(Id),Boss) && SameNativeMobLevel(Boss._level,currentLevel);
    }

    private sealed class SpikeBirth(SpikePortal portal,CollectorSpikeCue? cue)
    {
        internal readonly SpikePortal Portal=portal;
        internal readonly CollectorSpikeCue? Replay=cue;
        internal CollectorSpikeBall? Ball;
        internal int Units;
    }

    private static readonly ConditionalWeakTable<Collector,SpikePortal> portals=new();
    [ThreadStatic] private static SpikePortal? replayingPortal;
    [ThreadStatic] private static SpikeBirth? spikeBirth;

    private static void RetirePortal(Collector c,SpikePortal portal)
    {
        portals.Remove(c);
        // #29186 removes balls at the room boundary. Also release
        // surviving guest hazards on a disconnected or reassigned seat.
        if(!portal.Replay || c.destroyed || c.__uid!=portal.Uid || !SameNativeMobLevel(c._level,currentLevel))return;
        foreach(var b in portal.Balls)
            if(!b.destroyed && SameNativeMobLevel(b._level,c._level) && IsSameNativeEntity(c,b.collector))b.destroy();
    }

    private static bool SuppressPortal(Collector c)
    {
        if(replayingPortal is {} replay && IsSameNativeEntity(c,replay.Boss))return false;
        return LiveCollector(c,out _,out _) &&
            (c.stepPhase1>=2 || portals.TryGetValue(CollectorKey(c),out var active) && active.Replay);
    }

    private static void SendSpike(SpikePortal row,CollectorSpikeCue cue)
    {
        if(!row.Valid || cue.Encode() is not {} data ||
           !row.Order.Advance(cue,cue.Slot+1))return;
        TrySendHostMobAttack(row.Boss,CollectorSpikeCue.Mark(row.Actor,row.Seat.Epoch),false,data,null,row.Net.id);
#if TOGETHER_QA
        ModEntry.Instance?.ObserveSpike(row.Boss,cue,row.Balls.LastOrDefault(),false);
#endif
    }

    private static void PopSpike(SpikePortal row,CollectorSpikeCue? cue,Action original)
    {
        var prior=spikeBirth;
        var birth=spikeBirth=new(row,cue);
        try{original();}
        finally{spikeBirth=prior;}
        if(birth.Ball is not {destroyed:false} ball || birth.Units==0 || row.Balls.Count>=3)return;
        row.Balls.Add(ball);
        if(!row.Replay)SendSpike(row,row.Opening with {Slot=row.Order.Next,Eighths=birth.Units});
    }

    private static void ReceiveSpike(Collector source,ClientMobAttackIntent intent,long seq)
    {
        var c=CollectorKey(source);
        if(!LiveCollector(c,out var n,out var seat) || ModEntry.Instance is not {} mod ||
           mod.CollectorSeriesSeat(n,c)!=seat || c._level.map is not {} map ||
           !CollectorSpikeCue.Read(intent.SkillId,intent.Data,seq,intent.RequiresTargetInArea,intent.TargetUserId,
                mod.PassageRoom,seat,n.id,c.phase,c.stepPhase1,map.wid,map.hei,out var cue))return;
        if(portals.TryGetValue(c,out var live) && !live.Valid){RetirePortal(c,live);live=null;}
        if(cue.Slot==0)
        {
            if(live!=null || Math.Abs(c.cx-cue.X)>28 || Math.Abs(c.cy-cue.Y)>16 ||
               map.getRoomAt(c.cx,c.cy) is not {} chamber || map.getRoomAt(cue.X,cue.Y)?.id!=chamber.id)return;
            live=new(c,n,seat,mod.PassageRoom,cue);
            if(!live.Valid)return;
            portals.Add(c,live);
        }
        else if(live is not {Replay:true} || c.ringPortal is not {destroyed:false} ||
                c._level.ftime-live.Start is <0 or >420 || cue.Ball && c.arSBAngle is not {length:>0})return;
        if(!live.Order.Advance(cue,seq))return;
        var before=replayingPortal;
        replayingPortal=live;
        try
        {
            if(cue.Slot==0)
            {
                // #7662 reads the integer tile twice, for the native
                // ring sprite and its opening FX. Restore the actor pose.
                int x=c.cx,y=c.cy;
                try{c.cx=cue.X;c.cy=cue.Y;c.initPopSpikeBall();}
                finally{c.cx=x;c.cy=y;}
            }
            else if(cue.Ball)PopSpike(live,cue,()=>c.popSpikeBall());
            else c.endPopSpikeBall();
#if TOGETHER_QA
            mod.ObserveSpike(c,cue,live.Balls.LastOrDefault(),true);
#endif
        }
        finally{replayingPortal=before;}
    }

    private static void InstallCollectorPortal()
    {
        Hook_Collector.initPopSpikeBall+=(orig,source)=>
        {
            if(SuppressPortal(source))return;
            orig(source);
            if(replayingPortal!=null || source.destroyed || source.phase!=1 || source.stepPhase1<2 ||
               source.ringPortal is not {destroyed:false} || LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} n ||
               ModEntry.Instance is not {PassageRoom:>0} mod || mod.CollectorSeriesSeat(n,source) is not {} seat ||
               seat.Count<2)return;
            var c=CollectorKey(source);
            var cue=new CollectorSpikeCue(c.cx,c.cy,c.stepPhase1,0,0);
            if(cue.Encode()==null)return;
            if(portals.TryGetValue(c,out var prior))
            {
                if(prior.Valid)return;
                RetirePortal(c,prior);
            }
            var row=new SpikePortal(c,n,seat,mod.PassageRoom,cue);
            portals.Add(c,row);
            SendSpike(row,cue);
        };
        Hook_Collector.popSpikeBall+=(orig,c)=>
        {
            if(SuppressPortal(c))return;
            if(replayingPortal==null && portals.TryGetValue(CollectorKey(c),out var row) && !row.Replay && row.Valid)
                PopSpike(row,null,()=>orig(c));
            else orig(c);
        };
        Hook__CollectorSpikeBall.__constructor__+=(orig,b,c,x,y,angle)=>
        {
            // Keep both native RNG draws and the array-splice operation.
            // Only replace the six-way launch angle, never the reflection.
            var birth=spikeBirth;
            if(birth==null || birth.Ball!=null || !IsSameNativeEntity(birth.Portal.Boss,c))
            {orig(b,c,x,y,angle);return;}
            if(birth.Replay is {} replay)angle=replay.Angle;
            orig(b,c,x,y,angle);
            birth.Ball=b;
            birth.Units=CollectorSpikeCue.FromAngle(angle);
        };
        Hook_Collector.endPopSpikeBall+=(orig,c)=>
        {
            if(SuppressPortal(c))return;
            orig(c);
            if(replayingPortal==null && portals.TryGetValue(CollectorKey(c),out var row) && !row.Replay)
                SendSpike(row,row.Opening with {Slot=CollectorSpikeCue.Close});
        };
#if TOGETHER_QA
        ModEntry.InstallSpikeWitness();
#endif
    }
}
