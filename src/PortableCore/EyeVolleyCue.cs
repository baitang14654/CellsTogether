namespace DeadCellsMultiplayerMod;

// #7546 sets these four native count pairs, but only on the seat which
// performs bossLevelUp. #29076 always schedules twenty mega rounds.
internal static class EyeVolleyCue
{
    internal const string Ring="@oldexec:spikesShoot", Mega="@oldexec:megaSpikesShoot";
    internal const string Step="@beholder:megaStep", RingStep="@beholder:ringStep", Close="@beholder:volleyCancel";
    internal const int MegaRounds=20;
    private const int RingTag=0x26000000,MegaTag=0x27000000;

    internal static int Start(string skill,int phase,int spokes,int rounds)
    {
        int tag=skill switch {Ring=>RingTag,Mega=>MegaTag,_=>0};
        if(tag==0 || phase is <1 or >7 ||
           (spokes,rounds) is not ((4,1) or (4,2) or (5,3) or (6,4)))return 0;
        return tag | phase<<16 | spokes<<8 | rounds;
    }

    internal static bool ReadStart(string skill,int? key,out int phase,out int spokes,out int rounds)
    {
        int raw=key.GetValueOrDefault();
        phase=(raw>>16)&255;
        spokes=(raw>>8)&255;
        rounds=raw&255;
        return raw>0 && Start(skill,phase,spokes,rounds)==raw;
    }

    // The first ring is #29073 itself. Only its subsequent #7517 timers
    // have a separate receipt, carrying the real launch origin in x/y.
    internal static int NextRing(long opened,int remaining) =>
        opened>0 && remaining is >=1 and <=3 ? 0x28000000 | ((int)opened&0x1fffff)<<3 | remaining : 0;

    internal static bool ReadRing(int? key,long opened,long previous,long seq,int expected,out int remaining)
    {
        int raw=key.GetValueOrDefault();
        remaining=raw&7;
        return raw>0 && previous>=opened && seq>previous && expected is >=1 and <=3 &&
               remaining<=expected && raw==NextRing(opened,remaining);
    }

    // A newer coalesced phase snapshot may arrive during a reliable
    // volley. Only events bound to the open cast may lead that snapshot.
    internal static bool Continues(bool mega,long opened,long previous,int expected,
        string wire,int? key,long seq)
    {
        if(expected<=0)return false;
        if(wire==Close)return CanClose(key,opened,previous,seq);
        return mega
            ? wire==Step && ReadPath(key,opened,previous,seq,expected,out _,out _,out _)
            : wire==RingStep && ReadRing(key,opened,previous,seq,expected,out _);
    }

    // A zero-charge v35 tentacle can execute inside prepare, so the
    // notification and encoded Wave follow the final shot in that order.
    // Only retain a snapshot for a single spawn of the current phase.
    internal static bool BufferedWave(bool rush,int phase,int left,long last,
        string wire,int? data,long seq)
    {
        if(!rush || left!=0 || phase is <1 or >7 || ArenaImpactCue.Shield(phase,true) ||
           last<=0 || seq<=last || seq>int.MaxValue || seq-last>2 ||
           wire!=ArenaImpactCue.Wave || data is not >0)return false;
        return data==ArenaImpactCue.Encode(ArenaImpactCue.Wave,true,true,phase,1);
    }

    internal static bool CanClose(int? key,long opened,long previous,long seq) =>
        key is >0 && key==opened && previous>=opened && seq>previous;

    // #7531 PCs 515..529 sends integer CPoint cells multiplied by 24.
    // The final round has no dash and instead restores the viewport.
    internal static int Path(long opened,int remaining,int cx,int cy)
    {
        if(opened<=0 || remaining is <1 or >MegaRounds ||
           (remaining==1 ? cx!=0 || cy!=0 : cx is <=0 or >=1024 || cy is <=0 or >=1024))return 0;
        return (1<<30) | ((int)(opened&31)<<25) | remaining<<20 | cx<<10 | cy;
    }

    internal static bool ReadPath(int? key,long opened,long previous,long seq,int expected,
        out int remaining,out int cx,out int cy)
    {
        int raw=key.GetValueOrDefault();
        cx=(raw>>10)&1023;
        cy=raw&1023;
        remaining=(raw>>20)&31;
        return raw>0 && previous>=opened && seq>previous && expected is >0 and <=MegaRounds &&
               remaining<=expected && raw==Path(opened,remaining,cx,cy);
    }
}
