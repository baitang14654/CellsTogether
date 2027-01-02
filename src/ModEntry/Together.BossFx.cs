using System.Globalization;
using dc;
using dc.en;
using dc.en.mob.boss;
using HaxeProxy.Runtime;
using Math=System.Math;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Bosses=DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers;

namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private enum BossFxKind { Blaze=1,Shield=2,Aura=3,Scream=4,Strike=5,Wall=6,Ground=7,AreaFire=8,WallPrepare=9,Shock=10,GroundShock=11,Nova=12,QueenCut=13 }
    private readonly record struct BossFxPulse(int Id,BossFxKind Kind,double X,double Y,double A,double B,int Color,int Flags);
    private readonly Dictionary<(int Id,BossFxKind Kind,int Cell),(long Until,int Flags)> bossFxSent=[];
    private readonly Dictionary<(int Id,BossFxKind Kind,int Cell),(BossFxPulse Pulse,long Until)> bossFxGuest=[];
    private NetNode? bossFxNet;
    private string bossFxScope="";
    private bool playingAuthoritativeBossArt;
    private int bossFxGeneration;

    private void InstallBossFx()
    {
        Hook_Fx.behemothBlazeArmor+=(orig,fx,e,r,c)=>
        {
            if(SuppressReplicaBossArt(fx,e))return;
            orig(fx,e,r,c);
            AnnounceBossFx(fx,e,BossFxKind.Blaze,0,0,r,0,c,0);
        };
        Hook_Fx.globalShield+=(orig,fx,e,c,a,ending,padding)=>
        {
            if(SuppressReplicaBossArt(fx,e))return;
            orig(fx,e,c,a,ending,padding);
            AnnounceBossFx(fx,e,BossFxKind.Shield,0,0,a,padding??0,c,((ending??false)?1:0)|(padding.HasValue?2:0));
        };
        Hook_Fx.damageAura+=(orig,fx,e,r,c,a)=>
        {
            if(SuppressReplicaBossArt(fx,e))return;
            orig(fx,e,r,c,a);
            AnnounceBossFx(fx,e,BossFxKind.Aura,0,0,r,a,c,0);
        };
        Hook_Fx.behemothScream+=(orig,fx,x,y,dir,d,c)=>
        {
            var boss=fx.level?.boss as Behemoth;
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y,dir,d,c);
            // Preserve native optional parameters, including the game's native color.
            AnnounceBossFx(fx,boss,BossFxKind.Scream,x,y,BossFxRef(d,0.0),0,BossFxRef(c,0),
                (dir>0?1:0)|(d.IsNull?0:2)|(c.IsNull?0:4));
        };
        Hook_Fx.behemothAttack+=(orig,fx,x,y,scale)=>
        {
            var boss=fx.level?.boss as Behemoth;
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y,scale);
            AnnounceBossFx(fx,boss,BossFxKind.Strike,x,y,BossFxRef(scale,1.0),0,0,0);
        };
        Hook_Fx.fireWall+=(orig,fx,wall,r,h,c,width)=>
        {
            orig(fx,wall,r,h,c,width);
            if(wall?.mob is Behemoth b && !wall.destroyed)
                AnnounceBossFx(fx,b,BossFxKind.Wall,(wall.cx+wall.xr)*24,(wall.cy+wall.yr)*24,BossFxRef(width,30.0),h,BossFxRef(c,0),wall.dir);
        };
        Hook_Fx.groundFire+=(orig,fx,x,y)=>
        {
            var boss=MobSync.NativeBehemothFxOwner(fx.level);
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y);
            AnnounceBossFx(fx,boss,BossFxKind.Ground,x,y,0,0,0,0);
        };
        Hook_Fx.aoeFire+=(orig,fx,x,y,oil)=>
        {
            var boss=MobSync.NativeBehemothFxOwner(fx.level);
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y,oil);
            AnnounceBossFx(fx,boss,BossFxKind.AreaFire,x,y,0,0,0,oil?1:0);
        };
        Hook_Fx.fireWallPrepare+=(orig,fx,x,y,radius)=>
        {
            var boss=MobSync.NativeBehemothFxOwner(fx.level);
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y,radius);
            AnnounceBossFx(fx,boss,BossFxKind.WallPrepare,x,y,radius,0,0,0);
        };
        Hook_Fx.shockwave+=(orig,fx,x,y,radius)=>
        {
            var boss=MobSync.NativeBehemothFxOwner(fx.level);
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y,radius);
            AnnounceBossFx(fx,boss,BossFxKind.Shock,x,y,radius,0,0,0);
        };
        Hook_Fx.shockwaveGroundSmoke+=(orig,fx,x,y,dir)=>
        {
            var boss=MobSync.NativeBehemothFxOwner(fx.level);
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y,dir);
            AnnounceBossFx(fx,boss,BossFxKind.GroundShock,x,y,0,0,0,dir>0?1:-1);
        };
        Hook_Fx.fireNova+=(orig,fx,x,y,r)=>
        {
            var boss=MobSync.NativeBehemothFxOwner(fx.level);
            if(SuppressReplicaBossArt(fx,boss))return;
            orig(fx,x,y,r);
            AnnounceBossFx(fx,boss,BossFxKind.Nova,x,y,r,0,0,0);
        };
        InstallQueenCuts();
        InstallThroneStomp();
    }

    internal bool CombatSourceOnThisFloor() =>
        _net is {IsAlive:true,DrivesCombat:false} n &&
        (n.LocalSeat is {Delegated:true} ? OnDetachedFloor(n) : IsHostConfirmedInSameLevelAndBranch());

    // A guest can be the simulator even when P1 has joined the fight.
    // Send only to the other members of this seat, including that host.
    private void SendBossToFollowers(NetNode n,CombatSeat seat,string payload)
    {
        if(!n.DrivesCombat || seat.Owner!=n.id || !seat.Contains(n.id) ||
           !n.IsHost && n.LocalSeat!=seat)return;
        for(int peer=1;peer<=PartyLimits.MaxPlayers;peer++)
            if(peer!=n.id && seat.Contains(peer) && (!n.IsHost || ConfirmedSeatMember(n,seat,peer)))
                n.SendTogetherTo(peer,payload);
    }

    private bool SuppressReplicaBossArt(Fx fx,Entity? e) =>
        !playingAuthoritativeBossArt && e is Mob boss && Bosses.IsBossMob(boss) &&
        _net is {IsAlive:true,DrivesCombat:false} && LobbySession._inActualRun &&
        MobSync.SameNativeMobLevel(fx.level,me?._level) && CombatSourceOnThisFloor();

    private void ResetBossFxScope(NetNode n,string scope,int gen)
    {
        if(bossFxNet==n && bossFxScope==scope && bossFxGeneration==gen)return;
        bossFxNet=n;bossFxScope=scope;bossFxGeneration=gen;
        bossFxSent.Clear();bossFxGuest.Clear();
        ResetQueenCuts();
    }

    private static bool BossFxUsesPosition(BossFxKind k)=>k is not (BossFxKind.Blaze or BossFxKind.Shield or BossFxKind.Aura);
    private static bool BossFxRepeats(BossFxKind k)=>k is BossFxKind.Blaze or BossFxKind.Shield or BossFxKind.Aura or BossFxKind.Wall or BossFxKind.Ground;
    private static (int,BossFxKind,int) BossFxKey(BossFxPulse p)=>(p.Id,p.Kind,p.Kind switch
    {
        // Ordinary black bridge emits the native orange ground strike tile by tile.
        // A single per-boss key discarded nearby tiles before they could be drawn.
        BossFxKind.Strike=>CoopCombatScopeRules.NativeFxCell(p.X,p.Y),
        BossFxKind.Wall or BossFxKind.Ground or BossFxKind.AreaFire or BossFxKind.WallPrepare or BossFxKind.GroundShock=>(int)(p.X/24),
        _=>0
    });

    private void AnnounceBossFx(Fx fx,Entity? entity,BossFxKind kind,double x,double y,double a,double b,int c,int flags)
    {
        if(playingAuthoritativeBossArt || _net is not {IsAlive:true,DrivesCombat:true,HasRemote:true} n || n.CombatPartySize<2 ||
           !LobbySession._inActualRun || entity is not Mob {destroyed:false,life:>0} boss ||
           fx.level==null || !MobSync.SameNativeMobLevel(fx.level,me?._level) || !MobSync.SameNativeMobLevel(boss._level,fx.level) || !Bosses.IsBossMob(boss) ||
           !MayMergeNativeWorld(n))return;
        var scope=CurrentWorldScope;
        var w=CurrentNativeWorld(fx.level);
        int id=MobSync.ApiTryGetSyncId(boss);
        if(!w.IsValid || string.IsNullOrEmpty(scope) || id<=0)return;
        ResetBossFxScope(n,scope,w.Generation);
        var pulse=new BossFxPulse(id,kind,x,y,a,b,c,flags);
        var key=BossFxKey(pulse);
        long now=Environment.TickCount64;
        if(bossFxSent.Count>=128 && !bossFxSent.ContainsKey(key))
        {
            foreach(var k in bossFxSent.Where(v=>v.Value.Until+800<now).Select(v=>v.Key).ToArray())bossFxSent.Remove(k);
            if(bossFxSent.Count>=128)return;
        }
        if(bossFxSent.TryGetValue(key,out var last) && last.Until>now && last.Flags==flags)return;
        bossFxSent[key]=(now+(BossFxRepeats(kind)?74:400),flags);
        n.SendTogether(FormattableString.Invariant($"fxBoss|{scope}|{w.Generation}|{id}|{(int)kind}|{x:R}|{y:R}|{a:R}|{b:R}|{c}|{flags}"));
#if TOGETHER_QA
        if(qaCirMap=="Bridge")QaBridgePulse(n,pulse,"offer",-1,-1);
#endif
    }

    private bool ReceiveBossFx(NetNode n,int sender,string[] p)
    {
        if(p[0]!="fxBoss")return false;
        // Each v35 stomp callback is an independent native hit, including
        // equal centres in the same frame. Never coalesce these by tile.
        if(p.Length==11 && p[4]=="14"){ReceiveThroneStomp(n,sender,p);return true;}
        if(n.DrivesCombat || sender!=1 || p.Length!=11 || !LobbySession._inActualRun || !MayMergeNativeWorld(n) ||
           me?._level is not {} l || !CombatSourceOnThisFloor() ||
           !CoopWorldScope.Matches(CurrentWorldScope,p[1]) ||
           !int.TryParse(p[2],out int gen) || gen<=0 || CurrentNativeWorld(l).Generation!=gen ||
           !int.TryParse(p[3],out int id) || id<=0 || !int.TryParse(p[4],out int k) || k is <1 or >13 ||
           !FxNumber(p[5],2000000,out double x) || !FxNumber(p[6],2000000,out double y) ||
           !FxNumber(p[7],2000,out double a) || !FxNumber(p[8],2000,out double b) ||
           !int.TryParse(p[9],out int c) || !int.TryParse(p[10],out int flags) || flags is < -1 or >7)return true;
        if((BossFxKind)k==BossFxKind.Scream && (a<0 || a>5) ||
           (BossFxKind)k==BossFxKind.Strike && (a<0 || a>5) ||
           (BossFxKind)k==BossFxKind.QueenCut && (Math.Abs(a)>64 || flags is <0 or >2 ||
               c<=0 || b!=Math.Truncate(b) || b is <0 or >64))return true;
        ResetBossFxScope(n,CurrentWorldScope,gen);
        var pulse=new BossFxPulse(id,(BossFxKind)k,x,y,a,b,c,flags);
        if(pulse.Kind==BossFxKind.QueenCut){QueueQueenCut(pulse);return true;}
        var key=BossFxKey(pulse);
        if(bossFxGuest.Count<96 || bossFxGuest.ContainsKey(key))
            bossFxGuest[key]=(pulse,Environment.TickCount64+(BossFxRepeats(pulse.Kind)?210:500));
        return true;
    }

    internal static T BossFxRef<T>(Ref<T> r,T fallback) where T:unmanaged => r.IsNull?fallback:r.value;

    private static bool FxNumber(string s,double max,out double v)=>
        double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out v) && double.IsFinite(v) && Math.Abs(v)<=max;

