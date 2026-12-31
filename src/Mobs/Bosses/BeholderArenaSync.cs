using System.Globalization;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod.Mobs.Bosses;

/// <summary>
/// Boss-specific adapter for Conjunctivius (internal type <c>dc.en.mob.boss.Beholder</c>).
/// </summary>
/// <remarks>
/// The player running the arena publishes the native vulnerability,
/// hiding, platform and tentacle-skill decisions. Other players run their
/// own local effects and bind the resulting tentacles to the mob registry.
/// Only the registry carries per-entity IDs, health, deaths and despawns.
/// </remarks>
internal static class BeholderArenaSync
{
    internal const string VulnerablePrefix = "bvul:";
    internal const string PlatformsPrefix = "bplat:";
    internal const string HiddenPrefix = "bhide:";
    internal const string WavePrefix = "bwave:";
    private sealed class Encounter
    {
        public TentacleWave Created;
        public TentacleWave Announced;
        public int Applied;
        public long MissingSince;
        public bool Replaying;
        public bool Repaired;
        public bool InShield;
    }
    private static readonly ConditionalWeakTable<Beholder,Encounter> Encounters = new();

    // v35 HL 29075 calls this native factory from the tentacles skill.
    // An intro that ended late can swallow the whole one-shot skill event.
    // Remember the actual batch, never infer a count from a health ratio.
    private static void OnTentacles(Hook_Beholder.orig_createTentacles orig, Beholder boss, int count, bool sweep)
    {
        if (LobbySession.NetRef is not {IsAlive:true} net || !MultiplayerSettingsStorage.EnableMobsSync ||
            boss._level?.map?.id?.ToString() != "BeholderPit")
        {
            orig(boss,count,sweep);
            return;
        }
        var state = Encounters.GetOrCreateValue(boss);
        if (!net.DrivesCombat && !state.Replaying && state.Repaired && state.InShield) return;
        orig(boss,count,sweep);
        if (net.DrivesCombat)
            state.Created = new TentacleWave(System.Math.Max(state.Created.Number,state.Applied)+1, count, sweep);
        else if (state.InShield && state.Announced.Valid)
            state.Applied = state.Announced.Number;
    }

    private static bool HasLiveTentacles(Beholder boss)
    {
        if (boss._level?.entities is not {} list || list.length > 8000) return true;
        for (int i=0; i<list.length; i++)
            if (list.getDyn(i) is BeholderTtcl {destroyed:false,life:>0}) return true;
        return false;
    }

    // Run after the registry pass on the main thread, never while iterating
    // its dictionaries. Let the original skill arrive first. A missing batch
    // is recreated once with the real boss as parent and bound by the roster.
    internal static void TickReplica(NetNode net, dc.pr.Level? level, long now)
    {
        if (net.DrivesCombat || !MultiplayerSettingsStorage.EnableMobsSync ||
            level is not {destroyed:false, boss:Beholder {destroyed:false,life:>0,bHidden:true,isDying:false} boss} ||
            !Encounters.TryGetValue(boss,out var state) || !state.InShield ||
            !state.Announced.Valid || state.Applied >= state.Announced.Number ||
            level.game?.curCine is {destroyed:false} || boss.bossRoom == null || boss.cd?.fastCheck == null ||
            level.map?.id?.ToString() != "BeholderPit" || net.LocalSeat is not {} group ||
            !group.World.SameGrid(ModEntry.CurrentNativeWorld(level))) return;
        var wave = state.Announced;
        if (HasLiveTentacles(boss)) { state.Applied = wave.Number; return; }
        if (state.MissingSince == 0) state.MissingSince = now;
        if (now-state.MissingSince < 360) return;
        state.Replaying = true;
        state.Applied = wave.Number;
        try
        {
            boss.createTentacles(wave.Count,wave.Sweep);
            state.Repaired = true;
            MobsSynchronization.MobsSynchronization.RefreshCombatRoster(net,group.World.Generation);
            Serilog.Log.Information("[Relay] Recovered missing native Beholder wave {Wave} count={Count}",wave.Number,wave.Count);
        }
        finally { state.Replaying = false; }
    }


