using HaxeProxy.Runtime;
using ModCore.Utilities;
using Math=System.Math;

namespace DeadCellsMultiplayerMod.Core.Models;

/// <summary>A name and optional speech line anchored to a rendered hero.</summary>
internal sealed class GhostLabelState
{
    private readonly dc.h2d.Object root;
    private readonly dc.h2d.Graphics backing;
    private dc.ui.Text? speech;
    internal dc.ui.Text Label { get; }
    internal dc.h2d.Object Anchor { get; }
    internal bool OnHud { get; private set; }
    private string text="";
    private (double Width,double Height) measured;
    private bool needsLayout=true;
    private double lastDensity,lastScale,lastSpeechScale;

    internal GhostLabelState(dc.h2d.Object parent,string value)
    {
        Anchor=parent;
        root=new dc.h2d.Object(parent);
        try
        {
            backing=new dc.h2d.Graphics(root);
            Label=MakeLabel(0xE0F3FF);
            UpdateText(value);
        }
        catch
        {
            root.remove();
            throw;
        }
    }

    private dc.ui.Text MakeLabel(int color)
    {
        var label=dc.Assets.Class.makeText("".AsHaxeString(),color,true,root);
        label.textColor=color;
        label.highResFont=true;
        label.onResize();
        return label;
    }

    internal void Bind(dc.h2d.Object hud)
    {
        if(OnHud && ModEntry.SameNativeProxy(hud,root.parent))return;
        hud.addChild(root);
        OnHud=true;
        needsLayout=true;
    }

    internal void Show(bool visible)
    {
        if(root.visible!=visible)root.visible=visible;
    }
    internal bool IsAttached=>root.parent!=null && Label.parent!=null;

    internal void UpdateText(string value)
    {
        if(value==text)return;
        int separator=value.LastIndexOf('\n');
        Label.set_text(value[(separator+1)..].AsHaxeString());
        if(separator>0)
        {
            speech??=MakeLabel(0xFFE5AC);
            speech.set_text(value[..separator].Replace('\n',' ').AsHaxeString());
        }
        else if(speech!=null)
        {
            speech.remove();
            speech=null;
        }
        text=value;
        needsLayout=true;
    }

    internal (double Width,double Height) Measure(double density)
    {
        if(!needsLayout && lastDensity==density && Label.scaleY==lastScale &&
           (speech?.scaleY??0)==lastSpeechScale)return measured;
        double width=0,height=0;
        backing.clear();
        void AddLine(dc.ui.Text label,double limit)
        {
            double line=OnHud?Math.Round(20*density):12*density;
            double h=HudLayout.Fit(label,limit*density,line);
            double w=label.textWidth*Math.Abs(label.scaleX);
            double pad=OnHud?Math.Ceiling(3*density):2.5;
            double inset=OnHud?Math.Ceiling(density):0;
            label.x=OnHud?-Math.Round(w*.5):-w*.5;
            label.y=height+inset;
            // No extra filtering when a glyph texel already maps to one pixel.
            label.smooth=!OnHud || Math.Abs(label.scaleY-1)>.001;
            double half=OnHud?Math.Ceiling(w*.5)+pad:w*.5+pad;
            double box=OnHud?Math.Ceiling(h-.001)+2*inset:h;
            int ink=0x081320;
            double alpha=.8;
            backing.beginFill(Ref<int>.From(ref ink),Ref<double>.From(ref alpha));
            backing.drawRect(-half,height,2*half,box);
            backing.endFill();
            width=Math.Max(width,2*half);
            height+=box+(OnHud?Math.Ceiling(density):1);
        }
        if(speech!=null)AddLine(speech,OnHud?310:179);
        AddLine(Label,OnHud?260:108);
        lastScale=Label.scaleY;
        lastSpeechScale=speech?.scaleY??0;
        lastDensity=density;
        needsLayout=false;
        return measured=(width,height);
    }

    internal void Place(double sign,double top)
    {
        if(root.scaleX!=sign)root.scaleX=sign;
        root.y=top;
    }

    internal void PlaceOnHud(double x,double y,double sx,double sy)
    {
        if(root.x==x && root.y==y && root.scaleX==sx && root.scaleY==sy)return;
        root.x=x;root.y=y;
        root.scaleX=sx;root.scaleY=sy;
        root.posChanged=true;
    }

    internal void Remove()
    {
        try{root.remove();}catch{ /* Native sprite already destroyed. */ }
    }
}
