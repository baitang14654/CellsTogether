namespace DeadCellsMultiplayerMod;

internal static class HostTargetPressure
{
    internal const long DamageWindowMs=9000;
    internal const double DamageHalfLifeMs=2500;
    internal const double NativeTilesPerPixel=1.0/24.0;
    internal const double KeepCurrentPoints=7;
    internal const int BossFocusSettleMs=3900;
    internal const int CommonAlternativeSettleMs=360;
    internal const int BossAlternativeSettleMs=510;

    internal static int AlternativeSettle(bool boss)=>boss?BossAlternativeSettleMs:CommonAlternativeSettleMs;
    internal static bool CanMatureAlternate(bool unlocked,long stableFor,bool boss)=>
        unlocked && stableFor>=AlternativeSettle(boss);
    internal static bool LeadsByUsefulMargin(double current,double alternative,bool boss)=>
        double.IsFinite(alternative) && (!double.IsFinite(current) || alternative-current >= (boss?4.5:6.0));
    internal static bool PreserveAttackAim(bool committed,bool eligible,bool sameArea)=>
        committed && eligible && sameArea;
    internal static bool CanAccrueChase(long delta)=>delta is >0 and <=750;

    internal static bool UsesFreshHitAwareness(double dx,double dy,double damage,int maxHp,long age)=>
        double.IsFinite(dx) && double.IsFinite(dy) && double.IsFinite(damage) &&
        damage>=Math.Max(1,maxHp)*0.06 && age is >=0 and <=2100 &&
        Math.Abs(dx)<=24*9 && Math.Abs(dy)<=24*2.0;

    internal static double Decay(double damage,long age)
    {
        if(!double.IsFinite(damage) || damage<=0 || age<0 || age>=DamageWindowMs)return 0;
        return damage*Math.Pow(.5,age/DamageHalfLifeMs);
    }

    internal static double ChaseAttraction(long chasedMs)
    {
        if(chasedMs<=4500)return 0;
        return 46*(1-Math.Exp(-(Math.Min(chasedMs,90000)-4500)/11500.0));
    }

    // A chosen alternate needs enough time to start one native action. Without a
    // short settling term, resetting pursuit age on the successful switch brings
    // the slightly closer previous player straight back before any attack starts.
    internal static double BossFocusSettle(long elapsed)=>elapsed is >=0 and <BossFocusSettleMs
        ? 22*(1-Math.Clamp((elapsed-2300)/1600.0,0,1)):0;

    // Higher wins: distance falls off gradually, threat uses actual normalized
    // hit points, and holding a boss's attention smoothly benefits alternatives.
    internal static double Score(double dx,double dy,double recentDamage,int maxHp,bool current,
        bool boss,bool hasAlternatives,long chasedMs)
    {
        if(!double.IsFinite(dx) || !double.IsFinite(dy))return double.NegativeInfinity;
        double tiles=Math.Sqrt(dx*dx+1.9*dy*dy)*NativeTilesPerPixel;
        double fraction=double.IsFinite(recentDamage)?Math.Clamp(recentDamage/Math.Max(1,maxHp),0,1):0;
        if(!boss)return 88/(1+tiles/9)+64*fraction/(.12+fraction)+(current?KeepCurrentPoints:0);

        // In an active arena a real ranged hit must compete with a contact
        // target. Boss max HP is much larger than a single weapon strike.
        return 42/(1+tiles/9)+52*fraction/(.032+fraction)+(current?3.5:0)+
            (!current && hasAlternatives ? .78*ChaseAttraction(chasedMs):0);
    }
}
