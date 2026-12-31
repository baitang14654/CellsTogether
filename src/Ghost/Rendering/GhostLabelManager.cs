using DeadCellsMultiplayerMod.Core.Abstractions;
using DeadCellsMultiplayerMod.Core.Models;
using HaxeProxy.Runtime;
using Math=System.Math;
using Point=dc.h2d.col.Point;

namespace DeadCellsMultiplayerMod.Ghost.Rendering;

/// <summary>
/// Manages nickname labels for ghost entities.
/// </summary>
public sealed class GhostLabelManager : IGhostRenderer
{
    private readonly Dictionary<dc.Entity, GhostLabelState> _labels = new();
    private readonly List<dc.Entity> _staleLabels = new();
    private readonly IDisplayScaleProvider _scaleProvider;

    // Snapshot the most recently placed name/speech bounds in level coordinates.
    // Reproject with the current camera so a scrolling scene cannot leave a stale screen rect.
    private readonly PlayerLabelBounds[] occupied = new PlayerLabelBounds[4];
    private int occupiedCount;
    internal ReadOnlySpan<PlayerLabelBounds> Occupied=>occupied.AsSpan(0,occupiedCount);

#if TOGETHER_QA
    internal dc.ui.Text? QaName(dc.Entity actor) => _labels.GetValueOrDefault(actor)?.Label;
#endif

    private const double LabelYOffset = -59.0;

    public GhostLabelManager(IDisplayScaleProvider scaleProvider)
    {
        _scaleProvider = scaleProvider ?? throw new ArgumentNullException(nameof(scaleProvider));
    }

    public void SetLabel(dc.Entity entity, string? text)
    {
        if (entity == null) return;

        var normalizedText = NormalizeText(text);

        if (_labels.TryGetValue(entity, out var existing))
        {
            if (existing.IsAttached && ModEntry.SameNativeProxy(entity.spr,existing.Anchor))
            {
                existing.UpdateText(normalizedText);
                return;
            }

            existing.Remove();
            _labels.Remove(entity);
        }

        CreateLabel(entity, normalizedText);
    }

    // Measure text in framebuffer pixels, while the level scroller determines
    // the anchor and the HUD parent may itself be scaled or letterboxed.
    private Point? origin,end;
    private readonly record struct Projection(dc.pr.Level Level,dc.h2d.Object Hud,
        double Density,double Left,double Top,double UnitX,double UnitY,
        double ZoomX,double ZoomY,double CameraX,double CameraY);

    private Projection? ReadProjection()
    {
        if(ModEntry.me?._level is not {destroyed:false,scroller:{} camera} level ||
           !(camera.scaleX>0 && camera.scaleY>0) ||
           dc.ui.HUD.Class.ME?.root is not {} hud || hud.getScene() is not {} scene)return null;
        var stage=DisplayStamp.Read(scene);
        if(!stage.Valid)return null;
        origin??=new Point(Ref<double>.Null,Ref<double>.Null);
        end??=new Point(Ref<double>.Null,Ref<double>.Null);
        origin.x=stage.Left;origin.y=stage.Top;
        end.x=stage.Left+stage.Width;end.y=stage.Top+stage.Height;
        hud.globalToLocal(origin);hud.globalToLocal(end);
        double ux=(end.x-origin.x)/stage.Width,uy=(end.y-origin.y)/stage.Height;
        if(!(ux>0 && uy>0 && double.IsFinite(ux) && double.IsFinite(uy)))return null;
        return new(level,hud,stage.View.Scale,origin.x,origin.y,ux,uy,
            camera.scaleX,camera.scaleY,camera.x,camera.y);
    }

    internal void Clear()
    {
        foreach(var state in _labels.Values)state.Remove();
        _labels.Clear();
        _staleLabels.Clear();
        occupiedCount=0;
        origin=end=null;
    }

