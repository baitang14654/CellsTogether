namespace DeadCellsMultiplayerMod;

internal partial class GameDataSync
{
    // The room tree determines generation order. A side passage can also have
    // another entrance linking two rooms which are NOT parent and child.
    // Keep the original order and both ids: map generation consumes the list
    // in order and Level.activateSubLevel uses the numeric link on arrival.
    internal readonly record struct SideDoorEdge(string From,string To,int Id,string? DoorId,int? Clue);

    internal sealed record SideDoorPlan(int NextId,IReadOnlyList<SideDoorEdge> Edges)
    {
        internal static bool TryBuild(IReadOnlyList<LevelGraphNodeSync> nodes,int nextId,
            out SideDoorPlan plan,out string reason)
        {
            plan=new(0,[]);
            reason="invalid side door graph";
            if(nextId<0 || nodes.Count is 0 or >MaxRemoteLevelGraphNodes)return false;
            var rooms=new HashSet<string>(StringComparer.Ordinal);
            bool legacy=true;
            foreach(var n in nodes)
            {
                if(n==null || string.IsNullOrWhiteSpace(n.Uid) || string.IsNullOrWhiteSpace(n.RType) ||
                   !rooms.Add(n.Uid))return false;
                legacy &= n.ZLinks==null;
            }

            var edges=new List<SideDoorEdge>();
            var pairs=new Dictionary<int,(string From,string To)>();
            var complete=new HashSet<int>();
            int generated=0;
            foreach(var n in nodes)
            {
                string from=n.Uid;
                if(legacy)
                {
                    // Only use tree reconstruction for snapshots with no link
                    // field at all. An explicitly empty list is authoritative.
                    if(!n.IsZRoot || string.IsNullOrEmpty(n.ParentUid))continue;
                    if(from==n.ParentUid || !rooms.Contains(n.ParentUid))return false;
                    edges.Add(new(n.ParentUid,from,generated,null,null));
                    edges.Add(new(from,n.ParentUid,generated++,null,null));
                    continue;
                }
                if(n.ZLinks==null)continue;
                foreach(var link in n.ZLinks)
                {
                    if(link==null || link.Id<0 || link.Id>=nextId ||
                       !rooms.Contains(link.DestUid) || from==link.DestUid ||
                       link.ContentClue is <0 or >5)return false;
                    if(!pairs.TryAdd(link.Id,(from,link.DestUid)))
                    {
                        var other=pairs[link.Id];
                        if(other.From!=link.DestUid || other.To!=from || !complete.Add(link.Id))
                        {
                            reason="conflicting side door "+link.Id;
                            return false;
                        }
                    }
                    edges.Add(new(from,link.DestUid,link.Id,link.DoorId,link.ContentClue));
                }
            }
            if(complete.Count!=pairs.Count)
            {
                reason="missing return side door";
                return false;
            }
            plan=new(Math.Max(generated,nextId),edges);
            reason=string.Empty;
            return true;
        }
    }
}
