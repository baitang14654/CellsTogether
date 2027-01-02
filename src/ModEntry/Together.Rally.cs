using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private NetNode? rallyNet;
    private long nextLocalRally;
    private readonly (long Lease,long Until)[] nextPeerRally=new (long,long)[PartyLimits.Slots];
    private const int RallyCooldownMs=4200;

    private void ResetRallySessionIfNeeded(NetNode n)
    {
        if(rallyNet==n)return;
        ClearSignalMarkers();
        rallyNet=n;
        nextLocalRally=0;
        System.Array.Clear(nextPeerRally);
    }

    private static string? NearbyRoute(dc.pr.Level? level,int x,int y)
    {
        if(level is not {destroyed:false,isSubLevel:false,entities:{} list})return null;
        string? best=null;
        long closest=17;
        for(int i=0;i<list.length && i<6000;i++)
        {
            if(list.getDyn(i) is not dc.en.inter.Exit {destroyed:false} door ||
               door is dc.en.inter.exit.JumpDoor or dc.en.inter.exit.SideDoor or dc.en.inter.exit.FisherBarqueExit)continue;
            long dx=(long)door.cx-x,dy=(long)door.cy-y;
            if(dx is <-4 or >4 || dy is <-3 or >3 || dx*dx+dy*dy>=closest)continue;
            string destination=LevelExitSync.ResolveExitDestinationLevelId(door);
            if(!NativeWorldRecipe.Name(destination,64) || destination=="Challenge" ||
               !MapDisplayNames.ContainsKey(destination))continue;
            best=destination;
            closest=dx*dx+dy*dy;
        }
        return best;
    }

    private static string RouteLabel(string route)
    {
        var name=TravelName(route);
        return name.StartsWith("过渡·",StringComparison.Ordinal)?name[3..]:name;
    }

    private string? ValidateRoute(NetNode n,int sender,string suggested,string map,int branch)
    {
        if(!NativeWorldRecipe.Name(suggested,64) || !MapDisplayNames.ContainsKey(suggested) ||
           !TryGetAuthorityPeer(n,sender,out var world,out int x,out int y,false) ||
           world.Map!=map || world.Branch!=branch)return null;
        if(FindAuthoritativeLevel(world,true) is {} level)
            return NearbyRoute(level,x,y)==suggested?suggested:null;
        // An unloaded floor has no host entities to inspect. Limit its
        // display-only hint to a known edge. No transition is authorized.
        return FreeRoutes && assignments[sender] is {Delegated:true} seat && seat.World.SameGrid(world) &&
            FallbackNextLevelRoutes.TryGetValue(map,out var edges) && edges.Contains(suggested)?suggested:null;
    }

    // One deliberately optional rally notice; never opens a dialog on a
    // teammate's screen, changes anyone's position, or exposes new location data.
    private bool SendRallySignal(QuickSignal signal=QuickSignal.Gather)
    {
        if(_net is not {IsAlive:true,id:>0} n || !LobbySession._inActualRun || !n.HasRemote ||
            !TryGetCurrentVisibilityContext(out var map,out var branch))
        {MultiplayerUI.PushSystemMessage("目前没有可集合的队友。",4,1);return false;}
        if(IsRecoveryBarrierBlocking(n) || !MayMergeNativeWorld(n))
        {MultiplayerUI.PushSystemMessage("等世界恢复后再发集合信号。",4,1);return false;}
        ResetRallySessionIfNeeded(n);
        long now=Environment.TickCount64;
        if(now<nextLocalRally)return false;
        nextLocalRally=now+RallyCooldownMs;
        string? route=signal==QuickSignal.Gather && !_localFakeDead && me!=null ? NearbyRoute(me._level,me.cx,me.cy) : null;
        if(n.IsHost)
        {
            SendCurrentTravelLocation(n,map,branch);
            PublishRallySignal(n,n.id,map,branch,signal,route);
        }
        else
        {
            SendCurrentTravelLocation(n,map,branch);
            n.SendTogether(RallyWire.Request(signal,route));
        }
        return true;
    }

    private void PublishRallySignal(NetNode n,int player,string map,int branch,QuickSignal signal,string? route)
    {
        if(!n.IsHost || player is <1 or >PartyLimits.MaxPlayers || !NativeWorldRecipe.Name(map,64) || branch<0)return;
        n.SendTogether(RallyWire.Announce(player,map,branch,signal,route));
        ShowRallySignal(n,player,map,branch,signal,route);
    }

    private bool ReceiveRallySignal(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("rallyAsk" or "rally"))return false;
        if(!LobbySession._inActualRun || IsRecoveryBarrierBlocking(n))return true;
        ResetRallySessionIfNeeded(n);
        if(n.IsHost)
        {
            long now=Environment.TickCount64;
            long lease=n.CombatPlayerLease(sender);
            if(!RallyWire.ReadRequest(p,sender,lease,now,nextPeerRally,out var requested) ||
                IsKnownPeerWorldDivergent(n,sender) ||
                !locations.TryGetValue(sender,out var place) || now-place.Seen>2700 ||
               !SignalNames.MayRelay(place.Ready,RecentCard(sender,now),sender,personalRoomSeed))return true;
            nextPeerRally[sender]=(lease,now+RallyCooldownMs);
            var route=place.Ready && p.Length==3 && requested==QuickSignal.Gather?
                ValidateRoute(n,sender,p[2],place.Map,place.Branch):null;
            PublishRallySignal(n,sender,place.Map,place.Branch,requested,route);
            return true;
        }
        if(RallyWire.ReadAnnouncement(p,sender,out var signal,out int id,out int remoteBranch))
            ShowRallySignal(n,id,p[2],remoteBranch,signal,RallyWire.Route(p,signal,MapDisplayNames.ContainsKey));
        return true;
    }

    private void ShowRallySignal(NetNode n,int player,string map,int branch,QuickSignal signal,string? route)
    {
        string label;
        bool down=player==n.id?_localFakeDead:DownIndicator(player);
        bool rescueCall=signal.NeedsRescue(down);
        PartyHint hint=rescueCall?PartyHint.Rescue:PartyHint.None;
        if(player==n.id)label=$"已发出{signal.Label()}信号（{TravelName(map)}）";
        else
        {
            var name=n.TryGetRemoteUsername(player,out var raw)&&!string.IsNullOrWhiteSpace(raw)?
                TogetherRules.Clean(n.PartyLabel(player,raw),14):player==1?"房主":$"队友 {player}";
            // The latest accepted signal replaces the previous one even if
            // it comes from a different branch and cannot place a local arrow.
            ForgetSignal(player);
            string where=TravelName(map);
            if(me!=null && TryGetCurrentVisibilityContext(out var localMap,out int localBranch) &&
                localMap==map && localBranch==branch && locations.TryGetValue(player,out var place) &&
                place.Map==map && place.Branch==branch && Environment.TickCount64-place.Seen<1900)
            {
                MarkRally(n,player,signal,place,rescueCall);
                var dx=place.X-me.cx;
                var dy=place.Y-me.cy;
                string horizontal=dx<-4?"左":dx>4?"右":"";
                string vertical=dy<-3?"上":dy>3?"下":"";
                where+=horizontal.Length+vertical.Length==0?"，就在附近":$"，大致在你的{horizontal}{vertical}方";
            }
            label=$"{name} 发出{signal.Label()}信号（{where}）";
            if(FreeRoutes && (signal is QuickSignal.Gather or QuickSignal.Rescue) &&
               TryGetCurrentVisibilityContext(out var here,out int at) && (here!=map || at!=branch) &&
               locations.TryGetValue(player,out var known) && known.Map==map && known.Branch==branch)
            {
                var reason=TeammateAvailability(n,player,Environment.TickCount64,forMenu:true);
                hint=down || reason==TeammateTravelState.PeerDown ? PartyHint.Rescue : PartyHint.Travel;
                label+="  ·  "+RescueGuidance.Meet(reason,down,here==map,false);
#if TOGETHER_QA
                Logger.Information("[GuideQA] rally peer={Peer} map={Map} reason={Reason} down={Fallen}",player,map,reason,down);
#endif
            }
        }
        if(route!=null)label="建议前往"+RouteLabel(route)+"  ·  "+label;
        history.Append(label);
        if(hint==PartyHint.None)MultiplayerUI.PushSystemMessage(label,5.5,1);
        else MultiplayerUI.ShowPartyHint(player,hint,label);
#if TOGETHER_QA
        if(qaMeeting)qaMeetRallies.Add((player,map,branch,signal,label));
        Qa6412RallyNotice(n,player,map,branch,label);
#endif
    }
}
