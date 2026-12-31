using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using ModCore.Utilities;
namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
public partial class MobsSynchronization
{
    private static bool IsNativeMobConcealed(Mob mob) =>
        mob.hidden ||
        mob is SewerTtcl {isInGround:true} ||
        mob is BeholderTtcl {_isInGround:true} ||
        mob is AxeStatue {isAwake:false} ||
        mob is HauntedArmor {awaken:false};

    // TimeKeeperBot natively returns true from canBeHitBy while hidden (smoke bomb re-hide
    // mid-fight); blocking hits on its hidden bit makes it invulnerable during smoke bombs.
    internal static bool IsMobDamageBlockedByConcealment(bool isConcealed, bool isTimeKeeperBot) =>
        isConcealed && !isTimeKeeperBot;

    private static bool IsNativeMobDamageBlockedByConcealment(Mob mob) =>
        IsMobDamageBlockedByConcealment(IsNativeMobConcealed(mob), mob is TimeKeeperBot);

    private static bool IsClientMobAuthoritativelyConcealedLocked(Mob mob)
    {
        if(mob is TimeKeeperBot)return false;
        if(HasResidentBranchPresentation(mob) && TryGetMobSyncId(mob,out int id) &&
           residentConcealment.TryGetValue(id,out bool residentHidden))return residentHidden;
        if(clientMobTargets.TryGetValue(mob,out var state) && state.HasAuthoritativeStatePayload)
        {
            ParseMobMetaStateCore(state.StatePayload,out _,out bool hidden,out _);
            return hidden;
        }
        return IsNativeMobConcealed(mob);
    }

    // Ephemeral child mobs spawned locally by an active replica in a verified separate branch
    // (or Training Room statues) do not exist on the host's parked sublevel; allow the guest
    // who owns that branch presentation to damage and kill them locally.
    private static bool IsEphemeralBranchChildMob(Mob mob)
    {
        if(mob is Spawnling or S_WallEggWorm or S_Worm or Worm or EliteSideKick)return true;
        try { return mob._level?.game?.isTraining() == true; }
        catch { return false; }
    }

    private static bool IsClientInVerifiedResidentBranch(dc.pr.Level? level) =>
        level is {destroyed:false} &&
        LobbySession.NetRef is {IsAlive:true,DrivesCombat:false} n &&
        residentWireSession==n &&
        residentPresentationUntil>=Environment.TickCount64 &&
        SameNativeMobLevel(residentPresentationLevel,level) &&
        ModEntry.Instance?.IsClientAwayFromHostInResidentBranch(n,ModEntry.CurrentNativeWorld(level))==true;

    private static bool IsLocalOnlyEphemeralBranchMob(Mob? mob)
    {
        if(mob is not {destroyed:false} || !IsClient(LobbySession.NetRef) || !IsSyncMob(mob) ||
           !IsEphemeralBranchChildMob(mob) || !IsClientInVerifiedResidentBranch(mob._level))
            return false;
        return !TryGetMobSyncId(mob,out int id) || id<=0;
    }

    private static void ApplyNativeConcealment(Mob mob,bool concealed)
    {
        applyingNativeConcealment++;
        try { ApplyNativeConcealmentCore(mob,concealed); }
        finally { applyingNativeConcealment--; }
    }

    private static void ApplyNativeConcealmentCore(Mob mob,bool concealed)
    {
        bool burrowed=mob is SewerTtcl {isInGround:true} or BeholderTtcl {_isInGround:true};
        if(mob is SewerTtcl ttcl && ttcl.isInGround!=concealed)
        {
            // Invoke the native Haxe setter so sprScaleY, hei, radius and affect 5 (invincible)
            // update together; raw field assignment leaves the tentacle invisible & invulnerable.
            try { ttcl.set_isInGround(concealed); }
            catch { ttcl.isInGround=concealed; }
        }
        if(mob is BeholderTtcl bossTtcl && bossTtcl._isInGround!=concealed)
            bossTtcl._isInGround=concealed;
        if(!concealed && mob is HauntedArmor armor && !armor.awaken)
        {
            try { armor.awake(); } catch { }
            armor.awaken=true;
        }
        if(!concealed && mob is AxeStatue statue && !statue.isAwake)
        {
            if(!statue.isRevealed)
            {
                try { statue.reveal(); } catch { }
            }
            if(!statue.isAwake && !SameNativeMobLevel(statue._level,ModEntry.me?._level))
            {
                // Parked host level does not tick Level.cm; finalize awake state directly so
                // branch hits are never blocked by !canBeHit().
                statue.isRevealed=true;
                statue.isAwake=true;
                statue.hidden=false;
                statue.visible=true;
            }
        }
        if(!concealed && mob.hidden && mob is Scorpio or WormZombie or Mimic or FlyZombie or Tick or NunchuckPitcher or BootlegBase or EliteSideKick or TimeKeeperBot)
        {
            try { mob.reveal(); } catch { }
        }
        // Only undo actual concealed state. Ordinary vanilla invisible or off-screen
        // entities must not all become visible just because a packet's hidden bit is 0.
        if(mob.hidden==concealed && burrowed==concealed && (concealed || !IsResidentWakeActor(mob) || mob.visible)) return;
        mob.hidden=concealed;
        mob.visible=!concealed;
        if(!concealed && mob.spr is {destroyed:false} sprite && sprite.alpha<=0.01)
            sprite.alpha=1.0;
    }

    private static bool CanGuestDamageRoomMob(Mob mob)
    {
        lock(Sync)
        {
            if(currentLevel==null || !SameNativeMobLevel(mob._level,currentLevel))
                return false;
            if(TryGetGuestBoundMobLocked(mob,out _,out var canonical))
                return !IsClientMobAuthoritativelyConcealedLocked(canonical);
            return IsEphemeralBranchChildMob(mob) && IsClientInVerifiedResidentBranch(mob._level);
        }
    }
}
