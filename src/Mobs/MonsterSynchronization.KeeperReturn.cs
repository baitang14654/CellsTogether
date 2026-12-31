using dc.en;
using dc.en.mob.boss;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static void StartKeeperReturn(KeeperFlight shot,int peer)
    {
        shot.Peer=peer;
        if(shot.Net.DrivesCombat==(peer==shot.Net.id) || !TryGetMobSyncId(shot.Boss,out int id))return;
        shot.Ticket=ModEntry.Instance?.NewKeeperReturn(shot.Boss,id,peer,shot.Open,shot.Flight);
        ObserveKeeperRay(shot);
    }

    private static void ObserveKeeperRay(KeeperFlight shot)
    {
        if(shot.NearRay || !shot.Net.DrivesCombat || shot.Ticket==null ||
           RemoteDrainActor(shot.Peer) is not {destroyed:false,life:>0} hero ||
           !SameNativeMobLevel(hero._level,shot.Floor))return;
        shot.NearRay=KeeperHookReturn.InFlightPath(shot.Boss.shootXHook(),shot.Boss.shootYHook(),
            shot.Hook.ang,shot.Hook.maxChainLength,GetWorldX(hero),GetWorldY(hero)-hero.hei*.5);
    }

    private static bool LiveKeeperTicket(KeeperFlight shot,KeeperHookReturn ticket,long now) =>
        shot.Slash==0 && shot.Strike==0 && shot.Peer==ticket.Victim && shot.Active(shot.Boss) &&
        ModEntry.Instance?.KeeperReturnLive(shot.Net,shot.Boss,ticket,now)==true;

    private static void NotifyKeeper(KeeperFlight shot,KeeperNote note)
    {
        long now=Environment.TickCount64;
        if(shot.Ticket is not {Authority:false} ticket || !LiveKeeperTicket(shot,ticket,now) ||
           !ticket.Local(note,now))return;
        shot.Net.SendTogether(ticket.Packet(note));
#if TOGETHER_QA
        QaKeeperHook("note",shot,KeeperHookCue.Launch,shot.Flight,shot.Aim,new {note=(int)note});
#endif
    }

    private static void InstallKeeperReturn()
    {
        // The owner's empty #7305 return runs @30069 PC1 (unlockAi)
        // before the designated Hero reaches PC1266 on its own machine.
        // During that interval a new #7461 decision would close the ticket.
        // Pause only the owner's next decision. Leave native updates,
        // loss, interruptions, level transitions and the real pull running.
        Hook_TimeKeeper.behaviourAi+=(orig,b)=>
        {
            if(CurrentKeeperFlight(b) is
                {Ticket:{Authority:true,Pending:true} ticket,NearRay:true,RemoteReturn:false} shot)
            {
                long now=Environment.TickCount64;
                if(ticket.WaitForSnap(shot.Hook.isBack,shot.Hook.canRetract,shot.Hook.hooked==null,now) &&
                   LiveKeeperTicket(shot,ticket,now) && !b.needLevelUp && !b.isUnconscious() &&
                   !b.hasAffect(23) && !b.hasSkillCharging())
                {
#if TOGETHER_QA
                    if(!ticket.WaitObserved)
                    {
                        ticket.WaitObserved=true;
                        QaKeeperHook("wait",shot,KeeperHookCue.Launch,shot.Flight,shot.Aim,
                            new {shot.Hook.isBack,shot.Hook.canRetract,empty=shot.Hook.hooked==null});
                    }
#endif
                    return;
                }
            }
            orig(b);
        };
        // @30044 returns both Heroes and an Ethereal Door. Filter Heroes
        // exclusively in #7305 for this designated flight. Leave doors,
        // collision, immunity, roll and parry checks to vanilla.
        Hook_Hero.canBeHitBy+=(orig,hero,by)=>
        {
            if(tickingKeeperHook is {Peer:>0} shot && IsSameNativeEntity(shot.Boss,by) &&
                (shot.Peer!=shot.Net.id || !IsSameNativeEntity(hero,ModEntry.me)))return false;
            return orig(hero,by);
        };
        Hook_Hero.setAffectS+=(orig,hero,affect,duration,value,ignore)=>
        {
            orig(hero,affect,duration,value,ignore);
            if(tickingKeeperHook is not {Ticket.Authority:false} shot || !IsSameNativeEntity(hero,ModEntry.me) ||
               !IsSameNativeEntity(hero,shot.Hook.hooked) || shot.Hook.atkData?.isSuccess()!=true)return;
            if(affect==8 && duration==.5)NotifyKeeper(shot,KeeperNote.Caught); // @30070
            // The common replica guard can reject the nested prepare before
            // our OldSkill hook. Trust the actual native root after the snap.
            if(affect==15 && duration==1.5 && shot.Hook.isBack && !shot.Hook.canRetract &&
               hero.cx==(int)(shot.Boss.shootXHook()/24) && hero.cy==shot.Boss.cy)
                NotifyKeeper(shot,KeeperNote.Returned); // @30069 PCs 17..35
        };
    }

    internal static void ReceiveKeeperContact(NetNode n,TimeKeeper boss,int sender,string[] fields)
    {
        long now=Environment.TickCount64;
        if(CurrentKeeperFlight(boss) is not {Ticket:{Authority:true} ticket} shot || shot.Net!=n ||
           !LiveKeeperTicket(shot,ticket,now) || shot.Hook.hooked!=null)return;
        ObserveKeeperRay(shot);
        if(!shot.NearRay || !ticket.Receive(sender,fields,now,out var note))return;
#if TOGETHER_QA
        QaKeeperHook("receipt",shot,KeeperHookCue.Launch,shot.Flight,shot.Aim,new {note=(int)note,sender});
#endif
        if(note==KeeperNote.Caught && !shot.Hook.isBack && shot.Hook.isExtending())
        {
            // #7305 PC978..1011 ends this chain's extension timer. The
            // next #7305 calls #7303 and @30068 once at its normal edge.
            var cd=shot.Hook.cd;
            if(cd?._getCdObject(633339904) is {k:633339904} ext && cd.cdList.remove(ext))
            {
                ext.frames=0;
                ext.cb=null;
                cd.fastCheck.remove(ext.k);
                shot.Hook.canRetract=true;
            }
        }
        if(ticket.Ready && shot.Hook.isBack)FinishKeeperReturn(shot,ticket);
    }

    private static void TickKeeperReturn(KeeperFlight shot)
    {
        if(shot.Ticket is not {} ticket || shot.Slash!=0)return;
        if(!LiveKeeperTicket(shot,ticket,Environment.TickCount64)){ticket.Close();return;}
        if(ticket.Authority)
        {
            ObserveKeeperRay(shot);
            if(shot.Hook.isBack && ticket.Ready)FinishKeeperReturn(shot,ticket);
        }
        else if(shot.Hook.isBack && !ticket.Ready)NotifyKeeper(shot,KeeperNote.Lost);
    }

    private static void FinishKeeperReturn(KeeperFlight shot,KeeperHookReturn ticket)
    {
        ticket.Close();
        var b=shot.Boss;
        if(!shot.NearRay || shot.RemoteReturn || b.isUnconscious() || b.hasSkillCharging() ||
           b.hasAffect(23) || b.hook.hooked!=null ||
           RemoteDrainActor(ticket.Victim) is not {destroyed:false,life:>0} victim ||
           !SameNativeMobLevel(victim._level,shot.Floor))return;
        // The host's empty return has already run @30069 PCs 0..6.
        // Reproduce only the next windup in PCs 8..14. The real victim's
        // #7305 performed the pull, cell snap and root on its own seat.
        var previousTarget=b.aTarget;
        var previousNemesis=b.nemesisTarget;
        shot.RemoteReturn=true;
        try
        {
            b.aTarget=victim;
            b.nemesisTarget=victim;
            shot.Sword.resetCoolDown();
            shot.Sword.prepare(null);
        }
        catch(Exception ex){Log.Warning(ex,"[MobsSync] TimeKeeper follow-up failed flight={Seq}",shot.Flight);}
        finally
        {
            if(IsSameNativeEntity(b.aTarget,victim))b.aTarget=previousTarget;
            if(IsSameNativeEntity(b.nemesisTarget,victim))b.nemesisTarget=previousNemesis;
        }
    }
}
