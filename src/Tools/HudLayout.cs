using dc.h2d;
using Window=dc.hxd.Window;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

internal readonly record struct DisplayStamp(int Width,int Height,int WindowW,int WindowH,int Mode,int Fullscreen,int Left,int Top)
{
    internal bool Valid=>Width>0 && Height>0 && WindowW>0 && WindowH>0;
    internal ViewportLayout View=>new(Width,Height);

    internal static DisplayStamp Read(Scene? scene)
    {
        var w=scene?.window??Window.Class.getInstance();
        if(w==null)return default;
        int width=w.get_width(),height=w.get_height();
        var (sx,left)=ViewportLayout.StageAxis(scene?.width??width,width,dc.libs.Process.Class.CUSTOM_STAGE_WIDTH);
        var (sy,top)=ViewportLayout.StageAxis(scene?.height??height,height,dc.libs.Process.Class.CUSTOM_STAGE_HEIGHT);
        return new(sx,sy,width,height,w.window?.displayMode??-1,w.fullScreenMode,left,top);
    }
}

internal static class HudLayout
{
    // Native Text swaps bitmap fonts and their intrinsic scale on resize.
    // Measure first, then let the parent scale this design-space line once.
    internal static double Fit(dc.ui.Text t,double width,double line)
    {
        t.smooth=true;
        if(t.customScale<=0 || t.scaleX<=0 || t.scaleY<=0)
        {t.customScale=1;t.onResize();}
        // A live label may still report the previous bitmap on the first
        // frame after changing modes. Recheck it after the native refresh.
        for(int pass=0;pass<2;pass++)
        {
            double w=t.textWidth*Math.Abs(t.scaleX),h=t.textHeight*Math.Abs(t.scaleY);
            double factor=ViewportLayout.TextFactor(w,h,width,line);
            if(Math.Abs(factor-1)<=.001)break;
            t.customScale*=factor;
            t.onResize();
        }
        return t.textHeight*Math.Abs(t.scaleY);
    }

    internal static void CenterLine(dc.ui.Text text,double left,double top,double w,double h,double line,
        double inset=4,bool center=true)
    {
        double height=Fit(text,Math.Max(1,w-inset*2),Math.Min(line,h));
        double width=text.textWidth*Math.Abs(text.scaleX);
        text.x=left+(center?Math.Max(inset,(w-width)*.5):inset);
        text.y=top+(h-height)*.5;
    }

    // The receiver may be under a scaled HUD or pause root. Convert both
    // location and size so graphics and their interactive children agree.
    internal static dc.h2d.Object Place(dc.h2d.Object parent,double x,double y,double scale)
    {
        var stage=DisplayStamp.Read(parent.getScene());
        x+=stage.Left;y+=stage.Top;
        var pos=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null){x=x,y=y};
        var end=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null){x=x+scale*100,y=y+scale*100};
        parent.globalToLocal(pos);parent.globalToLocal(end);
        return new dc.h2d.Object(parent){x=pos.x,y=pos.y,
            scaleX=(end.x-pos.x)/100,scaleY=(end.y-pos.y)/100};
    }
}
