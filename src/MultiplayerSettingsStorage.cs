using System;
using System.IO;
using ModCore.Storage;

namespace DeadCellsMultiplayerMod;

public enum DebugModuleId
{
    MultiplayerModLang,
    CineHooks,
    MultiplayerUI,
    LevelInit,
    MobsSynchronization,
    MinimapReveal,
    LevelExitSync,
    InteractionSync,
    ConnectionUI
}

public sealed class MultiplayerSettingsData
{
    public bool EnableMobsSync { get; set; } = true;
    public bool FreeRoutes { get; set; }
    public double PartyVolume { get; set; } = 0.65;
    public bool HoldTeamScrolls { get; set; }
    public bool ShowPartyMap { get; set; } = true;

    public double MobsInterpolationQuality { get; set; } = 0.20;

    public double MobsHpMultiplier { get; set; } = 1.0;

    public double BossesHpMultiplier { get; set; } = 1.0;

    public bool SyncVerticalPosition { get; set; } = false;

    public bool ModuleMultiplayerModLangEnabled { get; set; } = true;

    public bool ModuleCineHooksEnabled { get; set; } = true;

    public bool ModuleMultiplayerUIEnabled { get; set; } = true;

    public bool ModuleLevelInitEnabled { get; set; } = true;

    public bool ModuleMobsSynchronizationEnabled { get; set; } = true;

    public bool ModuleMinimapRevealEnabled { get; set; } = true;

    public bool ModuleLevelExitSyncEnabled { get; set; } = true;

    public bool ModuleInteractionSyncEnabled { get; set; } = true;

    public bool ModuleConnectionUIEnabled { get; set; } = true;

    public bool DebugPlayerImmortal { get; set; } = false;

    public bool DebugUseExplorersRune { get; set; } = false;

    public bool DebugMobsSyncTrace { get; set; } = false;

    public bool DebugBossSyncTrace { get; set; } = false;

    public bool ShowPerfLogs { get; set; } = false;

    public string DebugStartPerkId { get; set; } = MultiplayerSettingsStorage.NoStartPerkValue;

    public string SavedGuestHeroSkin { get; set; } = string.Empty;

    public string SavedGuestHeroHeadSkin { get; set; } = string.Empty;
}

public static class MultiplayerSettingsStorage
{
    private const string ConfigName = "DeadCellsMultiplayerMod.MultiplayerSettings";
    private const double InterpolationMin = 0.20;
    private const double InterpolationMax = 1.00;
    private const double HpMultiplierMin = RoomHealth.Min;
    private const double HpMultiplierMax = RoomHealth.Max;
    public const string NoStartPerkValue = "None";

    private static readonly object SyncRoot = new();
#if TOGETHER_QA
    // DCCM saves on native restart. A host/guest pair on one install must not
    // race each other or write the player's live settings during a probe.
    private static readonly Config<MultiplayerSettingsData> Config =
        new(ConfigName + (Environment.GetEnvironmentVariable("TOGETHER_QA_INSTANCE") switch
        {
            "guest3" => ".QA6-guest3", "guest4" => ".QA6-guest4",
            _ => Environment.GetEnvironmentVariable("TOGETHER_QA")=="guest" ? ".QA6-guest" : ".QA6-host"
        }));
#else
    private static readonly Config<MultiplayerSettingsData> Config = new(ConfigName);
#endif
    private static bool? _isDebugSectionEnabledCache;

    public static bool IsDebugSectionEnabled
    {
        get
        {
            lock (SyncRoot)
            {
                _isDebugSectionEnabledCache ??= ResolveDebugSectionEnabledUnsafe();
                return _isDebugSectionEnabledCache.Value;
            }
        }
    }

    public static double PartyVolume
    {
        get { lock (SyncRoot) return Clamp(EnsureDataNormalizedUnsafe().PartyVolume,0,1); }
        set
        {
            lock (SyncRoot)
            {
                var data=EnsureDataNormalizedUnsafe();
                double v=Clamp(value,0,1);
                if(Approximately(data.PartyVolume,v))return;
                data.PartyVolume=v;
                SaveUnsafe();
            }
        }
    }

