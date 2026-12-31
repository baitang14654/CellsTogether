namespace DeadCellsMultiplayerMod;

// A guest can retry before its previous pickup reaches the display. Its
// local landing tile is not the authoritative one. Once resolved, replay
// that receipt instead of resolving the same press against the next drop.
internal sealed class ScrollTakeWindow
{
    private long lease,press;
    private string scope="",spot="";
    private bool dropped;
    private int origin;
    private WorldPickups.Receipt? result;

    internal bool Begin(long connection,long id,string area,string site,bool dynamic,out WorldPickups.Receipt? replay,int dropId=0)
    {
        replay=null;
        if(connection<=0 || id<=0 || dropId<0 || dropId>0 && !dynamic || area is not {Length:>0 and <=112} || site is not {Length:>0 and <=64})
            return false;
        if(connection==lease)
        {
            if(id<press)return false;
            if(id==press)
            {
                if(area!=scope || site!=spot || dynamic!=dropped || dropId!=origin)return false;
                replay=result;
                return result==null;
            }
        }
        lease=connection;press=id;scope=area;spot=site;dropped=dynamic;origin=dropId;result=null;
        return true;
    }

    internal void Confirm(long connection,long id,WorldPickups.Receipt receipt)
    {
        if(connection==lease && press==id && id>0 && result==null && receipt.Scope==scope &&
            (origin==0 || origin==receipt.DropId) && DeferredScrollBook.Valid(receipt))result=receipt;
    }
}
