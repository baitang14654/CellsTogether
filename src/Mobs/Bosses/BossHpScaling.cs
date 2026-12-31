using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;

namespace DeadCellsMultiplayerMod.Mobs.Bosses;

public static class BossHpScaling
{
    private static long nextWarning;
    internal sealed class ScaleState
    {
        public int Party;
        public bool Elite;
        public long RuleRevision;
        public int BaseMaxLife;
        public int AppliedMaxLife;
        public double AppliedMultiplier;
        internal int RoundedLife;
        internal double ExactFraction;
    }

    internal readonly record struct SerializedScaleRecord(
        int Party,
        int BaseMaxLife,
        int AppliedMaxLife,
        double AppliedMultiplier);

    private static readonly ConditionalWeakTable<Mob, ScaleState> ScaleStates = new();
    private static readonly object SerializedLock = new();
    private static readonly Dictionary<int, SerializedScaleRecord> s_serializedScaleByUid = new();

    // A managed proxy can be collected and rebound while its native entity is still alive.
    // Do not treat its already scaled maximum as the unscaled base after a rebind.
    // Keep no proxies here; both native address AND serialization identity must match.
    // Scoped to one game (ResetSerializedHistory); no Mob or level references are retained.
    private static readonly ScaleLedger liveScales = new();
    internal sealed class ScaleLedger
    {
        private readonly Dictionary<(nint Address, int Uid), ScaleState> entries = new();

        internal ScaleState Bind((nint Address, int Uid) key)
        {
            if (key.Address==0 || key.Uid<=0) return new ScaleState();
            if (entries.TryGetValue(key, out var saved)) return saved;
            return entries[key] = new ScaleState();
        }

        internal void Reinitialize((nint Address, int Uid) key)
        {
            // Reset in place so already bound proxies cannot diverge again.
            if (entries.TryGetValue(key, out var state))
            {
                state.Party = state.AppliedMaxLife = state.BaseMaxLife = 0;
                state.AppliedMultiplier = 0;
                state.RoundedLife = 0;
            }
        }

        internal int ReadBase((nint Address,int Uid) key) =>
            entries.TryGetValue(key,out var state)?state.BaseMaxLife:0;

        internal void Clear() => entries.Clear();
    }

    private static (nint Address, int Uid)? NativeIdentity(Mob mob)
    {
        try
        {
            var address = ((HaxeProxy.Runtime.HaxeProxyBase)mob).HashlinkPointer;
            int uid = mob.__uid;
            return address != 0 && uid > 0 ? (address, uid) : null;
        }
        catch { return null; }
    }

    private static ScaleState StateFor(Mob mob) => ScaleStates.GetValue(mob, static proxy =>
    {
        if (NativeIdentity(proxy) is not {} key) return new ScaleState();
        lock (SerializedLock) return liveScales.Bind(key);
    });

    internal static (int NewLife, int NewMaxLife, int NewBaseMaxLife, bool Changed) ComputeScaledHpCore(
        int currentLife,
        int currentMaxLife,
        double targetMultiplier,
        int previousAppliedMaxLife,
        int previousBaseMaxLife,
        double previousAppliedMultiplier)
    {
        var safeMax = System.Math.Max(1, currentMaxLife);
        var safeLife = System.Math.Clamp(currentLife, 0, safeMax);
        var mult = double.IsFinite(targetMultiplier) && targetMultiplier > 0.0 ? targetMultiplier : 1.0;

        int baseMaxLife;
        double lifeRatio;
        if (previousAppliedMaxLife > 0 && safeMax == previousAppliedMaxLife)
        {
            if (System.Math.Abs(previousAppliedMultiplier - mult) <= 0.0001)
                return (safeLife, safeMax, System.Math.Max(1, previousBaseMaxLife), false);

            baseMaxLife = System.Math.Max(1, previousBaseMaxLife);
            lifeRatio = safeLife / (double)previousAppliedMaxLife;
        }
        else
        {
            baseMaxLife = safeMax;
            lifeRatio = safeLife / (double)safeMax;
        }

        var newMaxLife = (int)System.Math.Clamp(System.Math.Round(baseMaxLife * mult), 1, int.MaxValue);
        var newLife = System.Math.Clamp(
            (int)System.Math.Round(newMaxLife * System.Math.Clamp(lifeRatio, 0.0, 1.0)),
            safeLife>0 ? 1 : 0, // A roster change must neither kill a living enemy nor revive a dead one.
            newMaxLife);
        var changed = safeMax != newMaxLife || safeLife != newLife;
        return (newLife, newMaxLife, baseMaxLife, changed);
    }

