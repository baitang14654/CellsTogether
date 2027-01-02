using dc;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HaxeProxy.Runtime;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static int placementCursor;
    private static long nextPlacementScan;
    private static readonly List<(Mob Mob,ClientMobState State)> dormantReplicaPlacements=new();
    private static readonly List<dc.libs.heaps.slib.HSprite> temporarilyHiddenMobSprites=new();

    private static void ResetReplicaPlacement()
    {
        nextPlacementScan=placementCursor=0;
        dormantReplicaPlacements.Clear();
    }

    /// <summary>
    /// Native rendering uses the local replica's coordinates to decide whether to wake it.
    /// A culled replica gets no fixedUpdate, so a new host coordinate cannot reach that
    /// path. Move the dormant body independently; never wake it or change anyone's viewport.
    /// The cached out-of-game flag can remain false near a remote combat anchor.
    /// The actual local camera test is the only one relevant to off-screen placement.
    /// </summary>
    private static void AdvanceDormantReplicaPlacement()
    {
        long now=Environment.TickCount64;
        if (now<nextPlacementScan) return;
        nextPlacementScan=now+100;
        dormantReplicaPlacements.Clear();
        lock (Sync)
        {
            if (currentLevel is not {destroyed:false} || !SameNativeMobLevel(currentLevel,ModEntry.me?._level)) return;
            int count=trackedMobs.Count;
            for (int i=0;i<System.Math.Min(count,96);i++)
            {
                if (placementCursor>=count) placementCursor=0;
                var mob=trackedMobs[placementCursor++];
                if (mob!=null && clientMobTargets.TryGetValue(mob,out var target) &&
                    target.Life>0 && target.MaxLife>0)
                    dormantReplicaPlacements.Add((mob,target));
            }
        }

        foreach(var (mob,target) in dormantReplicaPlacements)
        {
            if (mob.destroyed || !SameNativeMobLevel(mob._level,ModEntry.me?._level) ||
                mob._isOnScreen() || !IsMobHostileToPlayers(mob) ||
                BossSyncHelpers.IsBossEncounterCombatant(mob) || IsBossOwnedTransientPart(mob)) continue;
            try
            {
                var x=GetWorldX(mob);
                var y=GetWorldY(mob);
                if (!ReplicaPlacement.ShouldMove(x,y,target.X,target.Y)) continue;
                double arrivalY=target.Y-(mob.hasGravity?ClientGroundedSafeLandingLiftPx:0);
                PlaceReplicaFeet(mob,target.X,arrivalY);
                mob.fallStartY=arrivalY; // A replicated relocation is not a local fall.
                // Position is authoritative; movement and visibility stay with the native
                // viewport next frame. Do not set isOnScreen / isOutOfGame / visible here.
                mob.dx=mob.dy=mob.bdx=mob.bdy=0;
#if TOGETHER_QA
                if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="view645")
                    Log.Information("[QA645][VIEW] dormant relocation id={Id} ({X0:F0},{Y0:F0}) -> ({X1:F0},{Y1:F0})",
                        ApiTryGetSyncId(mob),x,y,target.X,target.Y);
#endif
            }
            catch (Exception ex) { Log.Debug(ex,"[MobSync] Could not place dormant replica"); }
        }
        dormantReplicaPlacements.Clear();
    }

    private static void BeforeRenderAuthority(Hook_Entity.orig_beforeRender orig,Entity entity)
    {
        orig(entity);
        if (!IsClient(LobbySession.NetRef) || !LobbySession._inActualRun ||
            entity is not Mob {destroyed:false,spr:{destroyed:false,visible:true} sprite} mob ||
            !SameNativeMobLevel(mob._level,ModEntry.me?._level) || !IsSyncMob(mob) ||
            !IsMobHostileToPlayers(mob) || BossSyncHelpers.IsBossEncounterCombatant(mob) ||
            IsBossOwnedTransientPart(mob) || IsSyncQuiescedForTransition()) return;
        lock(Sync)
        {
            if(!SameNativeMobLevel(currentLevel,mob._level)) return;
            if(TryGetGuestBoundMobLocked(mob,out _,out var canonical) &&
               !IsClientMobAuthoritativelyConcealedLocked(canonical)) return;
        }
        // Native local generation and summons may create an unbound entity before the
        // host's list arrives. It is not an authoritative enemy. Suppress only the draw.
        sprite.visible=false;
        temporarilyHiddenMobSprites.Add(sprite);
    }

    internal static void FinishRelayFrame()
    {
        FinishSlashDraw();
#if TOGETHER_QA
        try
        {
            if(ModEntry.Instance is {RelayObserved:{destroyed:false} actor} mod)
                mod.InspectRelayDraw(actor.spr is {} observed && temporarilyHiddenMobSprites.Contains(observed));
        }
        finally { RestoreTemporaryMobDraws(); }
#else
        RestoreTemporaryMobDraws();
#endif
    }

    private static void RestoreTemporaryMobDraws()
    {
        foreach(var sprite in temporarilyHiddenMobSprites)
            try { if (!sprite.destroyed) sprite.visible=true; } catch { }
        temporarilyHiddenMobSprites.Clear();
    }
}
