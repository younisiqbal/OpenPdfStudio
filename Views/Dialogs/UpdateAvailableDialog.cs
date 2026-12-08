using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OpenPdfStudio.Services;

namespace OpenPdfStudio.Views.Dialogs;

/// <summary>Offers to upgrade when a newer GitHub Release is available. Returns true if Upgrade was chosen.</summary>
public sealed class UpdateAvailableDialog : Window
{
    private readonly UpdateCheckResult _update;
    private readonly TextBlock _status;
    private readonly Button _upgrade;
    private readonly Button _later;
    private bool _busy;

    public UpdateAvailableDialog(UpdateCheckResult update)
    {
        _update = update;
        Title = "Update available";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        _status = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        _upgrade = new Button
        {
            Content = "Upgrade",
            IsDefault = true,
            MinWidth = 88,
            Classes = { "primary" }
        };
        _later = new Button
        {
            Content = "Not now",
            IsCancel = true,
            MinWidth = 88,
            Classes = { "ghost" }
        };

        _upgrade.Click += async (_, _) => await OnUpgradeAsync();
        _later.Click += (_, _) =>
        {
            if (!_busy)
                Close(false);
        };

        var children = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "A newer version is available", FontSize = 16, FontWeight = FontWeight.SemiBold },
                new TextBlock
                {
                    Text = $"You have {update.CurrentVersion}. Version {update.LatestVersion} is ready to install.",
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        if (!string.IsNullOrWhiteSpace(update.ReleaseNotes))
        {
            children.Children.Add(new TextBlock
            {
                Text = update.ReleaseNotes,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8,
                MaxHeight = 160
            });
        }

        children.Children.Add(_status);
        children.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _later, _upgrade }
        });

        Content = children;
    }

    private async Task OnUpgradeAsync()
    {
        if (_busy)
            return;

        _busy = true;
        _upgrade.IsEnabled = false;
        _later.IsEnabled = false;
        _status.Text = OperatingSystem.IsWindows() && !string.IsNullOrEmpty(_update.SetupDownloadUrl)
            ? "Downloading update…"
            : "Opening download page…";

        var progress = new Progress<string>(msg =>
            Dispatcher.UIThread.Post(() => _status.Text = msg));

        try
        {
            await AppUpdateChecker.UpgradeAsync(_update, progress);
            Close(true);
        }
        catch (System.Exception ex)
        {
            _status.Text = ex.Message;
            _busy = false;
            _upgrade.IsEnabled = true;
            _later.IsEnabled = true;
        }
    }
}
