using dc.en.mob;
using dc.en.mob.boss;
using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #29697 creates both Shockers inside castMegaBomb. #9404 creates
    // the Gardener's Pitcher and mushrooms at the fork. MOBREG may arrive
    // first, even on localhost (registry is drained before attacks). Bind
    // existing natives immediately but postpone only the generic constructor.
    // Late join/repair without the original cast still gets a bounded fallback.
    private sealed record PendingSummon(NetNode.MobRegistryEntry Entry,CombatSeat Seat,
        long Lease,int BossUid,long Until);
    private sealed class SummonQueue
    {
        internal readonly Dictionary<int,PendingSummon> Entries=new();
        internal long Next;
    }
    private static readonly ConditionalWeakTable<NetNode,SummonQueue> summonQueues=new();

    private static bool WaitForNativeSummonLocked(NetNode.MobRegistryEntry entry)
    {
        if(entry.HasShrineOrigin || currentLevel?.boss is not {destroyed:false} boss ||
           boss is not (KingsHand {bossRushModifiers.hasShockers:true} or GardenerBoss) ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false,LocalSeat:{} seat} net ||
           net.MobLease(seat.Owner) is not >0 || HasResidentBranchPresentation(boss))return false;
        var type=ResolveMobRuntimeType(ExtractRuntimeClassKey(entry.Type));
        if(boss is KingsHand ? type!=typeof(Shocker)
                              : type!=typeof(Pitcher) && type!=typeof(ThrowableMushroom))return false;
        long now=System.Environment.TickCount64,lease=net.MobLease(seat.Owner);
        var q=summonQueues.GetOrCreateValue(net);
        if(q.Entries.TryGetValue(entry.NetId,out var old))
        {
            if(old.Entry.Generation==entry.Generation && old.BossUid==boss.__uid &&
               old.Seat==seat && old.Lease==lease)
            {
                if(now<old.Until)return true;
                q.Entries.Remove(entry.NetId);
                return false;
            }
            q.Entries.Remove(entry.NetId);
        }
        if(q.Entries.Count>=24)return false;
        q.Entries[entry.NetId]=new(entry,seat,lease,boss.__uid,now+950);
        q.Next=now+1;
#if TOGETHER_QA
        Serilog.Log.Information("[SummonBindQA] waiting for native {Type} #{Id}",type?.Name,entry.NetId);
#endif
        return true;
    }

    private static void RetrySummonRegistry(NetNode net)
    {
        if(!summonQueues.TryGetValue(net,out var q))return;
        long now=System.Environment.TickCount64;
        List<NetNode.MobRegistryEntry>? retry=null;
        lock(Sync)
        {
            if(q.Entries.Count==0 || q.Next>now)return;
            q.Next=now+85;
            foreach(var pair in q.Entries)
            {
                var p=pair.Value;
                if(now>p.Until+1500 || !net.IsAlive || net.LocalSeat!=p.Seat || net.MobLease(p.Seat.Owner)!=p.Lease ||
                   currentLevel?.boss is not {destroyed:false} boss || boss.__uid!=p.BossUid ||
                   !IsPacketGenerationCurrentLocked(p.Entry.Generation) || rosterFence.Absent(pair.Key) ||
                   IsFinalDeath(p.Entry.Generation,pair.Key) || IdToMob.ContainsKey(pair.Key))
                {
                    q.Entries.Remove(pair.Key);
                    continue;
                }
                (retry??=[]).Add(p.Entry);
            }
        }
        if(retry!=null)ApplyRegistry(retry);
    }
}
