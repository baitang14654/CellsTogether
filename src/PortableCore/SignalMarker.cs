namespace DeadCellsMultiplayerMod;

internal readonly record struct SignalMarker(int Player,QuickSignal Signal,long Room,long Seat,int X,int Y,long Seen)
{
    internal const int Lifetime=5700;
    internal bool Visible(long room,CombatSeat? group,int local,long now)=>
        now>=Seen && now-Seen<Lifetime && room==Room && room>0 && group!=null &&
        group.Epoch==Seat && group.Contains(Player) && group.Contains(local) && Player!=local &&
        JoinReturnPoint.ValidCell(X,Y);

    internal static int Tint(QuickSignal signal)=>signal switch
    {
        QuickSignal.Rescue => 0x7FE0A1,
        QuickSignal.Danger => 0xFC826D,
        QuickSignal.Scroll => 0xC6A4FA,
        QuickSignal.Equipment => 0x80CDF7,
        _ => 0xF5D276
    };
}

// Pixel position in the HUD scene. The pointer, not the player's position,
// is clamped. Leave room for the boss target and the bottom health bar.
internal readonly record struct SignalPlacement(double X,double Y,double Angle)
{
    internal static SignalPlacement? Fit(int width,int height,double scale,double x,double y,ReadOnlySpan<SignalPlacement> others,
        ReadOnlySpan<PlayerLabelBounds> labels=default)
    {
        if(width<320 || height<240 || !double.IsFinite(x) || !double.IsFinite(y) ||
           !double.IsFinite(scale) || scale is <.45 or >ViewportLayout.MaxScale ||
           width<120*scale || others.Length>2)return null;
        double left=60*scale, right=width-left;
        double top=height*.18+8*scale, bottom=height*.77, gap=33*scale;
        double cx=Math.Clamp(x,left,right), cy=Math.Clamp(y-23*scale,top,bottom);
        SignalPlacement? fallback=null;
        // Try the original stacking first. If names fill the impact point, move
        // above the entire stack before considering a position over the sprite.
        for(int attempt=0;attempt<=12;attempt++)
        {
            int shift=attempt%2==1?-(attempt+1)/2:attempt/2;
            double y1=cy+gap*shift;
            if(y1<top || y1>bottom)continue;
            bool intersects=false;
            foreach(var marker in others)
                if(Math.Abs(marker.X-cx)<103*scale && Math.Abs(marker.Y-y1)<gap-.01)
                {intersects=true;break;}
            if(intersects)continue;
            var spot=new SignalPlacement(cx,y1,Math.Atan2(y-y1,x-cx)-Math.PI*.5);
            foreach(var label in labels)
                if(cx+53*scale>label.Left && cx-53*scale<label.Right &&
                   y1+24*scale>label.Top && y1-24*scale<label.Bottom)
                {intersects=true;break;}
            if(!intersects && (shift<=0 || labels.IsEmpty))return spot;
            if(!intersects)fallback??=spot;
        }
        // At very small sizes all rows can be covered. Keep a valid pointer.
        return fallback ?? (labels.Length==0?null:Fit(width,height,scale,x,y,others));
    }
}
