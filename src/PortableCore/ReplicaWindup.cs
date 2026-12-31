namespace DeadCellsMultiplayerMod;

// Timers of an earlier *replica* action are not a veto on a newer
// authoritative windup. The caller owns identity, lease and replay checks.
internal readonly record struct ReplicaWindup(double Charge,double Cooldown)
{
    internal bool Begin(long sequence,bool active,double duration,double multiplier,
        Action<double,double> timers,Func<bool> prepare)
    {
        if(sequence is <=0 or >int.MaxValue || !active || !double.IsFinite(Charge) ||
           !double.IsFinite(Cooldown) || !(duration>0) || !(multiplier>0) ||
           !(duration*multiplier>0) || !double.IsFinite(duration*multiplier))return false;
        // #1509 resets the timer only. #1508 would also fabricate a
        // dynOnCoolDownComplete, so no native cooldown completion here.
        bool ready=false;
        try
        {
            timers(Charge>0?-1:Charge,Cooldown>0?0:Cooldown);
            return ready=prepare();
        }
        finally
        {
            if(!ready)timers(Charge,Cooldown);
        }
    }
}
