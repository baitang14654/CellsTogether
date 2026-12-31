namespace DeadCellsMultiplayerMod;

// One body, one peer, one scope. The inbox can drain several updates before
// Boot.render. Protect just the first unseen group for one draw. Never build
// a playback queue, retime combat, or resurrect stale art after a long stall.
internal sealed class PeerPose
{
    internal const int HoldMs = 100;
    private CoopVisual latest;
    private CoopVisual? first;
    private string? shown;
    private long started;

    internal bool NeedsDraw => first.HasValue || latest.Group != shown;

    internal CoopVisual Push(CoopVisual image, long now)
    {
        latest = image;
        if (first is {} held && now - started < HoldMs)
        {
            // Keep advancing frames of this motion. Repeated packets cannot
            // extend the deadline of a group which has never been drawable.
            if (image.Group == held.Group) first = image;
        }
        else
        {
            first = image.Group == shown ? null : image;
            started = now;
        }
        return Select(now);
    }

    internal CoopVisual Select(long now)
    {
        if (first is {} held && now - started < HoldMs) return held;
        first = null;
        return latest;
    }

    internal void Presented(CoopVisual frame)
    {
        shown = frame.Group;
        if (first?.Group == shown) first = null;
    }
}
