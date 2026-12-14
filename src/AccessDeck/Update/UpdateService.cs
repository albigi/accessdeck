using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccessDeck.Config;
using AccessDeck.Http;

namespace AccessDeck.Update;

/// <summary>
/// Self-update from this repository's GitHub releases: a throttled check of the latest release; then download, SHA-256
/// verification and an in-place swap of the running exe (<see cref="File.Replace(string, string, string?, bool)"/>, backup
/// kept); then a restart in the same console (<see cref="Relaunch"/>). Only published single-file builds on Windows
/// update themselves (<see cref="ForThisProcess"/>).
/// </summary>
public sealed class UpdateService : IUpdater
{
    // The update source is deliberately compile-time constant: no config setting, environment variable or option can
    // point the updater at another repository or host.
    public const string RepositoryUrl = "https://github.com/albigi/accessdeck";
    public const string Feed = "https://api.github.com/repos/albigi/accessdeck";
    /// <summary>Every downloaded asset URL must start with this.</summary>
    public const string DownloadPrefix = RepositoryUrl + "/releases/download/";
    public const string ReleasesPage = RepositoryUrl + "/releases/latest";

    /// <summary>Set for the restarted process only: the version it was updated from (informational; drives a log line).</summary>
    public const string UpdatedFromVariable = "ACCESSDECK_UPDATED_FROM";
    /// <summary><c>AssemblyMetadata</c> key the csproj adds to published single-file builds.</summary>
    public const string SingleFileMarker = "AccessDeck.SingleFile";
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private const string ProductName = "AccessDeck";
    private const string OriginalFileName = "accessdeck.dll";
    private const string CacheFileName = "update-check.json";
    private const string SumsAssetName = "SHA256SUMS.txt";
    private const string GitHubJson = "application/vnd.github+json";
    private const string Binary = "application/octet-stream";
    private const long MaxAssetSize = 512L * 1024 * 1024;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions CacheJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly HttpClient _http;
    private readonly SemVersion _current;
    private readonly string _exePath;
    private readonly string _cachePath;
    private readonly string _assetName;
    private readonly Func<DateTimeOffset> _clock;

    public string CurrentVersion { get; }

