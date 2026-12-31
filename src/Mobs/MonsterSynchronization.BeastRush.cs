using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #29399 intentionally uses the boss Rand to shuffle 300 lanes, but
    // uses ArrayStd.shuffle/getRandom(null) to choose four Rush rows. Let
    // both native callbacks run and reconcile only the selected #8911 row.
    private readonly record struct BeastRow(int X,int Y,int H,int V);
    private sealed record BeastVolley(int Count,double Delay,dc.hl.types.ArrayBytes_Int Order,
        int Height,double Speed,object Power,double Amp,double Freq,HlAction Done);
    private sealed class BeastWave
    {
        internal long Seq;
        internal int Slot=-1;
        internal BeastRow Raw;
    }

    private sealed class BeastWaves(NetNode net,CombatSeat seat,DookuBeast boss,int id,int peer,
        int dir,int open,BeastRow[][] rows)
    {
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly DookuBeast Boss=boss;
        internal readonly int Id=id,Uid=boss.__uid,Phase=boss.bossLevel,Generation=s_levelIdentityGeneration;
        internal readonly int Peer=peer,Dir=dir,Open=open;
        internal readonly long Lease=net.MobLease(seat.Owner);
        internal readonly double Start=boss.delayer.now;
        internal readonly BeastRow[][] Rows=rows;
        internal readonly BeastWaveCue Wire=new(open);
        internal readonly BeastWave[] Waves=[new(),new(),new(),new()];
        internal readonly BeastWaveClock Clock=new();
        internal BeastVolley? Template;
        internal int Seen;
        internal bool Enhanced=>Rows.Length!=0;
    }

    private static readonly ConditionalWeakTable<dc.pr.Level,BeastWaves> beastWaves=new();
    [ThreadStatic] private static DookuBeast? replayingBeastWave;

    private static bool IsBeastRush(DookuBeast b) =>
        b is {destroyed:false,bossRushModifiers:{enabled:true},_level:{destroyed:false,game:{} game}} &&
        game.isBossRush() && game.bossRush is {} mode && mode.get_isActualBossModified() &&
        mode.currentBossRushData?.bossData?.boss?.ToString()=="DookuBeast";

    private static bool LiveBeastWaves(DookuBeast b,BeastWaves c) =>
        IsBeastRush(b)==c.Enhanced && BeastJawArena(b,c.Net,c.Seat,c.Peer) &&
        c.Lease==c.Net.MobLease(c.Seat.Owner) && c.Generation==s_levelIdentityGeneration &&
        c.Id==ApiTryGetSyncId(b) && c.Uid==b.__uid && c.Phase==b.bossLevel &&
        IsSameNativeEntity(b,c.Boss) && IsSameNativeEntity(ApiTryGetMobBySyncId(c.Id),b) &&
        b.delayer.now>=c.Start && b.delayer.now-c.Start<=12*b.delayer.fps;

    // The vertical table is mutated in place. Its index is meaningful
    // only after sorting a private value copy by platform centre.
    private static BeastRow[]? BeastRows(dc.hl.types.ArrayObj? table,bool vertical)
    {
        if(table==null || table.length!=(vertical?3:2))return null;
        var rows=new BeastRow[table.length];
        for(int i=0;i<rows.Length;i++)
        {
            var r=table.getDyn(i) switch
            {
                virtual_cx_cy_dirX_dirY_ e=>e,
                HaxeProxyBase p=>p.ToVirtual<virtual_cx_cy_dirX_dirY_>(),
                _=>null
            };
            if(r==null || (vertical ? r.dirX!=0 || r.dirY!=1 : r.dirY!=0 || r.dirX!=(i==0?1:-1)))
                return null;
            rows[i]=new(r.cx,r.cy,r.dirX,r.dirY);
        }
        if(vertical)Array.Sort(rows,(a,b)=>a.X.CompareTo(b.X));
        for(int i=1;i<rows.Length;i++)if(rows[i].X==rows[i-1].X)return null;
        return rows;
    }

    private static bool ArmBeastWaves(DookuBeast b,NetNode n,int peer,int dir,long seq)
    {
        if(currentLevel is not {} level || ModEntry.Instance?.BeastShotSeat(n,b) is not {} seat ||
           !BeastJawArena(b,n,seat,peer) || dir is not (-1 or 1) || BeastWaveCue.Marker(seq)==0 ||
           !TryGetMobSyncId(b,out int id) || id<=0)return false;
        try
        {
            if(!IsBeastRush(b))
            {
                beastWaves.AddOrUpdate(level,new(n,seat,b,id,peer,dir,(int)seq,[]));
                return true;
            }
            var m=b.bossRushModifiers;
            if(BeastRows(m.lowBatVolleys,false) is not {} low ||
               BeastRows(m.highBatVolleys,false) is not {} high ||
               BeastRows(m.vertBatVolleys,true) is not {} vertical)return false;
            beastWaves.AddOrUpdate(level,new(n,seat,b,id,peer,dir,(int)seq,[low,vertical,vertical,high]));
            return true;
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobsSync] Beast Rush native row table unavailable seq={Seq}",seq);
            return false;
        }
    }

    private static void ReceiveBeastWave(DookuBeast b,string packet,int? raw,int peer,int dir,long seq)
    {
        if(currentLevel is not {} level || !beastWaves.TryGetValue(level,out var c) ||
           c.Net.DrivesCombat || c.Peer!=peer || c.Dir!=dir || !LiveBeastWaves(b,c))return;
        int ordinal,slot;
        if(packet.StartsWith(BeastLanes.Prefix,StringComparison.Ordinal))
        {
            if(!c.Wire.Bind(packet,raw,seq,c.Enhanced) || c.Enhanced)return;
            // Unmodified #29399 has one horizontal volley. Keep its native
            // origin and side from the already confirmed charge.
            ordinal=1;
            slot=0;
        }
        else if(packet!=(c.Enhanced?BeastWaveCue.Pulse:BeastLanes.Ordinary) ||
                c.Wire.Mark(raw,seq,c.Seen) || !c.Enhanced || c.Wire.Lanes==null ||
                !c.Wire.Read(raw,seq,out ordinal,out slot))return;
        var w=c.Waves[ordinal-1];
        w.Slot=slot;
        w.Seq=seq;
        c.Clock.Offer(ordinal,b.delayer.now,Environment.TickCount64);
        ReplayBeastWave(b,c);
    }

    private static bool PublishBeastLanes(DookuBeast b,BeastWaves c,dc.hl.types.ArrayBytes_Int order,int count,int token)
    {
        if(count!=(c.Enhanced?75:300) || order is not {length:300})return false;
        int[] values=new int[count];
        for(int i=0;i<count;i++)values[i]=order.getDyn(i) is int lane?lane:-1;
        if(BeastLanes.Write(values) is not {} packet)return false;
        PublishHostMobAttack(c.Net,b,packet,false,c.Open,c.Id,token,c.Peer,GetWorldX(b),GetWorldY(b),c.Dir);
        return true;
    }

    private static void TickBeastWaves(DookuBeast b)
    {
        if(b.destroyed || currentLevel is not {} level || !beastWaves.TryGetValue(level,out var c) ||
           c.Net.DrivesCombat || !c.Clock.Pending || c.Uid!=b.__uid)return;
        if(c.Template!=null)
        {
            if(LiveBeastWaves(b,c))WithClientNetworkAttackReplayContext(b,()=>ReplayBeastWave(b,c));
            return;
        }
        long now=Environment.TickCount64;
        if(!c.Clock.Late(now) || !LiveBeastWaves(b,c) || b.onLastAnimEnd==null ||
           b._level.game?.curCine is {destroyed:false} ||
           b.sprite?.anim?.state?.tracks is not {length:>0} tracks ||
           tracks.getDyn(0) is not dc.spine.TrackEntry t ||
           !c.Clock.Seek(now,t.animation?.name?.ToString(),t.loop,t.trackTime,t.animationEnd-t.animationStart,
               out double next))return;
#if TOGETHER_QA
        Log.Information("[BatSeekQA] open={Open} before={Time} after={Next}",c.Open,t.trackTime,next);
#endif
        t.trackTime=next;
    }

    // One cast, one local #29399 template. Only the host can supply the
    // individual rows and times. Never retain a hook's orig delegate.
    private static void ReplayBeastWave(DookuBeast b,BeastWaves c)
    {
        if(c.Template is not {} a || b._level.game.curCine is {destroyed:false} ||
           c.Wire.Lanes is not {} lanes || lanes.Length!=a.Count || a.Order is not {length:300})return;
        int ordinal=c.Clock.Take(b.delayer.now,b.delayer.fps,a.Count*a.Delay);
        if(ordinal<=0)return;
        var w=c.Waves[ordinal-1];
        if(!c.Enhanced || ordinal==4)c.Template=null;
        // @29399 shuffles the *previous* permutation in place. Reseeding
        // alone does not fix a later cast or a peer that joined mid-fight.
        // Leave the game-owned vector intact. #8919 copies our private
        // vector and @29417 consumes only its first count entries.
        var order=a.Order.copy();
        for(int i=0;i<lanes.Length;i++)order.setDyn(i,lanes[i]);
        var row=c.Enhanced?c.Rows[ordinal-1][w.Slot]:w.Raw;
        var previous=replayingBeastWave;
        replayingBeastWave=b;
        try
        {
#if TOGETHER_QA
            ModEntry.Instance?.QaBeastWave(b,c.Enhanced?c.Open:0,c.Enhanced?ordinal:0,c.Enhanced?w.Slot:-1,
                c.Enhanced?c.Peer:0,c.Enhanced?w.Seq:0,w.Raw.X,w.Raw.Y,
                row.X,row.Y,row.H,row.V,a.Count,a.Delay,order,a.Height,a.Speed,a.Amp,a.Freq);
#endif
            b.spawnBatVolley(row.X,row.Y,row.H,row.V,a.Count,a.Delay,order,a.Height,
                a.Speed,a.Power,a.Amp,a.Freq,a.Done);
        }
        catch(Exception ex){Log.Warning(ex,"[MobsSync] Beast Rush wave failed seq={Seq}",w.Seq);}
        finally {replayingBeastWave=previous;}
    }

