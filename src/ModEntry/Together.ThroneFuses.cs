using dc.en;
using dc.en.gr;
using dc.en.mob.boss;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private readonly Dictionary<int,(ThroneFuse Fuse,long At)> throneFlights=[];

    internal void TagThronePair(KingsHand h,long seq,BossGrenade? a,BossGrenade? b)
    {
        if(seq is <=0 or >int.MaxValue || a==null || b==null || a.destroyed || b.destroyed ||
           SameNativeProxy(a,b) || _net is not {IsAlive:true} n ||
           ThroneRoute(n,h,Environment.TickCount64,out int id) is not {} seat ||
           !projectiles.TryGetValue(a,out var first) || !projectiles.TryGetValue(b,out var next) ||
           first.Fuse!=null || next.Fuse!=null)return;
        first.Fuse=new(actorEpoch,seat.Epoch,id,(int)seq,1);
        next.Fuse=new(actorEpoch,seat.Epoch,id,(int)seq,2);
    }

    private bool LiveThroneFlight(NetNode n,ThroneFuse f)=>
        !n.LeadsEnemyActions && f.Actor==actorEpoch && n.LocalSeat is {} seat && seat.Epoch==f.Seat &&
        MobSync.ApiTryGetMobBySyncId(f.Boss) is KingsHand {destroyed:false} h &&
        ActiveThroneSeat(n,h)==seat;

    private bool RememberThroneFlight(NetNode n,int id,ShotPoint p,ThroneFuse f,long now)
    {
        if(p.Kind!=2 || p.Owner!=f.Boss || !LiveThroneFlight(n,f))return false;
        if(throneFlights.TryGetValue(id,out var old))
        {
            if(old.Fuse!=f)return false;
        }
        else if(throneFlights.Count>=48 || throneFlights.Values.Any(v=>v.Fuse==f) ||
                boundShots.ContainsKey(id))return false;
        throneFlights[id]=(f,now);
        return true;
    }

    private int ReserveThroneFlight(ThroneFuse f,long now)
    {
        foreach(var (id,row) in throneFlights)
            if(row.Fuse==f && now-row.At<=640 && !ShotInUse(id) && !shotLedger.Finished(id))return id;
        return 0;
    }

    // A shield immediately retires the correct id through the normal
    // "turned" branch. A genuine #10499 lets only that grenade finish.
    private bool ThroneOutcome(NetNode n,int id,string[] p,long now)
    {
        if(!ThroneFuse.Read(p[3],out var fuse) || !LiveThroneFlight(n,fuse) ||
           me?._level?.map is not {} map ||
           !ThroneBlast.Read(p,fuse,map.wid,map.hei,out var hit))return false;
        bool known=throneFlights.TryGetValue(id,out var flight);
        if(known && flight.Fuse!=fuse)return false;
        if(!boundShots.TryGetValue(id,out var obj))
        {
            // An explosion can precede the first visible sample. Do not resurrect
            // it on a late orb, or take a slot already assigned to a different id.
            if(!known && (hostShotMotion.ContainsKey(id) ||
               throneFlights.Values.Any(v=>v.Fuse==fuse)))return false;
            RetireShot(id);
            return true;
        }
        if(!known || obj is not BossGrenade g || g.destroyed || locallyTurned(g) ||
           !SameNativeProxy(g._level,me._level) ||
           !projectiles.TryGetValue(obj,out var s) || s.Fuse!=fuse || s.Id!=id)return false;
        if(s.Blast!=null)return true;
        s.Blast=hit;
        // #4692 (880..903) gates the native explosion on the fuse and the
        // one-shot latch. Let the next real step trigger it, even if the
        // replica's clock was slowed. Don't call onTrigger or touch the latch.
        var timer=g.cd.fastCheck.get(369098752) as dc.tool._Cooldown.CdInst;
#if TOGETHER_QA
        s.ThroneReceived=now;
        s.ThroneRemaining=timer?.frames??0;
#endif
        if(timer is {k:369098752,frames:>0})timer.frames=0;
        hostShotMotion.Remove(id);
        HideShot(id);
        finishingFuses.TryAdd(id,now+850);
        return true;
    }

    private bool HoldThroneFuse(Grenade obj)
    {
        // #4692 pc888. Freeze only the final tick of the already running
        // guest fuse. No new damage, collision or substitute explosion.
        if(obj is not BossGrenade || !projectiles.TryGetValue(obj,out var shot) ||
           shot.Fuse is not {} f || shot.Blast!=null || _net is not {IsAlive:true,LeadsEnemyActions:false} n ||
           obj.cd.fastCheck.exists(369098752) || locallyTurned(obj))return false;
        long now=Environment.TickCount64;
        if(shot.Waiting==0)shot.Waiting=now;
        if(!LiveThroneFlight(n,f) || now-shot.Waiting>=720)
        {
#if TOGETHER_QA
            Serilog.Log.Warning("[ThroneFuseQA] expired {Slot} seq={Seq} id={Id}",f.Slot,f.Seq,shot.Id);
#endif
            if(!obj.destroyed)obj.destroy();
        }
        return true;
    }

    internal void AlignThroneBlast(KingsHand h,BossGrenade g)
    {
        if(!projectiles.TryGetValue(g,out var s) || s.Id<=0 || s.Fuse is not {} f ||
           !SameNativeProxy(h,g.parent) || locallyTurned(g))return;
        if(_net is {LeadsEnemyActions:true})
            s.Blast=ThroneBlast.From(f,(g.cx+g.xr)*24,(g.cy+g.yr)*24);
        else if(s.Blast is {} hit && hit.Fuse==f)
            g.setPosPixel(hit.Px,hit.Py);
#if TOGETHER_QA
        if(s.Blast is {} tag)QaThroneBound(h,g,s.Id,tag,s.ThroneReceived,s.ThroneRemaining);
#endif
    }
}
