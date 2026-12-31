namespace DeadCellsMultiplayerMod;

// #29302 is an area AND hit-result test on the selected native Hero. Only
// that Hero's process can report its result. Queen #29902 also requires a
// local Hero, followed by a local throw instead of Soul Eater. Neither side sends damage,
// healing, duration, coordinates or a replacement target.
internal enum GripNote { Caught, Missed, Dropped, Cancel, Thrown }
internal enum GripFinish { Cancel, Waiting, Ready }
internal enum GripPhase { Waiting, Held, Draining, Closed }

internal sealed class GripAttempt(long run, CombatSeat seat, int boss, int target, long turn,
    long lease, bool owner, long started, bool queen=false)
{
    internal long Turn => turn;
    internal int Target => target;
    internal int Boss => boss;
    internal bool Owner => owner;
    internal GripPhase Phase {get;private set;} = owner ? GripPhase.Waiting : GripPhase.Held;
    private long deadline=started+(owner ? 2400 : queen ? 7200 : 4400);

    // Do not extend a deadline for repeated messages. An invalid seat/lease
    // also ends a pending grab when no reply ever comes back.
    internal bool Current(long actor,CombatSeat? live,int local,long generation,bool drives,long now) =>
        Phase!=GripPhase.Closed && now>=started && now<deadline && owner==drives && run>0 && actor==run &&
        lease>0 && generation==lease && turn>0 && boss>0 && seat.Epoch>0 && seat==live &&
        seat.World.IsValid && seat.World.Map==(queen?"QueenArena":"DookuArena") && seat.Contains(seat.Owner) &&
        seat.Contains(target) && target!=seat.Owner && local==(owner ? seat.Owner : target);

    internal string Packet(GripNote note)
    {
        string verb=queen ? (note==GripNote.Cancel ? "queenCancel" : "queenContact")
                          : (note==GripNote.Cancel ? "gripCancel" : "gripContact");
        return FormattableString.Invariant($"{verb}|{run}|{seat.Epoch}|{boss}|{target}|{turn}|{(int)note}");
    }

    // Compare to our own complete stamp. No remote fields select an entity.
    // FM remaps a delegated simulator to sender 1 at its replicas.
    internal bool Receive(int sender,string[] fields,long now,out GripNote note)
    {
        note=default;
        if(fields.Length!=7 || sender!=(owner ? target : 1) || Phase==GripPhase.Closed ||
            now<started || now>=deadline)return false;
        note=fields[6] switch
        {
            "0"=>GripNote.Caught, "1"=>GripNote.Missed, "2"=>GripNote.Dropped, "3"=>GripNote.Cancel,
            "4" when queen && Phase==GripPhase.Held=>GripNote.Thrown,
            _=>(GripNote)(-1)
        };
        if((int)note<0 || (note==GripNote.Cancel)==owner ||
           Phase!=GripPhase.Waiting && note is GripNote.Caught or GripNote.Missed ||
           !string.Equals(string.Join('|',fields),Packet(note),StringComparison.Ordinal))return false;
        if(note==GripNote.Caught)
        {
            Phase=GripPhase.Held;
            deadline=now+(queen?7200:3100);
        }
        else Phase=GripPhase.Closed;
        return true;
    }

    private long prepared, finishBy;
    internal bool AcceptFinish(int peer,long seq,long now)
    {
        if(owner || Phase!=GripPhase.Draining || peer!=target || seq<=prepared ||
           now<started || now>=deadline || finishBy!=0)return false;
        finishBy=Math.Min(deadline,now+1000);
        return true;
    }

    // Native hit stop can leave the victim several frames behind the
    // owner's @oldcc. Never skip the tail of #29307. Match the .01 dynamic
    // charge boundary in #1527 and UpdateReplicaCharge. Abort on interrupt.
    internal GripFinish Completion(bool sameCharge,double chargeF,long now) =>
        !sameCharge || Phase!=GripPhase.Draining || finishBy==0 || now<started ||
        now>=finishBy || !double.IsFinite(chargeF) || chargeF<=0 ? GripFinish.Cancel :
        chargeF<=0.010001 ? GripFinish.Ready : GripFinish.Waiting;

    internal bool Drain(int peer,long seq,long now)
    {
        if(queen || Phase!=GripPhase.Held || peer!=target || seq<=turn || now<started || now>=deadline)return false;
        prepared=seq;
        Phase=GripPhase.Draining;
        deadline=now+7000;
        return true;
    }
}
