namespace DeadCellsMultiplayerMod;

// All rectangles are measured in the scene's coordinate system. A window
// and its backing scene can use different units on high-DPI displays.
internal readonly record struct ViewportLayout(double Width,double Height)
{
    // Main.onResize restricts each dimension independently and centres
    // the resulting stage. Black pixels outside the mask cannot host UI.
    internal static (int Size,int Origin) StageAxis(int scene,int window,int native)
    {
        if(scene<=0 || window<=0)return (0,0);
        if(native<=0 || native>=window)return (scene,0);
        int start=(window-native)/2;
        int origin=(int)((long)start*scene/window);
        int size=Math.Max(1,(int)((long)native*scene/window));
        return (size,origin);
    }

    internal const double MaxScale=3.2;
    internal double Scale => Math.Clamp(Math.Min(Width/1360.0,Height/790.0),.97,MaxScale);
    // The lobby reserves a row of four 172-unit character cards plus
    // the menu on the left. Keep the two clickable regions separate.
    internal double MenuScale => Math.Min(Math.Max(1,Width)/1450.0,
        Math.Clamp(Math.Min(Width/1630.0,Height/940.0),.78,MaxScale));
    internal double CaptionScale => Math.Clamp(740/Math.Max(1,Math.Min(Width*.60,Height)),1,1.22);
    internal double Edge => Math.Clamp(Math.Round(Height*.012),5,32);

    internal double Fit(double w,double h,double top=0,double factor=1)
    {
        double width=Math.Max(1,Width-2*Edge);
        double height=Math.Max(1,Height-Edge-Math.Max(Edge,top));
        return Math.Min(Scale*factor,Math.Min(width/Math.Max(1,w),height/Math.Max(1,h)));
    }

    internal readonly record struct Box(double X,double Y,double Scale);
    internal Box DockRight(double w,double h,double top,double factor=1)
    {
        double y=Math.Clamp(top,Edge,Math.Max(Edge,Height-Edge-1));
        double scale=Fit(w,h,y,factor);
        return new(Width-Edge-w*scale,y,scale);
    }

    // Use the actual measured line box at the current font and pixel scale.
    // Never multiply a native resolution change by a second font boost.
    internal static double TextFactor(double measuredW,double measuredH,double space,double line)
    {
        if(!(measuredH>0 && double.IsFinite(measuredH) && line>0 && double.IsFinite(line)))
            return 1;
        double height=line/measuredH;
        return measuredW>0 && double.IsFinite(measuredW) && space>0
            ? Math.Min(height,space/measuredW) : height;
    }
}
