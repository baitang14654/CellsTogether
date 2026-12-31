using System.Globalization;
namespace DeadCellsMultiplayerMod;

internal readonly record struct PlayerLabelBounds(double Left,double Top,double Right,double Bottom)
{
    // A group may stand on one tile. Lift the later label above any touching
    // one, then recheck the earlier lines. Up to four players, no heap work.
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
