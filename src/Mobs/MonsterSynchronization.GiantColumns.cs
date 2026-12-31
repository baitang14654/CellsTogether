using System.Runtime.CompilerServices;
using dc.en;
using dc.en.bu;
using dc.en.mob.boss.giant;
using ModCore.Utilities;
using Delayed=dc.libs._Delayer.Task;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
public partial class MobsSynchronization
{
    private sealed class GridFlight(HandBase h,NetNode n,long cast,int[] ends,long run,bool ring)
    {
        internal readonly int Id=ApiTryGetSyncId(h),Uid=h.__uid,Pattern=ring?0:GridSignature(h.shootGrid);
        internal readonly NetNode Net=n;
        internal readonly long Cast=cast,Room=run;
        internal readonly bool Host=n.DrivesCombat, Ring=ring;
        internal string Skill=>Ring?"bulletHell":"shootGrid";
        internal bool Active(HandBase hand)=>Ring?(int?)hand.curAction?.Index==7:hand.curAction is GHAction.GH_ShootGrid;
        internal readonly CombatSeat? Seat=n.LocalSeat;
        internal readonly long Lease=n.MobLease(n.LocalSeat?.Owner??1);
        internal readonly GiantGridOrder Order=new(cast,ends.Length);
        internal readonly double Born=h._level.ftime;
        internal readonly int[] Ends=ends;
        internal readonly HashSet<int> NativeShots=[];
        internal readonly List<Delayed> Work=[];
        internal int Published;
        internal bool Live(HandBase b)=>!b.destroyed && Uid==b.__uid && Id>0 &&
            IsSameNativeEntity(ApiTryGetMobBySyncId(Id),b) && Net==LobbySession.NetRef &&
            Room==ModEntry.Instance?.PassageRoom && Host==Net.DrivesCombat &&
            (Host || Seat!=null && Seat==Net.LocalSeat && Lease>0 && Lease==Net.MobLease(Seat.Owner)) &&
            Active(b) && b.giant!=null && InGiantBattle(b.giant,Net) &&
            b._level.ftime-Born is >=0 and <=510 && (Ring || GridSignature(b.shootGrid)==Pattern);
    }
    private static readonly ConditionalWeakTable<HandBase,GridFlight> giantGrids=new();

    private static HandBase GridKey(HandBase h)=>ApiTryGetSyncId(h) is >0 and var id &&
        ApiTryGetMobBySyncId(id) is HandBase key && IsSameNativeEntity(h,key)?key:h;

    // @30323 schedules one @30324 per non-empty column in descending
    // X order. The distinct final @30325 task clears the original CD.
    // #7752 also uses "shootBall", but with exactly four callbacks of
    // twelve balls. A landing can cancel it even before the first callback.
    private static void TrackGiantGrid(HandBase h,long seq,bool host,bool ring=false)
    {
        var key=GridKey(h);
        if(giantGrids.TryGetValue(key,out var old))RetireGiantGrid(key,h,old);
        if(h.destroyed || h.delayer==null || !ring && GridSignature(h.shootGrid)==0 ||
           GiantGridOrder.Word(seq,1)==null || ModEntry.Instance is not {PassageRoom:>0} mod ||
           LobbySession.NetRef is not {} n || n.DrivesCombat!=host || !InGiantBattle(h.giant,n))return;
        var grid=h.shootGrid;
        var ends=new List<int>();
        int total=0;
        if(ring)
        {
            for(int wave=1;wave<=4;wave++)ends.Add(total=wave*12);
        }
        else for(int x=grid.wid-1;x>=0;x--)
        {
            int before=total;
            for(int y=0;y<grid.hei;y++)if(grid.get(x,y))total++;
            if(total>before)ends.Add(total);
        }
        if(ends.Count==0 || total>256)return;
        var entry=new GridFlight(h,n,seq,ends.ToArray(),mod.PassageRoom,ring);
        if(!host)
        {
            if(!entry.Live(h))return;
            var d=h.delayer;
            var list=d.delays;
            for(int i=0;list!=null && i<list.length;i++)
                if(list.getDyn(i) is Delayed {cb:not null} a && a.id?.ToString()=="shootBall")
                    entry.Work.Add(a);
            if(entry.Work.Count!=ends.Count+(ring?0:1))return;
            // Keep the original tasks in their owner. Native interrupt,
            // #30326 and #7743 must still cancel every pending column.
            foreach(var task in entry.Work)task.t+=720;
            // #1482 adds to *all* tasks then re-sorts. Use zero.
            d.modifyDelayF("shootBall".AsHaxeString(),0);
        }
        giantGrids.Add(key,entry);
#if TOGETHER_QA
        TowerRecord(h,"gridReady",entry.Skill,seq,new {host,pattern=entry.Pattern,total,columns=ends.Count});
#endif
    }

