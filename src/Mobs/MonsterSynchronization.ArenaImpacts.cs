using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class ArenaImpactBook(NetNode net,Boss b)
    {
        internal readonly NetNode Net=net;
        internal readonly dc.pr.Level Floor=b._level;
        internal long Last;
        internal int Phase,Stage;
        internal EyeBirth? LastBirth;
#if TOGETHER_QA
        internal long StageSeq;
#endif
    }

    private sealed class ArenaImpact(Boss b,string wire,long seq,int phase,OldSkill? wave=null)
    {
        internal readonly Boss Actor=b;
        internal readonly string Wire=wire;
        internal readonly long Seq=seq;
        internal readonly int Phase=phase;
        internal readonly OldSkill? Skill=wave;
        internal bool Entered;
    }

    private sealed class BridgeBump(ArenaImpactBook owner,Behemoth b,long seq)
    {
        internal readonly ArenaImpactBook Book=owner;
        internal readonly dc.tool.Cooldown Timer=b.cd;
        internal readonly long Seq=seq;
        internal readonly double Frame=GetCurrentFrame(b);
    }

    private static readonly ConditionalWeakTable<Boss,ArenaImpactBook> arenaImpactBooks=new();
    private static readonly ConditionalWeakTable<Boss,BridgeBump> bridgeBumps=new();
    [ThreadStatic] private static ArenaImpact? arenaImpact;

    private static Boss ImpactActor(Boss b) =>
        b._level?.boss is {} active && IsSameNativeEntity(active,b) ? active : b;

    private static bool ImpactRush(Boss b) => b is Beholder e ? e.bossRushModifiers?.enabled==true :
        b is MamaTick tick ? tick.bossRushModifiers?.enabled==true :
        b is Behemoth bridge && bridge.bossRushModifiers?.enabled==true;

    private static bool ImpactLive(Boss b,NetNode? n) =>
        EarlyArenaLive(b,n) && b is {ready:true,initDone:true,bossRoom:not null} &&
        b._level.game?.curCine is not {destroyed:false} &&
        (b is Beholder {isDying:false} || b is Behemoth {shouldScream:true} && !ImpactRush(b));

    private static bool ImpactPosition(Boss b,double x,double y)
    {
        if(b._level?.map is not {} map || b.bossRoom is not {} room ||
           !double.IsFinite(x) || !double.IsFinite(y) || x<24 || y<24 ||
           x>=map.wid*24.0 || y>=map.hei*24.0)return false;
        int cx=(int)(x/24),cy=(int)(y/24);
        return map.getRoomAt(cx,cy)?.id==room.id || map.getRoomAt(cx,cy-1)?.id==room.id;
    }

    private static bool OwnImpact(Boss b,string wire) =>
        arenaImpact is {} action && action.Wire==wire && IsSameNativeEntity(b,action.Actor);

    private static bool EnterImpact(Boss b,string wire)
    {
        if(!OwnImpact(b,wire) || arenaImpact!.Entered)return false;
        arenaImpact.Entered=true;
        return true;
    }

    private static bool ReplayingEyePhase(Beholder b) => OwnImpact(b,ArenaImpactCue.Stage);

    // #29075 does not read a victim. An authenticated, zero-charge extra
    // tentacle remains valid even if the former target was just downed.
    private static bool ReplayingEyeWave(Mob b,OldSkill? skill) =>
        b is Beholder eye && skill!=null && OwnImpact(eye,ArenaImpactCue.Wave) &&
        ModEntry.SameNativeProxy(eye.tentaclesAtk,skill) &&
        ModEntry.SameNativeProxy(arenaImpact!.Skill,skill);

    private static int? HostEyeWave(Beholder b,int? count)
    {
        int key=ArenaImpactCue.Encode(ArenaImpactCue.Wave,true,ImpactRush(b),b.bossLevel,count??1);
        return key>0 ? key : count;
    }

    private static void SendImpact(Boss b,string wire)
    {
        var n=LobbySession.NetRef;
        if(n is not {DrivesCombat:true} || !ImpactLive(b,n) ||
           !TryGetMobSyncId(b,out int id) || !TryGetCurrentLevelIdentityToken(out int token))return;
        int key=ArenaImpactCue.Encode(wire,b is Beholder,ImpactRush(b),b.bossLevel);
        if(key>0)PublishHostMobAttack(n,b,wire,false,key,id,token,n.id,
            GetWorldX(b),GetWorldY(b),NormalizeDir(b.dir));
    }

    private static void ReceiveArenaImpact(Mob mob,string wire,int? key,bool area,int peer,long seq,
        double x,double y,int dir)
    {
        if(mob is not Boss b || LobbySession.NetRef is not {DrivesCombat:false} n ||
           area || peer is <1 or >PartyLimits.MaxPlayers || wire!=ArenaImpactCue.Wave && peer!=(n.LocalSeat?.Owner??1) ||
           !ImpactLive(b,n) || !ImpactPosition(b,x,y) || dir is not (-1 or 1) ||
           b is Behemoth && IsMobCulledLocally(b))return;
        var actor=ImpactActor(b);
        BossStateSync.TryGetLastSyncedBossPhase(b,out int observed);
        if(!ArenaImpactCue.Decode(wire,key,b is Beholder,ImpactRush(b),observed,out int phase,out int count))return;
        if(!arenaImpactBooks.TryGetValue(actor,out var book) || book.Net!=n ||
           !SameNativeMobLevel(book.Floor,b._level))
        {
            arenaImpactBooks.Remove(actor);
            book=new(n,b);
            arenaImpactBooks.Add(actor,book);
        }
        if(!ArenaImpactCue.Accept(wire,seq,book.Last,phase,book.Phase,book.Stage))return;
        if(b is Beholder model && (phase<model.bossLevel || wire==ArenaImpactCue.Stage &&
           !ArenaImpactCue.CanEnterEye(model.bossLevel,phase,model.chainLeft!=null,
                model.chainRight!=null,model.chainTop!=null)))return;
        OldSkill? wave=null;
        if(wire==ArenaImpactCue.Wave)
        {
            if(b is not Beholder eye || eye.tentaclesAtk is not {} skill ||
               skill.owner is not Beholder owner || !IsSameNativeEntity(owner,b) ||
               skill.id?.ToString()!="tentacles" || skill.chargeMaxF!=0 ||
               count==1 && eye.bossRushModifiers?.moreTentacles is not >0)return;
            wave=skill;
        }
        book.Phase=phase;
        book.Last=seq;
        if(wire==ArenaImpactCue.Stage)
        {
            book.Stage=phase;
#if TOGETHER_QA
            book.StageSeq=seq;
#endif
        }
        var prior=arenaImpact;
        int local=b.bossLevel;
        arenaImpact=new(b,wire,seq,phase,wave);
        try
        {
            // The replica never runs #4448 to advance its local AI. #7547
            // needs the wave's original phase, #7546 also breaks its chains.
            b.bossLevel=phase;
            if(wire==ArenaImpactCue.Roar)
            {
                PlaceReplicaFeet(b,x,y);
                b.dir=dir;
                if(b is Behemoth bridge)
                {
                    bridgeBumps.Remove(actor);
                    bridge.onScream();
                    if(arenaImpact.Entered && HasMobCooldownKey(bridge,1837105152))
                        bridgeBumps.Add(actor,new(book,bridge,seq));
                }
                else ((Beholder)b).onScream();
            }
            else if(wire==ArenaImpactCue.Stage)((Beholder)b).onBossLevelUp();
            else if(wave!=null)
            {
                book.LastBirth=null;
                var before=count==1 ? EyeArms((Beholder)b) : null;
                WithClientNetworkAttackReplayContext(b,()=>
                {
                    wave.resetCoolDown();
                    wave.prepare(count==1?null:count);
                });
                if(before!=null)book.LastBirth=ObserveBirth((Beholder)b,before);
            }
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobSync] Native arena callback failed actor={Actor} wire={Wire} seq={Seq}",
                b.GetType().Name,wire,seq);
        }
        finally
        {
            arenaImpact=prior;
            // #7546 nulls chainLeft/Right/Top in phases 2/4/6. Reverting
            // that phase crashes the next #7554 at PC394, 670 or 942.
            if(!b.destroyed)b.bossLevel=b is Beholder
                ? ArenaImpactCue.EyeAfterCallback(local,book.Stage) : local;
        }
    }

    private static void RunArenaRoar(Boss b,Action original)
    {
        var n=LobbySession.NetRef;
        bool live=ImpactLive(b,n);
        if(live && IsClient(n) && !EnterImpact(b,ArenaImpactCue.Roar))return;
        if(b is Beholder eye)StopEyeVolley(eye,true);
#if TOGETHER_QA
        if(live || SoloBridge(b))QaImpactScan(b,"roar",original);
        else
#endif
        original();
        if(live && IsHost(n))SendImpact(b,ArenaImpactCue.Roar);
    }

    private static void RunEyePhase(Beholder b,Action original)
    {
        bool live=b.bossLevel>=2 && ImpactLive(b,LobbySession.NetRef);
        if(live && IsClient(LobbySession.NetRef) && !EnterImpact(b,ArenaImpactCue.Stage))return;
        StopEyeVolley(b,true);
        // #7546 can prepare a wave synchronously. Its separately sequenced
        // @oldprep must follow the transition and remain its sole trigger.
        if(live && IsHost(LobbySession.NetRef))SendImpact(b,ArenaImpactCue.Stage);
#if TOGETHER_QA
        if(live)QaImpactScan(b,"phase",original);
        else
#endif
        original();
    }

    private static void RunBridgeBump(Behemoth b,Action original)
    {
        var actor=ImpactActor(b);
        var n=LobbySession.NetRef;
        if(bridgeBumps.TryGetValue(actor,out var pending))
        {
            bridgeBumps.Remove(actor);
            var book=pending.Book;
            BossStateSync.TryGetLastSyncedBossPhase(b,out int observed);
            if(n!=book.Net || !IsClient(n) || !ImpactLive(b,n) || !SameNativeMobLevel(book.Floor,b._level) ||
               !ModEntry.SameNativeProxy(b.cd,pending.Timer) ||
               !ArenaImpactCue.LiveTimer(pending.Seq,book.Last,book.Phase,observed,pending.Frame,GetCurrentFrame(b)))return;
        }
        else if(IsClient(n) && ImpactLive(b,n))return;
#if TOGETHER_QA
        if(ImpactLive(b,n) || SoloBridge(b))QaImpactScan(b,"bump",original,pending?.Seq??0);
        else
#endif
        original();
    }

    private static void InstallArenaImpacts()
    {
        Hook_Behemoth.onScream+=(orig,b)=>RunArenaRoar(b,()=>orig(b));
        Hook_Behemoth.onCooldownEnd+=(orig,b,k,i)=>
        {
            if(k?.ToString()=="screamBump")RunBridgeBump(b,()=>orig(b,k,i));
            else orig(b,k,i);
        };
        Hook_Beholder.toggleVisibility+=(orig,b,show)=>
        {
            // #7542 expels ammunition and drives arena platforms. Keep
            // those under BeholderArenaSync and the normal loot stream.
            if(!ReplayingEyePhase(b))orig(b,show);
        };
    }
}