    public static bool HoldTeamScrolls
    {
        get { lock (SyncRoot) return EnsureDataNormalizedUnsafe().HoldTeamScrolls; }
        set
        {
            lock (SyncRoot)
            {
                var data=EnsureDataNormalizedUnsafe();
                if(data.HoldTeamScrolls==value)return;
                data.HoldTeamScrolls=value;
                SaveUnsafe();
            }
        }
    }

    public static bool ShowPartyMap
    {
        get { lock (SyncRoot) return Config.Value?.ShowPartyMap ?? true; }
        set
        {
            lock (SyncRoot)
            {
                var data=EnsureDataNormalizedUnsafe();
                if(data.ShowPartyMap==value)return;
                data.ShowPartyMap=value;
                SaveUnsafe();
            }
        }
    }

    public static bool FreeRoutes
    {
        get { lock (SyncRoot) return EnsureDataNormalizedUnsafe().FreeRoutes; }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.FreeRoutes == value) return;
                data.FreeRoutes = value;
                SaveUnsafe();
            }
        }
    }

    public static bool EnableMobsSync
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().EnableMobsSync;
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.EnableMobsSync == value)
                    return;

                data.EnableMobsSync = value;
                SaveUnsafe();
            }
        }
    }

    public static double MobsInterpolationQuality
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().MobsInterpolationQuality;
        }
        set
        {
            lock (SyncRoot)
            {
                var clamped = Clamp(value, InterpolationMin, InterpolationMax);
                var data = EnsureDataNormalizedUnsafe();
                if (Approximately(data.MobsInterpolationQuality, clamped))
                    return;

                data.MobsInterpolationQuality = clamped;
                SaveUnsafe();
            }
        }
    }

    public static double MobsHpMultiplier
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().MobsHpMultiplier;
        }
        set
        {
            lock (SyncRoot)
            {
                var clamped = Clamp(value, HpMultiplierMin, HpMultiplierMax);
                var data = EnsureDataNormalizedUnsafe();
                if (Approximately(data.MobsHpMultiplier, clamped))
                    return;

                data.MobsHpMultiplier = clamped;
                SaveUnsafe();
            }
        }
    }

    public static double BossesHpMultiplier
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().BossesHpMultiplier;
        }
        set
        {
            lock (SyncRoot)
            {
                var clamped = Clamp(value, HpMultiplierMin, HpMultiplierMax);
                var data = EnsureDataNormalizedUnsafe();
                if (Approximately(data.BossesHpMultiplier, clamped))
                    return;

                data.BossesHpMultiplier = clamped;
                SaveUnsafe();
            }
        }
    }

    public static bool SyncVerticalPosition
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().SyncVerticalPosition;
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.SyncVerticalPosition == value)
                    return;

                data.SyncVerticalPosition = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugPlayerImmortal
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().DebugPlayerImmortal;
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugPlayerImmortal == value)
                    return;

                data.DebugPlayerImmortal = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugUseExplorersRune
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().DebugUseExplorersRune;
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugUseExplorersRune == value)
                    return;

                data.DebugUseExplorersRune = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugMobsSyncTrace
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().DebugMobsSyncTrace;
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugMobsSyncTrace == value)
                    return;

                data.DebugMobsSyncTrace = value;
                SaveUnsafe();
            }
        }
    }

    public static bool DebugBossSyncTrace
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().DebugBossSyncTrace;
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.DebugBossSyncTrace == value)
                    return;

                data.DebugBossSyncTrace = value;
                SaveUnsafe();
            }
        }
    }

    public static bool ShowPerfLogs
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().ShowPerfLogs;
        }
        set
        {
            lock (SyncRoot)
            {
                var data = EnsureDataNormalizedUnsafe();
                if (data.ShowPerfLogs == value)
                    return;

                data.ShowPerfLogs = value;
                SaveUnsafe();
            }
        }
    }

    public static string DebugStartPerkId
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().DebugStartPerkId;
        }
        set
        {
            lock (SyncRoot)
            {
                var normalized = NormalizePerkId(value);
                var data = EnsureDataNormalizedUnsafe();
                if (string.Equals(data.DebugStartPerkId, normalized, StringComparison.Ordinal))
                    return;

                data.DebugStartPerkId = normalized;
                SaveUnsafe();
            }
        }
    }

    public static bool IsModuleEnabled(DebugModuleId moduleId)
    {
        lock (SyncRoot)
        {
            var data = EnsureDataNormalizedUnsafe();
            return moduleId switch
            {
                DebugModuleId.MultiplayerModLang => data.ModuleMultiplayerModLangEnabled,
                DebugModuleId.CineHooks => data.ModuleCineHooksEnabled,
                DebugModuleId.MultiplayerUI => data.ModuleMultiplayerUIEnabled,
                DebugModuleId.LevelInit => data.ModuleLevelInitEnabled,
                DebugModuleId.MobsSynchronization => data.ModuleMobsSynchronizationEnabled,
                DebugModuleId.MinimapReveal => data.ModuleMinimapRevealEnabled,
                DebugModuleId.LevelExitSync => data.ModuleLevelExitSyncEnabled,
                DebugModuleId.InteractionSync => data.ModuleInteractionSyncEnabled,
                DebugModuleId.ConnectionUI => data.ModuleConnectionUIEnabled,
                _ => true
            };
        }
    }

    public static void SetModuleEnabled(DebugModuleId moduleId, bool enabled)
    {
        lock (SyncRoot)
        {
            var data = EnsureDataNormalizedUnsafe();
            var changed = false;
            switch (moduleId)
            {
                case DebugModuleId.MultiplayerModLang:
                    changed = data.ModuleMultiplayerModLangEnabled != enabled;
                    data.ModuleMultiplayerModLangEnabled = enabled;
                    break;
                case DebugModuleId.CineHooks:
                    changed = data.ModuleCineHooksEnabled != enabled;
                    data.ModuleCineHooksEnabled = enabled;
                    break;
                case DebugModuleId.MultiplayerUI:
                    changed = data.ModuleMultiplayerUIEnabled != enabled;
                    data.ModuleMultiplayerUIEnabled = enabled;
                    break;
                case DebugModuleId.LevelInit:
                    changed = data.ModuleLevelInitEnabled != enabled;
                    data.ModuleLevelInitEnabled = enabled;
                    break;
                case DebugModuleId.MobsSynchronization:
                    changed = data.ModuleMobsSynchronizationEnabled != enabled;
                    data.ModuleMobsSynchronizationEnabled = enabled;
                    break;
                case DebugModuleId.MinimapReveal:
                    changed = data.ModuleMinimapRevealEnabled != enabled;
                    data.ModuleMinimapRevealEnabled = enabled;
                    break;
                case DebugModuleId.LevelExitSync:
                    changed = data.ModuleLevelExitSyncEnabled != enabled;
                    data.ModuleLevelExitSyncEnabled = enabled;
                    break;
                case DebugModuleId.InteractionSync:
                    changed = data.ModuleInteractionSyncEnabled != enabled;
                    data.ModuleInteractionSyncEnabled = enabled;
                    break;
                case DebugModuleId.ConnectionUI:
                    changed = data.ModuleConnectionUIEnabled != enabled;
                    data.ModuleConnectionUIEnabled = enabled;
                    break;
            }

            if (changed)
                SaveUnsafe();
        }
    }

    public static void Save()
    {
        lock (SyncRoot)
            SaveUnsafe();
    }

    private static MultiplayerSettingsData EnsureDataNormalizedUnsafe()
    {
        var data = Config.Value ?? new MultiplayerSettingsData();
        bool changed = false;

        var interpolation = Clamp(data.MobsInterpolationQuality, InterpolationMin, InterpolationMax);
        if (!Approximately(data.MobsInterpolationQuality, interpolation))
        {
            data.MobsInterpolationQuality = interpolation;
            changed = true;
        }

        var mobsHp = Clamp(data.MobsHpMultiplier, HpMultiplierMin, HpMultiplierMax);
        if (!Approximately(data.MobsHpMultiplier, mobsHp))
        {
            data.MobsHpMultiplier = mobsHp;
            changed = true;
        }

        var bossesHp = Clamp(data.BossesHpMultiplier, HpMultiplierMin, HpMultiplierMax);
        if (!Approximately(data.BossesHpMultiplier, bossesHp))
        {
            data.BossesHpMultiplier = bossesHp;
            changed = true;
        }

        var normalizedPerkId = NormalizePerkId(data.DebugStartPerkId);
        if (!string.Equals(data.DebugStartPerkId, normalizedPerkId, StringComparison.Ordinal))
        {
            data.DebugStartPerkId = normalizedPerkId;
            changed = true;
        }

        var normalizedGuestSkin = NormalizeSavedCosmeticId(data.SavedGuestHeroSkin);
        if (!string.Equals(data.SavedGuestHeroSkin, normalizedGuestSkin, StringComparison.Ordinal))
        {
            data.SavedGuestHeroSkin = normalizedGuestSkin;
            changed = true;
        }

        var normalizedGuestHead = NormalizeSavedCosmeticId(data.SavedGuestHeroHeadSkin);
        if (!string.Equals(data.SavedGuestHeroHeadSkin, normalizedGuestHead, StringComparison.Ordinal))
        {
            data.SavedGuestHeroHeadSkin = normalizedGuestHead;
            changed = true;
        }

        if (!ReferenceEquals(Config.Value, data))
        {
            Config.Value = data;
            changed = true;
        }

        if (changed)
            SaveUnsafe();

        return data;
    }

    private static bool ResolveDebugSectionEnabledUnsafe()
    {
#if DEBUG
        return true;
#else
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 8 && dir != null; depth++)
            {
                var csprojPath = Path.Combine(dir.FullName, "DeadCellsMultiplayerMod.csproj");
                if (File.Exists(csprojPath))
                {
                    var content = File.ReadAllText(csprojPath);
                    return content.IndexOf("<Debug>true</Debug>", StringComparison.OrdinalIgnoreCase) >= 0;
                }

                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return false;
#endif
    }

    public static string SavedGuestHeroSkin
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().SavedGuestHeroSkin;
        }
        set
        {
            lock (SyncRoot)
            {
                var normalized = NormalizeSavedCosmeticId(value);
                var data = EnsureDataNormalizedUnsafe();
                if (string.Equals(data.SavedGuestHeroSkin, normalized, StringComparison.Ordinal))
                    return;

                data.SavedGuestHeroSkin = normalized;
                SaveUnsafe();
            }
        }
    }

    public static string SavedGuestHeroHeadSkin
    {
        get
        {
            lock (SyncRoot)
                return EnsureDataNormalizedUnsafe().SavedGuestHeroHeadSkin;
        }
        set
        {
            lock (SyncRoot)
            {
                var normalized = NormalizeSavedCosmeticId(value);
                var data = EnsureDataNormalizedUnsafe();
                if (string.Equals(data.SavedGuestHeroHeadSkin, normalized, StringComparison.Ordinal))
                    return;

                data.SavedGuestHeroHeadSkin = normalized;
                SaveUnsafe();
            }
        }
    }

    internal static string NormalizeSavedCosmeticId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 96)
            return string.Empty;

        for (int i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '|' || char.IsControl(ch))
                return string.Empty;
        }

        return trimmed;
    }

    private static string NormalizePerkId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return NoStartPerkValue;

        var trimmed = value.Trim();
        return string.Equals(trimmed, NoStartPerkValue, StringComparison.OrdinalIgnoreCase)
            ? NoStartPerkValue
            : trimmed;
    }

    private static void SaveUnsafe()
    {
        Config.Save();
    }

    private static bool Approximately(double left, double right)
    {
        return Math.Abs(left - right) <= 0.0001;
    }

    private static double Clamp(double value, double min, double max)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return min;
        if (value < min)
            return min;
        if (value > max)
            return max;
        return value;
    }
}
