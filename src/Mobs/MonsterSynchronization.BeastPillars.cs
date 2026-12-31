using dc.en;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using dc.en.inter;
using dc.en.mob.boss;
using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // @29396 emits on the load animation. #8912 then emits once per
    // loop. #8916 samples game.hero at that exact instant, even *before*
    // oldcc, and uses a fight-wide counter for every third Rush column.
    private sealed class PillarSeries(DookuBeast b,NetNode net,CombatSeat seat,int seq)
    {
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly int Open=seq,Id=ApiTryGetSyncId(b),Uid=b.__uid,Generation=s_levelIdentityGeneration;
        internal readonly long Lease=net.MobLease(seat.Owner);
        internal readonly double Start=b._level.ftime;
        internal readonly BeastPillarCue Order=new(seq);
        internal int Emitted;
        internal bool Live(DookuBeast boss)=>Lease>0 && Lease==Net.MobLease(Seat.Owner) &&
            Generation==s_levelIdentityGeneration && Id>0 && Uid==boss.__uid &&
            IsSameNativeEntity(ApiTryGetMobBySyncId(Id),boss) && boss.kindleInf!=null &&
            BeastJawArena(boss,Net,Seat,Seat.Owner) && boss._level.ftime-Start is >=0 and <=900;
    }
    private sealed record PillarSpawn(DookuBeast Boss,int X,int Y,DookuBreakableFloor? Floor);
    private static readonly ConditionalWeakTable<dc.pr.Level,PillarSeries> pillarSeries=new();
    [System.ThreadStatic] private static PillarSpawn? playingPillar;
    [System.ThreadStatic] private static PillarSeries? emittingPillar;

    private static void WatchBeastPillars(DookuBeast b,NetNode net,long seq)
    {
        if(currentLevel is not {} level || !SameNativeMobLevel(level,b._level))return;
        pillarSeries.Remove(level);
        if(seq is <=0 or >BeastPillarCue.Limit || ModEntry.Instance?.BeastShotSeat(net,b) is not {} seat)return;
        var series=new PillarSeries(b,net,seat,(int)seq);
        if(series.Live(b))pillarSeries.Add(level,series);
    }

    private static bool PillarCallback(DookuBeast b,bool load) =>
        b.fireCount>0 && (b.onLastAnimEnd!=null)==load;

    private static bool WaitingForPillar(DookuBeast b,out PillarSeries c)
    {
        c=null!;
        return currentLevel is {} l && pillarSeries.TryGetValue(l,out c!) &&
            c.Uid==b.__uid && c.Order.Waiting;
    }

#if TOGETHER_QA
    internal static bool QaWaitingForPillar(DookuBeast b)=>WaitingForPillar(b,out _);
