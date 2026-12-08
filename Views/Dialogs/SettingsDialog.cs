using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OpenPdfStudio.Models;
using OpenPdfStudio.Services;
using OpenPdfStudio.Services.Ocr;
using OpenPdfStudio.Themes;
using OpenPdfStudio.ViewModels;

namespace OpenPdfStudio.Views.Dialogs;

/// <summary>App settings. Every change applies and saves immediately.</summary>
public sealed class SettingsDialog : Window
{
    private static readonly AppTheme[] Themes = Enum.GetValues<AppTheme>();
    private static readonly (PageLayoutMode Mode, string Name)[] Layouts =
    [
        (PageLayoutMode.Continuous, "Continuous scroll"),
        (PageLayoutMode.SinglePage, "Single page"),
        (PageLayoutMode.TwoPage, "Two pages")
    ];
    private static readonly (HandCursorStyle Style, string Name)[] HandCursors =
    [
        (HandCursorStyle.PalmAndFist, "Open palm, fist while dragging"),
        (HandCursorStyle.Palm, "Open palm"),
        (HandCursorStyle.MoveArrows, "Move arrows"),
        (HandCursorStyle.PointingFinger, "Pointing finger")
    ];
    private static readonly (RulerUnit Unit, string Name)[] RulerUnits =
    [
        (RulerUnit.Inches, "Inches"),
        (RulerUnit.Centimeters, "Centimeters")
    ];
    private static readonly (OcrEngineKind Kind, string Name)[] OcrEngines =
    [
        (OcrEngineKind.Tesseract, "Standard (Tesseract)"),
        (OcrEngineKind.Paddle, "Enhanced (PaddleOCR)")
    ];

    public SettingsDialog(MainViewModel main)
    {
        Title = "Settings";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var theme = Choice(Themes.Select(AppThemes.DisplayName), Array.IndexOf(Themes, main.SelectedTheme),
            index => main.SetThemeCommand.Execute(Themes[index]));
        var layout = Choice(Layouts.Select(l => l.Name), Array.FindIndex(Layouts, l => l.Mode == ViewerPreferences.PageLayout),
            index => ViewerPreferences.PageLayout = Layouts[index].Mode);
        var handCursor = Choice(HandCursors.Select(h => h.Name), Array.FindIndex(HandCursors, h => h.Style == ViewerPreferences.HandCursorStyle),
            index => ViewerPreferences.HandCursorStyle = HandCursors[index].Style);
        var rulerUnit = Choice(RulerUnits.Select(u => u.Name), Array.FindIndex(RulerUnits, u => u.Unit == ViewerPreferences.RulerUnit),
            index => ViewerPreferences.RulerUnit = RulerUnits[index].Unit);

        var showRuler = Toggle("Show the ruler", ViewerPreferences.ShowRuler, value => ViewerPreferences.ShowRuler = value);
        var keepTool = Toggle("Keep a comment tool selected after using it", ViewerPreferences.KeepToolSelected,
            value => ViewerPreferences.KeepToolSelected = value);
        var collapseRibbon = Toggle("Collapse the ribbon to its tab names", ViewerPreferences.RibbonCollapsed,
            value => ViewerPreferences.RibbonCollapsed = value);

        var ocrStatus = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        var installOcr = new Button
        {
            Content = "Install…",
            Classes = { "ghost" },
            HorizontalAlignment = HorizontalAlignment.Left
        };
        ToolTip.SetTip(installOcr,
            "Downloads English PaddleOCR models once (needs network). Works offline afterward.");

        var installing = false;

        void RefreshOcrStatus()
        {
            var paddle = OcrEngineCatalog.TryGet(OcrEngineKind.Paddle);
            var preferred = ViewerPreferences.OcrEngine;
            if (installing)
            {
                installOcr.IsEnabled = false;
                installOcr.IsVisible = preferred == OcrEngineKind.Paddle;
                return;
            }

            if (preferred == OcrEngineKind.Paddle && paddle is not { IsAvailable: true })
            {
                ocrStatus.Text = "PaddleOCR: Not installed — Tesseract will be used until you install the optional pack.";
                installOcr.IsVisible = true;
                installOcr.IsEnabled = true;
            }
            else if (preferred == OcrEngineKind.Paddle)
            {
                ocrStatus.Text = "PaddleOCR: Installed.";
                installOcr.IsVisible = false;
            }
            else
            {
                ocrStatus.Text = "Tesseract ships with the app and works offline.";
                installOcr.IsVisible = false;
            }
        }

        installOcr.Click += async (_, _) =>
        {
            if (OcrEngineCatalog.TryGet(OcrEngineKind.Paddle) is not PaddleOcrEngine paddle)
            {
                ocrStatus.Text = "PaddleOCR engine is unavailable.";
                return;
            }

            installing = true;
            installOcr.IsEnabled = false;
            ocrStatus.Text = "Downloading PaddleOCR models…";

            var progress = new Progress<string>(msg =>
            {
                Dispatcher.UIThread.Post(() => ocrStatus.Text = msg);
            });

            try
            {
                await paddle.InstallAsync(progress);
                ocrStatus.Text = "PaddleOCR: Installed.";
            }
            catch (Exception ex)
            {
                ocrStatus.Text = $"PaddleOCR install failed: {ex.Message}";
            }
            finally
            {
                installing = false;
                RefreshOcrStatus();
            }
        };

        var ocrEngine = Choice(OcrEngines.Select(e => e.Name),
            Array.FindIndex(OcrEngines, e => e.Kind == ViewerPreferences.OcrEngine),
            index =>
            {
                ViewerPreferences.OcrEngine = OcrEngines[index].Kind;
                RefreshOcrStatus();
            });
        RefreshOcrStatus();

        var makeDefault = new Button { Content = "Use as default PDF app...", Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Left };
        makeDefault.Click += (_, _) => main.MakeDefaultPdfAppCommand.Execute(null);

        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, MinWidth = 88, Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Settings", FontSize = 16, FontWeight = FontWeight.SemiBold },
                Labeled("Theme", theme),
                Labeled("Page layout for new documents", layout),
                Labeled("Hand cursor", handCursor),
                Labeled("Ruler unit", rulerUnit),
                showRuler,
                keepTool,
                collapseRibbon,
                new TextBlock { Text = "OCR", FontSize = 14, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                Labeled("Engine for Image to PDF", ocrEngine),
                ocrStatus,
                installOcr,
                makeDefault,
                close
            }
        };
    }

    private static ComboBox Choice(IEnumerable<string> names, int selected, Action<int> apply)
    {
        var box = new ComboBox { ItemsSource = names.ToList(), SelectedIndex = Math.Max(0, selected), HorizontalAlignment = HorizontalAlignment.Stretch };
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex >= 0)
                apply(box.SelectedIndex);
        };
        return box;
    }

    private static CheckBox Toggle(string label, bool value, Action<bool> apply)
    {
        var box = new CheckBox { Content = label, IsChecked = value };
        box.IsCheckedChanged += (_, _) => apply(box.IsChecked == true);
        return box;
    }

    private static Control Labeled(string label, Control content) => new StackPanel
    {
        Spacing = 4,
        Children = { new TextBlock { Text = label, FontSize = 12, Opacity = 0.75 }, content }
    };
}
