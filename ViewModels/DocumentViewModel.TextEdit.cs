using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.Input;
using OpenPdfStudio.Models;
using OpenPdfStudio.Services.Convert;
using OpenPdfStudio.Services.Pdf;
using OpenPdfStudio.Services.Pdf.Text;

namespace OpenPdfStudio.ViewModels;

public sealed class PageTextVisual
{
    public required Rect Cover { get; init; }
    public required Rect Outline { get; init; }
    public required bool PaintCover { get; init; }
    public required IReadOnlyList<PageTextGlyphDraw> Glyphs { get; init; }
    public required Rect Caret { get; init; }
    public required IReadOnlyList<Rect> Selection { get; init; }
}

public readonly record struct PageTextGlyphDraw(
    string Text, Rect Box, int Color, bool Bold, bool Italic, bool Underline, bool Strikethrough,
    PdfFlowFontKind Kind, double FontSize, string FontFamily);

public partial class DocumentViewModel
{
    private PdfTextBuffer? _buffer;
    private PdfTextDraft? _draft;
    private IReadOnlyList<PdfTextGlyph> _glyphs = [];
    private Rect _textCover;
    private bool _textBusy;
    private int _layoutGeneration;

    public bool IsEditingPageText => _buffer is not null;
    public int EditingPageIndex => _draft?.PageIndex ?? -1;
    public PdfTextStyle? PageTextStyle => _buffer?.StyleAtCaret;
    public PdfFlowAlignment? PageTextAlignment => _draft?.Frame.Alignment;
    public double PageTextLineSpacing => _draft is null || PageTextStyle is not { } style || style.FontSize <= 0
        ? 1
        : Math.Clamp(Math.Round(_draft.Frame.LineSpacing / style.FontSize, 2), 1, 3);
    public bool PageTextChanged => _buffer?.Changed == true;

    public enum PageTextEdge
    {
        None,
        Left,
        Right
    }

    private PageTextEdge _resizeEdge;

    partial void OnToolChanged(ViewerTool value)
    {
        if (value != ViewerTool.EditText && _buffer is not null && !_textBusy)
            _ = CommitPageTextAsync();
    }

    [RelayCommand]
    private void UseEditTextTool()
    {
        AnnotationTool = AnnotationTool.None;
        Tool = ViewerTool.EditText;
        _setStatus("Edit Text: click a paragraph. Enter on the last line applies it. Esc cancels.");
    }

    public bool ContainsPageText(int pageIndex, Point point) =>
        // Inflate must cover grip hit radius so corner/side handles stay clickable.
        _draft?.PageIndex == pageIndex && _textCover.Inflate(20).Contains(point);

    /// <summary>
    /// Hit-tests the six outline grips (corners + mid-left/right). Left-side grips resize
    /// the left edge; right-side grips resize the right edge.
    /// </summary>
    public PageTextEdge HitPageTextEdge(Point point)
    {
        if (_draft is null || _draft.EditMode == PdfTextEditMode.GlyphLine
            || _textCover.Width <= 0 || _textCover.Height <= 0)
            return PageTextEdge.None;

        var outline = _textCover;
        // Drawn handles are ~5–8 pts; generous targets so corners/sides are easy to grab.
        const double radius = 20;
        const double edgeHalf = 12;
        var radiusSq = radius * radius;
        var grips = new (Point Center, PageTextEdge Edge)[]
        {
            (outline.TopLeft, PageTextEdge.Left),
            (outline.BottomLeft, PageTextEdge.Left),
            (new Point(outline.Left, outline.Center.Y), PageTextEdge.Left),
            (outline.TopRight, PageTextEdge.Right),
            (outline.BottomRight, PageTextEdge.Right),
            (new Point(outline.Right, outline.Center.Y), PageTextEdge.Right),
        };

        var best = PageTextEdge.None;
        var bestDist = double.MaxValue;
        foreach (var (center, edge) in grips)
        {
            var dx = point.X - center.X;
            var dy = point.Y - center.Y;
            var dist = dx * dx + dy * dy;
            if (dist <= radiusSq && dist < bestDist)
            {
                bestDist = dist;
                best = edge;
            }
        }

        if (best != PageTextEdge.None)
            return best;

        // Full-height edge strips catch near-misses between corner and mid grips.
        if (point.Y >= outline.Top - radius && point.Y <= outline.Bottom + radius)
        {
            if (Math.Abs(point.X - outline.Left) <= edgeHalf)
                return PageTextEdge.Left;
            if (Math.Abs(point.X - outline.Right) <= edgeHalf)
                return PageTextEdge.Right;
        }

        return PageTextEdge.None;
    }

