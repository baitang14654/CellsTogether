using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.tool;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class KeeperFlight(TimeKeeper b,NetNode net,int phase,long open)
    {
        internal readonly NetNode Net=net;
        internal readonly dc.pr.Level Floor=b._level;
        internal readonly TimeKeeper Boss=b;
        internal readonly HookChainTimeKeeper Hook=b.hook;
        internal readonly OldSkill Cast=b.hookAttack,Sword=b.bigFrontAttk;
        internal readonly bool Rush=b.bossRushModifiers?.enabled==true;
        internal readonly int Phase=phase;
        internal readonly long Open=open;
        internal readonly double Frame=GetCurrentFrame(b);
        internal int Aim;
        internal long Flight,Slash,Strike;
        internal double Angle;
        internal bool Launched;
        internal int Peer;
        internal KeeperHookFocus? Focus;
        internal KeeperHookReturn? Ticket;
        internal bool NearRay,RemoteReturn;

        internal bool Active(TimeKeeper owner)
        {
            double age=GetCurrentFrame(owner)-Frame;
            return Net==LobbySession.NetRef && EarlyBossLive(owner,Net) &&
                SameNativeMobLevel(Floor,owner._level) && IsSameNativeEntity(Boss,owner) &&
                age is >=0 and <=360 && (Net.DrivesCombat ? Phase==owner.bossLevel :
                    !BossStateSync.TryGetLastSyncedBossPhase(owner,out int seen) || seen<=Phase) &&
                Rush==(owner.bossRushModifiers?.enabled==true) &&
                ModEntry.SameNativeProxy(Cast,owner.hookAttack) && ModEntry.SameNativeProxy(Sword,owner.bigFrontAttk) &&
                Hook is {destroyed:false} && ModEntry.SameNativeProxy(Hook,owner.hook) &&
                IsSameNativeEntity(Hook.owner,owner);
        }
    }

    private static readonly ConditionalWeakTable<TimeKeeper,KeeperFlight> keeperFlights=new();
    [ThreadStatic] private static KeeperFlight? playingKeeperHook,tickingKeeperHook;

    private static TimeKeeper KeeperActor(TimeKeeper b) =>
        b._level.boss is TimeKeeper tk && IsSameNativeEntity(tk,b) ? tk : b;

    private static KeeperFlight? CurrentKeeperFlight(TimeKeeper b) =>
        b is {destroyed:false,_level:{destroyed:false}} &&
        keeperFlights.TryGetValue(KeeperActor(b),out var shot) && shot.Active(b) ? shot : null;

    private static KeeperFlight? StartKeeperFlight(TimeKeeper b,NetNode net,int phase,long seq)
    {
        if(b.hook is not {destroyed:false} h || !IsSameNativeEntity(h.owner,b) ||
           b.hookAttack is not {} a || !IsSameNativeEntity(a.owner,b) || a.id?.ToString()!="hook" ||
           b.bigFrontAttk is not {} s || !IsSameNativeEntity(s.owner,b) || s.id?.ToString()!="bigFront")return null;
        var actor=KeeperActor(b);
        if(keeperFlights.TryGetValue(actor,out var old) && old.Active(b) &&
           seq<=Math.Max(Math.Max(old.Open,old.Flight),Math.Max(old.Slash,old.Strike)))return null;
        keeperFlights.Remove(actor);
        var shot=new KeeperFlight(b,net,phase,seq);
        keeperFlights.Add(actor,shot);
        return shot;
    }

    // No additional flight packet. #7300 ran inside @30067 on this same
    // hook before the existing @oldexec was published.
    private static int HostKeeperHook(TimeKeeper b,string wire,int raw,long seq,ref int peer)
    {
        if(raw!=0 || !KeeperHookCue.Known(wire) || LobbySession.NetRef is not {DrivesCombat:true} n ||
           !EarlyBossLive(b,n) || seq is <=0 or >int.MaxValue)return raw;
        int key=0;
        KeeperFlight? shot;
        if(wire==KeeperHookCue.Windup)
        {
            key=KeeperHookCue.Begin(b.bossLevel,b.bossRushModifiers?.enabled==true,seq);
            if(key<=0 || b.hookAttack is not {chargeF:>0} ||
               (shot=StartKeeperFlight(b,n,b.bossLevel,seq))==null)return raw;
            if(KeeperTarget(b,n,out _) is {} focus)
            {
                shot.Focus=focus;
                shot.Peer=peer=focus.Peer;
            }
        }
        else
        {
            shot=CurrentKeeperFlight(b);
            if(shot==null)return raw;
            if(wire==KeeperHookCue.Launch && shot.Launched && shot.Flight==0 &&
               KeeperHookCue.Later(shot.Open,shot.Open,seq))
            {
                key=shot.Aim;
                if(key>0)
                {
                    shot.Flight=seq;
                    if(shot.Peer is >=1 and <=PartyLimits.MaxPlayers)peer=shot.Peer;
                    StartKeeperReturn(shot,peer);
                }
            }
            // @30069 is the sole native caller of bigFrontAttk.prepare.
            else if(wire==KeeperHookCue.Slash && shot.Hook.isBack && shot.Slash==0 && shot.Sword.chargeF>0 &&
                (shot.RemoteReturn || ReferenceEquals(tickingKeeperHook,shot) && shot.Hook.hooked!=null))
            {
                key=KeeperHookCue.Sword(true,shot.Flight,seq,seq);
                if(key>0)shot.Slash=seq;
            }
            else if(wire==KeeperHookCue.Strike && shot.Strike==0)
            {
                key=KeeperHookCue.Sword(false,shot.Flight,shot.Slash,seq);
                if(key>0)shot.Strike=seq;
            }
            if(wire is KeeperHookCue.Slash or KeeperHookCue.Strike && shot.RemoteReturn)peer=shot.Peer;
        }
#if TOGETHER_QA
        QaKeeperHook("sent",shot,wire,seq,key,new {});
#endif
        return key>0 ? key : raw;
    }

    private static void ReceiveKeeperHook(TimeKeeper b,string wire,int? data,bool area,int peer,int dir,
        long seq,double x,double y)
    {
        if(area || dir is not (1 or -1) || peer is <1 or >PartyLimits.MaxPlayers || seq is <=0 or >int.MaxValue ||
           data is not >0 || LobbySession.NetRef is not {DrivesCombat:false} n || !EarlyBossLive(b,n) ||
           IsMobCulledLocally(b) || !ImpactPosition(b,x,y))return;
        bool prepare=wire is KeeperHookCue.Windup or KeeperHookCue.Slash;
        KeeperFlight? shot;
        if(wire==KeeperHookCue.Windup)
        {
            int observed=BossStateSync.TryGetLastSyncedBossPhase(b,out int latest) ? latest : 0;
            if(!KeeperHookCue.ReadBegin(data,b.bossRushModifiers?.enabled==true,seq,observed,out int phase) ||
               (shot=StartKeeperFlight(b,n,phase,seq))==null)return;
        }
        else
        {
            shot=CurrentKeeperFlight(b);
            if(shot==null)return;
            if(wire==KeeperHookCue.Cancel)
            {
                long opened=shot.Slash>0 ? shot.Slash : shot.Open;
                if(peer!=(n.LocalSeat?.Owner??1) || data!=opened || seq<=opened || shot.Strike>0 ||
                   shot.Slash==0 && shot.Flight>0)return;
                keeperFlights.Remove(KeeperActor(b));
                var canceled=shot.Slash>0 ? shot.Sword : shot.Cast;
                if(canceled.chargeF>0)canceled.interrupt();
                return;
            }
            if(wire==KeeperHookCue.Launch)
            {
                if(shot.Flight!=0 || !KeeperHookCue.ReadFlight(data,dir,shot.Rush,shot.Open,seq,out double angle))return;
                shot.Flight=seq;
                shot.Angle=angle;
                shot.Aim=data.Value;
                shot.Peer=peer;
            }
            else
            {
                if(!shot.Launched || shot.Strike>0 || prepare && shot.Slash>0 ||
                   data!=KeeperHookCue.Sword(prepare,shot.Flight,prepare ? seq : shot.Slash,seq))return;
                if(prepare)shot.Slash=seq;
                else shot.Strike=seq;
            }
        }
        var skill=wire is KeeperHookCue.Windup or KeeperHookCue.Launch ? shot.Cast : shot.Sword;
        var prior=playingKeeperHook;
        playingKeeperHook=shot;
        try
        {
            WithClientNetworkAttackReplayContext(b,()=>
            {
                if(!TryResolveClientExecuteTargetEntity(b,peer,out _))return;
                NoteClientAttackCommit(b,new(wire,false,null,peer,dir));
                RegisterClientNetworkAttackExecuted(b);
                TrySetClientMobAttackTarget(b,peer,dir,forceRetarget:true);
                TryWakeMobForForcedSimulation(b);
                PlaceReplicaFeet(b,x,y);
                b.dir=dir;
                if(prepare)
                {
                    skill.resetCoolDown();
                    bool armed=skill.prepare(null);
                    b.dir=dir;
#if TOGETHER_QA
                    QaKeeperHook("armed",shot,wire,seq,data.Value,new {armed,skill.chargeF});
#else
                    _=armed;
#endif
                    return;
                }
                skill.chargeF=0;
                ReplayHostCommittedFinish(skill,()=>skill.execute(null));
            });
        }
        catch(Exception ex){Log.Warning(ex,"[MobsSync] TimeKeeper hook failed wire={Wire} seq={Seq}",wire,seq);}
        finally{playingKeeperHook=prior;}
    }
}
