using dc.en;
using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        internal KeeperHookFocus? NewKeeperFocus(NetNode n,int peer)
        {
            long now=Environment.TickCount64;
            if(peer is <1 or >PartyLimits.MaxPlayers || peer==n.id || !n.DrivesCombat ||
               ListeningGroup(n,now) is not {} group)return null;
            var aim=new KeeperHookFocus(group,actorEpoch,peer,n.MobLease(peer),now);
            return aim.Live(group,actorEpoch,n.id,aim.Lease,now) ? aim : null;
        }

        internal bool KeeperFocusLive(NetNode n,KeeperHookFocus aim)
        {
            long now=Environment.TickCount64;
            return n.DrivesCombat && aim.Live(ListeningGroup(n,now),actorEpoch,n.id,n.MobLease(aim.Peer),now);
        }
    }
}

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // #7461 PCs 489..698 selects the skill against aTarget. @30063
        // and @30067 instead use nemesisTarget, which the native Hero
        // guard can keep pointed at the local Hero. The separate AI read
        // expires before these callbacks. Do not change a committed chain.
        private static KeeperHookFocus? KeeperTarget(TimeKeeper b,NetNode n,out Hero point)
        {
            point=null!;
            int peer=ResolveHostTargetUserId(b.aTarget,n.id);
            if(ModEntry.Instance?.NewKeeperFocus(n,peer) is not {} focus ||
               !KeeperAimBody(b,n,focus,out point))return null;
            return focus;
        }

        private static bool KeeperAimBody(TimeKeeper b,NetNode n,KeeperHookFocus focus,out Hero point)
        {
            point=null!;
            return ModEntry.Instance?.KeeperFocusLive(n,focus)==true &&
                RemoteDrainActor(focus.Peer) is {destroyed:false,life:>0} ghost &&
                CanHostMobChooseRemotePlayer(ghost,b) && SameThreatRoom(b,ghost) &&
                TryGetSafeSpatialHeroProbe(ghost,b._level,out point);
        }

        private static bool WithKeeperAim(TimeKeeper b,Hero point,Func<bool> call)
        {
            var prior=b.nemesisTarget;
            bool tracked=TryGetHybridHeroProbeGhost(point,out var marker);
            b.nemesisTarget=point;
            try{return call();}
            finally
            {
                // WithScopedBossHeroProbe may have already normalized
                // this borrowed body to its GhostKing inside our call.
                if(!b.destroyed && (IsSameNativeEntity(b.nemesisTarget,point) ||
                   tracked && IsSameNativeEntity(b.nemesisTarget,marker)))b.nemesisTarget=prior;
            }
        }
    }
}