    public bool BeginPageTextResize(Point point)
    {
        _resizeEdge = HitPageTextEdge(point);
        // GlyphLine: only the right grip (extends how far the line may grow).
        if (_draft?.EditMode == PdfTextEditMode.GlyphLine)
            return _resizeEdge == PageTextEdge.Right;
        return _resizeEdge != PageTextEdge.None;
    }

    public void ResizePageText(Point point)
    {
        if (_draft is null || _resizeEdge == PageTextEdge.None)
            return;

        var frame = _draft.Frame;
        var minWidth = Math.Max(frame.FirstBaseline > 0 ? 24 : 24, 24);
        if (_draft.EditMode == PdfTextEditMode.GlyphLine)
        {
            if (_resizeEdge != PageTextEdge.Right)
                return;
            var right = Math.Clamp(point.X, frame.Left + minWidth, _draft.PageWidth - 4);
            _draft.Frame = frame with { Right = right };
            _draft.ColumnRight = right;
            _draft.LineRightLimit = right;
            ForcePageTextChanged();
            _ = RelayoutAsync();
            return;
        }

        if (_resizeEdge == PageTextEdge.Left)
        {
            var left = Math.Clamp(point.X, 0, frame.Right - minWidth);
            var first = frame.FirstLineLeft + (left - frame.Left);
            _draft.Frame = frame with { Left = left, FirstLineLeft = first };
            _draft.ColumnLeft = left - 8;
        }
        else
        {
            var right = Math.Clamp(point.X, frame.Left + minWidth, _draft.PageWidth);
            _draft.Frame = frame with { Right = right };
            _draft.ColumnRight = right + 8;
        }

        // Editor-dirty only — PDF IsModified flips after a successful Apply.
        ForcePageTextChanged();
        _ = RelayoutAsync();
    }

    public void EndPageTextResize() => _resizeEdge = PageTextEdge.None;

    private void ForcePageTextChanged()
    {
        if (_buffer is null || _buffer.Changed)
            return;
        // Touch the caret run with an identical style so Changed stays false... Restyle returns false.
        // Use a tiny no-visual restyle that still marks Changed: bump via public helper.
        _buffer.MarkChanged();
    }

