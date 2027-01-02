namespace DeadCellsMultiplayerMod;

// Each tentacle has its own ordered component sequence. The crossing
// and closing events can only refer to this arm's exact @29121 opening.
internal static class EyeSweepCue
{
    internal const string Start="@oldcc:sweep",Cross="@beholder:sweepCross",Close="@beholder:sweepClose";

    internal static bool Live(long at,long now,double age) =>
        at>=0 && now>=at && now-at<14000 && age is >=0 and <720;

    internal static bool Accept(string wire,int? key,long open,long last,long seq,int peer,int owner,
        bool area,int dir,double x,double y,double floor,int begin,int left,int width)
    {
        if(open is <=0 or >int.MaxValue || key!=open || last<open || seq<=last || seq>int.MaxValue ||
           area || owner is <1 or >PartyLimits.MaxPlayers || peer!=owner || dir is not (-1 or 1) ||
           !EarlyArenaCue.SweepEdge(begin,left,width) || !double.IsFinite(x) ||
           !double.IsFinite(y) || !double.IsFinite(floor) || Math.Abs(y-floor)>24)return false;
        if(wire==Close)return x>=left*24.0 && x<=(left+width)*24.0;
        // #19689 PCs 217..235 face the opposite platform edge. Pixel
        // origins on the wire are rounded, including at a cell boundary.
        return wire==Cross && last==open && dir==(begin==left+1 ? 1 : -1) &&
            x>=begin*24.0-.1 && x<=(begin+1)*24.0+.1;
    }

    internal static double Speed(double native,int local,int level) =>
        local is >=1 and <=3 && level is >=1 and <=3 && local!=level ? native*level/local : native;
}
