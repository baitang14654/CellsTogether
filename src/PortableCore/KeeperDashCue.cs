namespace DeadCellsMultiplayerMod;

internal static class KeeperDashCue
{
    // #21239 starts horizontal motion only while grounded. A later Y
    // snapshot must also describe this flat floor, never a jump or fall.
    internal static bool SameFloor(double ground,double y,double dy) =>
        double.IsFinite(ground) && ground>=24 && ground%24==0 && y==ground && dy==0;

    internal static bool Live(long seq,double frames,long age) =>
        seq>0 && frames is >=0 and <=180 && age is >=0 and <=3000;

    internal static bool Next(long seq,long next,string skill,double ground,double y) =>
        seq>0 && next>seq && skill is ("@oldprep:dash" or EarlyBossCue.Dash) &&
        SameFloor(ground,y,0);
}
