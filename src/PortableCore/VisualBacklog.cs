using Packet = (int Sender,long Lease,string Data,long Epoch,long Until);
namespace DeadCellsMultiplayerMod;

// CT1 shares a bounded FIFO between visual snapshots and gameplay commands.
// Under load, replace obsolete regular visuals in their newer position. Do
// not move a command relative to any other surviving message, or infer the
// lifetime of a reflected shot from an ordinary sprite.
internal sealed class VisualBacklog
{
    internal const int Threshold=192, Capacity=512, AudioCapacity=128;
    private int incoming;
    private bool unscanned,mayHaveSound;
    private long firstExpiry=long.MaxValue;

    private static bool Sound(Packet p)=>p.Until!=0 && p.Data.StartsWith("sfx|",StringComparison.Ordinal);

    // Pending packets can expire while the consumer is loading a level.
    // Rotate once only at capacity. Never reorder or evict a live command.
    private void Reclaim(Queue<Packet> queue,long now,bool allowSound)
    {
        if(firstExpiry>=now && (!allowSound || !mayHaveSound))return;
        if(firstExpiry<now)
        {
            firstExpiry=long.MaxValue;
            mayHaveSound=false;
            for(int n=queue.Count;n>0;n--)
            {
                var item=queue.Dequeue();
                if(item.Until!=0)
                {
                    if(item.Until<now)continue;
                    firstExpiry=Math.Min(firstExpiry,item.Until);
                    mayHaveSound|=Sound(item);
                }
                queue.Enqueue(item);
            }
        }
        if(!allowSound || !mayHaveSound || queue.Count<Capacity)return;
        bool removed=false;
        mayHaveSound=false;
        for(int n=queue.Count;n>0;n--)
        {
            var item=queue.Dequeue();
            if(Sound(item))
            {
                if(!removed){removed=true;continue;}
                mayHaveSound=true;
            }
            queue.Enqueue(item);
        }
    }

    internal bool Enqueue(Queue<Packet> queue,Packet packet,long now=0)
    {
        // ffask/ffhit have a TTL too. Only audio has the 128-packet limit.
        if(packet.Until!=0 && packet.Until<now)return false;
        bool sound=Sound(packet);
        if(sound && queue.Count>=AudioCapacity)return false;
        if(queue.Count==0){incoming=0;unscanned=mayHaveSound=false;firstExpiry=long.MaxValue;}
        // A few poses followed by hundreds of commands can still fill the
        // queue without hitting the periodic scan. Try once per dirty set.
        if(queue.Count>=Capacity && unscanned)
        {
            unscanned=false;
            incoming=0;
            Compact(queue);
        }
        bool visual=packet.Data.StartsWith("vis|",StringComparison.Ordinal);
        if(queue.Count>=Capacity)
        {
            bool terminal=visual && CoopVisual.Read(packet.Data.Split('|'),out var img) && img.Group.Length==0;
            Reclaim(queue,now,!visual || terminal);
            if(queue.Count>=Capacity)return false;
        }
        if(packet.Until!=0)firstExpiry=Math.Min(firstExpiry,packet.Until);
        mayHaveSound|=sound;
        unscanned|=visual;
        queue.Enqueue(packet);
        if(queue.Count<Threshold)
        {
            incoming=0;
            return true;
        }
        // Scan only an already backed-up inbox. Bound the work even if
        // the stream contains mostly unique devices or no duplicates.
        if(visual && ++incoming>=64)
        {
            unscanned=false;
            incoming=0;
            Compact(queue);
        }
        return true;
    }

    private readonly record struct Sprite(int Sender,long Lease,long Epoch,string Scope,int Author,int Id);

    private static void Compact(Queue<Packet> queue)
    {
        var pending=queue.ToArray();
        var seen=new HashSet<Sprite>();
        for(int i=pending.Length-1;i>=0;i--)
        {
            var item=pending[i];
            bool reflected=item.Data.StartsWith("rvis|",StringComparison.Ordinal);
            if(item.Until!=0 || (!reflected && !item.Data.StartsWith("vis|",StringComparison.Ordinal)))continue;
            var fields=item.Data.Split('|');
            if(!CoopVisual.Read(fields,out var image) || fields[1].Length==0 ||
               !int.TryParse(fields[2],out int author) || author is <1 or >PartyLimits.MaxPlayers ||
               item.Sender!=1 && item.Sender!=author)continue;
            var key=new Sprite(item.Sender,item.Lease,item.Epoch,fields[1],author,image.Id);
            // An empty group is a terminal event. Never merge across it,
            // including if the ID is reused while the consumer is stalled.
            if(reflected || image.Group.Length==0)seen.Remove(key);
            else if(!seen.Add(key))pending[i]=default;
        }
        queue.Clear();
        foreach(var item in pending)
            if(item.Data!=null)queue.Enqueue(item);
    }
}
