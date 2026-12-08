using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenPdfStudio.Services;
using OpenPdfStudio.Services.Ocr;

namespace OpenPdfStudio.Views.Dialogs;

/// <summary>Options for Image to PDF. Returns true to continue, false to cancel.</summary>
public sealed class ImageToPdfOptionsDialog : Window
{
    private readonly CheckBox _useOcr;

    public ImageToPdfOptionsDialog()
    {
        Title = "Image to PDF";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        _useOcr = new CheckBox
        {
            Content = "Make text searchable (OCR)",
            IsChecked = ViewerPreferences.ImageToPdfUseOcr
        };

        var engine = new TextBlock
        {
            Text = $"Engine: {OcrEngineCatalog.ActiveDisplayName}",
            FontSize = 12,
            Opacity = 0.75,
            Margin = new Thickness(24, 0, 0, 0)
        };

        var create = new Button { Content = "Create PDF", IsDefault = true, MinWidth = 100, Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 88 };
        create.Click += (_, _) =>
        {
            ViewerPreferences.ImageToPdfUseOcr = _useOcr.IsChecked == true;
            Close(true);
        };
        cancel.Click += (_, _) => Close(false);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = "Image to PDF", FontSize = 16, FontWeight = FontWeight.SemiBold },
                new TextBlock
                {
                    Text = "Each image becomes one page. Turn on OCR to embed invisible text so the PDF can be searched and selected.",
                    TextWrapping = TextWrapping.Wrap
                },
                _useOcr,
                engine,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, create }
                }
            }
        };
    }

    public bool UseOcr => _useOcr.IsChecked == true;
}
