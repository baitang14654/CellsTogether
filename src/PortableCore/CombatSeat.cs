using System.Globalization;
namespace DeadCellsMultiplayerMod;

// Only the room host assigns these. A seat applies to an exact native
// layout, including its side room and generation, never just a map name.
internal sealed record CombatSeat(NativeWorldWitness World, long Epoch, int Owner, int Mask)
{
    internal bool Contains(int id) => id is >=1 and <=PartyLimits.MaxPlayers && (Mask & (1<<id))!=0;
    internal int Count => System.Numerics.BitOperations.PopCount((uint)Mask);
    internal bool Delegated => Owner!=1;
    // Positive only on a host-confirmed, active free-route boss layout.
    // The host can be a follower here without giving up room authority.
    internal long Arena {get;init;}
    internal bool HostedArena=>Arena>0 && Contains(1) && Delegated;
    // A single native MOB registry follows the fighter. Map surveys and
    // world doors retain the floor's incumbent, even when P1 is watching.
    internal int MapDelegate {get;init;}
    internal int MapOwner=>HostedArena?1:MapDelegate>0?MapDelegate:Owner;
    internal bool MapDelegated=>MapOwner!=1;
    // A parked native side room is still on the host's HP ledger.
    // Only presentation can be handed to a player inside that room.
    internal int MotionOwner {get; init;}
    internal bool Accepts(int id,long epoch) => epoch==Epoch && Contains(id) &&
        (Delegated || MotionOwner==id && id>1);
    // A member can request a parry but cannot originate a shot or a skill.
    internal bool Accepts(int id,long epoch,ReadOnlySpan<char> body) =>
        Accepts(id,epoch) || (epoch==Epoch && MotionOwner>0 && Contains(id) &&
            body.StartsWith("CT1|parry|",StringComparison.Ordinal));
    internal static int ElectMotion(int mask,int incumbent,int unavailable)
    {
        if((mask&2)!=0 || (mask&~PartyLimits.GuestMask)!=0 || System.Numerics.BitOperations.PopCount((uint)mask)<2)return 0;
        int active=mask & ~unavailable;
        return Elect(active!=0?active:mask,incumbent,false);
    }
    internal string Encode(int menus=0) => FormattableString.Invariant(
        $"seat|{World.Run}|{World.Map}|{World.Seed}|{World.Branch}|{World.Generation}|{World.Layout:x16}|{Epoch}|{Owner}|{Mask}|{menus}") +
        (Arena>0 ? FormattableString.Invariant($"|0|{Arena}") +
            (MapDelegate==0?"":"|"+MapDelegate.ToString(CultureInfo.InvariantCulture)) :
            MotionOwner==0?"":"|"+MotionOwner.ToString(CultureInfo.InvariantCulture));

    internal static CombatSeat? Parse(string[] p,int local)
    {
        if(p.Length is not (11 or 12 or 13 or 14) || p[0]!="seat" || local is <2 or >PartyLimits.MaxPlayers ||
           !int.TryParse(p[1],out int run) || !int.TryParse(p[3],out int seed) ||
           !int.TryParse(p[4],out int branch) || !int.TryParse(p[5],out int gen) ||
           !ulong.TryParse(p[6],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out ulong layout) ||
           !long.TryParse(p[7],out long epoch) || epoch<=0 ||
           !int.TryParse(p[8],out int owner) || owner is <1 or >PartyLimits.MaxPlayers ||
           !int.TryParse(p[9],out int mask) || (mask & ~PartyLimits.MemberMask)!=0 ||
            !int.TryParse(p[10],out int menus) || (menus & ~mask)!=0)return null;
        var seat=new CombatSeat(new(run,p[2],seed,branch,gen,layout),epoch,owner,mask);
        if(!seat.World.IsValid || !seat.Contains(local) || seat.Delegated && !seat.Contains(owner))return null;
        if(p.Length>=13)
        {
            if(p[11]!="0" || !ArenaGate.Supported(seat.World) || !seat.Contains(owner) ||
               !long.TryParse(p[12],NumberStyles.None,CultureInfo.InvariantCulture,out long arena) || arena<=0)return null;
            int survey=0;
            if(p.Length==14 && (seat.Contains(1) ||
                !int.TryParse(p[13],NumberStyles.None,CultureInfo.InvariantCulture,out survey) ||
                survey<2 || survey==owner || !seat.Contains(survey)))return null;
            return seat with {Arena=arena,MapDelegate=survey};
        }
        if(seat.Delegated && seat.Contains(1))return null;
        if(p.Length==11)return seat;
        if(!int.TryParse(p[11],NumberStyles.None,CultureInfo.InvariantCulture,out int motion) ||
            owner!=1 || motion is <2 or >PartyLimits.MaxPlayers || ElectMotion(mask,motion,0)!=motion)return null;
        return seat with {MotionOwner=motion};
    }

    internal static int Elect(int mask,int incumbent,bool resident)
    {
        if(resident || (mask & 2)!=0)return 1;
        if(incumbent is >=2 and <=PartyLimits.MaxPlayers && (mask & (1<<incumbent))!=0)return incumbent;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)if((mask & (1<<id))!=0)return id;
        return 0;
    }
}
