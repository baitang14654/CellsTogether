namespace DeadCellsMultiplayerMod;

// MOBDRAW distinguishes native simulation range from actual screen
// visibility. Both are per player, never last-writer-wins across clients.
internal readonly record struct MobAudience(int Following=0,int Watching=0)
{
    internal bool Any => Following!=0;
    internal bool InView => Watching!=0;

    internal MobAudience With(int peer,bool follows,bool onScreen)
    {
        if(peer is <1 or >PartyLimits.MaxPlayers)return this;
        int bit=1<<peer;
        return new(follows?Following|bit:Following&~bit,
            follows && onScreen?Watching|bit:Watching&~bit);
    }

    internal bool RefreshesMovement(bool nearPlayer,bool engaged) =>
        InView || nearPlayer || engaged;
}
