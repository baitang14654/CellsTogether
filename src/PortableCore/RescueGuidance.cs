namespace DeadCellsMultiplayerMod;

// Keep display thresholds and the actual payment rule on the same integer formula.
internal static class RescueGuidance
{
    // Rendering a *new* remote body while down requires a third, confirmed
    // living member in this room. Do not change the all-downed restart path.
    internal static bool SpectatorHasSurvivor(CombatSeat? group,int viewer,int victim,int watching,bool restart,
        TeamStatus? casualty,TeamStatus? survivor) =>
        !restart && viewer!=victim && viewer!=watching && victim!=watching &&
        group!=null && group.Contains(viewer) && group.Contains(victim) && group.Contains(watching) &&
        casualty is {Down:>0} fallen && fallen.Player==victim && fallen.Run==group.World.Run &&
        survivor is {Down:0} alive && alive.Player==watching && alive.Run==group.World.Run;

    // P1 can attest the remote group even when P1 is its network owner
    // without being in the branch. A guest can attest only its own group.
    internal static bool OtherBranch(NativeWorldWitness here, CombatSeat? seat, int local, int peer,
        string? area, int branch, long age)
    {
        if (local is < 1 or > PartyLimits.MaxPlayers || peer is < 1 or > PartyLimits.MaxPlayers || local == peer || !here.IsValid ||
            seat is not { Epoch: > 0 } || !seat.World.IsValid || seat.World.Run != here.Run ||
            area != here.Map || branch < 0 || branch == here.Branch || age is < 0 or > 3200)
            return false;
        return local == 1
            ? seat.Contains(peer) && !seat.Contains(local) && seat.World.Map == area && seat.World.Branch == branch
            : seat.Contains(local) && !seat.Contains(peer) && seat.World.SameGrid(here);
    }

    internal static string Nearby(int peer, int life, int maximum, bool pending)
    {
        if (pending) return "正在确认救援…";
        if (maximum < 2) return "生命上限不足，暂时无法救援";
        return TogetherRules.TryComputeBloodRevive(life,maximum,out int cost,out int left)
            ? $"救起 P{peer}  ·  消耗 {cost} 生命，剩余 {left}"
            : $"救起 P{peer}  ·  至少需 {cost+1} 生命，还差 {Math.Max(1,cost+1-life)}";
    }

    // Never point to an unconfirmed body or a coordinate on another map.
    // This is straight-line distance. The game has 24 pixels per tile.
    internal static int Cells(double x,double y,double targetX,double targetY,double range)
    {
        double dx=targetX-x,dy=targetY-y;
        double distance=Math.Sqrt(dx*dx+dy*dy);
        if(!double.IsFinite(distance) || distance<=range || distance>180000)return 0;
        return Math.Clamp((int)Math.Ceiling(distance/24),1,9999);
    }

    internal static string Meet(TeammateTravelState state,bool down,bool sub,bool compact)
    {
        if (state is TeammateTravelState.Recovering or TeammateTravelState.LocalDown or
            TeammateTravelState.PlayerGone or TeammateTravelState.Stale)
            return TeammateTravelPolicy.Text(state);
        if (down || state == TeammateTravelState.PeerDown)
            return compact ? "需同房救援" : sub ? "需进入队友所在房间才能救援"
                : "倒地队友无法直传，需在同一房间靠近救援";
        return state == TeammateTravelState.Ready
            ? (compact ? "可会合" : "按 Esc 选择队友传送会合")
            : TeammateTravelPolicy.Text(state);
    }
}
