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
    private static int clientHitSerial;

    private static string GuestHitEvent(Mob mob,int proposedLife,double resolvedDamage,int parkedDamage)
    {
        var serial=Interlocked.Increment(ref clientHitSerial);
        if(serial>0 && double.IsFinite(resolvedDamage) && resolvedDamage>0)
        {
            var book=hitReceipts.GetOrCreateValue(mob);
            long now=Environment.TickCount64;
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
        if(n.IsHost || sender!=1 || p.Length!=7 || !int.TryParse(p[1],out int gen) ||
            !TryGetCurrentLevelIdentityToken(out int local) || gen!=local ||
            !int.TryParse(p[2],out int peer) || n.id!=peer || !int.TryParse(p[3],out int id) || id<=0 ||
            !int.TryParse(p[4],out int sequence) || sequence<=0 || !int.TryParse(p[5],out int life) || life<0 ||
            !double.TryParse(p[6],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out double frame) ||
            !double.IsFinite(frame) || frame<=0)
            return true;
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

    private static void SendMobHitReceipt(NetNode? n,int gen,int peer,int id,int serial,int hp,double frame)
    {
        if(n is {IsHost:true,IsAlive:true} && gen>0 && peer is >=2 and <=4 && id>0 && serial>0)
            n.SendTogetherTo(peer,FormattableString.Invariant($"hpReceipt|{gen}|{peer}|{id}|{serial}|{Math.Max(0,hp)}|{frame:R}"));
    }
}