    /// <summary>Last value native <c>canBeHitBy</c> returned on the host, per boss instance.</summary>
    private static readonly ConditionalWeakTable<Beholder, StrongBox<bool>> HostVulnerable = new();

    /// <summary>Last value the host passed to <c>setPlatformsState</c>, per boss instance.</summary>
    private static readonly ConditionalWeakTable<Beholder, StrongBox<bool>> HostPlatformsUp = new();

    /// <summary>Authoritative vulnerability received from the host, per client replica.</summary>
    private static readonly ConditionalWeakTable<Beholder, StrongBox<bool>> ClientVulnerable = new();

    /// <summary>Last platform state this client actually applied, so re-sends are inert.</summary>
    private static readonly ConditionalWeakTable<Beholder, StrongBox<bool>> ClientAppliedPlatforms = new();

    private static bool _hooksInstalled;

    internal static void InstallHooks()
    {
        if (_hooksInstalled)
            return;
        _hooksInstalled = true;

        try
        {
            Hook_Beholder.createTentacles += OnTentacles;
            Hook_Beholder.canBeHitBy += Hook_Beholder_canBeHitBy;
            Hook_Beholder.setPlatformsState += Hook_Beholder_setPlatformsState;
            BossSyncDiag.Trace("beholder arena hooks installed");
        }
        catch (Exception ex)
        {
            // A generated-binding mismatch must never stop the rest of mob sync from initializing.
            _hooksInstalled = false;
            Serilog.Log.Warning(ex, "[BossSync] Beholder arena hooks unavailable");
        }
    }

    private static bool Hook_Beholder_canBeHitBy(Hook_Beholder.orig_canBeHitBy orig, Beholder self, Entity by)
    {
        var native = orig(self, by);
        if (self == null)
            return native;

        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return native;

        if (net.DrivesCombat)
        {
            // Observe only. The host's own fight is untouched; we just remember what it decided so
            // the state can be published with the boss snapshot.
            Remember(HostVulnerable, self, native);
            return native;
        }

        // Client: the host is authoritative. Returning the host's value in BOTH directions is
        // deliberate. Clamping only to false would stop the client from landing hits (and therefore
        // from reporting damage at all) during a phase the host considers vulnerable, which reads
        // as an invulnerable boss just the same. Until a host value arrives, native behaviour
        // stands.
        if (ClientVulnerable.TryGetValue(self, out var box) && box != null)
            return box.Value;

        return native;
    }

    private static void Hook_Beholder_setPlatformsState(Hook_Beholder.orig_setPlatformsState orig, Beholder self, bool state)
    {
        orig(self, state);
        if (self == null)
            return;

        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return;

        if (net.DrivesCombat)
        {
            Remember(HostPlatformsUp, self, state);
            BossSyncDiag.Trace("beholder platforms host state={State}", state);
            return;
        }

        // A client can also reach this natively (its replica runs its own phase scripts). Record it
        // as the applied value so an identical authoritative re-send does not replay the change.
        Remember(ClientAppliedPlatforms, self, state);
    }

    /// <summary>Host: append the observed arena state to the boss's authoritative snapshot.</summary>
    internal static void AppendState(List<string> parts, Mob mob)
    {
        if (parts == null || mob is not Beholder beholder)
            return;

        // A phase may end without the owner attempting a hit. Sampling the
        // native v35 gate also refreshes replicas after the last tentacle
        // dies. The query checks bHidden, canBeHit, cooldown and isDying.
        if (LobbySession.NetRef?.DrivesCombat==true && ModEntry.me is {destroyed:false} hero &&
            hero._level==beholder._level && !beholder.destroyed && beholder.cd?.fastCheck!=null)
            parts.Add(VulnerablePrefix + (beholder.canBeHitBy(hero) ? "1" : "0"));
        else if (HostVulnerable.TryGetValue(beholder, out var vuln) && vuln != null)
            parts.Add(VulnerablePrefix + (vuln.Value ? "1" : "0"));

        parts.Add(HiddenPrefix + (beholder.bHidden ? "1" : "0"));
        if (beholder.bHidden && Encounters.TryGetValue(beholder,out var state) &&
            state.Created.Valid && HasLiveTentacles(beholder))
            parts.Add(WavePrefix+state.Created.Wire);
        if (HostPlatformsUp.TryGetValue(beholder, out var platforms) && platforms != null)
            parts.Add(PlatformsPrefix + (platforms.Value ? "1" : "0"));
    }

