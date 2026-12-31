namespace DeadCellsMultiplayerMod;

// A second click or a delayed UI callback must not spend the next ticket.
// Retries carry the original colour and are still subject to host validation.
internal sealed class HeldScrollRequest
{
    private long room,started,retryAt,unlockAt;
    internal int Ticket {get;private set;}
    internal char Color {get;private set;}
    internal bool Active=>Ticket>0;

    internal void Clear()
    {
        room=started=retryAt=unlockAt=0;
        Ticket=0;
        Color='-';
    }
    internal bool Begin(long epoch,int current,int presented,string kind,char selected,long now)
    {
        if(epoch<=0 || Active || now<unlockAt || current<=0 || current!=presented ||
           !DeferredScrollBook.Permitted(kind,selected))return false;
        Ticket=current;
        Color=selected;
        started=now;
        retryAt=now+700;
        room=epoch;
        return true;
    }
    internal bool Check(long epoch,int current,long now,out bool timedOut)
    {
        timedOut=false;
        if(!Active)return false;
        bool same=room==epoch && current==Ticket;
        if(same && now>=started && now-started<8000)return true;
        timedOut=same;
        Clear();
        unlockAt=now+420;
        return false;
    }
    internal bool Retry(long now)
    {
        if(!Active || now<retryAt || now-started>=8000)return false;
        retryAt=now+700;
        return true;
    }
}