#if TOGETHER_QA
    // ParticlePool.alloc (#2230:72–80) increments nalloc when a real
    // particle leaves the free list. Pool reuse alone is inconclusive.
    private void QaBridgePulse(NetNode n,BossFxPulse p,string action,int before,int after) =>
        Logger.Information("[BridgeFxQA] {Row:l}",System.Text.Json.JsonSerializer.Serialize(new {
            at=Environment.TickCount64,actor=n.id,action,generation=bossFxGeneration,scope=bossFxScope,
            p.Id,kind=p.Kind.ToString(),p.X,p.Y,p.A,p.B,p.Color,p.Flags,before,after}));
#endif

    private void TickGuestBossFx(NetNode n,long now)
    {
        TickQueenCuts(n,now);
        if(n.DrivesCombat || bossFxGuest.Count==0)return;
        if(n!=bossFxNet || !CoopWorldScope.Matches(CurrentWorldScope,bossFxScope) || !CombatSourceOnThisFloor() ||
           !MayMergeNativeWorld(n) || me?._level is not {destroyed:false,fx:{} fx} l)
        { bossFxGuest.Clear();return; }
        foreach(var (key,row) in bossFxGuest.ToArray())
        {
            var p=row.Pulse;
            if(now>row.Until){bossFxGuest.Remove(key);continue;}
            if(MobSync.ApiTryGetMobBySyncId(p.Id) is not {destroyed:false,life:>0} boss || !MobSync.SameNativeMobLevel(boss._level,l) ||
               !Bosses.IsBossMob(boss))continue;
            if(!BossFxUsesPosition(p.Kind) && !boss._isOnScreen())continue;
#if TOGETHER_QA
            int qaBefore=qaCirMap=="Bridge" ? fx.pool?.nalloc??-1 : -1;
#endif
            playingAuthoritativeBossArt=true;
            try
            {
                switch(p.Kind)
                {
                    case BossFxKind.Blaze:
                        fx.behemothBlazeArmor(boss,p.A,p.Color);break;
                    case BossFxKind.Shield:
                        fx.globalShield(boss,p.Color,p.A,(p.Flags&1)!=0,(p.Flags&2)!=0?p.B:null);break;
                    case BossFxKind.Aura:
                        fx.damageAura(boss,p.A,p.Color,p.B);break;
                    case BossFxKind.Scream:
                        var delay=p.A;var color=p.Color;
                        fx.behemothScream(p.X,p.Y,(p.Flags&1)!=0?1:-1,
                            (p.Flags&2)!=0?Ref<double>.From(ref delay):Ref<double>.Null,
                            (p.Flags&4)!=0?Ref<int>.From(ref color):Ref<int>.Null);break;
                    case BossFxKind.Strike:
                        var scale=p.A;
                        fx.behemothAttack(p.X,p.Y,Ref<double>.From(ref scale));break;
                    case BossFxKind.Wall:
                        // Only presentation: the actual fire/hit tests run in the native
                        // skill. Never spawn a second hitbox to paint remote flames.
                        fx.fireEmber(p.X,p.Y,p.Flags,Math.Clamp(p.A,6.0,100.0),Math.Clamp(p.B,8.0,200.0));break;
                    case BossFxKind.Ground:
                        fx.groundFire(p.X,p.Y);break;
                    case BossFxKind.AreaFire:
                        fx.aoeFire(p.X,p.Y,(p.Flags&1)!=0);break;
                    case BossFxKind.WallPrepare:
                        fx.fireWallPrepare(p.X,p.Y,p.A);break;
                    case BossFxKind.Shock:
                        fx.shockwave(p.X,p.Y,p.A);break;
                    case BossFxKind.GroundShock:
                        fx.shockwaveGroundSmoke(p.X,p.Y,p.Flags);break;
                    case BossFxKind.Nova:
                        fx.fireNova(p.X,p.Y,p.A);break;
                }
            }
            finally {playingAuthoritativeBossArt=false;}
            // These native functions emit particles; repainting the same pulse
            // every render frame creates much brighter, longer-lived effects.
            // A real continuing effect emits subsequent pulses at source cadence.
            bossFxGuest.Remove(key);
#if TOGETHER_QA
            if(qaBefore>=0)QaBridgePulse(n,p,"replay",qaBefore,fx.pool?.nalloc??-1);
#endif
        }
    }
}