    /// <summary>Client: adopt the authoritative arena state parsed from the boss snapshot.</summary>
    internal static void ApplyState(Mob mob, bool? vulnerable, bool? platformsUp, bool? hidden, TentacleWave wave)
    {
        if (mob is not Beholder beholder)
            return;

        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive || net.DrivesCombat)
            return;

        if (vulnerable.HasValue)
        {
            var hadPrevious = ClientVulnerable.TryGetValue(beholder, out var previous) && previous != null;
            if (!hadPrevious || previous!.Value != vulnerable.Value)
            {
                Remember(ClientVulnerable, beholder, vulnerable.Value);
                BossSyncDiag.Trace("beholder vulnerability applied vulnerable={Vulnerable}", vulnerable.Value);
            }
        }

        // v35 toggleVisibility also expels ammo and starts camera/phase scripts.
        // Only mirror its contact and tracking flags. Platforms may move on their
        // own during cinematics and are not a reliable indicator of hiding.
        if (hidden.HasValue && !beholder.isDying && beholder.life > 0)
        {
            var state = Encounters.GetOrCreateValue(beholder);
            if (!hidden.Value)
            {
                state.Announced = default;
                state.Repaired = false;
                state.MissingSince = 0;
            }
            else
            {
                if (!state.InShield) beholder.deleteAllSpikes();
                if (wave.Valid && wave.Number > state.Announced.Number)
                {
                    state.Announced = wave;
                    state.MissingSince = 0;
                }
            }
            state.InShield = hidden.Value;
            beholder.bHidden = hidden.Value;
            beholder.hasEntityTouchChecks = !hidden.Value;
            beholder.cameraTrackingDisabled = hidden.Value;
        }

        if (!platformsUp.HasValue)
            return;

        // Platform state changes collision, so only drive it when it actually differs from what
        // this replica last applied; calling it every snapshot would restart the native transition.
        var alreadyApplied = ClientAppliedPlatforms.TryGetValue(beholder, out var applied) &&
                             applied != null &&
                             applied.Value == platformsUp.Value;
        if (alreadyApplied)
            return;

        try
        {
            beholder.setPlatformsState(platformsUp.Value);
            Remember(ClientAppliedPlatforms, beholder, platformsUp.Value);
            BossSyncDiag.Trace("beholder platforms applied state={State}", platformsUp.Value);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[BossSync] Beholder setPlatformsState apply failed");
        }
    }

    /// <summary>Drops per-encounter state so a later fight cannot inherit the previous one.</summary>
    internal static void Reset()
    {
        Encounters.Clear();
        HostVulnerable.Clear();
        HostPlatformsUp.Clear();
        ClientVulnerable.Clear();
        ClientAppliedPlatforms.Clear();
    }

    /// <summary>
    /// Updates in place when an entry already exists.
    /// </summary>
    /// <remarks>
    /// <c>canBeHitBy</c> is called many times per frame during a fight (once per attempted hit), and
    /// a Remove+Add with a fresh StrongBox on every one of those calls put avoidable allocation
    /// pressure directly in the hottest boss path. Mutating the existing box costs nothing and is
    /// safe here: every caller is on the game main thread, and the payload is a single bool.
    /// </remarks>
    private static void Remember(ConditionalWeakTable<Beholder, StrongBox<bool>> table, Beholder key, bool value)
    {
        if (table.TryGetValue(key, out var existing) && existing != null)
        {
            existing.Value = value;
            return;
        }

        table.Add(key, new StrongBox<bool>(value));
    }
}
