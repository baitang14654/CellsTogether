namespace DeadCellsMultiplayerMod;

// Dooku.grab and Queen.grabHero are targeted once per charge. A missing
// owner at release is a miss. The next ordinary attack may choose again.
internal readonly record struct GrabWindup(int Actor, long Lease, int Floor, int Boss, double Start)
{
    internal int Resolve(long lease, int floor, int boss, double now, bool sameBody, bool eligible)
    {
        if(Actor is <1 or >PartyLimits.MaxPlayers || Lease<=0 || Floor<=0 || Boss<=0 ||
           !double.IsFinite(Start) || !double.IsFinite(now) || now<Start || now-Start>210 ||
           Lease!=lease || Floor!=floor || Boss!=boss || !sameBody || !eligible)
            return 0;
        return Actor;
    }
}
