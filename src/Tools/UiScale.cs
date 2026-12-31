namespace DeadCellsMultiplayerMod.Tools
{
    public static class UiScale
    {
        private static double s_lastGoodScale = 1;

        public static double GetResolutionScale()
        {
            var display=DisplayStamp.Read(null);
            if(display.Valid)s_lastGoodScale=display.View.MenuScale;
            return s_lastGoodScale;
        }
    }
}
