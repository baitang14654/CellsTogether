using dc;
using dc.en.inter;
using dc.en.mob;
using dc.en.mob.boss;
using ModCore.Utilities;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Native #29697 constructs each entity synchronously from the
    // global random stream. Keep consuming the stream on both peers.
    // Substitute *only* the final X argument of this exact actor.
    private sealed class StandardDrop(KingsHand h,NetNode net,CombatSeat seat,long run,int id,ThroneStandard? replay)
    {
        internal readonly KingsHand Hand=h;
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly long Run=run,Lease=net.MobLease(seat.Owner);
        internal readonly int Id=id,Uid=h.__uid,Left=h.playZone.left,Width=h.playZone.wid;
        internal readonly double Start=h._level.ftime;
        internal readonly bool Shock=h.bossRushModifiers.hasShockers;
        internal readonly ThroneStandard? Replay=replay;
        internal readonly int[] Columns=new int[3];
        internal readonly List<Entity> Bodies=[];
        internal ThroneStandard Geometry=>new(Shock,Columns[0],Columns[1],Columns[2]);
        internal int X(bool shock,dc.pr.Level level,int x)
        {
            if(shock!=Shock || !SameNativeProxy(level,Hand._level) || Bodies.Count>=(Shock?2:3))return x;
            int slot=Bodies.Count;
            if(Replay is {} cue)x=Left+cue.Column(slot);
            Columns[slot]=x-Left;
            return x;
        }
    }
    private StandardDrop? pendingStandards;
    [ThreadStatic] private static StandardDrop? dropping;

    private StandardDrop? StandardRoute(KingsHand h,ThroneStandard? replay)
    {
        if(_net is not {IsAlive:true,HasRemote:true,LeadsResidentMotion:false} n ||
           n.DrivesCombat==(replay!=null) || h.playZone is not {wid:>=12 and <=255} zone ||
           h.bossRushModifiers==null || zone.left<0 || h._level?.map==null ||
           zone.left+zone.wid>h._level.map.wid ||
           ThroneRoute(n,h,Environment.TickCount64,out int id) is not {} seat)return null;
        return new(h,n,seat,actorEpoch,id,replay);
    }

    private static void RunStandardCast(StandardDrop? d,Action original)
    {
        var previous=dropping;
        dropping=d;
        try{original();}
        finally{dropping=previous;}
    }

    internal int? CaptureStandards(KingsHand hand,Action native)
    {
        pendingStandards=null;
        var d=StandardRoute(hand,null);
        RunStandardCast(d,native);
        if(d==null || d.Bodies.Count!=d.Geometry.Count || !d.Geometry.Fits(d.Width))return null;
        pendingStandards=d;
        return d.Geometry.Code;
    }

    internal void BindStandards(KingsHand hand,long seq,int? data)
    {
        var d=pendingStandards;
        pendingStandards=null;
        if(d!=null && SameNativeProxy(hand,d.Hand) && data==d.Geometry.Code)RegisterStandards(d,seq);
    }

    internal void ReplayStandards(KingsHand hand,long seq,int? data,Action native)
    {
        if(seq is <=0 or >int.MaxValue || hand.playZone==null || hand.bossRushModifiers==null ||
           !ThroneStandard.Read(data,hand.bossRushModifiers.hasShockers,hand.playZone.wid,out var cue) ||
           StandardRoute(hand,cue) is not {} d)return;
        RunStandardCast(d,native);
        if(d.Bodies.Count==cue.Count && d.Geometry==cue)RegisterStandards(d,seq);
    }

    private void RegisterStandards(StandardDrop drop,long seq)
    {
        if(seq is <=0 or >int.MaxValue || drop.Run!=actorEpoch || drop.Hand.destroyed ||
           drop.Hand._level.ftime-drop.Start is <0 or >2)return;
        for(int i=0;i<drop.Bodies.Count;i++)
        {
            Entity body=drop.Bodies[i];
            if(body.destroyed || body.cx!=drop.Left+drop.Columns[i] || body.life<=0 ||
               !SameNativeProxy(body._level,drop.Hand._level))continue;
            if(body is KingsHandBomb flag && !drop.Shock && flag.onTrigger!=null)
            {
                var link=new StandardLink(drop,flag,(int)seq,i);
                if(standardLinks.Count>=36 || standardLinks.Any(row=>row.Stamp==link.Stamp))continue;
                standardLinks.Add(link);
            }
#if TOGETHER_QA
            QaStandard("spawn",drop,body,(int)seq,i,0);
#endif
        }
    }

    private void InstallStandards()
    {
        Hook__KingsHandBomb.__constructor__+=(orig,b,level,x,y,info)=>
        {
            var d=dropping;
            x=d?.X(false,level,x)??x;
            orig(b,level,x,y,info);
            if(d is {Shock:false} && SameNativeProxy(level,d.Hand._level))d.Bodies.Add(b);
        };
        Hook__Shocker.__constructor__+=(orig,b,level,x,y,tier,life)=>
        {
            var d=dropping;
            x=d?.X(true,level,x)??x;
            orig(b,level,x,y,tier,life);
            if(d is {Shock:true} && SameNativeProxy(level,d.Hand._level))d.Bodies.Add(b);
        };
        InstallFlagOutcomes();
    }
}