    /// <param name="handler">Test seam; it answers requests to the real (constant) GitHub URLs.</param>
    internal UpdateService(string currentVersion, string exePath, string cacheDir, Architecture arch,
        HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null)
    {
        if (!SemVersion.TryParse(currentVersion, out _current)) throw new ArgumentException($"'{currentVersion}' is not a version.", nameof(currentVersion));
        CurrentVersion = _current.ToString();
        _exePath = Path.GetFullPath(exePath);
        _cachePath = Path.Combine(cacheDir, CacheFileName);
        _assetName = AssetName(arch) ?? throw new ArgumentException($"No AccessDeck build for {arch}.", nameof(arch));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            // System proxy (the default) with the signed-in user's credentials, as browsers do on corporate networks.
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            // Applies to buffered (metadata) responses only; the exe download is streamed.
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(ProductName, CurrentVersion));
    }

    /// <summary>
    /// The updater for this process; null when it can't update itself: not Windows, not a published single-file build
    /// (e.g. <c>dotnet run</c>) or an architecture without a release asset.
    /// </summary>
    public static UpdateService? ForThisProcess()
    {
        if (!OperatingSystem.IsWindows() || !IsSingleFileBuild || Environment.ProcessPath is not { } exe) return null;
        if (AssetName(RuntimeInformation.OSArchitecture) is null || !SemVersion.TryParse(Options.AppVersion, out _)) return null;
        return new UpdateService(Options.AppVersion, exe, AppState.Directory, RuntimeInformation.OSArchitecture);
    }

    internal static bool IsSingleFileBuild
        => typeof(UpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Any(a => a is { Key: SingleFileMarker, Value: "true" });

    /// <summary>Release asset for the OS architecture (an x64 build emulated on Arm64 moves to the native build).</summary>
    internal static string? AssetName(Architecture arch) => arch switch
    {
        Architecture.X64 => "accessdeck-win-x64.exe",
        Architecture.Arm64 => "accessdeck-win-arm64.exe",
        _ => null,
    };

    #region Check

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct)
    {
        var now = _clock();
        // One request per interval across all launches: anonymous API calls are limited per IP (shared corporate NAT).
        var cache = LoadCache();
        if (cache is not null && cache.CheckedAt <= now.AddMinutes(1) && now < Min(cache.NextCheck, cache.CheckedAt.AddDays(1)))
            return Result(cache.LatestTag, cache.NotesUrl, cache.NextCheck);

        var next = now + CheckInterval;
        try
        {
            using var timeout = WithTimeout(ct, MetadataTimeout);
            using var response = await GetAsync(new Uri($"{Feed}/releases/latest"), GitHubJson, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (RetryAt(response) is { } retry && retry > next) next = retry;
                SaveCache(new CheckCache(now, next, cache?.LatestTag, cache?.NotesUrl));
                return new UpdateCheckResult(UpdateCheckStatus.Failed, next, Error: $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }
            var release = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            UpdateOffer offer;
            try { offer = ParseRelease(release, _assetName); }
            catch (UpdateException ex)
            {
                // An incomplete or unexpected release is never offered; it is only worth a warning if it would be an update.
                SaveCache(new CheckCache(now, next, null, null));
                return SemVersion.TryParseTag(release.Str("tag_name"), out var v) && v > _current
                    ? new UpdateCheckResult(UpdateCheckStatus.Failed, next, Error: ex.Message)
                    : new UpdateCheckResult(UpdateCheckStatus.UpToDate, next);
            }
            SaveCache(new CheckCache(now, next, offer.Tag, offer.NotesUrl));
            return Result(offer.Tag, offer.NotesUrl, next);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            SaveCache(new CheckCache(now, next, cache?.LatestTag, cache?.NotesUrl));
            return new UpdateCheckResult(UpdateCheckStatus.Failed, next, Error: ex is OperationCanceledException ? "GitHub did not answer in time." : ex.Message);
        }
    }

    private UpdateCheckResult Result(string? tag, string? notesUrl, DateTimeOffset next)
        => SemVersion.TryParseTag(tag, out var v) && v > _current
            ? new UpdateCheckResult(UpdateCheckStatus.Available, next, tag, notesUrl ?? ReleasesPage)
            : new UpdateCheckResult(UpdateCheckStatus.UpToDate, next);

    /// <summary>
    /// The installable asset of a GitHub release object; throws <see cref="UpdateException"/> for drafts, pre-releases,
    /// malformed tags, a missing asset, an asset hosted elsewhere or a release without a SHA-256 for the asset.
    /// </summary>
    internal static UpdateOffer ParseRelease(JsonNode? release, string assetName)
    {
        var tag = release.Str("tag_name") ?? "";
        if (!SemVersion.TryParseTag(tag, out var version)) throw new UpdateException($"Release tag '{tag}' is not v<major>.<minor>.<patch>.");
        if (release.Bool("draft") == true || release.Bool("prerelease") == true) throw new UpdateException($"Release {tag} is a draft or pre-release.");
        var asset = release.Items("assets").FirstOrDefault(a => a.Str("name") == assetName)
            ?? throw new UpdateException($"Release {tag} has no {assetName}.");
        if (asset.Str("state") is { } state && state != "uploaded") throw new UpdateException($"Release {tag}: {assetName} is not fully uploaded.");
        var url = AssetUrl(asset, tag);
        var size = asset.At("size") is JsonValue s && s.TryGetValue<long>(out var n) ? n : 0;
        if (size is <= 0 or > MaxAssetSize) throw new UpdateException($"Release {tag}: {assetName} has an unexpected size.");
        var sha = asset.Str("digest") is { } digest && digest.StartsWith("sha256:", StringComparison.Ordinal) ? Sha256Hex(digest[7..]) : null;
        var sums = sha is null ? release.Items("assets").Where(a => a.Str("name") == SumsAssetName).Select(a => AssetUrl(a, tag)).FirstOrDefault() : null;
        if (sha is null && sums is null) throw new UpdateException($"Release {tag} publishes no SHA-256 for {assetName}.");
        var notes = release.Str("html_url") is { } html && html.StartsWith(RepositoryUrl + "/releases/", StringComparison.Ordinal) ? html : ReleasesPage;
        return new UpdateOffer(tag, version, assetName, url, size, sha, sums, notes);
    }

    private static Uri AssetUrl(JsonNode asset, string tag)
        => Uri.TryCreate(asset.Str("browser_download_url"), UriKind.Absolute, out var uri) && uri.AbsoluteUri.StartsWith(DownloadPrefix, StringComparison.Ordinal)
            ? uri
            : throw new UpdateException($"Release {tag}: {asset.Str("name")} is not hosted on {RepositoryUrl}.");

    /// <summary>The hash for <paramref name="assetName"/> in a SHA256SUMS.txt ("&lt;hex&gt;  &lt;name&gt;" lines).</summary>
    internal static byte[]? ParseSums(string text, string assetName)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 65 && line[64] == ' ' && line[65..].TrimStart().TrimStart('*') == assetName) return Sha256Hex(line[..64]);
        }
        return null;
    }

    private static byte[]? Sha256Hex(string hex)
    {
        if (hex.Length != 64) return null;
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { return null; }
    }

    private static DateTimeOffset? RetryAt(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retry) return retry.Delta is { } delta ? DateTimeOffset.UtcNow + delta : retry.Date;
        return response.Headers.TryGetValues("x-ratelimit-reset", out var values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) && epoch < 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(epoch)
                : null;
    }

    private sealed record CheckCache(DateTimeOffset CheckedAt, DateTimeOffset NextCheck, string? LatestTag, string? NotesUrl);

    private CheckCache? LoadCache()
    {
        try { return File.Exists(_cachePath) ? JsonSerializer.Deserialize<CheckCache>(File.ReadAllText(_cachePath), CacheJson) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void SaveCache(CheckCache cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var temp = $"{_cachePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(cache, CacheJson));
            File.Move(temp, _cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    #endregion

    #region Install

    public async Task<RestartRequest> PrepareAsync(string tag, CancellationToken ct)
    {
        try { return await PrepareCoreAsync(tag, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var reason = ex is OperationCanceledException ? "GitHub did not answer in time." : ex.Message;
            throw new UpdateException($"{reason}\n\nYou can also download the update from {ReleasesPage}", ex);
        }
    }

    private async Task<RestartRequest> PrepareCoreAsync(string tag, CancellationToken ct)
    {
        if (!SemVersion.TryParseTag(tag, out var target) || target <= _current) throw new UpdateException($"{tag} is not newer than v{CurrentVersion}.");

        // Re-read the release the user confirmed by its tag (never "latest"), with the hash kept in memory only.
        UpdateOffer offer;
        byte[] sha;
        using (var timeout = WithTimeout(ct, MetadataTimeout))
        {
            using var response = await GetAsync(new Uri($"{Feed}/releases/tags/{Uri.EscapeDataString(tag)}"), GitHubJson, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new UpdateException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for release {tag}.");
            offer = ParseRelease(JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token)), _assetName);
            if (offer.Tag != tag) throw new UpdateException($"GitHub returned release {offer.Tag} instead of {tag}.");
            sha = offer.Sha256 ?? await ReadSumsAsync(offer, timeout.Token);
        }

        using var installLock = TryLock(_exePath) ?? throw new UpdateException("Another AccessDeck is updating this installation. Try again in a minute.");
        // Another window may have installed this (or a newer) version meanwhile: never download again, never downgrade.
        if (ReadVersion(_exePath) is { } installed && installed >= target)
            return new RestartRequest(_exePath, CurrentVersion, installed.ToString(), null);

        var staged = _exePath + ".new";
        var temp = Directory.CreateTempSubdirectory("accessdeck-update-");
        try
        {
            var download = Path.Combine(temp.FullName, offer.AssetName);
            await DownloadAsync(offer, sha, download, ct);
            Stage(download, staged, sha, target);
            // Last point where Esc cancels: the swap below completes or rolls back.
            ct.ThrowIfCancellationRequested();
            var backup = await CommitAsync(staged);
            return new RestartRequest(_exePath, CurrentVersion, target.ToString(), backup);
        }
        finally
        {
            TryDelete(staged);
            try { temp.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<byte[]> ReadSumsAsync(UpdateOffer offer, CancellationToken ct)
    {
        using var response = await GetAsync(offer.SumsUrl!, Binary, ct);
        if (!response.IsSuccessStatusCode) throw new UpdateException($"Couldn't read {SumsAssetName} of {offer.Tag} ({(int)response.StatusCode}).");
        return ParseSums(await response.Content.ReadAsStringAsync(ct), offer.AssetName)
            ?? throw new UpdateException($"{SumsAssetName} of {offer.Tag} lists no SHA-256 for {offer.AssetName}.");
    }

    /// <summary>Streams the asset to <paramref name="path"/>, hashing as it goes and refusing more bytes than the release lists.</summary>
    private async Task DownloadAsync(UpdateOffer offer, byte[] sha, string path, CancellationToken ct)
    {
        using var timeout = WithTimeout(ct, DownloadTimeout);
        using var response = await GetAsync(offer.DownloadUrl, Binary, timeout.Token, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) throw new UpdateException($"Download of {offer.AssetName} failed: {(int)response.StatusCode} {response.ReasonPhrase}.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var source = await response.Content.ReadAsStreamAsync(timeout.Token))
        await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            var buffer = new byte[1 << 16];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, timeout.Token)) > 0)
            {
                total += read;
                if (total > offer.Size) throw new UpdateException($"The download is larger than {offer.AssetName} in the release; nothing was changed.");
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }
            if (total != offer.Size) throw new UpdateException("The download is incomplete; nothing was changed.");
        }
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), sha))
            throw new UpdateException($"The SHA-256 of the download doesn't match release {offer.Tag}; nothing was changed.");
    }

    /// <summary>
    /// Copies the verified download next to the exe, verifies the copy again and checks its version resource. The staged
    /// exe is never executed.
    /// </summary>
    private static void Stage(string download, string staged, byte[] sha, SemVersion target)
    {
        File.Delete(staged);
        File.Copy(download, staged);
        using (var stream = File.OpenRead(staged))
        {
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), sha)) throw new UpdateException("The staged update is corrupt; nothing was changed.");
        }
        if (ReadVersion(staged) != target) throw new UpdateException($"The download is not AccessDeck {target}; nothing was changed.");
        Unblock(staged);
    }

    /// <summary>
    /// Swaps the staged exe in with one ReplaceFile call: a running exe can be renamed (to the backup) but not deleted.
    /// Returns the backup path.
    /// </summary>
    private async Task<string> CommitAsync(string staged)
    {
        var backup = BackupPath();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Replace(staged, _exePath, backup, ignoreMetadataErrors: true);
                break;
            }
            catch (IOException ex) when (attempt < 10 && IsSharingViolation(ex) && File.Exists(_exePath))
            {
                // Antivirus often scans a freshly written exe; wait for it.
                await Task.Delay(500, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RollBack(backup);
                throw new UpdateException($"Couldn't replace {Path.GetFileName(_exePath)}: {ex.Message}", ex);
            }
        }
        // ReplaceFile copies alternate data streams from the replaced file, including its Mark-of-the-Web.
        Unblock(_exePath);
        return backup;
    }

    /// <summary>&lt;exe&gt;.&lt;installed version&gt;.old, one per version, so a restarted session can update again.</summary>
    private string BackupPath()
    {
        var version = ReadVersion(_exePath)?.ToString() ?? CurrentVersion;
        var backup = $"{_exePath}.{version}.old";
        if (File.Exists(backup) && ReadVersion(backup) is not null) TryDelete(backup);
        return File.Exists(backup) ? $"{_exePath}.{version}.{_clock():yyyyMMddHHmmss}.old" : backup;
    }

    private void RollBack(string backup)
    {
        if (File.Exists(_exePath) || !File.Exists(backup)) return;
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            try { File.Move(backup, _exePath); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(500); }
        }
        throw new UpdateException($"The update failed and the previous version could not be put back. Restore it with:\n" +
            $"  Rename-Item -LiteralPath '{backup}' -NewName '{Path.GetFileName(_exePath)}'");
    }

    #endregion

    #region Restart and cleanup

    /// <summary>
    /// Runs the updated exe in this console with the same arguments and waits for it (otherwise the shell would take the
    /// console back while the new cockpit runs). Returns its exit code. If it can't be started, the backup is put back.
    /// </summary>
    public static int Relaunch(RestartRequest restart, IReadOnlyList<string> args)
    {
        // Ctrl+C / Ctrl+Break reach every process attached to the console; only the restarted one should react.
        using var interrupt = IgnoreSignal(PosixSignal.SIGINT);
        using var quit = IgnoreSignal(PosixSignal.SIGQUIT);
        Process? child = null;
        string? error = null;
        try { child = Process.Start(RestartStartInfo(restart, args)); }
        catch (Exception ex) { error = ex.Message; }
        if (child is null)
        {
            Console.Error.WriteLine($"Couldn't start AccessDeck {restart.ToVersion}: {error ?? "no process was created"}.");
            if (Restore(restart)) Console.Error.WriteLine($"Restored AccessDeck {restart.FromVersion} at {restart.ExePath}.");
            else if (restart.BackupPath is { } backup) Console.Error.WriteLine($"The previous version is at {backup}.");
            return 1;
        }
        using (child)
        {
            child.WaitForExit();
            return child.ExitCode;
        }
    }

    internal static ProcessStartInfo RestartStartInfo(RestartRequest restart, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(restart.ExePath) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment[UpdatedFromVariable] = restart.FromVersion;
        return start;
    }

    /// <summary>Puts the backup back at the exe path (the updated exe could not be started).</summary>
    internal static bool Restore(RestartRequest restart)
    {
        if (restart.BackupPath is not { } backup || !File.Exists(backup)) return false;
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            try
            {
                using var installLock = TryLock(restart.ExePath);
                if (installLock is not null)
                {
                    File.Move(backup, restart.ExePath, overwrite: true);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UpdateException) { }
            Thread.Sleep(250);
        }
        return false;
    }

    public IReadOnlyList<string> Cleanup()
    {
        var removed = new List<string>();
        var name = Path.GetFileName(_exePath);
        try
        {
            using var installLock = TryLock(_exePath);
            if (installLock is null) return removed;
            var candidates = Directory.EnumerateFiles(Path.GetDirectoryName(_exePath)!, $"{name}.*.old")
                .Where(f => Path.GetFileName(f).StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".old", StringComparison.OrdinalIgnoreCase))
                .Append(_exePath + ".new")
                .ToList();
            foreach (var file in candidates)
            {
                // Only AccessDeck builds. A backup still in use (the previous version waiting for this one) can't be deleted
                // and goes on a later start.
                if (ReadVersion(file) is null) continue;
                try
                {
                    File.Delete(file);
                    removed.Add(Path.GetFileName(file));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UpdateException) { }
        return removed;
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Exclusive install lock next to the exe, deleted on close; null while another AccessDeck holds it. Held across
    /// download, stage, swap and cleanup so two windows can't interfere.
    /// </summary>
    internal static FileStream? TryLock(string exePath)
    {
        var dir = Path.GetDirectoryName(exePath)!;
        var path = Path.Combine(dir, $".{Path.GetFileName(exePath)}.update.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) when (File.Exists(path)) { return null; }
        catch (UnauthorizedAccessException ex)
        {
            throw new UpdateException($"AccessDeck can't write to {dir}. Update it manually, or keep it in a folder you can write to.", ex);
        }
    }

    /// <summary>The AccessDeck version in a file's version resource; null for anything that isn't an AccessDeck build.</summary>
    internal static SemVersion? ReadVersion(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.ProductName == ProductName && string.Equals(info.OriginalFilename, OriginalFileName, StringComparison.OrdinalIgnoreCase)
                && SemVersion.TryParse(info.ProductVersion, out var version) ? version : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Removes Mark-of-the-Web (the Zone.Identifier stream) so SmartScreen doesn't block the new exe.</summary>
    internal static void Unblock(string path)
    {
        try { File.Delete(path + ":Zone.Identifier"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, string accept, CancellationToken ct, HttpCompletionOption option = HttpCompletionOption.ResponseContentRead)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd(accept);
        if (url.Host == "api.github.com") request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return await _http.SendAsync(request, option, ct);
    }

    private static CancellationTokenSource WithTimeout(CancellationToken ct, TimeSpan timeout)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        return cts;
    }

    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    private static PosixSignalRegistration? IgnoreSignal(PosixSignal signal)
    {
        try { return PosixSignalRegistration.Create(signal, context => context.Cancel = true); }
        catch (PlatformNotSupportedException) { return null; }
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    #endregion
}
