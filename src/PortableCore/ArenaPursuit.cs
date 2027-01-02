using System;
namespace DeadCellsMultiplayerMod;

internal readonly record struct ArenaFighter(int Id,long Lease,double X,double Y,double Damage);

// Instance per active enemy and native room. Candidate identity is a seat
// lease, never a permanent preference for P1 or the local Hero.
internal sealed class ArenaPursuit
{
    private readonly (long Lease,long Waiting)[] exposure=new (long,long)[PartyLimits.Slots];
    private long sampled;
    private int previous;

    internal static bool Admits(bool engaged,bool active,bool sameRoom,bool visible,long lease) =>
        engaged && active && sameRoom && visible && lease>0;

    internal int Choose(ReadOnlySpan<ArenaFighter> roster,int current,int maxHp,long chased,
        int focused,long focusLease,long focusAge,long now)
    {
        long delta=sampled>0 && HostTargetPressure.CanAccrueChase(now-sampled) ? now-sampled : 0;
        sampled=now;
        int mask=0;
        foreach(var p in roster)
            if(p.Id is >=1 and <=PartyLimits.MaxPlayers && p.Lease>0)mask|=1<<p.Id;
        for(int i=1;i<=PartyLimits.MaxPlayers;i++)if((mask&(1<<i))==0)exposure[i]=default;
        bool multiple=current is >=1 and <=PartyLimits.MaxPlayers && (mask&(1<<current))!=0 && (mask&~(1<<current))!=0;
        double best=double.NegativeInfinity,occupied=best;
        int winner=0;
        foreach(var p in roster)
        {
            if(p.Id is <1 or >PartyLimits.MaxPlayers || p.Lease<=0)continue;
            var prior=exposure[p.Id];
            // A short list of closer players must not keep alternating
            // forever in front of an equally eligible third or fourth.
            long waiting=!multiple || p.Id==current || prior.Lease!=p.Lease ? 0 :
                Math.Min(40000,prior.Waiting+delta);
            exposure[p.Id]=(p.Lease,waiting);
            double score=HostTargetPressure.Score(p.X,p.Y,p.Damage,maxHp,p.Id==current,true,multiple,chased);
            if(!double.IsFinite(score))continue;
            if(p.Id==focused && focusLease==p.Lease)score+=HostTargetPressure.BossFocusSettle(focusAge);
            if(p.Id==current)occupied=score;
            else if(multiple)score+=Math.Clamp((waiting-9000)*.0014,0,39);
            if(score>best || score==best && (p.Id==current ||
                winner!=current && ((p.Id-previous-1) & (PartyLimits.MaxPlayers - 1))<((winner-previous-1) & (PartyLimits.MaxPlayers - 1))))
            {best=score;winner=p.Id;}
        }
        if(winner!=current && double.IsFinite(occupied) &&
            !HostTargetPressure.LeadsByUsefulMargin(occupied,best,true))winner=current;
        if(current is >=1 and <=PartyLimits.MaxPlayers)previous=current;
        return winner;
    }
}
