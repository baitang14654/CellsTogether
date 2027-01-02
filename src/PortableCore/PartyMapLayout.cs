namespace DeadCellsMultiplayerMod;

// All coordinates are local to MiniMap.mask. Native #3327 has already applied
// viewport translation, zoom, pixel scaling and full-screen panning to map.
internal readonly record struct PartyMapPoint(double X,double Y,int ArrowX=0,int ArrowY=0);

internal static class PartyMapLayout
{
    internal static bool CanShow(bool enabled,bool fullScreen,bool worldAtlas)=>
        !worldAtlas && (enabled || fullScreen);

    internal static bool Eligible(int local,int peer,bool inSeat,string map,int branch,
        string observedMap,int observedBranch,long age,int x,int y,int width,int height)=>
        local is >=1 and <=PartyLimits.MaxPlayers && peer is >=1 and <=PartyLimits.MaxPlayers && peer!=local && inSeat &&
        map.Length>0 && map==observedMap && branch==observedBranch &&
        TeammateTravelPolicy.PositionFresh(age) &&
        x>=0 && y>=0 && x<width && y<height;

    internal static int Color(int peer)=>peer switch {
        1=>0xFFD479, 2=>0x65EEEC, 3=>0xD7A2FF, 4=>0xA8EA72,
        5=>0xFF9BC6, 6=>0x8CBBFF, 7=>0xFFA069, 8=>0xE9F7FD, _=>0xB3B9C5 };

    // 3 × 5 pixel numerals work without colours or a font.
    internal static int Digit(int peer)=>peer switch {
        1=>0b010_110_010_010_111, 2=>0b111_001_111_100_111,
        3=>0b111_001_111_001_111, 4=>0b101_101_111_001_001,
        5=>0b111_100_111_001_111, 6=>0b111_100_111_101_111,
        7=>0b111_001_010_010_010, 8=>0b111_101_111_101_111, _=>0 };

    internal static double Unit(double height,bool fullScreen)=>
        Math.Clamp(Math.Round(height/(fullScreen?320.0:96.0)*2)*.5,1,3.5);

    // Keep the marker at the actual tile when possible. At the boundary the
    // ray, not the individual coordinate limits, determines the direction.
    internal static bool TryPlace(double px,double py,double w,double h,double unit,
        ReadOnlySpan<PartyMapPoint> previous,out PartyMapPoint result)
    {
        result=default;
        if(!double.IsFinite(px) || !double.IsFinite(py) || !double.IsFinite(w) ||
           !double.IsFinite(h) || !double.IsFinite(unit) || unit is <1 or >4 ||
           Math.Abs(px)>10000000 || Math.Abs(py)>10000000 || Math.Min(w,h)<22*unit)return false;
        double mx=w*.5,my=h*.5,dx=px-mx,dy=py-my,pad=9*unit;
        double u=Math.Abs(dx)/(mx-pad),v=Math.Abs(dy)/(my-pad);
        double ratio=Math.Max(1,Math.Max(u,v));
        int ax=0,ay=0;
        if(ratio>1)
        {
            if(u>v)ax=Math.Sign(dx);
            else ay=Math.Sign(dy);
        }
        double x=Math.Clamp(mx+dx/ratio,pad,w-pad),y=Math.Clamp(my+dy/ratio,pad,h-pad);
        // Multiple teammates can share a cell, including at an edge.
        // Check bounded alternatives along the edge before moving inward.
        double best=-1;
        ReadOnlySpan<int> offsets=[0,-1,1,-2,2,-3,3];
        int count=previous.Length==0?1:7;
        for(int i=0;i<count;i++)
        {
            for(int j=0;j<count;j++)
            {
                double ox=(ax!=0?offsets[i]:offsets[j])*11*unit;
                double oy=(ax!=0?offsets[j]:offsets[i])*11*unit;
                double cx=x+ox,cy=y+oy;
                if(cx<pad || cy<pad || cx>w-pad || cy>h-pad)continue;
                double score=double.MaxValue;
                foreach(var b in previous)
                    score=Math.Min(score,Math.Max(Math.Abs(cx-b.X),Math.Abs(cy-b.Y)));
                if(score<=best)continue;
                best=score;
                result=new(cx,cy,ax,ay);
                if(best>=10*unit)return true;
            }
        }
        if(best<0)result=new(x,y,ax,ay);
        return true;
    }
}
