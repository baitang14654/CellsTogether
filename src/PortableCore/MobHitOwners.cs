namespace DeadCellsMultiplayerMod;

// onDie can run inside a damage callback. Expose the provisional hitter
// until native resolution returns. A cancelled hit rolls back only its
// own write, never a nested debit, despawn or new map.
internal sealed class MobHitOwners
{
    internal readonly record struct Write(int Id,long Serial,int Prior,long PriorSerial);
    private readonly Dictionary<int,(int Peer,long Serial)> owners=new();
    private long next;

    internal Write Begin(int id,int remotePeer)
    {
        if(id<=0 || remotePeer<0)return default;
        owners.TryGetValue(id,out var prior);
        var mark=new Write(id,++next,prior.Peer,prior.Serial);
        owners[id]=(remotePeer,mark.Serial);
        return mark;
    }

    internal void Finish(Write mark,bool lostLife)
    {
        if(mark.Id<=0 || !owners.TryGetValue(mark.Id,out var active) || active.Serial!=mark.Serial)return;
        if(!lostLife && mark.PriorSerial!=0)owners[mark.Id]=(mark.Prior,mark.PriorSerial);
        else if(!lostLife || active.Peer==0)owners.Remove(mark.Id);
    }

    internal bool TryGetValue(int id,out int peer)
    {
        peer=owners.TryGetValue(id,out var current)?current.Peer:0;
        return peer>0;
    }

    internal int GetValueOrDefault(int id,int localPeer) =>
        TryGetValue(id,out var remote)?remote:localPeer;
    internal void Remove(int id)=>owners.Remove(id);
    internal void Clear()=>owners.Clear();
}
