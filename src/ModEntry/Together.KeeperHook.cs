using dc.en.mob.boss;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal KeeperHookReturn? NewKeeperReturn(TimeKeeper b,int id,int target,long open,long flight)
    {
        long now=Environment.TickCount64;
        if(_net is not {IsAlive:true} n || ListeningGroup(n,now) is not {} seat ||
           n.DrivesCombat==(target==n.id) || target is <1 or >PartyLimits.MaxPlayers || id<=0)return null;
        var ticket=new KeeperHookReturn(actorEpoch,seat,id,target,open,flight,
            n.MobLease(n.DrivesCombat ? target : seat.Owner),n.DrivesCombat,now);
        return KeeperReturnLive(n,b,ticket,now) ? ticket : null;
    }

    internal bool KeeperReturnLive(NetNode n,TimeKeeper b,KeeperHookReturn ticket,long now)
    {
        if(n!=_net || !n.IsAlive || b.destroyed || b.life<=0 || b.isBeaten ||
           !SameNativeProxy(b._level,me?._level) || b._level?.game?.curCine is {destroyed:false} ||
           !SameNativeProxy(MobSync.ApiTryGetMobBySyncId(ticket.Boss),b) ||
           ListeningGroup(n,now) is not {} group ||
           !ticket.Current(actorEpoch,group,n.id,n.MobLease(ticket.Authority ? ticket.Victim : group.Owner),
               n.DrivesCombat,now))return false;
        if(!ticket.Authority)return !_localFakeDead && me is {destroyed:false,life:>0} && !IsEntityDownedForCombat(me);
        return MobSync.RemoteDrainActor(ticket.Victim) is {destroyed:false,life:>0} remote &&
            SameNativeProxy(remote._level,b._level) && !IsEntityDownedForCombat(remote) &&
            (!n.IsHost || ConfirmedSeatMember(n,group,ticket.Victim));
    }

    private void ReceiveKeeperContact(NetNode n,int sender,string[] fields)
    {
        if(n==_net && n is {IsAlive:true,DrivesCombat:true} &&
           me?._level?.boss is TimeKeeper b)
            MobSync.ReceiveKeeperContact(n,b,sender,fields);
    }
}