    internal static bool TryMatchSerializedScaleCore(
        int unserializedMaxLife,
        in SerializedScaleRecord saved,
        out SerializedScaleRecord matched)
    {
        matched = default;
        if (unserializedMaxLife <= 0 || saved.AppliedMaxLife <= 0)
            return false;
        if (System.Math.Abs(unserializedMaxLife - saved.AppliedMaxLife) > 2)
            return false;

        matched = saved with { AppliedMaxLife = unserializedMaxLife };
        return true;
    }

    internal static void ResetSerializedHistory()
    {
        lock (SerializedLock)
        {
            s_serializedScaleByUid.Clear();
            liveScales.Clear();
            ScaleStates.Clear();
        }
    }

    internal static void RememberSerialized(Mob? mob)
    {
        if (mob == null)
            return;
        var state = StateFor(mob);
        if (state.AppliedMaxLife <= 0)
            return;

        int uid;
        try { uid = mob.__uid; }
        catch { return; }
        if (uid <= 0)
            return;

        lock (SerializedLock)
        {
            if (s_serializedScaleByUid.Count >= 4096)
                s_serializedScaleByUid.Clear();
            s_serializedScaleByUid[uid] = new SerializedScaleRecord(
                state.Party,
                state.BaseMaxLife,
                state.AppliedMaxLife,
                state.AppliedMultiplier);
        }
    }

    internal static SavedHealth WithSerializedBases(SavedHealth snapshot)
    {
        if(snapshot.Ordinary>=1 && snapshot.Elite>=1 && snapshot.Boss>=1)return snapshot;
        Dictionary<int,int>? bases=null;
        lock(SerializedLock)
        {
            foreach(var (uid,record) in s_serializedScaleByUid)
            {
                var scale=record.AppliedMultiplier;
                if(scale is >0 and <1 && record.BaseMaxLife>0 &&
                   snapshot.Original(0,record.AppliedMaxLife,scale)!=record.BaseMaxLife &&
                   (scale==snapshot.Ordinary||scale==snapshot.Elite||scale==snapshot.Boss))
                    (bases??=new())[uid]=record.BaseMaxLife;
            }
        }
        return snapshot with {Bases=bases};
    }

    internal static void RestoreUnserialized(Mob? mob,SavedHealth fallback)
    {
        if (mob == null)
            return;

        int maxLife;
        int uid;
        try
        {
            maxLife = mob.maxLife;
            uid = mob.__uid;
        }
        catch
        {
            return;
        }

        if (maxLife <= 0)
            return;

        if (uid > 0)
        {
            SerializedScaleRecord saved;
            bool found;
            lock (SerializedLock)
                found = s_serializedScaleByUid.TryGetValue(uid, out saved);

            if (found && TryMatchSerializedScaleCore(maxLife, in saved, out var matched))
            {
                var state = StateFor(mob);
                state.RuleRevision=-1;
                state.Party=matched.Party;
                state.BaseMaxLife = matched.BaseMaxLife;
                state.AppliedMaxLife = matched.AppliedMaxLife;
                state.AppliedMultiplier = matched.AppliedMultiplier;
                return;
            }
        }

        AdoptSaved(mob,fallback);
    }

