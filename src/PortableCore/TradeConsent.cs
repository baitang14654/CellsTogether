namespace DeadCellsMultiplayerMod;

// The same frozen offer digest must be accepted by both authenticated leases.
// No selection, timeout or disconnect mutates an inventory.
internal sealed class TradeConsent(int first,long firstLease,int second,long secondLease,long until)
{
    private int confirms;
    internal bool Matches(long now,long a,long b)=> now<until && a==firstLease && b==secondLease;
    internal bool Approve(int player,long lease,long now)
    {
        if(now>=until)return false;
        int bit=player==first && lease==firstLease?1:player==second && lease==secondLease?2:0;
        if(bit==0)return false;
        confirms|=bit;return true;
    }
    internal bool BothConfirmed=>confirms==3;
}
