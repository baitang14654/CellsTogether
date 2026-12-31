using System.Runtime.CompilerServices;
using dc.en;
#if TOGETHER_QA
using dc.ui;
#endif

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class MobHitReceipts
    {
        internal readonly Dictionary<int,long> Pending=new();
        internal int LastSerial;
    }
    private static readonly ConditionalWeakTable<Mob,MobHitReceipts> hitReceipts=new();
    private static readonly ConditionalWeakTable<NetNode,HitReceiptWindow> credits=new();
    private static long ReceiptEpoch(NetNode n) => n.LocalSeat is {Delegated:true} seat ? seat.Epoch : 0;
    private static int clientHitSerial;

    // Authority-side only. Consume on the game thread, after sender and
    // generation checks, before applying a debit or queuing native reactions.
    private static readonly ConditionalWeakTable<NetNode,IncomingHitWindow> incomingHits=new();
    private static bool AcceptNewHit(NetNode n,NetNode.MobHit hit) =>
        incomingHits.GetOrCreateValue(n).Accept(hit.UserId,n.InteractionLease(hit.UserId),hit.HitSerial);

    private static string GuestHitEvent(NetNode n,int gen,int id,Mob mob,int proposedLife,double resolvedDamage,int parkedDamage)
    {
        var serial=Interlocked.Increment(ref clientHitSerial);
        if(serial>0 && double.IsFinite(resolvedDamage) && resolvedDamage>0)
        {
            var book=hitReceipts.GetOrCreateValue(mob);
            long now=Environment.TickCount64;
            credits.GetOrCreateValue(n).Track(serial,gen,id,ReceiptEpoch(n),now);
            foreach(var (seq,expiry) in book.Pending.ToArray())
                if(expiry<=now) book.Pending.Remove(seq);
            book.Pending[serial]=now+2200;
            if(book.Pending.Count>24) book.Pending.Remove(book.Pending.Keys.Min());
        }
        return FormattableString.Invariant($"hit|{proposedLife}|{resolvedDamage:R}|{serial}|{parkedDamage}");
    }

    private static void InstallGuestHitFeedback()
    {
#if TOGETHER_QA
        Hook_LifeBar.update+=(orig,bar,dt)=>
        {
            // dt is elapsed render time. Never replace it with a health value.
            orig(bar,dt);
            if(bar!=Qa647TrackedBar) return;
            Qa647BarUpdates++;
            Qa647LatestDraw=bar.lastV;
            Qa647LatestActual=bar.max;
        };
#endif
    }

    internal static bool ReceiveMobHitReceipt(NetNode n,int sender,string[] p)
    {
        if(p[0]!="hpReceipt") return false;
        if(n.DrivesCombat || sender!=1 || p.Length!=8 || !int.TryParse(p[7],out int loss) || loss<0 || !int.TryParse(p[1],out int gen) ||
            !TryGetCurrentLevelIdentityToken(out int local) || gen!=local ||
            !int.TryParse(p[2],out int peer) || n.id!=peer || !int.TryParse(p[3],out int id) || id<=0 ||
            !int.TryParse(p[4],out int sequence) || sequence<=0 || !int.TryParse(p[5],out int life) || life<0 ||
            !double.TryParse(p[6],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out double frame) ||
            !double.IsFinite(frame) || frame<=0)
            return true;
        // A death or a newer HP keyframe can win the race against the
        // receipt. This affects only the optional HP correction below.
        if (!credits.TryGetValue(n,out var window) ||
            !window.Consume(sequence,gen,id,ReceiptEpoch(n),Environment.TickCount64))return true;
        if(loss>0)ModEntry.Instance?.CountDamage(n,loss,0);
#if TOGETHER_QA
        ModEntry.Instance?.QaHitCredited(n,gen,id,sequence,loss,life);
#endif
        Mob? mob;
        lock(Sync) mob=ResolveMobBySyncIdLocked(id);
        if(mob==null || mob.destroyed || !hitReceipts.TryGetValue(mob,out var book) ||
            !book.Pending.Remove(sequence,out long expiry) || Environment.TickCount64>expiry ||
            sequence<=book.LastSerial) return true;
        int previous=book.LastSerial;
        book.LastSerial=sequence;
        // No prediction from a remote attacker. Only the authenticated host can
        // fast-forward this mob to a lower nonzero HP from our own outstanding hit.
        // A full keyframe can publish heals; normal authoritative death events still own kills.
        if(TogetherRules.ShouldApplyGuestHitReceipt(mob.life,life,sequence,previous) && AcceptHostHpTime(id,frame))
            ApplyAuthoritativeLifeState(mob,life,mob.maxLife);
        return true;
    }

#if TOGETHER_QA
    internal static LifeBar? Qa647TrackedBar;
    internal static int Qa647BarUpdates;
    internal static double Qa647LatestDraw,Qa647LatestActual;
#endif

    private static void SendMobHitReceipt(NetNode? n,int gen,int peer,int id,int serial,int hp,double frame,int before=0)
    {
        if(n is {DrivesCombat:true,IsAlive:true} && gen>0 && n.IsCombatFollower(peer) && id>0 && serial>0)
            n.SendTogetherTo(peer,FormattableString.Invariant($"hpReceipt|{gen}|{peer}|{id}|{serial}|{Math.Max(0,hp)}|{frame:R}|{Math.Max(0,before-Math.Max(hp,0))}"));
    }
}
