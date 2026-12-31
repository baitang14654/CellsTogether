using dc.en.mob.boss.death;
using dc.hl.types;
using HaxeProxy.Runtime;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // DeathSickle is an Entity, not a Mob or Bullet. #10742 samples the
    // local viewport, #30254 rolls a fresh overrun and @30302 a new pause.
    // Only the simulator chooses these. #30255 still tests local contact
    // and cooldowns on both machines. No peer supplies a damage value.
    private sealed class SickleLink(int token,DeathSickle body,int first)
    {
        internal readonly int Token=token,First=first;
        internal DeathSickle Body=body;
        internal bool Ready,Broken;
        internal long Awaiting;
    }

    private sealed class SickleRoom(NetNode net,Death boss,int id,long run,CombatSeat seat,long lease)
    {
        internal readonly NetNode Net=net;
        internal readonly Death Boss=boss;
        internal readonly int Id=id;
        internal readonly long Run=run,Lease=lease;
        internal readonly CombatSeat Seat=seat;
        internal readonly bool Owner=net.DrivesCombat;
        internal readonly List<SickleLink> Links=[];
        internal SickleFrame? Last;
        internal long Due,Received;
        internal int Highest;
        internal SickleLink? Find(DeathSickle body)=>Links.Find(r=>SameNativeProxy(r.Body,body));
    }

    private SickleRoom? sickleRoom;
    private int sickleToken,sickleSequence;
    private bool sickleBreaking;

    private static bool SickleAlive(DeathSickle body,Death boss) =>
        !body.destroyed && SameNativeProxy(body.parent,boss) && SameNativeProxy(body._level,boss._level);

    private static IEnumerable<DeathSickle> NativeSickles(Death boss)
    {
        // The v35 class bucket used by #10742 and #10743.
        if(boss._level?.entitiesByClass?.get(6565) is not ArrayObj entries)yield break;
        for(int i=0;i<entries.length;i++)
            if(entries.getDyn(i) is DeathSickle s && SickleAlive(s,boss))yield return s;
    }

    private void ResetDeathSickles()
    {
        var old=sickleRoom;
        sickleRoom=null;
        if(old is not {Owner:false} || old.Boss._level is not {destroyed:false})return;
        foreach(var link in old.Links)
            if(SickleAlive(link.Body,old.Boss))link.Body.destroy();
    }

    private bool BindDeathSickles(NetNode n,long now,out SickleRoom room)
    {
        room=null!;
        if(me?._level is not {destroyed:false,boss:Death {destroyed:false,life:>0} boss} level ||
           !SameNativeProxy(boss._level,level) || !MayMergeNativeWorld(n) || IsRecoveryBarrierBlocking(n) ||
           ListeningGroup(n,now) is not {Epoch:>0} seat || (seat.Owner==n.id)!=n.DrivesCombat ||
           !seat.Contains(seat.Owner) || !n.DrivesCombat && !CombatSourceOnThisFloor())return false;
        int id=MobSync.ApiTryGetSyncId(boss);
        long lease=n.DrivesCombat?0:n.MobLease(seat.Owner);
        if(id<=0 || !n.DrivesCombat && lease<=0 || !SameNativeProxy(boss,MobSync.ApiTryGetMobBySyncId(id)))
            return false;
        if(sickleRoom is {} old && (old.Net!=n || old.Run!=actorEpoch || old.Seat!=seat ||
           old.Id!=id || !SameNativeProxy(old.Boss,boss) || old.Owner!=n.DrivesCombat || old.Lease!=lease))
            ResetDeathSickles();
        room=sickleRoom??=new(n,boss,id,actorEpoch,seat,lease);
        return true;
    }

    private int SicklePeer(SickleRoom room,dc.Entity? target)
    {
        if(target is not {destroyed:false,life:>0} || IsEntityDownedForCombat(target))return 0;
        if(SameNativeProxy(target,me))return room.Net.id;
        for(int peer=1;peer<=4;peer++)
            if(peer!=room.Net.id && room.Seat.Contains(peer) && TryResolveRemoteCameraTarget(peer,out var remote) &&
               SameNativeProxy(target,remote))return peer;
        return 0;
    }

    private static int SickleX(DeathSickle s)=>(int)Math.Round((s.cx+s.xr)*768);
    private static int SickleY(DeathSickle s)=>(int)Math.Round((s.cy+s.yr)*768);

    private SicklePoint CaptureSickle(SickleRoom room,SickleLink row)
    {
        var s=row.Body;
        bool moving=s.move.hasTarget();
        row.Ready=s.hasEntityTouchChecks && s._targetable;
        return new(row.Token,SicklePeer(room,s.target),SickleX(s),SickleY(s),
            (int)Math.Round(s.dx*4096),(int)Math.Round(s.dy*4096),
            moving?(int)Math.Round(s.move.tx*32):0,moving?(int)Math.Round(s.move.ty*32):0,
            (moving?1:0)|(row.Ready?2:0));
    }

    private void PublishSickles(SickleRoom room,long now)
    {
        if(room.Due>now)return;
        int seq=++sickleSequence;
        var broken=room.Links.Where(r=>r.Broken).Select(r=>r.Token).ToArray();
        room.Links.RemoveAll(r=>r.Broken || !SickleAlive(r.Body,room.Boss));
        foreach(var s in NativeSickles(room.Boss))
            if(room.Links.Count<4 && room.Find(s)==null && sickleToken<SicklePoint.MaxToken)
                room.Links.Add(new(++sickleToken,s,seq));
        var live=room.Links.Select(r=>CaptureSickle(room,r)).ToArray();
        room.Due=now+(live.Length==0?1300:100);
        if(live.Any(r=>!r.Valid(room.Seat)))return;
        var stamp=new SickleStamp(room.Run,room.Seat.Epoch,room.Seat.World.Generation,room.Id,seq);
        var frame=new SickleFrame(stamp,live,broken);
        string data=frame.Encode();
        for(int peer=2;peer<=4;peer++)
            if(peer!=room.Net.id && room.Seat.Contains(peer) &&
               (!room.Net.IsHost || ConfirmedSeatMember(room.Net,room.Seat,peer)))
                room.Net.SendTogetherTo(peer,data);
#if TOGETHER_QA
        ObserveSickleFrame(room,frame);
#endif
        room.Last=frame;
    }

    private static void SetSickleContact(SickleLink row)
    {
        // #30257 waits one second for the local fade-in. A late joiner
        // cannot take an invisible hit even when the owner is already live.
        var s=row.Body;
        bool active=row.Ready && !s.cd.fastCheck.exists(750780416);
        if(s._targetable!=active)s.set_targetable(active);
        s.hasEntityTouchChecks=active;
    }

    private static DeathSickle CreateSickle(Death boss,SicklePoint value)
    {
        // #30265 stores target as Entity. Leave it empty on the replica
        // so #30254 still advances MvFly without rolling a second path.
        var s=new DeathSickle(boss._level,value.X/32d,value.Y/32d,boss,null);
        s.init();
        s.speedMul=boss.speedMul;
        return s;
    }

    private static void MoveSickle(SickleLink row,SicklePoint value)
    {
        var s=row.Body;
        bool moving=s.move.hasTarget();
        bool change=value.Moving!=moving || moving &&
            (Math.Abs(s.move.tx-value.Tx/32d)>.02 || Math.Abs(s.move.ty-value.Ty/32d)>.02);
        int tolerance=value.Moving?320:1;
        if(change || Math.Abs(SickleX(s)-value.X)>tolerance || Math.Abs(SickleY(s)-value.Y)>tolerance)
        {
            s.setPosPixel(value.X/32d,value.Y/32d);
            s.dx=value.Vx/4096d;
            s.dy=value.Vy/4096d;
        }
        if(change)
        {
            if(!value.Moving)s.move.stop();
            else
            {
                bool linear=true;
                s.move.gotoPixel(value.Tx/32d,value.Ty/32d,Ref<bool>.From(ref linear));
            }
        }
        row.Ready=value.Ready;
        SetSickleContact(row);
    }

    private void BreakSickle(DeathSickle body)
    {
        // #30256 reads no attack fields. It kills this single Entity and
        // plays the original break effect and sound. Never invoke hit().
        bool prior=sickleBreaking;
        sickleBreaking=true;
        try{body.onDamage(null);}
        finally{sickleBreaking=prior;}
    }

    private void ApplySickles(SickleRoom room,SickleFrame frame,long now)
    {
        var boss=room.Boss;
        room.Received=now;
        if(room.Last==null)
            foreach(var old in NativeSickles(boss).ToArray())old.destroy();
        for(int i=room.Links.Count-1;i>=0;i--)
        {
            var row=room.Links[i];
            if(frame.Live.Any(p=>p.Token==row.Token))continue;
            if(SickleAlive(row.Body,boss))
            {
                if(frame.Broken.Contains(row.Token))BreakSickle(row.Body);
                else row.Body.destroy();
            }
            room.Links.RemoveAt(i);
        }
        foreach(var value in frame.Live)
        {
            room.Highest=Math.Max(room.Highest,value.Token);
            if(receivedDeath.Holding || boss.isChokingHero)continue;
            var row=room.Links.Find(r=>r.Token==value.Token);
            if(row==null)
            {
                row=new(value.Token,CreateSickle(boss,value),frame.Stamp.Seq);
                room.Links.Add(row);
            }
            else if(!SickleAlive(row.Body,boss))
            {
                if(now<row.Awaiting)continue;
                row.Body=CreateSickle(boss,value);
            }
            MoveSickle(row,value);
        }
#if TOGETHER_QA
        ObserveSickleFrame(room,frame);
#endif
        room.Last=frame;
    }

    private void ReceiveDeathSickles(NetNode n,int sender,string[] p)
    {
        long now=Environment.TickCount64;
        if(!BindDeathSickles(n,now,out var room) ||
           !SickleStamp.ValidRoute(p,room.Run,room.Seat,n.id,sender,room.Owner,room.Id,out var stamp))return;
        int last=room.Last?.Stamp.Seq??0;
        if(!room.Owner)
        {
            if(SickleFrame.Read(p,room.Seat,stamp,last,room.Highest,room.Last) is not {} frame)return;
            // Relative to the live arena, not an arbitrary location.
            int bx=room.Boss.cx*768,by=room.Boss.cy*768;
            if(frame.Live.Any(v=>Math.Abs(v.X-bx)>128*768 || Math.Abs(v.Y-by)>96*768 ||
               v.Moving && (Math.Abs(v.Tx-bx)>128*768 || Math.Abs(v.Ty-by)>96*768)))return;
            ApplySickles(room,frame,now);
            return;
        }
        if(n.IsHost && !ConfirmedSeatMember(n,room.Seat,sender) || DownIndicator(sender) ||
           !stamp.ReadBreak(p,last,out int token,out int x,out int y) ||
           room.Links.Find(r=>r.Token==token) is not {Broken:false,Ready:true} row ||
           stamp.Seq<row.First || !SickleAlive(row.Body,room.Boss) || !row.Body._targetable ||
           Math.Abs(SickleX(row.Body)-x)>6*768 || Math.Abs(SickleY(row.Body)-y)>6*768)return;
        BreakSickle(row.Body);
        row.Broken=true;
        room.Due=0;
    }

    private void TickDeathSickles(NetNode n,long now)
    {
        if(!BindDeathSickles(n,now,out var room))
        {if(sickleRoom!=null)ResetDeathSickles();return;}
        if(room.Owner){PublishSickles(room,now);return;}
        if(now-room.Received<=1500 || room.Links.Count==0)return;
        foreach(var row in room.Links)
            if(SickleAlive(row.Body,room.Boss))row.Body.destroy();
        room.Links.Clear();
    }

    private void InstallDeathSickles()
    {
#if TOGETHER_QA
        InstallSickleProbe();
#endif
        Hook_Death.spawnSickles+=(orig,boss)=>
        {
            if(_net is {IsAlive:true,DrivesCombat:false} && LobbySession._inActualRun &&
               SameNativeProxy(me?._level,boss._level) && SameNativeProxy(boss._level?.boss,boss) &&
               CombatSourceOnThisFloor())return;
            orig(boss);
            if(sickleRoom is {Owner:true} room && SameNativeProxy(room.Boss,boss))room.Due=0;
        };
        Hook_Death.destroySickles+=(orig,boss)=>
        {
            // A replica may scream before the simulator. Wait for its
            // retirement frame, except for the real choke/defeat cleanup.
            if(sickleRoom is {Owner:false,Links.Count:>0} view && SameNativeProxy(view.Boss,boss) &&
               !receivedDeath.Holding && !boss.isChokingHero && !boss.destroyed && boss.life>0 &&
               view.Net==_net && !view.Net.DrivesCombat && Environment.TickCount64-view.Received<=1500 &&
               ListeningGroup(view.Net,Environment.TickCount64)==view.Seat)return;
            orig(boss);
            if(sickleRoom is {Owner:true} room && SameNativeProxy(room.Boss,boss))room.Due=0;
        };
        Hook_DeathSickle.onCooldownEnd+=(orig,s,key,sub)=>
        {
            orig(s,key,sub);
            if(!s.destroyed && sickleRoom is {Owner:false} room && room.Find(s) is {} row)
                SetSickleContact(row);
        };
        Hook_DeathSickle.onDamage+=(orig,s,attack)=>
        {
            if(sickleBreaking || sickleRoom is not {} room || room.Find(s) is not {} row)
            {orig(s,attack);return;}
            int x=SickleX(s),y=SickleY(s);
            bool live=row.Ready && s._targetable && !s.destroyed && attack?.source!=null;
            orig(s,attack);
            if(room.Owner){row.Broken=true;room.Due=0;return;}
            if(!live || _localFakeDead || me.life<=0 || room.Last is not {} last ||
               !BindDeathSickles(room.Net,Environment.TickCount64,out var current) || current!=room)return;
            row.Awaiting=Environment.TickCount64+850;
            room.Net.SendTogether(last.Stamp.Break(row.Token,x,y));
        };
    }
}
