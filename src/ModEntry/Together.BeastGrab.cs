using dc.en;
using dc.en.inter;
using dc.en.mob.boss;
using System.Runtime.CompilerServices;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record BeastContact(NetNode Net,Hero Body,DookuBreakableFloor Pad,BeastCatchClaim Claim);
    private readonly ConditionalWeakTable<DookuBeast,BeastContact> beastContacts=new();
    [ThreadStatic] private static DookuBeast? blockedBeastCatch;

    private static DookuBeast ContactKey(DookuBeast boss,int id) =>
        id>0 && MobSync.ApiTryGetMobBySyncId(id) is DookuBeast tracked && SameNativeProxy(tracked,boss)
            ? tracked : boss;

    internal void BeastCommitted(DookuBeast boss,int index,int target,long seq,bool authored)
    {
        if(_net is not {IsAlive:true} n || n.DrivesCombat!=authored ||
           boss.destroyed || boss.onLastAnimEnd==null || boss.targetGrabPf is not {destroyed:false} pad ||
           me is not {} local)return;
        var key=ContactKey(boss,index);
        var group=ListeningGroup(n,Environment.TickCount64);
        if(authored && target==n.id && group==null)
        {
            beastContacts.Remove(key); // ordinary solo play
            return;
        }
        long lease=group==null?0:n.MobLease(group.Owner);
        beastContacts.AddOrUpdate(key,new(n,local,pad,
            new(actorEpoch,group,lease,index,target,n.id,seq,authored)));
    }

    private void InstallBeastCatchGuard()
    {
        Hook_DookuBeast.onAnimEnd+=(orig,b,name)=>
        {
            if(name?.ToString()!="atkGrabCatch"){orig(b,name);return;}
            int id=MobSync.ApiTryGetSyncId(b);
            var key=ContactKey(b,id);
            if(!beastContacts.TryGetValue(key,out var mark)){orig(b,name);return;}
            var n=mark.Net;
            var group=ListeningGroup(n,Environment.TickCount64);
            bool allow=mark.Claim.Take(actorEpoch,group,group==null?0:n.MobLease(group.Owner),
                id,n.id,n.DrivesCombat) && n==_net && n.IsAlive &&
                !b.destroyed && b.life>0 && b.onLastAnimEnd!=null &&
                SameNativeProxy(b,MobSync.ApiTryGetMobBySyncId(id)) &&
                !mark.Pad.destroyed && SameNativeProxy(mark.Pad,b.targetGrabPf) &&
                me is {destroyed:false,life:>0} local && !_localFakeDead &&
                !IsEntityDownedForCombat(local) && SameNativeProxy(local,mark.Body) &&
                SameNativeProxy(local._level,b._level) && SameNativeProxy(local,b._level.game.hero);
#if TOGETHER_QA
            Logger.Information("[BeastContactQA] p={P} id={Id} seq={Seq} target={Target} allow={Allow} at={At}",
                n.id,id,mark.Claim.Sequence,mark.Claim.Target,allow,Environment.TickCount64);
#endif
            // Let #29407 decide the hit from its normal area, affects and
            // controls. A non-target can only take the original Missed path.
            var previous=blockedBeastCatch;
            blockedBeastCatch=allow?null:b;
            try {orig(b,name);}
            finally
            {
                blockedBeastCatch=previous;
                // No ticket can affect a later solo cast after disconnect.
                if(beastContacts.TryGetValue(key,out var live) && ReferenceEquals(mark,live))
                    beastContacts.Remove(key);
            }
        };
    }
}