    public async Task BeginPageTextAsync(int pageIndex, Point point)
    {
        if (_textBusy || pageIndex < 0 || pageIndex >= Pages.Count)
            return;

        if (_buffer is not null)
        {
            if (ContainsPageText(pageIndex, point))
            {
                PlacePageTextCaret(point, extend: false);
                return;
            }

            await CommitPageTextAsync();
        }

        PdfTextEditStart start;
        try
        {
            start = await _session.BeginTextEditAsync(pageIndex, point);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (Exception)
        {
            _setStatus("This text can't be edited.");
            return;
        }

        if (start.Kind != PdfTextProbeKind.Ready || start.Draft is null)
        {
            if (!string.IsNullOrEmpty(start.Message))
                _setStatus(start.Message);
            return;
        }

        _draft = start.Draft;
        _buffer = new PdfTextBuffer(start.Draft.Runs, start.Caret);
        _glyphs = start.Draft.OriginalGlyphs;
        ShowTextEditor();
        IsFormatPanelOpen = true;
        Format.Sync();
        OnPropertyChanged(nameof(IsEditingPageText));
        _setStatus(start.Draft.EditMode == PdfTextEditMode.GlyphLine
            ? (start.Message ?? "Editing absolute text (line mode). Enter applies it. Esc cancels.")
            : "Editing text. Enter on the last line applies it. Shift+Enter inserts a line break. Esc cancels.");
    }

    public void PlacePageTextCaret(Point point, bool extend)
    {
        if (_buffer is null)
            return;
        _buffer.MoveCaret(PdfDocumentSession.TextCaretAt(_glyphs, point), extend);
        RefreshPageTextCaret();
    }

    public void InsertPageText(string text)
    {
        if (_buffer is null || string.IsNullOrEmpty(text))
            return;
        _buffer.Insert(text);
        AfterTextChange();
    }

    public void BackspacePageText()
    {
        if (_buffer is null)
            return;
        _buffer.Backspace();
        AfterTextChange();
    }

    public void DeletePageText()
    {
        if (_buffer is null)
            return;
        _buffer.Delete();
        AfterTextChange();
    }

    public void MovePageTextCaret(int delta, bool extend)
    {
        if (_buffer is null)
            return;
        _buffer.MoveCaret(_buffer.Caret + delta, extend);
        RefreshPageTextCaret();
    }

    public void MovePageTextLine(int direction, bool extend)
    {
        if (_buffer is null || _glyphs.Count == 0)
            return;

        var caret = Math.Clamp(_buffer.Caret, 0, _glyphs.Count);
        var current = caret >= _glyphs.Count ? _glyphs[^1] : _glyphs[caret];
        var x = caret >= _glyphs.Count ? current.Box.Right : current.Box.Left;
        var target = current.Line + direction;
        var best = -1;
        var bestDx = double.MaxValue;
        for (var i = 0; i < _glyphs.Count; i++)
        {
            if (_glyphs[i].Line != target || _glyphs[i].Text == "\n")
                continue;
            var dx = Math.Abs(_glyphs[i].Box.Left - x);
            if (dx < bestDx)
            {
                bestDx = dx;
                best = i;
            }
        }

        if (best >= 0)
            _buffer.MoveCaret(best, extend);
        RefreshPageTextCaret();
    }

    public void HomePageText(bool extend)
    {
        if (_buffer is null)
            return;
        var line = LineOf(_buffer.Caret);
        var index = 0;
        for (var i = 0; i < _glyphs.Count; i++)
        {
            if (_glyphs[i].Line == line)
            {
                index = i;
                break;
            }
        }

        _buffer.MoveCaret(index, extend);
        RefreshPageTextCaret();
    }

    public void EndPageText(bool extend)
    {
        if (_buffer is null)
            return;
        var line = LineOf(_buffer.Caret);
        var index = _glyphs.Count;
        for (var i = 0; i < _glyphs.Count; i++)
        {
            if (_glyphs[i].Line == line && _glyphs[i].Text != "\n")
                index = i + 1;
        }

        _buffer.MoveCaret(index, extend);
        RefreshPageTextCaret();
    }

    public void SelectAllPageText()
    {
        _buffer?.SelectAll();
        RefreshPageTextCaret();
    }

    /// <summary>Redraw the overlay and push StyleAtCaret into the Format panel.</summary>
    private void RefreshPageTextCaret()
    {
        ShowTextEditor();
        Format.Sync();
    }

    /// <summary>Enter applies the edit on the last line. Shift+Enter always inserts a line break.</summary>
    public bool PageTextEnter(bool shift)
    {
        if (_buffer is null)
            return false;
        if (!shift && OnLastLine())
        {
            _ = CommitPageTextAsync();
            return true;
        }

        _buffer.Insert("\n");
        AfterTextChange();
        return true;
    }

    public void RestylePageText(
        int? color = null, double? size = null, bool? bold = null, bool? italic = null,
        bool? underline = null, bool? strikethrough = null, string? fontFamily = null)
    {
        if (_buffer is null || !_buffer.Restyle(style =>
        {
            var next = style with
            {
                Color = color ?? style.Color,
                FontSize = size is { } points && points > 0 ? points : style.FontSize,
                Bold = bold ?? style.Bold,
                Italic = italic ?? style.Italic,
                Underline = underline ?? style.Underline,
                Strikethrough = strikethrough ?? style.Strikethrough
            };
            // "Embedded" is a display placeholder for unnamed PDF faces — never promote it to sys:.
            if (!string.IsNullOrWhiteSpace(fontFamily)
                && !string.Equals(fontFamily, "Embedded", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fontFamily, style.FontName, StringComparison.OrdinalIgnoreCase))
            {
                next = next with
                {
                    FontName = fontFamily,
                    FontKey = "sys:" + fontFamily,
                    Kind = PdfFlowLayout.GuessFontKind(fontFamily, 0)
                };
            }

            return next;
        }))
            return;
        AfterTextChange();
    }

    public void SetPageTextAlignment(PdfFlowAlignment alignment)
    {
        if (_draft is null)
            return;
        if (_draft.Frame.Alignment == alignment)
            return;
        _draft.Frame = _draft.Frame with { Alignment = alignment };
        ForcePageTextChanged();
        AfterTextChange();
    }

    public void SetPageTextLineSpacing(double multiplier)
    {
        if (_draft is null || PageTextStyle is not { } style || style.FontSize <= 0)
            return;
        var spacing = Math.Clamp(multiplier, 1, 3) * style.FontSize;
        if (Math.Abs(_draft.Frame.LineSpacing - spacing) < 0.05)
            return;
        _draft.Frame = _draft.Frame with { LineSpacing = spacing };
        ForcePageTextChanged();
        AfterTextChange();
    }

    public void CancelPageText()
    {
        if (_buffer is null)
            return;
        CloseTextEditor(revertModified: true);
        _setStatus("Text edit cancelled.");
    }

    public async Task CommitPageTextAsync()
    {
        if (_buffer is null || _draft is null || _textBusy)
            return;

        var buffer = _buffer;
        var draft = _draft;
        if (!buffer.Changed)
        {
            CloseTextEditor(revertModified: true);
            return;
        }

        _textBusy = true;
        try
        {
            var result = await _session.CommitTextAsync(draft, buffer.Runs.ToList());
            CloseTextEditor(revertModified: false);
            if (!result.Ok || result.Revision is null)
            {
                _setStatus(result.Message);
                return;
            }

            // GlyphLine undo needs a dedicated rematch path; skip stack until that lands.
            if (draft.EditMode != PdfTextEditMode.GlyphLine)
                _undo.Push(result.Revision);
            IsModified = true;
            RefreshPage(Pages[draft.PageIndex]);
            _setStatus(result.Message);
        }
        catch (ObjectDisposedException)
        {
            CloseTextEditor(revertModified: true);
        }
        catch (Exception ex)
        {
            CloseTextEditor(revertModified: true);
            _setStatus(ex.Message);
        }
        finally
        {
            _textBusy = false;
        }
    }

    private async Task ApplyTextRevisionAsync(PdfTextRevision revision, bool reverse)
    {
        if (_buffer is not null)
            CancelPageText();

        try
        {
            await _session.ApplyTextRevisionAsync(revision, reverse);
            IsModified = true;
            if (revision.PageIndex >= 0 && revision.PageIndex < Pages.Count)
                RefreshPage(Pages[revision.PageIndex]);
            _setStatus(reverse ? "Undid the text edit." : "Redid the text edit.");
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
            _setStatus("The text edit could not be restored.");
        }
        catch (Exception)
        {
            _setStatus("The text edit could not be restored.");
        }
    }

    private void AfterTextChange()
    {
        // Editor dirty is buffer.Changed; document IsModified flips only after Apply.
        Format.Sync();
        _ = RelayoutAsync();
    }

    private async Task RelayoutAsync()
    {
        if (_buffer is null || _draft is null)
            return;

        var generation = ++_layoutGeneration;
        var draft = _draft;
        var runs = _buffer.Runs.ToList();
        try
        {
            var layout = await _session.LayoutTextAsync(draft, runs);
            if (generation != _layoutGeneration || _buffer is null)
                return;
            _glyphs = layout.Glyphs;
            ShowTextEditor();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            if (generation == _layoutGeneration)
                _setStatus(ex.Message);
        }
    }

    private void ShowTextEditor()
    {
        if (_draft is null || _buffer is null)
            return;

        // GlyphLine always paints a white cover + overlay glyphs so PDF ink cannot ghost
        // under the caret (otherwise it looks like stacked/distorted characters).
        var paint = _buffer.Changed || _draft.EditMode == PdfTextEditMode.GlyphLine;
        var cover = _draft.Original.Ink;
        foreach (var bounds in _draft.SourceBounds)
            cover = cover.Union(bounds);
        foreach (var source in _draft.GlyphSources)
            cover = cover.Union(source.Bounds);
        foreach (var glyph in _glyphs)
        {
            if (glyph.Text != "\n" && glyph.Box.Width > 0)
                cover = cover.Union(glyph.Box);
        }

        Rect outline;
        if (_draft.EditMode == PdfTextEditMode.GlyphLine)
        {
            // Grow with typed ink; right grip can still extend LineRightLimit.
            outline = cover.Inflate(3);
            var frameRight = Math.Max(_draft.Frame.Right, cover.Right + 3);
            outline = new Rect(outline.Left, outline.Top,
                Math.Max(outline.Width, frameRight - outline.Left), outline.Height);
        }
        else
        {
            // Outline follows the wrap frame so side handles resize the column, not just the ink.
            outline = new Rect(_draft.Frame.Left, cover.Top,
                Math.Max(_draft.Frame.Right - _draft.Frame.Left, 4), Math.Max(cover.Height, 4));
            outline = outline.Inflate(3);
        }

        // White mask must cover every original source object so PDF glyphs cannot ghost.
        cover = cover.Union(outline).Inflate(3);
        _textCover = outline;
        var caret = CaretRect();
        var selection = SelectionRects();
        var draws = new List<PageTextGlyphDraw>();
        if (paint)
        {
            foreach (var glyph in _glyphs)
            {
                if (glyph.Text == "\n")
                    continue;
                // Avalonia cannot load embedded PDF subset names — map to a real face.
                var family = glyph.Style.FontName;
                if (string.IsNullOrWhiteSpace(family)
                    || family.Contains('+', StringComparison.Ordinal)
                    || family.Equals("Embedded", StringComparison.OrdinalIgnoreCase))
                {
                    family = glyph.Style.Kind switch
                    {
                        PdfFlowFontKind.Serif => "Times New Roman",
                        PdfFlowFontKind.Sans => "Arial",
                        _ => "Consolas"
                    };
                }
                draws.Add(new PageTextGlyphDraw(glyph.Text, glyph.Box, glyph.Style.Color, glyph.Style.Bold,
                    glyph.Style.Italic, glyph.Style.Underline, glyph.Style.Strikethrough, glyph.Style.Kind,
                    glyph.Style.FontSize, family));
            }
        }

        foreach (var page in Pages)
            page.TextEdit = page.Index == _draft.PageIndex
                ? new PageTextVisual
                {
                    Cover = cover,
                    Outline = outline,
                    PaintCover = paint,
                    Glyphs = draws,
                    Caret = caret,
                    Selection = selection
                }
                : null;
    }

    private Rect CaretRect()
    {
        if (_glyphs.Count == 0)
            return _draft is null ? default : new Rect(_draft.Frame.FirstLineLeft, _draft.Frame.FirstBaseline - 10, 1, 12);
        if (_buffer is null)
            return default;
        if (_buffer.Caret >= _glyphs.Count)
        {
            var last = _glyphs[^1];
            return new Rect(last.Box.Right, last.Box.Top, 1, Math.Max(last.Box.Height, 1));
        }

        var glyph = _glyphs[_buffer.Caret];
        return new Rect(glyph.Box.Left, glyph.Box.Top, 1, Math.Max(glyph.Box.Height, 1));
    }

    private List<Rect> SelectionRects()
    {
        var rects = new List<Rect>();
        if (_buffer is not { HasSelection: true })
            return rects;
        var start = Math.Min(_buffer.Anchor, _buffer.Caret);
        var end = Math.Max(_buffer.Anchor, _buffer.Caret);
        for (var i = start; i < end && i < _glyphs.Count; i++)
        {
            if (_glyphs[i].Text != "\n")
                rects.Add(_glyphs[i].Box);
        }

        return rects;
    }

    private bool OnLastLine()
    {
        if (_glyphs.Count == 0 || _buffer is null)
            return true;
        var last = 0;
        foreach (var glyph in _glyphs)
            last = Math.Max(last, glyph.Line);
        return LineOf(_buffer.Caret) >= last;
    }

    private int LineOf(int caret)
    {
        if (_glyphs.Count == 0)
            return 0;
        if (caret >= _glyphs.Count)
            return _glyphs[^1].Line;
        return _glyphs[Math.Max(0, caret)].Line;
    }

    private void CloseTextEditor(bool revertModified)
    {
        _ = revertModified; // PDF IsModified is only set after a successful Apply.
        _layoutGeneration++;
        _buffer = null;
        _draft = null;
        _glyphs = [];
        _textCover = default;
        foreach (var page in Pages)
            page.TextEdit = null;
        OnPropertyChanged(nameof(IsEditingPageText));
        Format.Sync();
    }
}
