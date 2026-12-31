using dc.en.bu;
using dc.en.mob.boss;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // The host publishes remote seat assignments and never receives its
    // own LocalSeat. Resolve the group on both sides of the stream so a
    // wall crossing and its delayed waves have the same owner and lease.
    internal CombatSeat? BeastShotSeat(NetNode n,dc.en.Mob b) =>
        b is {destroyed:false,life:>0,_level:{destroyed:false} level} &&
        SameNativeProxy(level,me?._level) && !IsRecoveryBarrierBlocking(n) &&
        ListeningGroup(n,Environment.TickCount64) is {MotionOwner:0,Epoch:>0,Count:>=2} seat &&
        seat.Contains(seat.Owner) && n.DrivesCombat==(seat.Owner==n.id) && MayMergeNativeWorld(n)
            ?seat:null;

    private readonly BeastShotResolver beastShotResolver=new();
    private readonly BeastRocks beastRocks=new();

    [ThreadStatic] private static (DookuBeast Boss,double X,double Y,double Vx)? throwingRock;
    private static void InstallRockTracking()
    {
        Hook_DookuBeast.createRock+=(orig,b,x,y,v,damage,big)=>
        {
            var old=throwingRock;
            throwingRock=(b,x,y,v);
            try{orig(b,x,y,v,damage,big);}
            finally{throwingRock=old;}
        };
    }

    // Only the second form's #21827 uses this launch check. Do not infer
    // a shooter from the sprite alone. Dooku also uses this atlas.
    private void ObserveBeastShot(ShotPoint point,CoopVisual frame,int vx,int vy,long now)
    {
        if(point is not {Kind:1,Owner:>0} || frame.Group!="dookuMiniFireBall" || Area!="DookuArena" ||
           MobSync.ApiTryGetMobBySyncId(point.Owner) is not DookuBeast {destroyed:false} boss ||
           !SameNativeProxy(boss._level,me?._level))return;
        beastShotResolver.Observe(frame.Id,point,vx,vy,now,ShotInUse(frame.Id));
    }

    private bool ReservedShot(int id)=>beastShotResolver.Tracks(id) || beastRocks.Tracks(id) || throneFlights.ContainsKey(id) || ShotInUse(id);
    private bool InactiveShot(int id)=>shotLedger.Finished(id) || ShotInUse(id);

    private int BindReplicaShot(dc.Entity obj,NativeShot local,ShotPoint point,long now,bool includeEnded)
    {
        if(local.Fuse is {} fuse)return ReserveThroneFlight(fuse,now);
        if(local.Rock is {} rock)
            return beastRocks.Bind(point.Owner,rock,now,includeEnded?ShotInUse:InactiveShot);
        if(obj is not DookuBFireBall ball || Area!="DookuArena" || ball.atk?.source is not DookuBeast boss)
            return shotLedger.BindReplica(point,now,ReservedShot,includeEnded && lateTurns.Count>0);
        if(point.Owner<=0 || boss.destroyed ||
           !SameNativeProxy(ball._level,me?._level) || !SameNativeProxy(boss._level,ball._level) ||
           !SameNativeProxy(boss,MobSync.ApiTryGetMobBySyncId(point.Owner)))return 0;
        // ox/oy are the last #1748 origin, before any local translation.
        // A terminal orb can retire its exact late counterpart, never
        // an unrelated shot passing near the final position.
        // #949 can zero a near-vertical #21827's horizontal velocity before
        // either peer has a chance to process its first orb.
        if(local.BeastBirth is not {} birth || ball.dy!=birth.Dy ||
           ball.dx!=birth.Dx && !(ball.dx==0 && Math.Abs(birth.Dx)<=.01))return 0;
        return beastShotResolver.Bind(point.Owner,ball.ox,ball.oy,birth.Dx,birth.Dy,
                                      now,includeEnded?ShotInUse:InactiveShot);
    }

    private void ReserveBeastTurn(NetNode n,dc.Entity? original,NativeShot? local,ShotPoint? incoming)
    {
        // A native shield can fire before TickShots. Reserve the matched
        // identifier before vanilla mutates or discards the incoming body.
        if(n.LeadsEnemyActions || original is not dc.en.Bullet ball ||
           ball is not DookuBFireBall && local?.Rock==null ||
           ball.atk?.source is not DookuBeast || Area!="DookuArena" ||
           local is not {Id:0} || incoming is not {} point)return;
        int id=BindReplicaShot(ball,local,point,Environment.TickCount64,false);
        if(id<=0)return;
        local.Id=id;
        boundShots[id]=ball;
        HideShot(id);
    }
}
