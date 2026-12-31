using System.Runtime.CompilerServices;
using dc.en.mob.boss.giant;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
public partial class MobsSynchronization
{
    private const string GiantSlam="@giant:slam";
    private const int ActiveStomps=142606336,FallingFist=144703488;

    private sealed class StompRun(Hand h,NetNode n,long seq,long room)
    {
        internal readonly NetNode Net=n;
        internal readonly long Seq=seq;
        internal readonly int Id=ApiTryGetSyncId(h),Uid=h.__uid,Count=h.consecutiveStompCount;
        internal readonly bool Host=n.DrivesCombat;
        internal readonly CombatSeat? Seat=n.LocalSeat;
        internal readonly long Lease=n.MobLease(n.LocalSeat?.Owner??1);
        internal readonly double Born=h._level.ftime;
        internal int Left=h.consecutiveStompCount;
        internal bool Live(Hand b)=>Net==LobbySession.NetRef && Net.IsAlive && Host==Net.DrivesCombat &&
            (Host || Seat!=null && Seat==Net.LocalSeat && Lease>0 && Lease==Net.MobLease(Seat.Owner)) &&
            room==ModEntry.Instance?.PassageRoom && !b.destroyed && b.life>0 && b.__uid==Uid &&
            Id>0 && IsSameNativeEntity(ApiTryGetMobBySyncId(Id),b) && b.curAction is {} move && (int)move.Index==8 &&
            b.giant!=null && InGiantBattle(b.giant,Net) && b._level.ftime-Born is >=0 and <=900 &&
            b.cd?.fastCheck?.exists(ActiveStomps)==true && b.delayer!=null &&
            Count is >=2 and <=7 && Left>0 && Left==b.consecutiveStompCount;
    }

    private static readonly ConditionalWeakTable<HandBase,StompRun> giantStomps=new();
    [System.ThreadStatic] private static StompRun? steppingStomps;

    private static void TrackGiantStomps(Hand h,long seq,bool host)
    {
        var key=GridKey(h);
        giantStomps.Remove(key);
        if(seq is <=0 or >0xfffffff || h.destroyed || ModEntry.Instance is not {PassageRoom:>0} mod ||
           LobbySession.NetRef is not {} n || n.DrivesCombat!=host || !InGiantBattle(h.giant,n))return;
        var run=new StompRun(h,n,seq,mod.PassageRoom);
        if(run.Live(h))giantStomps.Add(key,run);
    }

    // #7863 advances only when the local hand passes the floor. A snapshot
    // can move it up again before that frame. Keep the vanilla ascent and
    // plunge, then accept each actual impact exactly once, in native order.
    private static void InstallGiantStomps()
    {
        Hook_Hand.updateStompHell+=(orig,h)=>
        {
            if(!giantStomps.TryGetValue(GridKey(h),out var run) || !run.Live(h))
            {orig(h);return;}
            bool impact=h.cd.fastCheck.exists(FallingFist) && GetWorldY(h)>=h.giant.combatZoneCYMax*24.0;
            if(!impact){orig(h);return;}
            if(!run.Host && steppingStomps!=run)
            {
                h.cancelVelocities();
                return;
            }
            int before=run.Left;
            double x=GetWorldX(h),y=GetWorldY(h);
            orig(h);
            if(h.consecutiveStompCount!=before-1)return;
            run.Left--;
            if(run.Host && TryGetCurrentLevelIdentityToken(out int token))
                PublishHostMobAttack(run.Net,h,GiantSlam,false,(int)(run.Seq<<3)|before,run.Id,token,
                    run.Net.id,x,y,NormalizeDir(h.dir));
#if TOGETHER_QA
            if(towerWitness)TowerRecord(h,"slam","stompHell",run.Seq,new {before,left=run.Left,x,y});
#endif
        };
    }

    private static void ReceiveGiantSlam(Hand h,int? word,long seq,bool area,int sender,double x,double y)
    {
        if(area || word is not >0 || !giantStomps.TryGetValue(GridKey(h),out var run) ||
           run.Host || !run.Live(h) || seq<=run.Seq || sender!=run.Seat?.Owner ||
           word!=((int)(run.Seq<<3)|run.Left) || IsMobCulledLocally(h) ||
           !double.IsFinite(x) || !double.IsFinite(y))return;
        var g=h.giant;
        double floor=g.combatZoneCYMax*24.0;
        double start=(g.combatZoneCXMin+2)*24.0;
        double step=(g.combatZoneCXMax-g.combatZoneCXMin-4)*24.0/(run.Count-1);
        double anchor=start+step*(run.Left-1);
        if(step<=0 || System.Math.Abs(x-anchor)>24 || y<floor || y>floor+96 ||
           h._level?.map is not {} map || x<0 || x>=map.wid*24.0 || y>=map.hei*24.0)return;
        var old=steppingStomps;
        steppingStomps=run;
        try
        {
            WithReplicaNativeEffectTransaction(h,()=>
            {
                h.stopMove();
                if(!h.cd.fastCheck.exists(FallingFist))
                {
                    // #7863 PC385-518 starts the native descent only within
                    // 2px of this exact waypoint. Scope the recovery to the
                    // confirmed stroke; do not invent a cooldown or damage.
                    h.setPosPixel(anchor,floor-9*24);
                    h.updateStompHell();
                    if(!h.cd.fastCheck.exists(FallingFist) || !run.Live(h))return;
                    h.stopMove();
                }
                h.setPosPixel(x,y);
                h.updateStompHell();
            });
        }
        finally{steppingStomps=old;}
    }
}
