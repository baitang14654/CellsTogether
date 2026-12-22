namespace DeadCellsMultiplayerMod;

internal static class ReplicaPlacement
{
    internal static bool ShouldMove(double oldX,double oldY,double hostX,double hostY)
    {
        if (!double.IsFinite(oldX) || !double.IsFinite(oldY) || !double.IsFinite(hostX) || !double.IsFinite(hostY))
            return false;
        // Small offsets are harmless jitter and should converge through the native
        // on-screen interpolation, not force off-screen ground re-placement.
        return Math.Abs(hostX-oldX)>=48 || Math.Abs(hostY-oldY)>=42;
    }
}
