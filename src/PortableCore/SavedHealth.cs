namespace DeadCellsMultiplayerMod;

// Store the factors that produced the serialized HP, independently of the
// current lobby. In free routes the host can save alone in a multiplayer run.
internal readonly record struct SavedHealth(int Party,double Ordinary,double Elite,double Boss)
{
    // Below one, distinct native maxima can round to the same saved HP.
    // Keep just the ambiguous originals, indexed by the game's persistent uid.
    public Dictionary<int,int>? Bases {get;init;}
    internal int Original(int uid,int maximum,double scale)
    {
        if(uid>0 && scale is >0 and <1 && Bases is {Count:<=4096} table &&
           table.TryGetValue(uid,out int value) && value>0 &&
           Math.Max(1,Math.Round(value*scale))==maximum)
            return value;
        return (int)Math.Clamp(Math.Round(maximum/scale),1,int.MaxValue);
    }

    // The current arena can have fewer participants than the saved floor.
    internal bool Valid=>Party is >=1 and <=PartyLimits.MaxPlayers && Ordinary is >=RoomHealth.Min and <=RoomHealth.Max &&
        ValidCombatFactor(Elite) && ValidCombatFactor(Boss);
    private static bool ValidCombatFactor(double value)=>value is >=RoomHealth.Min and <=RoomHealth.Max ||
        value is >RoomHealth.Max and <=RoomHealth.MaxAutomaticBoss && value%2==1;
    internal double Factor(LifeClass kind)=>kind switch
    {
        LifeClass.Elite=>Elite,LifeClass.Boss=>Boss,_=>Ordinary
    };

    internal static SavedHealth Capture(RoomHealth rules,int seats)
    {
        int count=Math.Clamp(seats,1,PartyLimits.MaxPlayers);
        return new(count,rules.Factor(LifeClass.Ordinary,count),
            rules.Factor(LifeClass.Elite,count),rules.Factor(LifeClass.Boss,count));
    }

    // Older room files recorded just the connected count. All three kinds
    // used the same party curve and local preference before protocol 35057.
    internal static SavedHealth Legacy(int players,double mobs,double bosses)
    {
        int count=Math.Clamp(players,1,4); // No legacy format supported more than four.
        double curve=RoomHealth.Automatic(LifeClass.Boss,count);
        double Scale(double x)=>x is >=RoomHealth.Min and <=RoomHealth.Max?x*curve:curve;
        return new(count,Scale(mobs),Scale(mobs),Scale(bosses));
    }
}
