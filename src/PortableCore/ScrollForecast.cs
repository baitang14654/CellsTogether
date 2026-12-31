namespace DeadCellsMultiplayerMod;

// v35 Inventory.getMainTier(false) compares scroll counters without gear,
// with ties resolved B > T > S. ColorlessUp follows that result. A preview
// must move the old bonus before predicting max life or the selected tier.
internal readonly record struct ScrollForecast(PersonalTierSnapshot Tokens,PersonalTierSnapshot Shown,int Adaptive)
{
    internal static char Primary(PersonalTierSnapshot s)=>
        s.Brutality>=s.Survival && s.Brutality>=s.Tactics?'B':s.Tactics>=s.Survival?'T':'S';

    internal static int Value(PersonalTierSnapshot tiers,char color)=>color switch
    {
        'B'=>tiers.Brutality,'T'=>tiers.Tactics,'S'=>tiers.Survival,_=>0
    };

    internal PersonalTierSnapshot? After(char color)
    {
        if(color is not ('B' or 'T' or 'S') || Adaptive<0 || Tokens.Increase(color) is not {} next)return null;
        char before=Primary(Tokens),after=Primary(next);
        int moved=Adaptive;
        int Result(int value,char slot)=>value+(color==slot?1:0)+(slot==after?moved:0)-(slot==before?moved:0);
        var displayed=new PersonalTierSnapshot(Result(Shown.Brutality,'B'),Result(Shown.Tactics,'T'),Result(Shown.Survival,'S'));
        return displayed.Brutality>=next.Brutality && displayed.Tactics>=next.Tactics && displayed.Survival>=next.Survival
            ? displayed:null;
    }
}
