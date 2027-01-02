namespace DeadCellsMultiplayerMod;

// Leave both the centred native tab title and the first row of gear free.
// Two teammates fit to the left of the title. A third fits by the actions.
internal readonly record struct PartyPanelLayout(double Margin, double Scale, double LeftWidth,
    double RightWidth, double CardWidth, double RightX)
{
    internal const int PerPage = 3;
    internal static int Pages(int peers) => Math.Max(1,(peers+PerPage-1)/PerPage);
    internal const double Height = 84;
    internal const double Gutter = 8;
    internal double Bottom => Margin + Height * Scale;
    internal double ActionsX => RightWidth - Gutter - CardWidth;
    internal static PartyPanelLayout Measure(double width, double height, int peers)
    {
        width = Math.Max(320, width);
        height = Math.Max(200, height);
        double edge = Math.Clamp(height * .008, 4, 14);
        // With a narrow game stage, reclaim the long travel button's
        // extra space before shrinking every label on the card.
        bool compact=width<920 && peers>1;
        double card = compact ? 302 : peers > 1 ? 356 : 550;
        double left = peers > 1 ? 2 * card + 3 * Gutter : card + 2 * Gutter;
        double right = peers > 2 ? left : card + 2 * Gutter;
        double scale = Math.Min(2.9, Math.Min((.448 * width - edge) / left,
            (Math.Min(height * (compact && width/height<1.68 ? .104 : .098), width * .063) - edge) / Height));
        return new(edge, scale, left, right, card, width - edge - right * scale);
    }
}
