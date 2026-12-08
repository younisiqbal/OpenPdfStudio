using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenPdfStudio.Services;

/// <summary>Checks GitHub Releases for a newer OpenPdfStudio version and can start an upgrade.</summary>
public static class AppUpdateChecker
{
    private const string ApiLatest =
        "https://api.github.com/repos/younisiqbal/OpenPdfStudio/releases/latest";

    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenPdfStudio");

    private static readonly string LastCheckPath = Path.Combine(SettingsDirectory, "update-last-check.txt");
    private static readonly string LastNotifiedTagPath = Path.Combine(SettingsDirectory, "update-last-notified-tag.txt");

    private static readonly HttpClient Http = CreateClient();

    public static bool ShouldAutoCheck()
    {
        try
        {
            if (!File.Exists(LastCheckPath))
                return true;
            if (!DateTimeOffset.TryParse(File.ReadAllText(LastCheckPath).Trim(), out var last))
                return true;
            return DateTimeOffset.UtcNow - last >= TimeSpan.FromHours(24);
        }
        catch
        {
            return true;
        }
    }

    public static void MarkChecked()
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(LastCheckPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch
        {
            // Ignore persistence failures.
        }
    }

    public static string? LastNotifiedTag()
    {
        try
        {
            return File.Exists(LastNotifiedTagPath) ? File.ReadAllText(LastNotifiedTagPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    public static void MarkNotified(string tag)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(LastNotifiedTagPath, tag);
        }
        catch
        {
            // Ignore persistence failures.
        }
    }

    public static async Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        MarkChecked();
        try
        {
            using var response = await Http.GetAsync(ApiLatest, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return UpdateCheckResult.Failed(
                    $"Could not check for updates (HTTP {(int)response.StatusCode}).");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString()?.Trim() ?? "";
            if (string.IsNullOrEmpty(tag))
                return UpdateCheckResult.Failed("Latest release has no version tag.");

            var htmlUrl = root.TryGetProperty("html_url", out var html)
                ? html.GetString() ?? ExternalLinks.LatestRelease
                : ExternalLinks.LatestRelease;
            var notes = root.TryGetProperty("body", out var body) ? TruncateNotes(body.GetString()) : null;

            string? setupUrl = null;
            string? setupName = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url))
                        continue;

                    if (OperatingSystem.IsWindows() &&
                        name.Contains("win-x64-setup", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        setupUrl = url;
                        setupName = name;
                        break;
                    }

                    if (OperatingSystem.IsLinux() &&
                        name.Contains("linux-x64", StringComparison.OrdinalIgnoreCase) &&
                        (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)))
                    {
                        setupUrl ??= url;
                        setupName ??= name;
                    }

                    if (OperatingSystem.IsMacOS() &&
                        name.Contains("osx", StringComparison.OrdinalIgnoreCase) &&
                        (name.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                    {
                        setupUrl ??= url;
                        setupName ??= name;
                    }
                }
            }

            if (!IsNewer(tag, currentVersion))
                return UpdateCheckResult.UpToDate(NormalizeVersion(currentVersion));

            return UpdateCheckResult.Available(
                NormalizeVersion(currentVersion),
                NormalizeVersion(tag),
                tag,
                htmlUrl,
                notes,
                setupUrl,
                setupName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Failed($"Could not check for updates: {ex.Message}");
        }
    }

    public static async Task UpgradeAsync(UpdateCheckResult update, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!update.UpdateAvailable)
            throw new InvalidOperationException("No update is available to install.");

        if (OperatingSystem.IsWindows() && !string.IsNullOrEmpty(update.SetupDownloadUrl))
        {
            var fileName = update.SetupFileName ?? "OpenPdfStudio-win-x64-setup.exe";
            var path = Path.Combine(Path.GetTempPath(), fileName);
            progress?.Report("Downloading update…");
            await using (var remote = await Http.GetStreamAsync(update.SetupDownloadUrl, cancellationToken)
                             .ConfigureAwait(false))
            await using (var local = File.Create(path))
                await remote.CopyToAsync(local, cancellationToken).ConfigureAwait(false);

            progress?.Report("Starting installer…");
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            })?.Dispose();
            return;
        }

        if (!ExternalLinks.Open(update.ReleasePageUrl ?? ExternalLinks.LatestRelease))
            throw new InvalidOperationException("Could not open the download page in a browser.");
    }

    /// <summary>True when <paramref name="latestTag"/> is a higher SemVer than <paramref name="currentVersion"/>.</summary>
    public static bool IsNewer(string latestTag, string currentVersion)
    {
        if (!TryParseVersion(latestTag, out var latest) || !TryParseVersion(currentVersion, out var current))
            return false;
        return latest > current;
    }

    private static bool TryParseVersion(string value, out Version version)
    {
        version = new Version(0, 0, 0);
        var normalized = NormalizeVersion(value);
        // Allow 0.5.0-dev / 0.5.0+meta → take numeric prefix.
        var numeric = new string(normalized.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
        if (string.IsNullOrWhiteSpace(numeric))
            return false;
        return Version.TryParse(numeric, out version!);
    }

    private static string NormalizeVersion(string value)
    {
        var v = value.Trim();
        if (v.StartsWith('v') || v.StartsWith('V'))
            v = v[1..];
        var plus = v.IndexOf('+');
        if (plus >= 0)
            v = v[..plus];
        return v;
    }

    private static string? TruncateNotes(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        var text = body.Replace("\r\n", "\n").Trim();
        if (text.Length > 400)
            text = text[..400].TrimEnd() + "…";
        return text;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenPdfStudio");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}

public sealed class UpdateCheckResult
{
    private UpdateCheckResult()
    {
    }

    public bool Succeeded { get; private init; }
    public bool UpdateAvailable { get; private init; }
    public string? ErrorMessage { get; private init; }
    public string? CurrentVersion { get; private init; }
    public string? LatestVersion { get; private init; }
    public string? LatestTag { get; private init; }
    public string? ReleasePageUrl { get; private init; }
    public string? ReleaseNotes { get; private init; }
    public string? SetupDownloadUrl { get; private init; }
    public string? SetupFileName { get; private init; }

    public static UpdateCheckResult UpToDate(string current) => new()
    {
        Succeeded = true,
        UpdateAvailable = false,
        CurrentVersion = current,
        LatestVersion = current
    };

    public static UpdateCheckResult Available(
        string current,
        string latest,
        string tag,
        string releasePageUrl,
        string? notes,
        string? setupUrl,
        string? setupName) => new()
    {
        Succeeded = true,
        UpdateAvailable = true,
        CurrentVersion = current,
        LatestVersion = latest,
        LatestTag = tag,
        ReleasePageUrl = releasePageUrl,
        ReleaseNotes = notes,
        SetupDownloadUrl = setupUrl,
        SetupFileName = setupName
    };

    public static UpdateCheckResult Failed(string message) => new()
    {
        Succeeded = false,
        ErrorMessage = message
    };
}
