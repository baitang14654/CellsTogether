using dc;
using dc.en.inter;
using dc.pr;
namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Physics-gated boss intros (EnterThroneRoom, EnterThroneRoomAsKing, EnterThroneBossRush,
    // EnterRoomDeathBoss) drive the boss's physical jump/flight across the ForceField into the
    // arena before calling ForceField.close() with onSkip=null. Turbo-draining or skipping their
    // queue closes the ForceField early and traps KingsHand or Death outside/on the barrier.
    internal static bool IsPhysicsGatedBossIntroName(string? name) =>
        name is "EnterThroneRoom" or "EnterThroneRoomAsKing" or "EnterThroneBossRush" or "EnterRoomDeathBoss";

    internal static bool TryClampKingsHandInsideBarrier(double bossX, double leftBarrierX, double rightBarrierX, out double clampedX)
    {
        clampedX = bossX;
        if (!double.IsFinite(bossX) || !double.IsFinite(leftBarrierX) || !double.IsFinite(rightBarrierX) ||
            rightBarrierX - leftBarrierX < 160.0)
            return false;
        const double edgeMarginPx = 36.0;
        const double safeInsetPx = 72.0;
        if (bossX < leftBarrierX + edgeMarginPx)
        {
            clampedX = leftBarrierX + safeInsetPx;
            return true;
        }
        if (bossX > rightBarrierX - edgeMarginPx)
        {
            clampedX = rightBarrierX - safeInsetPx;
            return true;
        }
        return false;
    }

    internal static void EnsureKingsHandInsideClosedBarriers(dc.pr.Level? level)
    {
        if (level is not { destroyed: false, entities: {} ents })
            return;
        dc.en.Mob? boss = level.boss is (dc.en.mob.boss.KingsHand or dc.en.mob.boss.death.Death) ? level.boss : null;
        double minClosedX = double.PositiveInfinity;
        double maxClosedX = double.NegativeInfinity;
        int closedCount = 0;
        for (int i = 0; i < ents.length; i++)
        {
            var e = ents.getDyn(i);
            if (boss == null && e is dc.en.Mob b && (b is dc.en.mob.boss.KingsHand or dc.en.mob.boss.death.Death) && !b.destroyed && b.life > 0)
                boss = b;
            if (e is dc.en.inter.ForceField ff && !ff.destroyed && ff.closed)
            {
                double fx = (ff.cx + ff.xr) * 24.0;
                if (fx < minClosedX) minClosedX = fx;
                if (fx > maxClosedX) maxClosedX = fx;
                closedCount++;
            }
        }
        if (boss == null || boss.destroyed || boss.life <= 0 || closedCount < 2)
            return;
        double bx = (boss.cx + boss.xr) * 24.0;
        if (!TryClampKingsHandInsideBarrier(bx, minClosedX, maxClosedX, out double clampedX))
            return;
        double by = (boss.cy + boss.yr) * 24.0;
        try
        {
            boss.dx = 0;
            boss.setPosPixel(clampedX, by);
            Serilog.Log.Warning("[Together][Barrier] Clamped {Boss} inside closed ForceField barrier: x={OldX:F1}->{NewX:F1} bounds=[{MinX:F1},{MaxX:F1}]",
                boss.GetType().Name, bx, clampedX, minClosedX, maxClosedX);
        }
        catch
        {
        }
    }

    private static string ScopeOf(NativeWorldWitness w)=>
        CoopWorldScope.Encode(w.Map,w.Run,w.Seed,w.Branch,w.Layout);

    // Briefly prefer the first actual entrant when combat starts.
    private (Level Level,int Peer,long Lease,long Until)? openingArena;
    internal int OpeningArenaPeer(NetNode n,dc.en.Mob mob,long now)
    {
        if(openingArena is not {} a)return 0;
        if(now>a.Until || !n.IsHost || !SameNativeProxy(a.Level,me?._level) || a.Level.destroyed ||
           a.Lease<=0 || n.CombatPlayerLease(a.Peer)!=a.Lease)
        {openingArena=null;return 0;}
        if(!SameNativeProxy(mob._level,a.Level) || !SameNativeProxy(a.Level.boss,mob) || a.Level.game.curCine is {destroyed:false})return 0;
        return a.Peer;
    }

}
