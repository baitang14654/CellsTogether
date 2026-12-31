using dc;
using dc.en;
using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static (Queen Boss,int Target,int Dir)? queenReplay;

    private static void PlayQueenGrab(Queen boss,int peer,int dir,long seq,Action play)
    {
        var old=queenReplay;
        queenReplay=(boss,peer,dir);
        try { play(); }
        finally { queenReplay=old; }
        ModEntry.Instance?.QueenCommitted(boss,ApiTryGetSyncId(boss),peer,seq,false);
    }

    // v35 #29902 reads nemesisTarget, including on bystanders standing in
    // the very same box. Only the named player's Hero can enter that branch.
    private static void ExecuteQueenGrab(NetNode n,Queen boss,Entity? target,Action play)
    {
        var previous=boss.nemesisTarget;
        if(!n.DrivesCombat)
        {
            target=null;
            if(queenReplay is {} cast && IsSameNativeEntity(cast.Boss,boss))
            {
                if(cast.Dir is -1 or 1)boss.dir=cast.Dir;
                if(cast.Target==n.id && ModEntry.me is {destroyed:false,life:>0} mine &&
                    !ModEntry.IsEntityDownedForCombat(mine) && SameNativeMobLevel(mine._level,boss._level))
                    target=mine;
            }
        }
        if(TryGetHybridHeroProbeGhost(target,out var ghost))target=ghost;
        boss.nemesisTarget=target;
        try { play(); }
        finally { boss.nemesisTarget=previous; }
    }
}
