using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly MarkerView?[] rescueMarkers = new MarkerView?[PartyLimits.Slots];
    private readonly long[] farDownSeen = new long[PartyLimits.Slots];
    private long nextRescueScan, nextRemoteRescueScan;

    private void ResetGuidance()
    {
        ClearRescueMarkers();
        Array.Clear(farDownSeen);
        for(int i=1;i<=PartyLimits.MaxPlayers;i++)MultiplayerUI.ShowPartyHint(i,PartyHint.Clear);
        nextRemoteRescueScan=0;
    }

    private void ClearRescueMarkers()
    {
        foreach (var marker in rescueMarkers) marker?.Close();
        Array.Clear(rescueMarkers);
        foreach (var cine in _remoteDownedCines.Values) cine.SetRescuePlateVisible(false);
        nextRescueScan=0;
    }

    private void TickDistantRescue(NetNode n,long now)
    {
        if(!FreeRoutes || now<nextRemoteRescueScan || _localFakeDead || LocalMenuOpen || typing ||
            !TravelReady || actorEpoch<=0 || !TryGetCurrentVisibilityContext(out var area,out var branch))return;
        nextRemoteRescueScan=now+250;
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
        {
            if(id==n.id || RecentCard(id,now) is not {Down:>0} card || farDownSeen[id]==card.Down ||
               card.Run!=personalRoomSeed || !locations.TryGetValue(id,out var loc) ||
               !TeammateTravelPolicy.PositionFresh(now-loc.Seen))continue;
            farDownSeen[id]=card.Down;
            if(loc.Map==area && loc.Branch==branch)continue;
            string where=loc.Map==area?"另一房间":TravelName(loc.Map);
            string line=$"P{id} 在{where}倒地  ·  " +
                RescueGuidance.Meet(TeammateTravelState.PeerDown,true,loc.Map==area,false);
            MultiplayerUI.ShowPartyHint(id,PartyHint.Rescue,line);
            history.Append(line);
#if TOGETHER_QA
            if(qaMeeting)qaMeetAlerts.Add((id,loc.Map,loc.Branch,card.Down,line));
            Logger.Information("[GuideQA] distant peer={Peer} map={Map} branch={Branch} from={Here}",id,loc.Map,loc.Branch,area);
#endif
        }
    }

    // Only the corpse, its team card and the verified combat seat together can
    // produce a pointer. Neither a party signal nor a location beacon is sufficient.
    private void UpdateRescuePointers(NetNode n,long now)
    {
        if (_localFakeDead || LocalMenuOpen || typing || wheel!=null || _remoteDowned.Count==0 ||
            actorEpoch<=0 || me is not {destroyed:false,life:>0} hero ||
            !TryGetHeroLogicalPixelPosition(hero,out double x,out double y))
        {
            if(nextRescueScan!=0)ClearRescueMarkers();
            return;
        }
        if(now<nextRescueScan)return;
        nextRescueScan=now+120;
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
        {
            var prior=rescueMarkers[id];
            if(id!=n.id && _remoteDowned.TryGetValue(id,out var body) &&
               RecentCard(id,now) is {Down:>0} card && RescueGroup(n,id) is {} group &&
               card.Run==group.World.Run && body.LevelId==group.World.Map &&
               (!TryGetRemoteLocationBranch(id,out var area,out var branch) ||
                area==body.LevelId && branch==group.World.Branch))
            {
                int cells=RescueGuidance.Cells(x,y,body.X,body.Y,ReviveUseDistancePx);
                if(cells>0)
                {
                    int cx=(int)Math.Floor(body.X/24), cy=(int)Math.Floor(body.Y/24);
                    if(prior is {} old && old.Signal.Room==actorEpoch && old.Signal.Seat==group.Epoch &&
                       old.Signal.X==cx && old.Signal.Y==cy && old.Down==card.Down && old.Distance==cells)continue;
                    prior?.Close();
                    rescueMarkers[id]=new(new(id,QuickSignal.Rescue,actorEpoch,group.Epoch,cx,cy,now),card.Down,cells);
                    continue;
                }
            }
            prior?.Close();
            rescueMarkers[id]=null;
        }
    }
}