    internal static void NotifyVanillaInitLife(Mob? mob)
    {
        if (mob == null)
            return;
#if TOGETHER_QA
        if (mob.GetType().Name=="DoomBringer" || mob.maxLife > 5000000)
            Serilog.Log.Information("[QA6][SCALE] initLife {Kind} uid={Uid} max={Max} before={Before} applied={Prev}",mob.GetType().Name,mob.__uid,mob.maxLife,ProbeBase(mob), ScaleStates.TryGetValue(mob,out var priorScale)?priorScale.AppliedMaxLife:0);
#endif
        ScaleStates.Remove(mob);
        if (NativeIdentity(mob) is {} key)
        {
            lock (SerializedLock) liveScales.Reinitialize(key);
        }
    }

    // Registration can precede vanilla initLife, DLC spawners and phase scripts.
    // Only touch a living entity after a native maximum or party change.
#if TOGETHER_QA
    internal static int ProbeBase(Mob mob)
    {
        if (ScaleStates.TryGetValue(mob,out var state) && state.BaseMaxLife>0) return state.BaseMaxLife;
        if (NativeIdentity(mob) is not {} key) return 0;
        lock(SerializedLock) return liveScales.ReadBase(key);
    }
    internal static bool ProbeScaleRebind(Mob boss)
    {
        int expected = boss.maxLife, original = ProbeBase(boss);
        if (expected == int.MaxValue || original < 1 || NativeIdentity(boss) == null) return false;
        for (int i=0; i<12; i++)
        {
            ScaleStates.Remove(boss);
            EnsureScaled(boss);
            if (boss.maxLife != expected || ProbeBase(boss) != original) return false;
        }
        return true;
    }
#endif
    internal static void AdoptSaved(Mob mob,SavedHealth saved)
    {
        int party=saved.Party;
        if (party<1 || mob.maxLife<=0) return;
        var mult=saved.Factor(BossSyncHelpers.HpClass(mob));
        if (!double.IsFinite(mult) || mult<=0) return;
        var state=StateFor(mob);
        if (state.AppliedMaxLife==mob.maxLife) return;
        state.AppliedMultiplier=mult;
        state.Elite=mob.elite;
        state.RuleRevision=-1;
        state.Party=party;
        state.AppliedMaxLife=mob.maxLife;
        state.BaseMaxLife=saved.Original(mult<1&&saved.Bases!=null?mob.__uid:0,mob.maxLife,mult);
    }

    internal static int ArenaBasis(Mob mob)
    {
        var s=StateFor(mob);
        return s.AppliedMaxLife==mob.maxLife && s.BaseMaxLife>0 ? s.BaseMaxLife:mob.maxLife;
    }

    internal static double ArenaFraction(Mob mob)=>Remaining(StateFor(mob),mob.life,mob.maxLife);

    internal static void AdoptArena(Mob mob,ArenaHealth health,double? fraction=null)
    {
        if(mob.maxLife!=health.Max || mob.life<=0 || !health.Valid ||
            !string.Equals(mob.GetType().Name,health.Kind,StringComparison.Ordinal))return;
        var s=StateFor(mob);
        s.BaseMaxLife=health.Basis;
        s.AppliedMaxLife=health.Max;
        s.AppliedMultiplier=(double)health.Max/health.Basis;
        s.RoundedLife=mob.life;
        s.ExactFraction=fraction ?? ArenaFrame.Parse(health)?.Fraction ?? mob.life/(double)mob.maxLife;
        s.RuleRevision=-1;
    }

    // Carry the unrounded fraction over join/leave churn. Native damage or
    // healing is a delta in units of the *current* bar. A different native
    // maximum (phase change) establishes a new basis instead.
    private static double Remaining(ScaleState state,int life,int max)
    {
        if(life<=0 || max<=0)return 0;
        double ratio=state.AppliedMaxLife==max && state.RoundedLife>0 ?
            state.ExactFraction+(life-state.RoundedLife)/(double)max:life/(double)max;
        return System.Math.Clamp(ratio,0,1);
    }

    internal static int ScaleRemaining(ScaleState state,int life,int max,int next)
    {
        if(life<=0 || max<=0 || next<=0)return 0;
        state.ExactFraction=Remaining(state,life,max);
        return state.RoundedLife=System.Math.Clamp((int)System.Math.Round(next*state.ExactFraction),1,next);
    }

