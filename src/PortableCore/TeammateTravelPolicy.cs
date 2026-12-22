namespace DeadCellsMultiplayerMod;

internal enum TeammateTravelState
{
    Ready, Recovering, LocalBusy, LocalDown, PlayerGone, Stale, PeerDown, PeerBusy,
    NoAuthoritativeMap, PortalOnly, DoorUnavailable, PeerAirborne, TargetMoved, UnsafeArrival
}

internal static class TeammateTravelPolicy
{
    internal const int FreshPositionMs=3000;
    internal const int MaxVisualRosterAgeMs=11000;
    internal const int MaxManualTravelMs=16000;
    internal static bool PositionFresh(long age)=>age is >=0 and <=FreshPositionMs;

    internal static string Text(TeammateTravelState state)=>state switch
    {
        TeammateTravelState.Ready=>"可以传送",
        TeammateTravelState.Recovering=>"世界恢复中",
        TeammateTravelState.LocalBusy=>"先结束剧情或选择",
        TeammateTravelState.LocalDown=>"倒地时不能传送",
        TeammateTravelState.PlayerGone=>"队友已离开",
        TeammateTravelState.Stale=>"队友位置未更新",
        TeammateTravelState.PeerDown=>"队友已倒地",
        TeammateTravelState.PeerBusy=>"队友加载或暂停中",
        TeammateTravelState.NoAuthoritativeMap=>"没有可用地图，请跟随房主",
        TeammateTravelState.PortalOnly=>"请使用裂隙入口",
        TeammateTravelState.DoorUnavailable=>"没有可用的房门",
        TeammateTravelState.PeerAirborne=>"等队友站稳",
        TeammateTravelState.TargetMoved=>"队友已换区，请重新选择",
        TeammateTravelState.UnsafeArrival=>"附近没有安全落点",
        _=>"暂不可用"
    };

    internal static bool IsSameDestination(string map,int branch,string? selectedMap,int selectedBranch)=>
        branch==selectedBranch && string.Equals(map,selectedMap,StringComparison.Ordinal);

    // -1 means the manual action doesn't need a local sub-room door.
    // 0 means return to main; otherwise stay within this native parent.
    internal static int RequiredDoorBranch(bool sameMap,int localBranch,int targetBranch)=>
        sameMap
            ? localBranch==targetBranch?-1:localBranch!=0?0:targetBranch
            : localBranch!=0?0:-1;

    internal static ReadOnlySpan<int> AdjacentOrder => [-1,1,-2,2,0];
    internal static bool InInterior(int x,int y,int width,int height)=>x>=1 && y>=2 && x<width-1 && y<height-2;
    internal static bool HasGroundAndHeadroom(int y,int floor,int ceiling)=>
        floor>=y && floor-y<=1 && ceiling<=y-1;
}
