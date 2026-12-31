using DeadCellsMultiplayerMod.Core.Abstractions;

namespace DeadCellsMultiplayerMod.Core.Services;

/// <summary>Captions are in world coordinates, so camera zoom already
/// follows the screen. Give narrow windows a small readability boost.</summary>
public sealed class DisplayScaleProvider : IDisplayScaleProvider
{
    private DisplayStamp display;
    private double scale=1;

    public double GetNicknameScale()
    {
        try
        {
            var live=DisplayStamp.Read(null);
            if(live.Valid && live!=display)
            {
                display=live;
                scale=live.View.CaptionScale;
            }
        }
        catch { /* Keep the previous reading while the driver is switching. */ }
        return scale;
    }

    public void InvalidateCache()=>display=default;
}
