namespace DeadCellsMultiplayerMod;

/// <summary>
/// One authoritative identity for main-menu branding, packaging, log diagnostics, and the network handshake.
/// All version constants are generated from the repository's version.props.
/// </summary>
internal static partial class BuildInfo
{
    /// <summary>
    /// Formats just the version tag portion (e.g. "Alpha 6.4 (v1.0.11)" or "v1.0.11").
    /// </summary>
    internal static string FormatTitleVersionTag(string? displayVersion, string? semVer)
    {
        var display = displayVersion?.Trim() ?? string.Empty;
        var numeric = semVer?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(display))
            return string.IsNullOrEmpty(numeric) ? string.Empty : $"v{numeric}";

        if (string.IsNullOrEmpty(numeric) ||
            display.Contains(numeric, StringComparison.OrdinalIgnoreCase))
        {
            return display;
        }

        return $"{display} (v{numeric})";
    }

    /// <summary>
    /// Formats the main-menu brand label shown on Dead Cells' TitleScreen.
    /// </summary>
    internal static string FormatTitleBanner(string? englishName, string? displayVersion, string? semVer)
    {
        var name = string.IsNullOrWhiteSpace(englishName) ? "Cells Together" : englishName.Trim();
        var versionTag = FormatTitleVersionTag(displayVersion, semVer);
        return string.IsNullOrEmpty(versionTag) ? name : $"{name}  {versionTag}";
    }

    // The mainline display label already includes both the brand and the version.
    // Keep the two elements separate so the menu can still scale and tint them independently.
    private static readonly bool FullLabel = DisplayVersion.EndsWith(" " + SemVer, StringComparison.Ordinal);
    internal static string TitleName => FullLabel ? DisplayVersion[..^(SemVer.Length + 1)] : EnglishName;
    internal static string TitleVersionTag => FullLabel ? SemVer : FormatTitleVersionTag(DisplayVersion, SemVer);
    internal static string TitleBannerText => FullLabel ? DisplayVersion : FormatTitleBanner(EnglishName, DisplayVersion, SemVer);
}
