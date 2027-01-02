using System.Globalization;
namespace DeadCellsMultiplayerMod;

internal readonly record struct PlayerLabelBounds(double Left,double Top,double Right,double Bottom)
{
    // A group may stand on one tile. Lift the later label above any touching
    // one, then recheck the earlier lines. Up to eight players, no heap work.
    internal static PlayerLabelBounds Place(double x,double bottom,double width,double height,
        ReadOnlySpan<PlayerLabelBounds> earlier)
    {
        double left=x-width*.5, right=x+width*.5;
        for(int step=0;step<earlier.Length;step++)
        {
            double prior=bottom;
            foreach(var other in earlier)
            {
                if(right+4<=other.Left || left>=other.Right+4 ||
                    bottom<=other.Top-3 || bottom-height>=other.Bottom+3)continue;
                bottom=other.Top-3;
            }
            if(bottom==prior)break;
        }
        return new(left,bottom-height,right,bottom);
    }

    private bool Covers(PlayerLabelBounds? prompt,bool panelAbove) => prompt is {} p &&
        Right>p.Left-2 && Left<p.Right+2 && Top<p.Bottom+2 && (panelAbove || Bottom>p.Top-2);

    // Coordinates here are level units. Leave offscreen actors offscreen.
    // Normally keep the label centred. A full party at one door can exceed
    // the space above it, especially when players are speaking.
    internal static PlayerLabelBounds PlaceInView(double x,double bottom,double width,double height,
        ReadOnlySpan<PlayerLabelBounds> earlier,PlayerLabelBounds area,PlayerLabelBounds? prompt,bool panelAbove=false)
    {
        double half=width*.5,lo=area.Left+half,hi=area.Right-half;
        if(x<area.Left || x>area.Right || bottom<area.Top || bottom>area.Bottom || lo>hi)
            return Place(x,bottom,width,height,earlier);

        double center=Math.Clamp(x,lo,hi);
        var first=Place(center,bottom,width,height,earlier);
        if(first.Top>=area.Top)
        {
            if(!first.Covers(prompt,panelAbove))return first;
            // Keep names and speech on the player's own column when possible.
            if(!panelAbove && prompt is {} key)
            {
                var raised=Place(center,key.Top-3,width,height,earlier);
                if(raised.Top>=area.Top)return raised;
            }
        }

        // Try the nearest free column beside the native control or a name.
        // Recheck the previous rows after each horizontal shift.
        var best=first;
        double distance=double.PositiveInfinity;
        for(int i=prompt.HasValue?-1:0;i<earlier.Length;i++)
        {
            var other=i<0?prompt.GetValueOrDefault():earlier[i];
            for(int side=0;side<2;side++)
            {
                double next=side==0?other.Right+4+half:other.Left-4-half;
                if(next<lo || next>hi || Math.Abs(next-x)>=distance)continue;
                var candidate=Place(next,bottom,width,height,earlier);
                if(candidate.Top<area.Top || candidate.Covers(prompt,panelAbove))continue;
                best=candidate;
                distance=Math.Abs(next-x);
            }
        }
        if(prompt is {} p && best.Covers(p,false))
            return Place(center,p.Top-3,width,height,earlier);
        return best;
    }

    // The full message stays in history. Keep an emoji or a composed
    // character intact when shortening a bubble over a moving character.
    internal static string Preview(string message)
    {
        const int budget=34;
        var elements=StringInfo.GetTextElementEnumerator(message);
        int used=0;
        while(elements.MoveNext())
        {
            int i=elements.ElementIndex;
            used+=message[i]<128?1:2;
            if(used>budget)return message[..i]+"…";
        }
        return message;
    }
}
