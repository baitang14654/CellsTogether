using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    internal readonly record struct RushMail(RushDraft Draft,int Peer,long Lease);
    private readonly Queue<RushMail> rushMailbox=new();

    private void ReceiveRushDraft(string line,int? sender)
    {
        if(!RushDraft.TryRead(line,IsHost,out var draft))return;
        int peer=IsHost?sender??0:1;
        if(IsHost && peer is not (>=2 and <=PartyLimits.MaxPlayers))return;
        long lease=IsHost?CombatPlayerLease(peer):0;
        if(IsHost && lease<=0)return;
        // No native objects or menu actions on a transport thread.
        lock(rushMailbox)
        {
            if(rushMailbox.Count>=24)rushMailbox.Dequeue();
            rushMailbox.Enqueue(new(draft,peer,lease));
        }
    }

    internal bool PollRushDraft(out RushMail mail)
    {
        lock(rushMailbox)return rushMailbox.TryDequeue(out mail);
    }

    internal void SendRushDraft(RushDraft draft)
    {
        if(!IsAlive || draft.FromHost!=IsHost || !HasAnyConnection())return;
        if(draft.Step is 'G' or 'X')SendControlAndFlush(draft.Encode(),450);
        else SendRaw(draft.Encode());
    }
}