#endif

    private static void ReleasePillarEnd(DookuBeast b,PillarSeries c)
    {
        if(b.destroyed || b.life<=0 || b._level is not {destroyed:false} level ||
           !SameNativeMobLevel(level,currentLevel) || c.Generation!=s_levelIdentityGeneration ||
           !c.Order.ReleaseEnd(level.ftime,out bool load) || !PillarCallback(b,load) || b.sprite==null ||
           c.Net!=LobbySession.NetRef || c.Net.DrivesCombat || c.Lease!=c.Net.MobLease(c.Seat.Owner))return;
        b.onAnimEnd((load?"atkKindleFireLoad":"atkKindleFireLoop").AsHaxeString());
    }

    private static void TickPillarEnd(DookuBeast b)
    {
        if(b.destroyed || currentLevel is not {} l || !pillarSeries.TryGetValue(l,out var c) ||
           c.Uid!=b.__uid || c.Net.DrivesCombat)return;
        if(c.Order.Waiting){ReleasePillarEnd(b,c);return;}
        long now=Environment.TickCount64;
        if(!c.Order.Late(now) || b.fireCount<=0 || !c.Live(b) || b._level.game?.curCine is {destroyed:false} ||
           b.sprite?.anim?.state?.tracks is not {length:>0} list ||
           list.getDyn(0) is not dc.spine.TrackEntry t || t.animation?.name?.ToString() is not {} name ||
           !PillarCallback(b,name=="atkKindleFireLoad") ||
           !c.Order.CatchUp(now,name,t.loop,t.trackTime,t.animationEnd-t.animationStart,out double next))return;
#if TOGETHER_QA
        Serilog.Log.Information("[PillarSeekQA] open={Open} name={Name} before={Time} after={Next}",c.Open,name,t.trackTime,next);
#endif
        t.trackTime=next;
    }

    private static void InstallBeastPillars()
    {
        Hook_DookuBeast.onAnimEnd+=(orig,b,name)=>
        {
            if(currentLevel is {} l && pillarSeries.TryGetValue(l,out var c) &&
               !c.Net.DrivesCombat && name?.ToString() is "atkKindleFireLoad" or "atkKindleFireLoop" &&
               c.Live(b))
            {
                bool load=name.ToString()=="atkKindleFireLoad";
                if(PillarCallback(b,load) && c.Order.HoldEnd(load,l.ftime))return;
            }
            orig(b,name);
        };
        // Keep #8916's sound, native type, area, warning, gfx, timer and
        // local overlap checks. Replace only the constructor's target cell
        // and platform within this one invocation. Never move game.hero.
        Hook__FirePillar.__constructor__+=(orig,p,b,k,x,y,w,h,delay,pf)=>
        {
            if(playingPillar is {} mark && IsSameNativeEntity(b,mark.Boss) &&
               k?.ToString()=="kindleFire")orig(p,b,k,mark.X,mark.Y,w,h,delay,mark.Floor);
            else orig(p,b,k,x,y,w,h,delay,pf);
        };
        Hook_FirePillar.init+=(orig,p)=>
        {
            orig(p);
            if(emittingPillar is not {} c || p.destroyed || p.dooku is not {} b || !c.Live(b) ||
               p.skillName?.ToString()!="kindleFire" || !MayPublishAttack(c.Net,b) ||
               !TryGetCurrentLevelIdentityToken(out var token))return;
            int slot=-1;
            if(p.dookuPf is {} anchor)
            {
                for(int i=0;i<3;i++)
                    if(IsSameNativeEntity(BeastFloor(b,i),anchor)){slot=i;break;}
                if(slot<0)return;
            }
            int word=BeastPillarCue.Pack(c.Open,c.Emitted+1,b.firePillarCount,slot);
            if(word==0)return;
            c.Emitted++;
            PublishHostMobAttack(c.Net,b,BeastPillarCue.Pulse,false,word,c.Id,token,
                c.Seat.Owner,p.cx*24.0,p.cy*24.0,NormalizeDir(b.dir));
        };
        Hook_DookuBeast.createFirePillar+=(orig,b)=>
        {
            if(playingPillar is {} mark && IsSameNativeEntity(mark.Boss,b)){orig(b);return;}
            if(currentLevel is {} l && pillarSeries.TryGetValue(l,out var c) && c.Uid==b.__uid &&
               c.Net==LobbySession.NetRef && c.Generation==s_levelIdentityGeneration &&
               c.Lease>0 && c.Lease==c.Net.MobLease(c.Seat.Owner) && c.Net.IsAlive &&
               b._level.ftime-c.Start is >=0 and <=900)
            {
                if(!c.Net.DrivesCombat)
                {
#if TOGETHER_QA
                    if(c.Live(b))ModEntry.Instance?.QaLocalPillarLoop(b,c.Open);
#endif
                    return;
                }
                if(c.Live(b))
                {
                    var prev=emittingPillar;
                    emittingPillar=c;
                    // #8916 samples pr.Game.hero in delayed Spine callbacks.
                    // onAnimEnd may run outside the AI's spatial probe.
                    try {WithScopedBossHeroProbe(b,()=>orig(b));}
                    finally {emittingPillar=prev;}
                    return;
                }
            }
            // Unmarked, local or pre-session native callbacks.
            if(!BeastVariantLive(b,LobbySession.NetRef) || !beastPillars.TryGetValue(BeastKey(b),out var aim) ||
               aim.Net!=LobbySession.NetRef || aim.Id!=ApiTryGetSyncId(b) || Environment.TickCount64>aim.Until ||
               aim.Target==aim.Net.id)
            {orig(b);return;}
            if(ResolveClientAttackTargetEntity(b,aim.Target) is GhostKing ghost &&
               TryGetSafeSpatialHeroProbe(ghost,b._level,out _))
                WithScopedGameHeroProbe(b._level,ghost,()=>orig(b));
        };
    }

    private static void ReceiveBeastPillar(DookuBeast b,int? word,int peer,long seq,double px,double py)
    {
        if(currentLevel is not {} l || !pillarSeries.TryGetValue(l,out var c) || c.Net.DrivesCombat ||
           peer!=c.Seat.Owner || !c.Live(b) || b._level.game?.curCine is {destroyed:false} ||
           !BeastPillarCue.ValidCell(px,py,l.map.wid,l.map.hei) || word is not >0)return;
#if TOGETHER_QA
        Serilog.Log.Information("[PillarWireQA] cast={Open} seq={Seq} grid={Width},{Height} cell={X},{Y} culled={Culled} count={Count}",
            c.Open,seq,l.map.wid,l.map.hei,px/24,py/24,IsMobCulledLocally(b),(word.Value>>2)&2047);
#endif
        int slot=(word.Value&3)-1;
        var floor=slot<0?null:BeastFloor(b,slot);
        bool modified=b.bossRushModifiers?.enabled==true;
        if(slot>=0 && floor==null || !c.Order.Take(word.Value,seq,modified,out int number,Environment.TickCount64))return;
        var before=playingPillar;
        playingPillar=new(b,(int)(px/24),(int)(py/24),floor);
        try
        {
            WithReplicaNativeEffectTransaction(b,()=>
            {
                b.firePillarCount=number-1;
                b.createFirePillar();
            });
        }
        finally {playingPillar=before;}
        if(c.Order.Waiting && c.Live(b))ReleasePillarEnd(b,c);
    }
}
