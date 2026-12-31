using Packet = (int Sender,long Lease,string Data,long Epoch,long Until);

namespace DeadCellsMultiplayerMod;

// CT1 is enqueued on receipt and consumed later by the game thread. A socket
// lease and a delegated seat epoch are different namespaces, even if equal.
internal static class TogetherDelivery
{
    // Even an ignored command occupies a reliable slot if it reaches the FIFO.
    // Keep matching exact tags, including legacy frames with no body.
    internal static bool Retired(string data)
    {
        int split=data.IndexOf('|');
        string action=split<0?data:data[..split];
        return PersonalSaveBoundary.IsLegacyProgressAction(action) ||
            action is "visit" or "shop" or "shopping" or "catchup" or "credit" or "roomRune" or "runRuneFind";
    }

    internal static long Expires(string data,long now)
    {
        // A stalled game thread must not renew an expired unanimous vote.
        // Keep watchEnd durable so it can close an instance after a stall.
        if(data.StartsWith("watch|",StringComparison.Ordinal) ||
           data.StartsWith("watchCount|",StringComparison.Ordinal))return now+StoryBallot.Lifetime;
        if(data.StartsWith("prewarn|",StringComparison.Ordinal))return now+AttackCue.LifetimeMs;
        if(data.StartsWith("sfx|",StringComparison.Ordinal))return now+PartySound.LifetimeMs;
        if(data.StartsWith("ffask|",StringComparison.Ordinal) ||
           data.StartsWith("ffhit|",StringComparison.Ordinal))return now+850;
        return 0;
    }

    internal static bool Current(Packet pending,long now,long liveLease,CombatSeat? seat)
    {
        if(pending.Until!=0 && now>pending.Until)return false;
        if(pending.Epoch!=0)return seat?.Epoch==pending.Epoch;
        return pending.Lease!=0 && pending.Lease==liveLease &&
            !CombatWire.RejectPlain(seat,"CT1|"+pending.Data);
    }
}
