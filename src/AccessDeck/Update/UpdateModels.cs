using System.Globalization;
using System.Text.RegularExpressions;

namespace AccessDeck.Update;

/// <summary>Checks for, installs and cleans up self-updates; <see cref="UpdateService"/> in production, a fake in UI tests.</summary>
public interface IUpdater
{
    /// <summary>The running version (SemVer, without build metadata).</summary>
    string CurrentVersion { get; }

    /// <summary>Asks GitHub (at most once per <see cref="UpdateService.CheckInterval"/>, across launches) for the latest release.</summary>
    Task<UpdateCheckResult> CheckAsync(CancellationToken ct);

    /// <summary>
    /// Downloads release <paramref name="tag"/>, verifies it and replaces the running exe in place (backup kept). Cancellable
    /// until the swap starts. Returns how to restart into the new version.
    /// </summary>
    Task<RestartRequest> PrepareAsync(string tag, CancellationToken ct);

    /// <summary>Deletes backups left by earlier updates (skipping any still in use); returns the deleted file names.</summary>
    IReadOnlyList<string> Cleanup();
}

public enum UpdateCheckStatus { UpToDate, Available, Failed }

/// <summary>Outcome of a check. <see cref="Tag"/> and <see cref="NotesUrl"/> are set when an update is available.</summary>
public sealed record UpdateCheckResult(UpdateCheckStatus Status, DateTimeOffset NextCheck, string? Tag = null, string? NotesUrl = null, string? Error = null);

/// <summary>A release asset that can be installed: exact name, GitHub download URL, size and expected SHA-256.</summary>
public sealed record UpdateOffer(string Tag, SemVersion Version, string AssetName, Uri DownloadUrl, long Size, byte[]? Sha256, Uri? SumsUrl, string NotesUrl);

/// <summary>
/// What <c>Program</c> runs after the cockpit closes for an update: <see cref="ExePath"/> now holds <see cref="ToVersion"/>,
/// and the replaced exe is at <see cref="BackupPath"/> (null when another window had already installed it).
/// </summary>
public sealed record RestartRequest(string ExePath, string FromVersion, string ToVersion, string? BackupPath);

/// <summary>An update that cannot be offered or installed; the message is shown to the user.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Semantic Versioning 2.0 version; build metadata is parsed but ignored, as in SemVer precedence.</summary>
public readonly partial record struct SemVersion(int Major, int Minor, int Patch, string Prerelease = "") : IComparable<SemVersion>
{
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>Parses "1.2.3", "1.2.3-beta.1" or "1.2.3+sha" (no "v" prefix).</summary>
    public static bool TryParse(string? text, out SemVersion version)
    {
        version = default;
        if (text is null || Pattern().Match(text) is not { Success: true } m) return false;
        if (!int.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(m.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(m.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var patch)) return false;
        version = new SemVersion(major, minor, patch, m.Groups[4].Value);
        return true;
    }

    /// <summary>Parses a release tag: "v" followed by a version, e.g. "v0.2.0".</summary>
    public static bool TryParseTag(string? tag, out SemVersion version)
    {
        version = default;
        return tag is ['v', .. var rest] && TryParse(rest, out version);
    }

    public int CompareTo(SemVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c != 0) return Math.Sign(c);
        // A pre-release sorts before its release; identifiers compare numerically when both are numbers, else ordinally.
        if (Prerelease.Length == 0 || other.Prerelease.Length == 0) return (Prerelease.Length == 0).CompareTo(other.Prerelease.Length == 0);
        var (a, b) = (Prerelease.Split('.'), other.Prerelease.Split('.'));
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var aNum = ulong.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out var x);
            var bNum = ulong.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out var y);
            c = (aNum, bNum) switch
            {
                (true, true) => x.CompareTo(y),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a[i], b[i]),
            };
            if (c != 0) return Math.Sign(c);
        }
        return Math.Sign(a.Length.CompareTo(b.Length));
    }

    public static bool operator <(SemVersion l, SemVersion r) => l.CompareTo(r) < 0;
    public static bool operator >(SemVersion l, SemVersion r) => l.CompareTo(r) > 0;
    public static bool operator <=(SemVersion l, SemVersion r) => l.CompareTo(r) <= 0;
    public static bool operator >=(SemVersion l, SemVersion r) => l.CompareTo(r) >= 0;

    public override string ToString() => Prerelease.Length == 0 ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Prerelease}";
}
