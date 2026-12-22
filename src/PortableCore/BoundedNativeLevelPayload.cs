namespace DeadCellsMultiplayerMod;

// Dictionary enumeration is not FIFO: after a removal, a new key can occupy
// its old slot. The order below is explicit and repeated writes refresh it.
internal sealed class BoundedNativeLevelPayload(int limit, string pinned)
{
    private readonly Dictionary<string, (string Body, LinkedListNode<string> Node)> _entries=new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order=new();

    internal bool ContainsKey(string key)=>_entries.ContainsKey(key);

    internal bool TryGetValue(string key,out string? body)
    {
        if(_entries.TryGetValue(key,out var item)){body=item.Body;return true;}
        body=null;
        return false;
    }

    internal IEnumerable<KeyValuePair<string,string>> Pairs
    {
        get
        {
            foreach(string key in _order)yield return new(key,_entries[key].Body);
        }
    }

    internal IEnumerable<string> Values=>Pairs.Select(x=>x.Value);

    internal void Set(string key,string body)
    {
        if(_entries.TryGetValue(key,out var prior))_order.Remove(prior.Node);
        _entries[key]=(body,_order.AddLast(key));
        while(_entries.Count>Math.Max(2,limit))
        {
            var oldest=_order.First!;
            if(oldest.Value==pinned)oldest=oldest.Next!;
            _entries.Remove(oldest.Value);
            _order.Remove(oldest);
        }
    }

    internal void Clear(){_entries.Clear();_order.Clear();}
}
