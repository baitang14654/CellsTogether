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
    private readonly PlayerLabelBounds[] occupied = new PlayerLabelBounds[PartyLimits.MaxPlayers];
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

        // After a door the same live hero can arrive in a new managed wrapper.
        // Move the key too, so retiring the previous wrapper leaves the name intact.
        if (!_labels.TryGetValue(entity, out var existing))
        {
            dc.Entity? previous = null;
            foreach (var owner in _labels.Keys)
            {
                if (!ModEntry.SameNativeProxy(owner, entity)) continue;
                previous = owner;
                break;
            }
            if (previous != null && _labels.Remove(previous, out existing))
                _labels.Add(entity, existing);
        }

        if (existing != null)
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
        double ZoomX,double ZoomY,double CameraX,double CameraY,DisplayStamp Stage);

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
            camera.scaleX,camera.scaleY,camera.x,camera.y,stage);
    }

    // v35 #2147, #4552. The local jump/head prompt is a separate UI flow.
    // Its position and size depend on the key binding, animation and zoom.
    // Reuse the projection points and read its finished layout once per frame.
    private PlayerLabelBounds? TutorialBounds(in Projection view)
    {
        if(ModEntry.me is not {destroyed:false,tutoTip:{destroyed:false,visible:true,
            root:{visible:true,parent:not null},f:{visible:true,alpha:>.05,parent:not null} flow} tip} hero ||
            !ModEntry.SameNativeProxy(hero,tip.e) || !ModEntry.SameNativeProxy(view.Level,tip.level) ||
            origin is not {} a || end is not {} b)return null;
        double width=flow.calculatedWidth,height=flow.calculatedHeight;
        if(!(width>0 && height>0))return null;
        a.x=a.y=0;
        b.x=width;b.y=height;
        flow.localToGlobal(a);
        flow.localToGlobal(b);
        if(!(b.x>a.x && b.y>a.y))return null;
        double x=view.Stage.Left+view.CameraX,y=view.Stage.Top+view.CameraY;
        return new((a.x-x)/view.ZoomX,(a.y-y)/view.ZoomY,
            (b.x-x)/view.ZoomX,(b.y-y)/view.ZoomY);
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
        // Labels live on the sharp HUD layer above the world blur. Keep their
        // anchors, but don't paint player names across the attribute choices.
        bool showNames=ModEntry.Instance?.ScrollDialogOpen!=true;
        var prompt=showNames && view is {} active ? TutorialBounds(active) : null;
        // v35 #10044 / #931. A focused scroll can have its pickup panel
        // immediately above the jump key. Its tooltip survives hide (#932).
        bool panelAbove=prompt.HasValue && view is {} local &&
            ModEntry.me?.focused is {destroyed:false,largeTip:{destroyed:false,visible:true}} focus &&
            ModEntry.SameNativeProxy(focus._level,local.Level);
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
            bool visible=showNames && spr.visible && spr.alpha>0.05 && spr.parent!=null &&
                (view is {} scene?ModEntry.SameNativeProxy(entity._level,scene.Level):!state.OnHud);
            state.Show(visible);
            if(!visible)continue;

            var earlier=occupied.AsSpan(0,count);
            var rect=view is {} screen?Project(spr,state,screen,earlier,prompt,panelAbove):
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
        in Projection view,ReadOnlySpan<PlayerLabelBounds> earlier,PlayerLabelBounds? prompt,bool panelAbove)
    {
        state.Bind(view.Hud);
        var (width,height)=state.Measure(view.Density);
        // Use the sprite that is riding the platform, not a delayed network
        // position. Only clearance depends on its animation or scale.
        double x=spr.x,bottom=spr.y+LabelYOffset*Math.Clamp(Math.Abs(spr.scaleY),.5,2);
        var area=new PlayerLabelBounds(-view.CameraX/view.ZoomX,-view.CameraY/view.ZoomY,
            (view.Stage.Width-view.CameraX)/view.ZoomX,(view.Stage.Height-view.CameraY)/view.ZoomY);
        var bounds=PlayerLabelBounds.PlaceInView(x,bottom,width/view.ZoomX,height/view.ZoomY,earlier,area,prompt,panelAbove);
        double center=Math.Round((bounds.Left+bounds.Right)*.5*view.ZoomX+view.CameraX);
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
