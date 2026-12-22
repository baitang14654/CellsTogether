namespace DeadCellsMultiplayerMod;

internal readonly record struct Blueprint(string Id,int Cells,bool Unlocked)
{
    public string Wire => $"{Id}:{Cells}:{(Unlocked ? 1 : 0)}";
    internal static bool ValidId(string id) => id.Length is >0 and <=128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    public static bool Parse(string wire,out Blueprint value)
    {
        value = default;
        var parts = wire.Split(':');
        if (parts.Length != 3 || !ValidId(parts[0]) || !int.TryParse(parts[1],out var cells) ||
            cells is <0 or >1000000 || parts[2] is not ("0" or "1")) return false;
        value = new(parts[0],cells,parts[2]=="1");
        return true;
    }
}

// A peer waits for the host receipt before requesting the next cell. Replaying a lost
// receipt cannot debit again, or complete a second project with an old request.
internal sealed class CellReceipts
{
    private readonly Dictionary<int,(long Serial,string Item,bool Accepted)> last = [];
    public bool Apply(int peer,long serial,string id,Func<bool> invest)
    {
        if (peer is <2 or >4 || serial<=0 || !Blueprint.ValidId(id)) return false;
        if (last.TryGetValue(peer,out var prev) && serial <= prev.Serial)
            return serial == prev.Serial && id == prev.Item && prev.Accepted;
        var accepted = invest();
        last[peer] = (serial,id,accepted);
        return accepted;
    }
    public void Clear() => last.Clear();
}

// Room projections deliberately have no personal wallet, including on a re-greet.
internal sealed record RoomProject(string Id,int Cells,bool Unlocked,bool New);
internal sealed record RoomResources(string World,int Seed,long Revision,RoomProject[] Projects,string[] Permanent,
    Dictionary<int,int> Forge,string[] Blueprints);

internal static class InvestmentResult
{
    internal static bool Settle(ref (string Scope,long Id,string Project)? pending,string scope,long id,string result)
    {
        if(result is not ("0" or "1") || pending is not {} request || request.Scope!=scope || request.Id!=id)return false;
        pending=null;
        return result=="1";
    }
}
