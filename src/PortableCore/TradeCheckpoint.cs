namespace DeadCellsMultiplayerMod;

// Main.writeSave #5640 reports User.prepareSave. It cannot acknowledge
// tool.File.saveBytes (#8373), which returns void even on a refused write.
// One synchronous write is the only evidence usable by this transaction.
internal sealed class TradeCheckpoint(int slot,string destination)
{
    private bool active,seen,written,ambiguous;
    internal bool Begin(bool sameUser,bool host,bool full,int selected)
    {
        if(seen){ambiguous=true;return false;}
        seen=true;
        active=sameUser && host && full && selected==slot && slot is >=0 and <=255;
        return active;
    }

    internal void Replaced(string path)
    {
        if(!active || !string.Equals(path,destination,StringComparison.OrdinalIgnoreCase))return;
        if(written)ambiguous=true;
        written=true;
    }

    internal void End()=>active=false;

    internal bool Confirmed(bool prepared,bool sameSession) =>
        prepared && sameSession && written && !active && !ambiguous;
}