#if TOGETHER_QA
    internal static bool PlayingBeastWave(DookuBeast b)=>
        replayingBeastWave!=null && IsSameNativeEntity(b,replayingBeastWave);
#endif
    private static void InstallBeastWaves()
    {
        Hook_DookuBeast.spawnBatVolley+=(orig,b,x,y,h,v,count,delay,order,height,speed,power,amp,freq,done)=>
        {
            if(replayingBeastWave!=null && IsSameNativeEntity(b,replayingBeastWave))
            {orig(b,x,y,h,v,count,delay,order,height,speed,power,amp,freq,done);return;}
            if(currentLevel is {} level && beastWaves.TryGetValue(level,out var c) &&
               IsSameNativeEntity(b,c.Boss))
            {
                bool live=LiveBeastWaves(b,c);
                bool follower=LobbySession.NetRef is {IsAlive:true,DrivesCombat:false};
                if(c.Wire.Marked && follower && !live)return;
                if(live && c.Seen<(c.Enhanced?4:1))
                {
                    int ordinal=++c.Seen;
                    var raw=new BeastRow(x,y,h,v);
                    int slot=c.Enhanced?Array.IndexOf(c.Rows[ordinal-1],raw):0;
                    if(c.Net.DrivesCombat && slot>=0 && MayPublishAttack(c.Net,b) &&
                       TryGetCurrentLevelIdentityToken(out var token))
                    {
                        if(ordinal==1)PublishBeastLanes(b,c,order,count,token);
#if TOGETHER_QA
                        ModEntry.Instance?.QaBeastWave(b,c.Enhanced?c.Open:0,c.Enhanced?ordinal:0,c.Enhanced?slot:-1,
                            c.Enhanced?c.Peer:0,0,x,y,x,y,h,v,
                            count,delay,order,height,speed,amp,freq);
#endif
                        orig(b,x,y,h,v,count,delay,order,height,speed,power,amp,freq,done);
                        if(c.Enhanced && LiveBeastWaves(b,c))PublishHostMobAttack(c.Net,b,BeastWaveCue.Pulse,false,
                            BeastWaveCue.Pack(c.Open,ordinal,slot),c.Id,token,c.Peer,GetWorldX(b),GetWorldY(b),c.Dir);
                        return;
                    }
                    if(c.Wire.Marked && follower)
                    {
                        if(slot<0 || order==null)return;
                        var w=c.Waves[ordinal-1];
                        w.Raw=raw;
                        if(ordinal==1)
                            c.Template=new(count,delay,order,height,speed,power,amp,freq,done);
                        ReplayBeastWave(b,c);
                        return;
                    }
                }
                else if(c.Wire.Marked && follower)return;
            }
#if TOGETHER_QA
            ModEntry.Instance?.QaBeastWave(b,0,0,-1,0,0,x,y,x,y,h,v,count,delay,order,height,speed,amp,freq);
#endif
            orig(b,x,y,h,v,count,delay,order,height,speed,power,amp,freq,done);
        };
    }
}