    private static void InstallGiantColumns()
    {
        Hook_Bullet.initOrigin+=(orig,b,x,y)=>
        {
            orig(b,x,y);
            if(b is not MagicBall || b.atk?.source is not HandBase h ||
               !giantGrids.TryGetValue(GridKey(h),out var row) || !row.Host || row.Published>=row.Ends.Length ||
               !row.Live(h) || !row.NativeShots.Add(b.__uid) || row.NativeShots.Count!=row.Ends[row.Published])return;
            int number=++row.Published;
            if(GiantGridOrder.Word(row.Cast,number) is not {} data)return;
            TrySendHostMobAttack(h,row.Ring?GiantGridOrder.Ring:GiantGridOrder.Event,false,data,null,row.Net.id);
#if TOGETHER_QA
            TowerRecord(h,"gridEmit",row.Skill,row.Cast,new {number,pattern=row.Pattern});
#endif
        };
    }

    private static void ReceiveGiantColumn(HandBase h,long seq,int? word,int owner,bool needsTarget,bool ring)
    {
        if(needsTarget || h.destroyed || h.delayer?.delays==null ||
           !giantGrids.TryGetValue(GridKey(h),out var row) || row.Host ||
           row.Ring!=ring || row.Seat?.Owner!=owner || !row.Live(h))return;
        int count=row.Order.Release(seq,word);
        if(count<=0)return;
        int first=row.Order.Through-count;
        int end=row.Order.Through;
        if(!row.Ring && end==row.Ends.Length)end++;
        for(int i=first;i<end;i++)
        {
            // #1483 removes the original task before invoking it.
            // A task cancelled by a real landing is never resurrected.
            var t=row.Work[i];
            if(!row.Live(h) || t.cb is not {} native || !h.delayer.delays.remove(t))return;
            try{native.Invoke();}
            finally{t.cb=null!;}
#if TOGETHER_QA
            if(i<row.Ends.Length)
                TowerRecord(h,"gridEmit",row.Skill,row.Cast,new {number=i+1,pattern=row.Pattern});
#endif
        }
    }

    private static void CheckGiantGrid(HandBase h)
    {
        if(h.destroyed || h.delayer==null)return;
        var key=GridKey(h);
        if(!giantGrids.TryGetValue(key,out var r) || r.Host || r.Order.Through==r.Ends.Length || r.Live(h))return;
        bool current=r.Active(h) && h.delayer.hasId("shootBall".AsHaxeString());
        RetireGiantGrid(key,h,r);
        if(current)h.resetAction();
    }

    private static void RetireGiantGrid(HandBase key,HandBase h,GridFlight r)
    {
        giantGrids.Remove(key);
        // Never leave a deferred callback behind on a changed seat/action.
        // Do not clear a later attack's task even if it has the same name.
        if(r.Host || h.delayer?.delays is not {} list)return;
        foreach(var task in r.Work)if(list.remove(task))task.cb=null!;
    }
}