    public void UpdateLabels()
    {
        occupiedCount=0;
        if (_labels.Count == 0) return;

        var view=ReadProjection();
        double targetScale=view?.Density??_scaleProvider.GetNicknameScale();
        _staleLabels.Clear();
        int count=0;

        foreach (var pair in _labels)
        {
            var entity = pair.Key;
            var state = pair.Value;
            var label = state.Label;

            if (!IsValidLabel(entity, label) || !state.IsAttached || !ModEntry.SameNativeProxy(entity.spr,state.Anchor))
            {
                if (entity != null)
                    _staleLabels.Add(entity);
                continue;
            }

            var spr=entity.spr;
            bool visible=spr.visible && spr.alpha>0.05 && spr.parent!=null &&
                (view is {} scene?ModEntry.SameNativeProxy(entity._level,scene.Level):!state.OnHud);
            state.Show(visible);
            if(!visible)continue;

            var earlier=occupied.AsSpan(0,count);
            var rect=view is {} screen?Project(spr,state,screen,earlier):
                PositionLabel(entity,state,targetScale,earlier);
            if(count<occupied.Length)occupied[count++]=rect;
        }

        occupiedCount=count;
        CleanupStaleLabels();
    }

    public void CleanupStaleLabels()
    {
        if (_staleLabels.Count == 0) return;

        foreach (var entity in _staleLabels)
        {
            if(_labels.Remove(entity,out var stale))stale.Remove();
        }
    }

    private void CreateLabel(dc.Entity entity, string text)
    {
        GhostLabelState? state=null;
        try
        {
            state=new GhostLabelState(entity.spr,text);
            PositionLabel(entity,state,_scaleProvider.GetNicknameScale(),[]);
            _labels[entity]=state;
        }
        catch
        {
            state?.Remove();
        }
    }

    private static PlayerLabelBounds Project(dc.h2d.Object spr,GhostLabelState state,
        in Projection view,ReadOnlySpan<PlayerLabelBounds> earlier)
    {
        state.Bind(view.Hud);
        var (width,height)=state.Measure(view.Density);
        // Use the sprite that is riding the platform, not a delayed network
        // position. Only clearance depends on its animation or scale.
        double x=spr.x,bottom=spr.y+LabelYOffset*Math.Clamp(Math.Abs(spr.scaleY),.5,2);
        var bounds=PlayerLabelBounds.Place(x,bottom,width/view.ZoomX,height/view.ZoomY,earlier);
        double center=Math.Round(x*view.ZoomX+view.CameraX);
        double top=Math.Round(bounds.Top*view.ZoomY+view.CameraY);
        state.PlaceOnHud(view.Left+center*view.UnitX,view.Top+top*view.UnitY,view.UnitX,view.UnitY);
        return bounds;
    }

    // During construction the level may exist before the HUD is attached.
    private static PlayerLabelBounds PositionLabel(dc.Entity entity,GhostLabelState state,double density,
        ReadOnlySpan<PlayerLabelBounds> earlier)
    {
        var spr=entity.spr;
        var (width,height)=state.Measure(density);
        double sx=System.Math.Clamp(System.Math.Abs(spr.scaleX),.5,2);
        double sy=System.Math.Clamp(System.Math.Abs(spr.scaleY),.5,2);
        // The name is a child of the visible sprite. Its displayed position
        // may already follow a moving platform while network coordinates lag.
        double feet=spr.y;
        var result=PlayerLabelBounds.Place(spr.x,feet+LabelYOffset*sy,
            width*sx,height*sy,earlier);
        // Compensate only once for the parent sprite facing left. Each
        // line is centred on x=0, independent of the other line's width.
        state.Place(entity.dir<0?-1:1,(result.Top-feet)/sy);
        return result;
    }

    private static bool IsValidLabel(dc.Entity? entity, dc.ui.Text? label)
    {
        return entity != null &&
               !entity.destroyed && label != null &&
               entity.spr != null &&
               label.parent != null;
    }

    private static string NormalizeText(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? "Guest" : text;
    }
}
