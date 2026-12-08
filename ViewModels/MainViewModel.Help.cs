using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using OpenPdfStudio.Services;

namespace OpenPdfStudio.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    private void OpenDocumentation() => OpenLink(ExternalLinks.Website, "documentation");

    [RelayCommand]
    private void ReportIssue() => OpenLink(ExternalLinks.NewIssue, "issue tracker");

    [RelayCommand]
    private Task ShowAbout() => ShowAboutAsync?.Invoke() ?? Task.CompletedTask;

    [RelayCommand]
    private Task CheckForUpdates() => CheckForUpdatesAsync(quietWhenCurrent: false);

    /// <summary>
    /// Checks GitHub for a newer release. When <paramref name="quietWhenCurrent"/> is true (startup auto-check),
    /// up-to-date and failures stay silent; only a new version prompts.
    /// </summary>
    public async Task CheckForUpdatesAsync(bool quietWhenCurrent)
    {
        if (ShowUpdateAvailableAsync is null)
            return;

        if (!quietWhenCurrent)
            Status = "Checking for updates…";

        var result = await AppUpdateChecker.CheckAsync(Version);
        if (!result.Succeeded)
        {
            if (!quietWhenCurrent)
                Status = result.ErrorMessage ?? "Could not check for updates.";
            return;
        }

        if (!result.UpdateAvailable)
        {
            if (!quietWhenCurrent)
                Status = $"You're up to date (version {result.CurrentVersion}).";
            return;
        }

        if (quietWhenCurrent &&
            !string.IsNullOrEmpty(result.LatestTag) &&
            string.Equals(AppUpdateChecker.LastNotifiedTag(), result.LatestTag, System.StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.IsNullOrEmpty(result.LatestTag))
            AppUpdateChecker.MarkNotified(result.LatestTag);

        Status = $"Version {result.LatestVersion} is available.";
        await ShowUpdateAvailableAsync(result);
    }

    private void OpenLink(string url, string name) =>
        Status = ExternalLinks.Open(url) ? $"Opened the {name} in your browser" : $"Could not open a browser. Visit {url}";
}
