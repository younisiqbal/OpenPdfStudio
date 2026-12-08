using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using OpenPdfStudio.Services.Convert;
using OpenPdfStudio.ViewModels;

namespace OpenPdfStudio.Views.Controls;

/// <summary>
/// Draws the paragraph being edited over the page. Coordinates are PDF points.
/// When <see cref="PageTextVisual.PaintCover"/> is false, only the outline, caret, and selection are drawn
/// so the real PDF glyphs stay visible.
/// </summary>
public class PageTextOverlay : Control
{
    private static readonly IBrush CaretCore = new SolidColorBrush(Color.FromRgb(0x6A, 0x3D, 0xC7));
    private static readonly IBrush CaretHalo = Brushes.White;
    private static readonly IBrush OutlineBrush = new SolidColorBrush(Color.FromRgb(0x6A, 0x3D, 0xC7));

    public static readonly StyledProperty<PageTextVisual?> VisualProperty =
        AvaloniaProperty.Register<PageTextOverlay, PageTextVisual?>(nameof(Visual));

    public static readonly StyledProperty<double> PageWidthPointsProperty =
        AvaloniaProperty.Register<PageTextOverlay, double>(nameof(PageWidthPoints), 612);

    private readonly DispatcherTimer _caretTimer;
    private bool _caretVisible = true;
    private bool _caretActive = true;

    static PageTextOverlay()
    {
        AffectsRender<PageTextOverlay>(VisualProperty, PageWidthPointsProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<PageTextOverlay>(false);
    }

    public PageTextOverlay()
    {
        _caretTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _caretTimer.Tick += (_, _) =>
        {
            _caretVisible = !_caretVisible;
            InvalidateVisual();
        };
    }

    public PageTextVisual? Visual
    {
        get => GetValue(VisualProperty);
        set => SetValue(VisualProperty, value);
    }

    public double PageWidthPoints
    {
        get => GetValue(PageWidthPointsProperty);
        set => SetValue(PageWidthPointsProperty, value);
    }

    /// <summary>
    /// When false (document view unfocused), stop blinking and hide the caret.
    /// When true while editing, show the caret and restart the blink timer.
    /// </summary>
    public void SetCaretActive(bool active)
    {
        _caretActive = active;
        if (active && Visual is not null)
        {
            _caretVisible = true;
            RestartCaretTimer();
        }
        else
        {
            _caretTimer.Stop();
            _caretVisible = false;
        }

        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != VisualProperty)
            return;

        if (change.NewValue is PageTextVisual)
        {
            _caretVisible = true;
            if (_caretActive)
                RestartCaretTimer();
            else
                _caretTimer.Stop();
        }
        else
        {
            _caretTimer.Stop();
            _caretVisible = true;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _caretTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        var visual = Visual;
        if (visual is null || PageWidthPoints <= 0 || Bounds.Width <= 0)
            return;

        var scale = Bounds.Width / PageWidthPoints;
        var outline = Scale(visual.Outline, scale);
        if (visual.PaintCover)
            context.FillRectangle(Brushes.White, Scale(visual.Cover, scale));

        var selection = new SolidColorBrush(Color.FromArgb(0x66, 0x00, 0x78, 0xD7));
        foreach (var rect in visual.Selection)
            context.FillRectangle(selection, Scale(rect, scale));

        if (visual.PaintCover)
        {
            foreach (var glyph in visual.Glyphs)
            {
                if (string.IsNullOrEmpty(glyph.Text) || char.IsWhiteSpace(glyph.Text[0]))
                    continue;
                var typeface = new Typeface(Family(glyph),
                    glyph.Italic ? FontStyle.Italic : FontStyle.Normal,
                    glyph.Bold ? FontWeight.Bold : FontWeight.Normal);
                var brush = new SolidColorBrush(Color.FromRgb(
                    (byte)((glyph.Color >> 16) & 255), (byte)((glyph.Color >> 8) & 255), (byte)(glyph.Color & 255)));
                var formatted = new FormattedText(glyph.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    typeface, Math.Max(glyph.FontSize * scale, 1), brush);
                var box = Scale(glyph.Box, scale);
                if (formatted.Width > 0.01 && box.Width > 0.01)
                {
                    var sx = box.Width / formatted.Width;
                    using (context.PushTransform(Matrix.CreateScale(sx, 1) * Matrix.CreateTranslation(box.X, box.Y)))
                        context.DrawText(formatted, default);
                }
                else
                {
                    context.DrawText(formatted, box.TopLeft);
                }

                if (glyph.Underline || glyph.Strikethrough)
                {
                    var pen = new Pen(brush, Math.Max(glyph.FontSize * scale * 0.06, 0.8));
                    if (glyph.Underline)
                    {
                        var y = box.Bottom - Math.Max(box.Height * 0.08, 1);
                        context.DrawLine(pen, new Point(box.Left, y), new Point(box.Right, y));
                    }

                    if (glyph.Strikethrough)
                    {
                        var y = box.Top + box.Height * 0.55;
                        context.DrawLine(pen, new Point(box.Left, y), new Point(box.Right, y));
                    }
                }
            }
        }

        context.DrawRectangle(null, new Pen(OutlineBrush, Math.Max(1.5 * scale, 1)), outline);
        DrawHandle(context, outline.TopLeft, scale);
        DrawHandle(context, new Point(outline.Right, outline.Top), scale);
        DrawHandle(context, outline.BottomLeft, scale);
        DrawHandle(context, new Point(outline.Right, outline.Bottom), scale);
        DrawHandle(context, new Point(outline.Left, outline.Center.Y), scale);
        DrawHandle(context, new Point(outline.Right, outline.Center.Y), scale);

        if (_caretVisible && _caretActive && visual.Selection.Count == 0)
            DrawCaret(context, Scale(visual.Caret, scale));
    }

    private void RestartCaretTimer()
    {
        _caretTimer.Stop();
        _caretTimer.Start();
    }

    private static void DrawCaret(DrawingContext context, Rect caret)
    {
        var width = Math.Max(caret.Width, 2);
        var core = new Rect(caret.X, caret.Y, width, Math.Max(caret.Height, 1));
        var halo = new Rect(core.X - 1, core.Y, core.Width + 2, core.Height);
        context.FillRectangle(CaretHalo, halo);
        context.FillRectangle(CaretCore, core);
    }

    private static void DrawHandle(DrawingContext context, Point center, double scale)
    {
        var size = Math.Max(7 * scale, 6);
        var rect = new Rect(center.X - size / 2, center.Y - size / 2, size, size);
        context.FillRectangle(Brushes.White, rect);
        context.DrawRectangle(null, new Pen(OutlineBrush, Math.Max(scale, 0.8)), rect);
    }

    private static Rect Scale(Rect rect, double scale) =>
        new(rect.X * scale, rect.Y * scale, Math.Max(rect.Width * scale, 1), Math.Max(rect.Height * scale, 1));

    private static FontFamily Family(PageTextGlyphDraw glyph)
    {
        if (!string.IsNullOrWhiteSpace(glyph.FontFamily))
            return new FontFamily(glyph.FontFamily);
        return glyph.Kind switch
        {
            PdfFlowFontKind.Serif => new FontFamily("Times New Roman, Liberation Serif, serif"),
            PdfFlowFontKind.Mono => new FontFamily("Courier New, Liberation Mono, monospace"),
            _ => new FontFamily("Arial, Liberation Sans, sans-serif")
        };
    }
}
