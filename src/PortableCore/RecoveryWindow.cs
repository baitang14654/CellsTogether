namespace DeadCellsMultiplayerMod;

internal sealed class RecoveryWindow
{
    private long start, last, retry;
    private int first, count, level;
    private bool several;
    public void Reset()
    {
        start=last=retry=first=count=level=0;
        several=false;
    }
    public bool Busy(long now) => last!=0 && now-last<5000;
    public void Observe(int id,long now)
    {
        if (id<=0) return;
        if (!Busy(now)) Reset();
        if (count==0 || now-start>2000)
        {
            first=id;
            count=0;
            start=now;
            several=false;
        }
        last=now;
        count++;
        several|=first!=id;
    }
    public bool Take(long now,out int tier,out int id)
    {
        tier=0;
        id=first;
        if (count<3 || now<retry || now-last>2000) return false;
        level=Math.Min(3,Math.Max(level+1,several ? 2 : 1));
        tier=level;
        retry=now+(level==1 ? 1200 : level==2 ? 4000 : 12000);
        count=0;
        return true;
    }
}
