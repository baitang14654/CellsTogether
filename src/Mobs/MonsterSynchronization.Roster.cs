using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HaxeProxy.Runtime;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static long nextRosterAt, rosterSerial,nextMissingRosterRepair;
    private static ProgressPages rosterPages=new();
    private static readonly MobRosterFence rosterFence=new();
    private static readonly PersistentRosterMembers<(nint Pointer,int Uid)> unboundRoster=new();

    private static void ResetRoster()
    {
        nextRosterAt=nextMissingRosterRepair=0;
        rosterPages=new();
        rosterFence.Clear();
        unboundRoster.Clear();
    }

    private static void SendAuthoritativeRoster(NetNode net,int generation,long now)
    {
#if TOGETHER_QA
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="ghostold644") return;
#endif
        var scope=ModEntry.Instance?.CurrentWorldScope;
        if (string.IsNullOrEmpty(scope) || !net.HasRemote || !LobbySession._inActualRun || now<nextRosterAt) return;
        nextRosterAt=now+2800;
        string? payload;
        lock (Sync)
        {
            if (currentLevel is not {destroyed:false} || s_levelIdentityToken!=generation) return;
            // Do not use the visible/interest-limited send queue. A dormant, locked
            // or dormant-phase mob still owns its ID and is not safe to retire.
            var ids=IdToMob.Where(p=>!retired.ContainsKey(p.Key) && IsSyncMob(p.Value) &&
                SameNativeMobLevel(p.Value._level,currentLevel)).Select(p=>p.Key);
            payload=MobRosterManifest.Encode(Math.Max(0,nextRuntimeSyncId-1),ids);
        }
        if (payload==null) return;
        foreach(var part in ProgressPages.Encode(payload,++rosterSerial,$"roster|{scope}|{generation}"))
            net.SendTogether(part);
    }

    internal static bool ReceiveAuthoritativeRoster(NetNode net,int sender,string[] fields)
    {
        if (fields[0]!="roster") return false;
        if (net.DrivesCombat || sender!=1 || !MultiplayerSettingsStorage.EnableMobsSync ||
            !LobbySession._inActualRun || IsSyncQuiescedForTransition() || fields.Length!=7 ||
            !CoopWorldScope.Matches(ModEntry.Instance?.CurrentWorldScope??"",fields[1]) ||
            !int.TryParse(fields[2],out int generation) || generation<=0 ||
            !TryGetCurrentLevelIdentityToken(out var localGeneration) || generation!=localGeneration) return true;
        if (rosterPages.Read(fields,"roster") is not {} payload ||
            !MobRosterManifest.TryRead(payload,out var roster) || roster==null) return true;

        List<Mob>? orphans=null;
        long now=Environment.TickCount64;
        bool requestRepair=false;
        lock (Sync)
        {
            if (currentLevel is not {destroyed:false} || !SameNativeMobLevel(currentLevel,ModEntry.me?._level) ||
                !rosterFence.Observe(roster,now)) return true;
            bool complete=roster.Present.All(id=>IsFinalDeath(generation,id) ||
                TryGetTrackedMobBySyncIdLocked(id,out var mob) && mob!=null && !mob.destroyed);
            if (!complete && now>=nextMissingRosterRepair)
            {
                nextMissingRosterRepair=now+4100;
                requestRepair=true;
            }
            var unboundNow=new Dictionary<(nint,int),Mob>();
            foreach(var mob in trackedMobs)
            {
                if (mob==null || mob.destroyed || !SameNativeMobLevel(mob._level,currentLevel) ||
                    BossSyncHelpers.IsBossEncounterCombatant(mob) || IsBossOwnedTransientPart(mob)) continue;
                bool retire;
                if (MobToId.TryGetValue(mob,out int id) && id>0) retire=rosterFence.Absent(id);
                else if (complete && IsMobHostileToPlayers(mob) && mob is not dc.en.mob.MariaCat)
                {
                    var key=(((HaxeProxyBase)mob).HashlinkPointer,mob.__uid);
                    retire=false;
                    if(key.Item1!=0) unboundNow.TryAdd(key,mob);
                }
                else retire=false;
                if (retire) (orphans??=[]).Add(mob);
            }
            foreach(var key in unboundRoster.Observe(complete,now,unboundNow.Keys))
                if(rosterFence.Confirmed && unboundNow.TryGetValue(key,out var orphan))
                    (orphans??=[]).Add(orphan);
#if TOGETHER_QA
            if (currentLevel.isSubLevel && Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="exit644")
                Log.Information("[QA644][ROSTER] Branch receipt gen={Gen} hostCount={Host} through={Through} local={Local} absent={Absent}",
                    generation,roster.Present.Count,roster.IssuedThrough,trackedMobs.Count,orphans?.Count??0);
#endif
        }

        if (requestRepair) net.SendTogether($"repair|{generation}|2|1");
        if (orphans==null) return true;
        var nativeSeen=new HashSet<nint>();
        int count=0;
        foreach (var orphan in orphans)
        {
            if (orphan.destroyed || !nativeSeen.Add(((HaxeProxyBase)orphan).HashlinkPointer)) continue;
            try
            {
                if (orphan.cd!=null) TryInterruptMobSkillsSafe(orphan,clearClientAttackState:true);
                orphan.aTarget=null;
            }
            catch (Exception) { /* Disposal below still owns cleanup. */ }
            try
            {
                // This is a despawn, not a kill. Do not drop loot or grant curse credit.
                RunWithSuppressedMobDieSend(orphan.destroy);
                lock(Sync) RemoveTrackedMobLocked(orphan,"complete_roster_absent");
                count++;
            }
            catch (Exception ex) { Log.Debug(ex,"[Together] Roster disposal deferred"); }
        }
        if(count>0) Log.Information("[Together] Removed {Count} non-authoritative mob replica(s) gen={Gen} hostRoster={Size}",count,generation,roster.Present.Count);
        return true;
    }
}
