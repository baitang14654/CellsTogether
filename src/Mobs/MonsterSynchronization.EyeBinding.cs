using dc.en;
using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Native #7547 rolls positions on each peer. A single Rush summon can
    // therefore be more than eight tiles away even before either actor moves.
    private sealed record EyeBirth(int Generation,int Parent,int Uid,nint Pointer,
        Dictionary<int,int> Siblings);

    private static Dictionary<int,BeholderTtcl>? EyeArms(Beholder parent)
    {
        if(parent._level?.entitiesByClass?.get(31357) is not dc.hl.types.ArrayObj list ||
           list.length is <0 or >64)return null;
        var arms=new Dictionary<int,BeholderTtcl>();
        for(int i=0;i<list.length;i++)
        {
            if(list.getDyn(i) is not BeholderTtcl {destroyed:false,life:>0} arm)continue;
            if(!arm.initDone || !IsSameNativeEntity(arm.bldr,parent) ||
               !arms.TryAdd(arm.__uid,arm))return null;
        }
        return arms;
    }

    private static EyeBirth? ObserveBirth(Beholder parent,Dictionary<int,BeholderTtcl> before)
    {
        if(EyeArms(parent) is not {} after || after.Count!=before.Count+1 ||
           !TryGetMobSyncId(parent,out int parentId))return null;
        var siblings=new Dictionary<int,int>();
        foreach(var (uid,old) in before)
        {
            if(!after.Remove(uid,out var arm) || !IsSameNativeEntity(old,arm) ||
               !TryGetMobSyncId(arm,out int id))return null;
            siblings.Add(uid,id);
        }
        var created=after.Values.Single();
        var pointer=TryGetNativeEntityPointer(created);
        return pointer==0 ? null : new(s_levelIdentityToken,parentId,created.__uid,pointer,siblings);
    }

    private static Mob? TryBindEyeBirthLocked(NetNode.MobStateSnapshot state,HashSet<Mob>? reserved)
    {
        int id=state.Index;
        if(state.Type!="BeholderTtcl|BeholderTtcl" || state.Life<=0 || state.MaxLife<=0 ||
           state.Generation!=s_levelIdentityToken || IsFinalDeath(state.Generation,id) ||
           !double.IsFinite(state.X) || !double.IsFinite(state.Y) ||
           IdToMob.ContainsKey(id) || clientAuthoritativeStateSeenSyncIds.Contains(id) ||
           currentLevel?.boss is not Beholder parent || rosterFence.Latest is not {} roster ||
           !arenaImpactBooks.TryGetValue(parent,out var book) || book.LastBirth is not {} birth ||
           book.Net!=LobbySession.NetRef || book.Net.DrivesCombat || !ImpactLive(parent,book.Net) ||
           !SameNativeMobLevel(book.Floor,currentLevel) || birth.Generation!=state.Generation ||
           !IdToMob.TryGetValue(birth.Parent,out var owner) || !IsSameNativeEntity(parent,owner) ||
           !ReplicaPartIdentity.SingleBirth(roster,birth.Parent,id,birth.Siblings.Values))return null;

        if(EyeArms(parent) is not {} live || !live.Remove(birth.Uid,out var created) ||
           TryGetNativeEntityPointer(created)!=birth.Pointer || live.Count!=birth.Siblings.Count)return null;
        foreach(var (uid,sibling) in birth.Siblings)
            if(!live.TryGetValue(uid,out var arm) || !IdToMob.TryGetValue(sibling,out var mapped) ||
               !IsSameNativeEntity(arm,mapped))return null;

        int index=FindTrackedMobIndexLocked(created);
        if(index<0 || trackedMobs[index] is not BeholderTtcl actor ||
           !IsSameNativeEntity(actor,created) || MobToId.ContainsKey(actor) ||
           reserved?.Contains(actor)==true || !IsStateRebindCandidateLocked(actor) ||
           !DoesMobMatchStateType(actor,state.Type) || !TryRebindTrackedMobSyncIdLocked(actor,id))return null;
        book.LastBirth=null;
#if TOGETHER_QA
        QaBoundEyeBirth(actor,birth,id,roster);
#endif
        return actor;
    }
}
