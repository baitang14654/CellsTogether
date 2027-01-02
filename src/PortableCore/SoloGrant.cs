namespace DeadCellsMultiplayerMod;

// Ephemeral only. The durable SoloUse prevents a second rescue on the floor.
// A retransmission may recover the original approval on this live connection.
internal sealed record SoloGrant(object Session,int Player,long Lease,SoloUse Use,SoloRescue Ticket)
{
    internal bool Matches(object session,int player,long lease,SoloUse use,SoloRescue ticket) =>
        ReferenceEquals(Session,session) && player is >=2 and <=PartyLimits.MaxPlayers && player==Player &&
        lease>0 && lease==Lease && use==Use && ticket.Valid && ticket==Ticket;
}

internal sealed class SoloRequest(SoloGrant grant,long sentAt)
{
    internal SoloGrant Grant {get;}=grant;
    internal long SentAt {get;}=sentAt;
    internal bool Approved {get;private set;}
    internal bool Awaiting(long now)=>!Approved && now-SentAt<6000;

    internal bool Approve(SoloRescue ticket,long now)
    {
        if(!Awaiting(now) || ticket!=Grant.Ticket || !ticket.Valid)return false;
        Approved=true;
        return true;
    }

    // The six-second limit applies to receiving the reply. A timely reply
    // stays valid behind the pause screen while the original context survives.
    internal bool Wait(long now,bool menuOpen)=>Approved?menuOpen:Awaiting(now);
}
