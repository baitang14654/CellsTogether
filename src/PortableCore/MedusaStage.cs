namespace DeadCellsMultiplayerMod;

internal enum MedusaStep { None,Charge,Finish,HeadOpen,HeadStrike,LookEnd,TailCancel }

// @28318/@28323 queue the next attack *inside* the current hit. The bare
// queue event therefore cannot open, finish or retarget either old skill.
internal static class MedusaStage
{
    private const string Head="@medusa:head/";
    private const string End="@medusa:lookEnd/";
    private const string Cancel="@medusa:tailCancel/";
    internal const string Gaze="@oldcc:gorgonLook",TailPrepare="@oldprep:tailWhip",TailFinish="@oldcc:tailWhip";
    internal static bool IsSkill(string name)=>name is "gorgonLook" or "tailWhip" or "frenzy" or "frenzyFollowUp";
    internal static bool Handles(string raw)=>raw.StartsWith(Head,StringComparison.Ordinal) ||
        raw.StartsWith(End,StringComparison.Ordinal) || raw.StartsWith(Cancel,StringComparison.Ordinal) ||
        IsSkill(raw) || raw.StartsWith("@oldprep:",StringComparison.Ordinal) && IsSkill(raw[9..]) ||
        raw.StartsWith("@oldcc:",StringComparison.Ordinal) && IsSkill(raw[7..]) ||
        raw.StartsWith("@oldexec:",StringComparison.Ordinal) && IsSkill(raw[9..]);
    internal static string Marker(long actor,long epoch)=>FormattableString.Invariant($"{Head}{actor}/{epoch}");
    internal static string LookEnd(long actor,long epoch)=>FormattableString.Invariant($"{End}{actor}/{epoch}");
    internal static string TailCancel(long actor,long epoch)=>FormattableString.Invariant($"{Cancel}{actor}/{epoch}");

    internal static MedusaStep Read(string raw,int? data,bool area,int peer,int dir,long seq,long actor,
        CombatSeat seat,int local,out string name)
    {
        name="";
        if(area || seq is <=0 or >int.MaxValue || actor<=0 || seat.Epoch<=0 || !seat.World.IsValid ||
           seat.Owner==local || !seat.Contains(local) || !seat.Contains(seat.Owner) ||
           !seat.Contains(peer))return MedusaStep.None;
        if(raw.StartsWith(Head,StringComparison.Ordinal))
            return peer==seat.Owner && raw==Marker(actor,seat.Epoch) ?
                data switch {1=>MedusaStep.HeadOpen,2=>MedusaStep.HeadStrike,_=>MedusaStep.None}:MedusaStep.None;
        if(raw.StartsWith(End,StringComparison.Ordinal) || raw.StartsWith(Cancel,StringComparison.Ordinal))
        {
            if(peer!=seat.Owner || !Matches(data.GetValueOrDefault(),seq,0))return MedusaStep.None;
            return raw==LookEnd(actor,seat.Epoch)?MedusaStep.LookEnd:
                raw==TailCancel(actor,seat.Epoch)?MedusaStep.TailCancel:MedusaStep.None;
        }
        if(dir is not (-1 or 1))return MedusaStep.None;
        if(raw is TailPrepare or TailFinish)
        {
            if(raw==TailPrepare ? data!=seq : !Matches(data.GetValueOrDefault(),seq,0))return MedusaStep.None;
        }
        else if(data is not (null or 0))return MedusaStep.None;
        bool prep=raw.StartsWith("@oldprep:",StringComparison.Ordinal);
        if(!prep && !raw.StartsWith("@oldcc:",StringComparison.Ordinal))return MedusaStep.None;
        name=raw[(prep?9:7)..];
        return !IsSkill(name)?MedusaStep.None:prep?MedusaStep.Charge:MedusaStep.Finish;
    }

    internal static bool Matches(long start,long seq,double age)=>
        start>0 && seq>start && seq<=int.MaxValue && seq-start<=32 && age is >=0 and <=360;

    internal static bool Bound(long start,long seq,int? stamp,double age,long elapsed)=>
        stamp==start && Matches(start,seq,age) && elapsed is >=0 and <=6500;

    // #1509 clears chargeF to -1 on a local reset. Only the host that actually
    // executed this same windup can commit the native tail hit after such a reset.
    internal static bool CanFinish(string name,double charge,long start,long seq,int? stamp,double age,long elapsed)=>
        IsSkill(name) && double.IsFinite(charge) && (name=="tailWhip" ?
            charge>=-1 && Bound(start,seq,stamp,age,elapsed) :
            charge>0 && Matches(start,seq,age) && stamp is null or 0);
}
