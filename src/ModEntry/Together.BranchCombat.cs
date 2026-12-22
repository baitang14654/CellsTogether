using dc.pr;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private bool TryGetAuthorityPeer(NetNode n,int id,out NativeWorldWitness world,out int x,out int y,bool requireReady=true)
    {
        world=default; x=y=0;
        if(_net!=n || !n.IsHost || id is <2 or >4 || n.CombatPlayerLease(id)==0 || !LobbySession._inActualRun ||
            IsRecoveryBarrierBlocking(n) || me?._level is not {destroyed:false} here ||
            !SameNativeProxy(here.game?.curLevel,here) || worldWitnessNet!=n ||
            !worldPeerWitnesses.TryGetValue(id,out var peer) || requireReady && !peer.Ready ||
            Environment.TickCount64-peer.At>(requireReady?2900:3800) || !locations.TryGetValue(id,out var loc) ||
            requireReady && !loc.Ready || Environment.TickCount64-loc.Seen>(requireReady?2400:3400) || loc.Map!=peer.World.Map ||
            loc.Branch!=peer.World.Branch || IsRemotePlayerDowned(id)) return false;
        var own=CurrentNativeWorld(here);
        // Host stores client location for proximity only. Its accepted level
        // fingerprint comes from the independently verified world-witness frame.
        if(!own.IsValid || !peer.World.IsValid || own.Run!=peer.World.Run)return false;
        world=peer.World; x=loc.X; y=loc.Y;
        return true;
    }

    private Level? FindAuthoritativeLevel(NativeWorldWitness peer,bool allowActive)
    {
        if(me?._level is not {destroyed:false} here || here.game is not {} game || !SameNativeProxy(game.curLevel,here))return null;
        if(allowActive && CurrentNativeWorld(here).SameGrid(peer))return here;
        var options=game.subLevels;
        for(int i=-1;i<(options?.length??0) && i<64;i++)
        {
            var candidate=i<0?RecoveryParent(here):options?.getDyn(i) as Level;
            if(candidate is {destroyed:false,entities:not null} found && !SameNativeProxy(found,here) &&
                SameNativeProxy(found.game,game) && CurrentNativeWorld(found).SameGrid(peer))return found;
        }
        return null;
    }

    internal bool TryGetHostResidentLevelByScope(NetNode n,int sender,string area,out Level level,
        out NativeWorldWitness world,out int px,out int py)
    {
        level=null!;
        world=default;
        px=py=0;
        if(!n.IsHost || string.IsNullOrEmpty(area))return false;
        if(!TryGetHostResidentCombatBranch(n,sender,out var resident,out var verified,out var x,out var y,
               requireReady:false,allowActive:true))return false;
        if(!CoopWorldScope.Matches(ScopeOf(verified),area))return false;
        level=resident;
        world=verified;
        px=x;
        py=y;
        return true;
    }

    internal bool TryGetHostResidentCombatBranch(NetNode n,int id,out Level level,
        out NativeWorldWitness world,out int x,out int y,bool requireReady=true,bool allowActive=false)
    {
        level=null!;
        if(!TryGetAuthorityPeer(n,id,out world,out x,out y,requireReady) ||
           FindAuthoritativeLevel(world,allowActive) is not {map:{} terrain} resident ||
           x<0 || y<0 || x>=terrain.wid || y>=terrain.hei)return false;
        level=resident;
        return true;
    }

    internal bool IsClientAwayFromHostInResidentBranch(NetNode n,NativeWorldWitness local) =>
        !n.IsHost && _net==n && local.IsValid && LobbySession._inActualRun &&
        MayMergeNativeWorld(n) && !IsRemoteKingTransitionActive && following==0 &&
        worldWitnessNet==n && worldPeerWitnesses.TryGetValue(1,out var host) &&
        Environment.TickCount64-host.At<=3000 && local.Run==host.World.Run &&
        (local.Map!=host.World.Map || local.Branch!=host.World.Branch);

    private void TickResidentBranchCombat(NetNode n,long now) => MobSync.TickHostResidentCombatBranches(this,n,now);
}
