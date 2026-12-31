namespace DeadCellsMultiplayerMod;

internal static class LiftMotion
{
    internal static bool Valid(double top,double bottom,double target,double platform,bool twoStops) =>
        double.IsFinite(top) && double.IsFinite(bottom) && top<bottom && target>=top && target<=bottom &&
        platform>=top-1 && platform<=bottom+1 && target%24==0 &&
        (!twoStops || target==top || target==bottom);

    // Native Elevator.fixedUpdate calls onArrival only when y != ty
    // and the car is <10 px from the stop. Snapping straight to ty
    // would skip closing the trip, including the landing cell and doors.
    internal static double? Correction(double here,double target,double platform,bool moving)
    {
        if(!double.IsFinite(here) || !double.IsFinite(target) || !double.IsFinite(platform) ||
           System.Math.Abs(platform-here)<=(moving?12:.5))return null;
        // The native car may cross the stop for one fixed tick (#8051).
        // An in-flight sample can arrive after our own onArrival. Never
        // reopen that trip, or drag a rider through the requested floor.
        double gap=target-here;
        if(System.Math.Abs(gap)<9)return null;
        int direction=System.Math.Sign(gap);
        return direction*(target-platform)>.5?platform:target-direction;
    }

    // At exact tile boundaries the feet belong to the tile above.
    internal static (int Cell,double Fraction) Height(double pixelY)
    {
        double tile=pixelY/24;
        int cell=(int)System.Math.Ceiling(tile)-1;
        return (cell,tile-cell);
    }
}
