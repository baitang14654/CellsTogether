using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class PendingJoinLanding(NetNode net,string room,int run,long end)
    {
        internal readonly NetNode Net=net;
        internal readonly string Room=room;
        internal readonly int Run=run;
        internal readonly long End=end;
        internal NativeWorldWitness Initial;
        internal NativeWorldWitness AttemptedWorld;
        internal string Travel="";
        internal long Next,RetryAt;
        internal int Loads;
    }

    private PendingJoinLanding? pendingJoinLanding;
    internal Action ArmHostRoomCatchup(NetNode net,string world,int run)
    {
        var end=Environment.TickCount64+55000;
        var landing=new PendingJoinLanding(net,world,run,end);
        pendingJoinLanding=landing;
        _continueCatchupUntilMs=end; // lets a legacy save build only a provisional entrance
        Logger.Information("[JoinLanding] Awaiting verified host world and own actor record for run={Run}",run);
        return () => ClearJoinLanding(landing);
    }

    private bool IsJoinPlacementPending(NetNode net)=>pendingJoinLanding is {} j && j.Net==net;
    private bool IsJoinPassage(NetNode n)=>pendingJoinLanding is {} j && j.Net==n && j.Travel.Length!=0 && j.Travel==travelNonce;

    private static bool TryGetSafeJoinCell(Level level,out (int X,int Y) cell)
    {
        cell=default;
        try
        {
            if(me is not {destroyed:false,life:>0} hero || !SameNativeProxy(hero._level,level) ||
               Math.Abs(hero.dy)>=.32 || hero.distToGroundCase()>1 ||
               !JoinReturnPoint.ValidCell(hero.cx,hero.cy) ||
               !IsNativeTeammateStand(level,hero.cx,hero.cy,null))return false;
            cell=(hero.cx,hero.cy);
            return true;
        }
        catch {return false;}
    }

    private static bool SafeJoinDestination(Level level,int x,int y)
    {
        try{return JoinReturnPoint.ValidCell(x,y) && IsNativeTeammateStand(level,x,y,null);}
        catch{return false;}
    }

    private void ClearJoinLanding(PendingJoinLanding j)
    {
        if(j!=pendingJoinLanding)return;
        if(IsJoinPassage(j.Net))FinishJoinPassage();
        pendingJoinLanding=null;
        _continueCatchupUntilMs=0;
    }

    private void FinishJoinPassage()
    {
        following=0;
        graphRequested=0;
        loadingMap="";
        savedMaps=null;
        expectedFollowSeed=null;
        nextBeacon=0;
        if(pendingJoinLanding is {} pending)pending.Travel="";
    }

    private void TickJoinLanding(NetNode n,long now)
    {
        if(pendingJoinLanding is not {} j)return;
        if(j.Net!=n || n.IsHost || NativeRoomFor(n)!=j.Room)
        {ClearJoinLanding(j);return;}
        if(now>=j.End)
        {
            ClearJoinLanding(j);
            Logger.Warning("[JoinLanding] Timed out. No unverified position applied");
            MultiplayerUI.PushSystemMessage("中途进入定位超时，未强制传送。可在安全时手动恢复。",6,1);
            return;
        }
        if(now<j.Next || me?._level is not {destroyed:false} level || !SameNativeProxy(level.game?.curLevel,level))return;
        j.Next=now+220;
        var local=CurrentNativeWorld(level);
        if(!local.IsValid || local.Run!=j.Run)return;
        if(!j.Initial.IsValid)j.Initial=local;

        if(IsRecoveryBarrierBlocking(n) || ManualRecoveryInProgress(n) || !TravelReady ||
           DoingLocalTravelBlockingAction() || passageFrames>0 || ResumingLevel ||
           !TryGetLiveHostFrame(n,out var live) || live.World.Run!=j.Run)return;
        bool same=local.SameGrid(live.World);
        if(same && IsJoinPassage(n)){FinishJoinPassage();return;}
        if(same && (!MayMergeNativeWorld(n) || following!=0))return;
        var known=personalNet==n && personalRoomWorld==j.Room && personalRoomSeed==j.Run && personalLookupFinished;
        var old=known?personalResumePoint:null;
        if(known && same && FreeArena(level))
        {
            if(n.LocalSeat is not {} seat || !seat.World.SameGrid(local) || now-lastSeatAt>3200)return;
            if(seat.Arena>0)
            {
                // Keep the native arrival. Only the explicit arena path may
                // take the hero inside a live field, even for a stored cell.
                ClearJoinLanding(j);
                return;
            }
        }
        var action=JoinLandingPolicy.Decide(false,local,j.Initial,live.World,true,true,known,old,
            same && old!=null && old.World.SameGrid(live.World) && SafeJoinDestination(level,old.X,old.Y),
            same && live.Cell is {} c && SafeJoinDestination(level,c.X,c.Y));
        switch(action)
        {
            case JoinLandingAction.Converge:
                if(local.SameBranch(live.World))
                    worldSyncHold=(n,"joining guest requires the exact host map instance",j.End+9000);
                if(following==0 && j.Loads<4)
                {
                    worldRecoveryTarget=live.World;
                    Follow(1,automatic:true);
                    j.Travel=travelNonce;
                    travelUntil=j.End;
                    Logger.Information("[JoinLanding] Waiting to enter current host world guest={Here} host={Host}",local.Summary(),live.World.Summary());
                }
                return;
            case JoinLandingAction.Keep:
                Logger.Information("[JoinLanding] Arrival kept native position in {World}; no verified own cell to move to",local.Summary());
                ClearJoinLanding(j);
                return;
            case JoinLandingAction.RestoreOwn:
            case JoinLandingAction.MeetHost:
                var point=action==JoinLandingAction.RestoreOwn?(old!.X,old.Y):live.Cell!.Value;
                // Finalize before invoking native code. In case of a callback/exception, this
                // lease cannot accidentally run the relocation twice on later frames.
                ClearJoinLanding(j);
                if(me.cx!=point.Item1 || me.cy!=point.Item2)
                {
                    me.stopClimbing();
                    me.cancelVelocities();
                    me.setPosCase(point.Item1,point.Item2,null,null);
                    MarkDiveNetGuardAfterSpawnOrRoomChange();
                    SendCurrentRoomTarget(force:true);
                }
#if TOGETHER_QA
                Qa653Landed(action,me.cx,me.cy);
#endif
                Logger.Information("[JoinLanding] {Decision} world={World} tile={X},{Y}",action,local.Summary(),point.Item1,point.Item2);
                break;
        }
    }
}