    private static int PartyFor(Mob mob,int fallback)=>
        ModEntry.Instance is {FreeRoutes:true} mod && BossSyncHelpers.IsBossMob(mob) ?
            mod.BossParty(mob._level,fallback) : fallback;

    internal static void EnsureScaled(Mob mob, int? residentParty=null)
    {
        if (mob.life<=0 || mob.maxLife<=0) return;
        int count=PartyFor(mob,residentParty ?? LobbySession.NetRef?.CombatPartySize ?? 1);
        if (ScaleStates.TryGetValue(mob,out var state) && state.AppliedMaxLife==mob.maxLife &&
            state.Party==count && state.Elite==mob.elite && state.RuleRevision==(LobbySession.NetRef?.CombatRuleRevision??0)) return;
        ApplyScale(mob,count);
    }

    public static void ScaleForMultiplayer(Mob mob) =>
        ApplyScale(mob,PartyFor(mob,LobbySession.NetRef?.CombatPartySize ?? 1));

    private static void ApplyScale(Mob mob, int playerCount)
    {
        if (mob == null || ModEntry.ResumingLevel)
            return;

        // The host owns authoritative mob HP. Scaling client proxies locally can briefly create a
        // different max-life value and can multiply the same boss more than once before the first
        // host snapshot arrives.
        var net = DeadCellsMultiplayerMod.LobbySession.NetRef;
        if (net == null || !net.IsAlive || !net.DrivesCombat)
            return;

        try
        {
            if (mob.maxLife<=0 || mob.life<=0) return;
            var mult = BossSyncHelpers.GetHpMultiplierForMob(mob, playerCount);
            if (double.IsNaN(mult) || double.IsInfinity(mult) || mult <= 0)
                mult = 1.0;

            var currentMaxLife = System.Math.Max(1, mob.maxLife);
            var currentLife = System.Math.Clamp(mob.life, 0, currentMaxLife);
            var state = StateFor(mob);
            state.Elite=mob.elite;
            state.RuleRevision=net.CombatRuleRevision;

            var (newLife, newMaxLife, baseMaxLife, changed) = ComputeScaledHpCore(
                currentLife,
                currentMaxLife,
                mult,
                state.AppliedMaxLife,
                state.BaseMaxLife,
                state.AppliedMultiplier);
            if (BossSyncHelpers.IsBossMob(mob) && ModEntry.Instance is {FreeRoutes:true})
                newLife=ScaleRemaining(state,currentLife,currentMaxLife,newMaxLife);

#if TOGETHER_QA
            if (changed && (mob is Boss || mob.GetType().Name=="DoomBringer" || newMaxLife > 5000000))
                Serilog.Log.Information("[QA6][SCALE] {Type} uid={Uid} prev={Previous} old={Old} life={Hp} base={Base} mult={M} new={New}",mob.GetType().Name,mob.__uid,state.AppliedMaxLife,currentMaxLife,currentLife,baseMaxLife,mult,newMaxLife);
#endif
            if (!changed && state.AppliedMaxLife > 0 && currentMaxLife == state.AppliedMaxLife)
            {
                state.Party = playerCount;
                state.AppliedMultiplier=mult;
                return;
            }

            if (mob.maxLife != newMaxLife || mob.life != newLife)
            {
                mob.maxLife = newMaxLife;
                mob.life = newLife;
                try { mob.oldLife = newLife; } catch { }
                // Update lifeBar directly instead of calling mob.initLife(...), because en.Mob.initLife
                // re-applies Boss Rush extra-life multipliers and would re-enter Hook_Mob.initLife.
                try { mob.lifeBar?.init(newMaxLife, null); } catch { }
            }

            state.Party = playerCount;
            state.BaseMaxLife = baseMaxLife;
            state.AppliedMaxLife = System.Math.Max(1, mob.maxLife);
            state.AppliedMultiplier = mult;
        }
        catch (Exception e)
        {
            if (Environment.TickCount64 >= nextWarning)
            {
                nextWarning=Environment.TickCount64+5000;
                Serilog.Log.Warning("[Together] HP scaling {Type} failed: {Reason}",mob.GetType().Name,e.Message);
            }
        }
    }
}
