using dc.en;
using dc.en.mob.boss.death;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly DeathReceipt receivedDeath=new();
    private long deathSequence,deathPulse;
    private DeathCast sentDeath;
    private Death? heldDeath;
    private Hero? heldByDeath;
    private bool? activeSickles;

    internal void DeathCaught(NetNode n,Death boss,int target)
    {
        long now=Environment.TickCount64;
        if(!n.DrivesCombat || !boss.isChokingHero || ListeningGroup(n,now) is not {} seat ||
           seat.Owner!=n.id || !seat.Contains(target) || seat.World.Map!="DeathArena" ||
           !SameNativeProxy(me?._level,boss._level) ||
           n.IsHost && target!=n.id && !ConfirmedSeatMember(n,seat,target))return;
        int index=MobSync.ApiTryGetSyncId(boss);
        if(index<=0)return;
        sentDeath=new(actorEpoch,seat.Epoch,++deathSequence,index,target);
        heldDeath=boss;
#if TOGETHER_QA
        Logger.Information("[ChainRouteQA] send {Body} boss={Mob} members={Mask}",sentDeath.Encode(DeathSignal.Catch),index,seat.Mask);
#endif
        PublishDeath(n,seat,DeathSignal.Catch,now);
    }

    private void PublishDeath(NetNode n,CombatSeat seat,DeathSignal step,long now)
    {
        deathPulse=now+DeathReceipt.HeartbeatMs;
        var line=sentDeath.Encode(step);
        for(int peer=2;peer<=4;peer++)
            if(peer!=n.id && seat.Contains(peer) && (!n.IsHost || ConfirmedSeatMember(n,seat,peer)))
                n.SendTogetherTo(peer,line);
    }

    internal void DeathEnded(Death boss,bool executed)
    {
        if(sentDeath.Turn<=0 || !SameNativeProxy(boss,heldDeath))return;
        long now=Environment.TickCount64;
        if(_net is {DrivesCombat:true} n && ListeningGroup(n,now) is {} seat && seat.Epoch==sentDeath.Seat &&
           seat.Owner==n.id && actorEpoch==sentDeath.Run && SameNativeProxy(me?._level,boss._level))
            PublishDeath(n,seat,executed ? DeathSignal.Execute : DeathSignal.Release,now);
#if TOGETHER_QA
        Logger.Information("[ChainRouteQA] end {Body}",sentDeath.Encode(executed ? DeathSignal.Execute : DeathSignal.Release));
#endif
        sentDeath=default;
        heldDeath=null;
    }

    private void ReceiveDeath(NetNode n,int sender,string[] p)
    {
        long now=Environment.TickCount64;
        if(ListeningGroup(n,now) is not {} seat ||
           !DeathCast.Read(p,actorEpoch,seat,n.id,sender,n.DrivesCombat,out var cast,out var step) ||
           MobSync.ApiTryGetMobBySyncId(cast.Boss) is not Death {destroyed:false,life:>0} boss ||
           !SameNativeProxy(me?._level,boss._level) || !SameNativeProxy(me,boss._level.game.hero))return;
        var effect=receivedDeath.Accept(cast,step,now);
        if(effect==DeathEffect.Ignore)return;
#if TOGETHER_QA
        Logger.Information("[ChainRouteQA] receive {Body} action={Effect} local={Peer}",cast.Encode(step),effect,n.id);
#endif
        if(effect!=DeathEffect.Hold)
        {
            FinishReplicaCatch(effect==DeathEffect.Finish && SameNativeProxy(boss,heldDeath));
            return;
        }
        FinishReplicaCatch(false);
        heldDeath=boss;
        // v35 #10735 suppresses the orbiting sickles during a grab. No
        // bystander should take repeated local contact hits after the catch.
        activeSickles=boss.sicklesEnabled;
        boss.sicklesEnabled=false;
        boss.destroySickles();
        if(cast.Target!=n.id || _localFakeDead || me is not {destroyed:false,life:>0} || boss.isChokingHero)return;
        heldByDeath=me;
        boss.startHeroChoke();
    }

    private void FinishReplicaCatch(bool execute)
    {
        var boss=heldDeath;
        var actor=heldByDeath;
        var sickles=activeSickles;
        heldByDeath=null;
        heldDeath=null;
        activeSickles=null;
        if(boss is {destroyed:false} && sickles!=null)boss.sicklesEnabled=sickles.Value;
        if(!execute || actor==null)
        {
            if(boss is {destroyed:false} && boss.soulUltimate is {} skill && skill.chargeF>0)skill.resetCharge();
        }
        if(actor is not {destroyed:false} || !SameNativeProxy(actor,me) || _localFakeDead || actor.life<=0)return;
        bool valid=boss is {destroyed:false,life:>0,isChokingHero:true} &&
            SameNativeProxy(boss._level,actor._level) && SameNativeProxy(boss._level?.game?.hero,actor);
        if(valid)
        {
            try { if(execute)MobSync.PlayReplicaDeathUltimate(boss!); }
            finally { if(!boss!.destroyed && boss.isChokingHero)boss.endHeroChoke(); }
        }
        else if(!actor.hasGravity && actor.hasAffect(5) && actor.hasAffect(16))
        {
            // Game disposal can remove the boss before the local hero.
            // Never unlock a new hero, a different fall, or an unrelated cine.
            actor.removeAllAffects(5);
            actor.removeAllAffects(16);
            actor.hasGravity=true;
            if(actor._level?.game?.curCine is not {destroyed:false})actor.unlockControls();
        }
    }

    private void ResetDeathCast()
    {
        if(receivedDeath.Holding)FinishReplicaCatch(false);
        receivedDeath.Close();
        MobSync.CancelDeathPin();
        sentDeath=default;
        heldDeath=null;
    }

    private void TickDeathCast(NetNode n,long now)
    {
        if(!receivedDeath.Holding && sentDeath.Turn<=0)return;
        var seat=ListeningGroup(n,now);
        var active=receivedDeath.Holding?receivedDeath.Last:sentDeath;
        if(seat==null || active.Run!=actorEpoch || seat.Epoch!=active.Seat ||
           (seat.Owner==n.id)!=n.DrivesCombat || heldDeath is not {destroyed:false,life:>0} boss ||
           !SameNativeProxy(me?._level,boss._level) || MobSync.ApiTryGetSyncId(boss)!=active.Boss)
        {ResetDeathCast();return;}
        if(receivedDeath.Holding)
        {
            if(n.DrivesCombat || receivedDeath.Stale(now) || heldByDeath!=null && _localFakeDead)ResetDeathCast();
        }
        else if(!n.DrivesCombat)ResetDeathCast();
        else if(!boss.isChokingHero)DeathEnded(boss,false);
        else if(now>=deathPulse)PublishDeath(n,seat,DeathSignal.Catch,now);
    }
}
