using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Platform;
using OpenPdfStudio.Services.Convert;
using OpenPdfStudio.Services.Pdf.Text;
using PDFiumCore;

namespace OpenPdfStudio.Services.Pdf;

/// <summary>Reads a paragraph of real page text and writes a replacement back into the content stream.</summary>
public sealed partial class PdfDocumentSession
{
    private const int PageObjectText = 1;
    private const int PageObjectPath = 2;
    private const int PageObjectForm = 5;
    private const int FontTrueType = 2;
    private const double TextMatchSlop = 2.5;

    private readonly Dictionary<string, EditFont> _editFonts = new();
    private readonly Dictionary<string, byte[]> _faceBytes = new();
    private readonly Dictionary<(nint Font, int Size), double> _spaceWidths = new();

    // Unicode code points each re-loaded embedded font can draw. Embedded fonts are usually
    // subsets, and PDFium happily encodes missing characters as invisible .notdef glyphs.
    private readonly Dictionary<nint, HashSet<int>> _fontCoverage = new();
    private readonly Dictionary<(nint Font, int Size), (char Glyph, double PairInk)> _advanceBrackets = new();
    private string[]? _pdfDeclaredFonts;
    private int _editFontId;

    /// <summary>Finds the paragraph or absolute glyph line under a point. The page is not changed.</summary>
    public Task<PdfTextEditStart> BeginTextEditAsync(int pageIndex, Point point) =>
        _worker.InvokeAsync(() =>
        {
            ThrowIfDisposed();
            if (pageIndex < 0 || pageIndex >= _pageSizes.Length)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            var size = _pageSizes[pageIndex];
            var text = GetTextPage(pageIndex);
            var chars = ReadFlowChars(text);
            if (!HasVisibleText(chars))
                return new PdfTextEditStart(PdfTextProbeKind.NoText, "This page has no editable text.", null, 0);

            var map = PageSpaceMap.For(text.Page, size);
            var pageObjects = CollectTextObjects(text.Page, map);
            var styleObjects = CollectTextObjects(text);
            var visibleChars = chars.Count(c => !c.IsLineBreak && !char.IsWhiteSpace(c.Value));
            var bounds = pageObjects.Where(o => o.Form is null).Select(o => o.Bounds).ToList();
            var sizes = new List<double>(bounds.Count);
            foreach (var obj in pageObjects)
            {
                if (obj.Form is not null)
                    continue;
                float fontSize = 0;
                fpdf_edit.FPDFTextObjGetFontSize(obj.Obj, ref fontSize);
                sizes.Add(fontSize > 0 ? fontSize : Math.Max(obj.Bounds.Height * 0.85, 4));
            }

            var metrics = PdfTextDensity.Measure(bounds, sizes, visibleChars);
            var mode = PdfTextDensity.Detect(metrics);
            if (mode == PdfTextEditMode.GlyphLine)
                return BeginGlyphLine(pageIndex, point, size, text, map, pageObjects, styleObjects, chars);

            var paragraphs = PdfFlowLayout.BuildEditable(size.Width, size.Height, chars);
            PdfEditParagraph? hit = null;
            var bestArea = double.MaxValue;
            foreach (var paragraph in paragraphs)
            {
                if (!paragraph.Bounds.Inflate(4).Contains(point))
                    continue;
                var area = paragraph.Bounds.Width * paragraph.Bounds.Height;
                if (area < bestArea)
                {
                    bestArea = area;
                    hit = paragraph;
                }
            }

            if (hit is null)
                return new PdfTextEditStart(PdfTextProbeKind.Miss, null, null, 0);
            if (hit.Rotated)
                return new PdfTextEditStart(PdfTextProbeKind.Rotated, "Rotated text can't be edited.", null, 0);

            var objects = styleObjects;
            var ink = hit.Bounds;
            var (sourceBounds, sourceFingerprints) = CollectSourceTargets(text.Page, text.Text, map, ink);
            if (sourceBounds.Count == 0)
            {
                var match = ink.Inflate(1);
                foreach (var obj in objects)
                {
                    if (obj.Form is not null || !match.Contains(obj.Bounds.Center))
                        continue;
                    sourceBounds.Add(obj.Bounds);
                    sourceFingerprints.Add(ReadFingerprint(obj.Obj, text.Text));
                }
            }

            if (sourceBounds.Count == 0)
                return new PdfTextEditStart(PdfTextProbeKind.Form, "This text can't be rewritten.", null, 0);

            var styles = new Dictionary<StyleIdentity, PdfTextStyle>();
            var glyphs = new List<PdfTextGlyph>();
            var runs = new List<PdfTextRun>();
            var visual = new List<PdfTextSpan>();
            BuildParagraphText(hit, objects, styles, glyphs, runs, visual);
            if (runs.Count == 0 || glyphs.Count == 0)
                return new PdfTextEditStart(PdfTextProbeKind.Form, "This text can't be rewritten.", null, 0);

            // A one-line paragraph's frame would end exactly at its last glyph, so any growth wraps onto
            // (and over) whatever sits below. Let it grow right into the free space on its own line.
            var frameRight = Math.Max(hit.Right, hit.Left + 4);
            if (hit.Lines.Count == 1 && hit.Alignment is PdfFlowAlignment.Left or PdfFlowAlignment.Justify)
                frameRight = Math.Max(frameRight, FreeLineRight(text.Page, map, hit.Bounds, chars, size.Width));

            var draft = new PdfTextDraft
            {
                PageIndex = pageIndex,
                EditMode = PdfTextEditMode.ParagraphRebuild,
                Frame = new PdfTextFrame(hit.Left, frameRight, hit.FirstLineLeft,
                    hit.FirstBaseline, hit.LineSpacing, hit.Alignment),
                Original = new PdfTextPlacement(visual, ink),
                SourceBounds = sourceBounds,
                SourceFingerprints = sourceFingerprints,
                GlyphSources = [],
                LineRightLimit = 0,
                Runs = runs,
                OriginalGlyphs = glyphs,
                ColumnLeft = hit.Left - 8,
                ColumnRight = frameRight + 8,
                PageWidth = size.Width,
                PageHeight = size.Height
            };
            return new PdfTextEditStart(PdfTextProbeKind.Ready, null, draft, CaretAt(glyphs, point));
        });

    /// <summary>Wraps the edited runs (paragraph) or lays out an absolute glyph line.</summary>
    public Task<PdfTextLayout> LayoutTextAsync(PdfTextDraft draft, IReadOnlyList<PdfTextRun> runs) =>
        _worker.InvokeAsync(() =>
        {
            ThrowIfDisposed();
            return draft.EditMode == PdfTextEditMode.GlyphLine
                ? LayoutGlyphLineRuns(draft, runs)
                : LayoutRuns(draft.Frame, runs);
        });

    /// <summary>Wraps the edited runs. Does not change the page.</summary>
    public Task<PdfTextLayout> LayoutTextAsync(PdfTextFrame frame, IReadOnlyList<PdfTextRun> runs) =>
        _worker.InvokeAsync(() =>
        {
            ThrowIfDisposed();
            return LayoutRuns(frame, runs);
        });

    /// <summary>Counts path objects on a page (used to verify edits do not delete table rules).</summary>
    public Task<int> CountPathObjectsAsync(int pageIndex) =>
        CountPageObjectsAsync(pageIndex, PageObjectPath);

    /// <summary>Counts top-level form XObjects on a page.</summary>
    public Task<int> CountFormObjectsAsync(int pageIndex) =>
        CountPageObjectsAsync(pageIndex, PageObjectForm);

    private Task<int> CountPageObjectsAsync(int pageIndex, int type) =>
        _worker.InvokeAsync(() =>
        {
            ThrowIfDisposed();
            ForgetPage(pageIndex);
            var page = fpdfview.FPDF_LoadPage(_document, pageIndex);
            if (PdfHandles.IsNull(page))
                throw new InvalidOperationException($"Page {pageIndex + 1} could not be loaded.");
            try
            {
                var count = 0;
                var n = fpdf_edit.FPDFPageCountObjects(page);
                for (var i = 0; i < n; i++)
                {
                    var obj = fpdf_edit.FPDFPageGetObject(page, i);
                    if (obj is not null && obj.__Instance != IntPtr.Zero
                        && fpdf_edit.FPDFPageObjGetType(obj) == type)
                        count++;
                }

                return count;
            }
            finally
            {
                fpdfview.FPDF_ClosePage(page);
            }
        });

    /// <summary>Draws a horizontal rule in page points (top-left origin). Used by smoke tests.</summary>
    public Task InsertHRuleAsync(int pageIndex, double x, double y, double width, double thickness = 1) =>
        EditPageAsync(pageIndex, (page, map) =>
        {
            var start = map.ToPage(new Point(x, y));
            var end = map.ToPage(new Point(x + width, y));
            var path = fpdf_edit.FPDFPageObjCreateNewPath((float)start.X, (float)start.Y);
            if (path is null || path.__Instance == IntPtr.Zero)
                throw new InvalidOperationException("PDFium could not create a rule.");
            fpdf_edit.FPDFPathLineTo(path, (float)end.X, (float)end.Y);
            fpdf_edit.FPDFPageObjSetStrokeColor(path, 0, 0, 0, 255);
            fpdf_edit.FPDFPageObjSetStrokeWidth(path, (float)thickness);
            fpdf_edit.FPDFPathSetDrawMode(path, 0, 1);
            fpdf_edit.FPDFPageInsertObject(page, path);
        });

    /// <summary>Commits a paragraph rebuild or a GlyphLine absolute edit. Never column-shifts.</summary>
    public Task<PdfTextCommit> CommitTextAsync(PdfTextDraft draft, IReadOnlyList<PdfTextRun> runs) =>
        EditContent(draft.PageIndex, (page, map) =>
        {
            if (draft.EditMode == PdfTextEditMode.GlyphLine)
                return CommitGlyphLine(page, map, draft, runs);

            var layout = LayoutRuns(draft.Frame, runs);
            if (!PreflightSpans(layout.Spans, out var encodeError))
                return new ContentEdit<PdfTextCommit>(false, new PdfTextCommit(false, encodeError, null));

            if (layout.Bounds.Top < -1 || layout.Bounds.Bottom > draft.PageHeight + 1)
            {
                return new ContentEdit<PdfTextCommit>(false, new PdfTextCommit(false,
                    "Text doesn’t fit in this box — shorten it or widen the frame.", null));
            }

            var expectedInk = 0;
            foreach (var span in layout.Spans)
            {
                if (HasInk(span.Text))
                    expectedInk++;
            }

            var textPage = fpdf_text.FPDFTextLoadPage(page);
            try
            {
                var (removed, shiftedFrom, shiftedTo, shift, afterBounds) = Rewrite(page, map, draft.Original.Ink,
                    draft.SourceBounds, draft.SourceFingerprints, textPage, draft.ColumnLeft, draft.ColumnRight,
                    draft.PageHeight, layout.Spans, draft.Frame.LineSpacing, SpanLineCount(draft.Original.Spans),
                    shiftBy: 0, protect: null, clearDecorations: null, exactShift: null);
                if (!removed)
                {
                    return new ContentEdit<PdfTextCommit>(false,
                        new PdfTextCommit(false, "This text can't be rewritten.", null));
                }

                if (afterBounds.Count != expectedInk)
                {
                    throw new InvalidOperationException(
                        "The paragraph could not be rewritten safely. The page was not fully updated.");
                }

                var afterInk = layout.Bounds.Inflate(1);
                var warning = Warn(page, map, afterInk, draft.PageHeight, afterBounds);
                var message = JoinMessage("Text updated.", layout.Substitution, warning);
                var revision = new PdfTextRevision(draft.PageIndex, draft.Original,
                    new PdfTextPlacement(layout.Spans, afterInk), shift, draft.ColumnLeft, draft.ColumnRight,
                    shiftedFrom, shiftedTo, [], draft.SourceBounds, afterBounds);
                return new ContentEdit<PdfTextCommit>(true, new PdfTextCommit(true, message, revision));
            }
            finally
            {
                if (!PdfHandles.IsNull(textPage))
                    fpdf_text.FPDFTextClosePage(textPage);
            }
        });

    /// <summary>Puts a committed edit back, or applies it again.</summary>
    public Task ApplyTextRevisionAsync(PdfTextRevision revision, bool reverse) =>
        EditContent(revision.PageIndex, (page, map) =>
        {
            var remove = reverse ? revision.After : revision.Before;
            var write = reverse ? revision.Before : revision.After;
            var protect = reverse ? revision.ShiftedTo : revision.ShiftedFrom;
            var delta = reverse ? -revision.ShiftDown : revision.ShiftDown;
            // Undo removes the recorded after-objects. Redo hunts the restored before ink (new handles).
            var targets = reverse
                ? revision.AfterBounds
                : TargetsInInk(page, map, remove.Ink);
            var exactShift = reverse ? revision.ShiftedTo : revision.ShiftedFrom;
            var clear = reverse ? revision.Decorations : null;
            var textPage = fpdf_text.FPDFTextLoadPage(page);
            try
            {
                var (removed, _, _, _, _) = Rewrite(page, map, remove.Ink, targets, [], textPage,
                    revision.ColumnLeft, revision.ColumnRight, _pageSizes[revision.PageIndex].Height, write.Spans,
                    Math.Max(revision.After.Spans.Count > 0 ? revision.After.Spans[0].Style.FontSize : 12, 1),
                    SpanLineCount(remove.Spans), shiftBy: delta, protect: protect, clearDecorations: clear,
                    exactShift: exactShift);
                if (!removed)
                    throw new InvalidOperationException("The text edit could not be restored.");
                return new ContentEdit<bool>(true, true);
            }
            finally
            {
                if (!PdfHandles.IsNull(textPage))
                    fpdf_text.FPDFTextClosePage(textPage);
            }
        });

    private PdfTextLayout LayoutRuns(PdfTextFrame frame, IReadOnlyList<PdfTextRun> runs)
    {
        var notes = new HashSet<string>(StringComparer.Ordinal);
        // Pick each run's font against its whole text first, so a subset font that lacks a
        // character swaps for the whole run instead of word by word (mixed faces in one line).
        var resolvedRuns = runs.Select(r => r with { Style = Resolve(r.Style, r.Text, notes) }).ToList();
        return PdfTextReflow.Layout(resolvedRuns, frame, (style, text) =>
        {
            var resolved = Resolve(style, text, notes);
            return new PdfTextReflow.Measure(WidthOf(resolved, text), resolved);
        }, notes);
    }

    private bool PreflightSpans(IReadOnlyList<PdfTextSpan> spans, out string error)
    {
        foreach (var span in spans)
        {
            if (!HasInk(span.Text))
                continue;
            if (!_editFonts.TryGetValue(span.Style.FontKey, out var font))
            {
                error = "A font needed for this edit isn’t available. The page was not changed.";
                return false;
            }

            if (!CanEncode(font.Font, span.Style.FontSize, span.Text))
            {
                error = "Some characters can’t be written with the chosen font. The page was not changed.";
                return false;
            }
        }

        error = "";
        return true;
    }

    private (bool Removed, IReadOnlyList<Rect> From, IReadOnlyList<Rect> To, double Shift, IReadOnlyList<Rect> AfterBounds) Rewrite(
        FpdfPageT page, PageSpaceMap map, Rect removeInk, IReadOnlyList<Rect> removeBounds,
        IReadOnlyList<string> removeFingerprints, FpdfTextpageT? textPage,
        double columnLeft, double columnRight, double pageHeight, IReadOnlyList<PdfTextSpan> spans,
        double lineSpacing, int oldLineCount, double? shiftBy, IReadOnlyList<Rect>? protect,
        IReadOnlyList<Rect>? clearDecorations, IReadOnlyList<Rect>? exactShift)
    {
        if (removeBounds.Count == 0)
            return (false, [], [], 0, []);

        var objects = CollectTextObjects(page, map);
        var removing = new List<TextObj>();
        // Prefer center-in-ink (same rule as Begin) so begin/commit stay aligned; fingerprints
        // further reject collateral hits when available.
        var inkMatch = removeInk.Inflate(1);
        foreach (var obj in objects)
        {
            if (obj.Form is not null)
                continue;
            if (protect is not null && Matches(obj.Bounds, protect))
                continue;
            if (!inkMatch.Contains(obj.Bounds.Center))
                continue;
            if (removeFingerprints.Count > 0 && textPage is not null && !PdfHandles.IsNull(textPage)
                && !FingerprintAllowed(obj.Obj, textPage, removeFingerprints))
                continue;
            removing.Add(obj);
        }

        // Fallback: legacy rect match when ink hunt finds nothing (undo/redo bound lists).
        if (removing.Count == 0)
        {
            foreach (var obj in objects)
            {
                if (obj.Form is not null)
                    continue;
                if (protect is not null && Matches(obj.Bounds, protect))
                    continue;
                if (MatchesSource(obj, removeBounds, removeFingerprints, textPage))
                    removing.Add(obj);
            }
        }

        if (removing.Count == 0)
            return (false, [], [], 0, []);

        // Abort when identity drifted badly — never half-delete the paragraph.
        if (removeBounds.Count > 0
            && Math.Abs(removing.Count - removeBounds.Count) > Math.Max(1, removeBounds.Count / 2))
            return (false, [], [], 0, []);

        // Create replacements before deleting so a failed encode never leaves a blank hole.
        var created = new List<FpdfPageobjectT>();
        try
        {
            foreach (var span in spans)
            {
                if (!HasInk(span.Text))
                    continue;
                var obj = CreateSpanObject(map, span);
                if (obj is null)
                {
                    DestroyCreated(created);
                    return (false, [], [], 0, []);
                }

                created.Add(obj);
            }
        }
        catch
        {
            DestroyCreated(created);
            throw;
        }

        foreach (var obj in removing)
        {
            if (fpdf_edit.FPDFPageRemoveObject(page, obj.Obj) == 0)
            {
                DestroyCreated(created);
                throw new InvalidOperationException("PDFium could not remove the old text.");
            }

            fpdf_edit.FPDFPageObjDestroy(obj.Obj);
        }

        // Only drop paths we previously wrote as decorations — never table rules or other graphics.
        RemovePaths(page, map, clearDecorations);

        var oldBottom = removeInk.Bottom;
        var newBottom = spans.Count == 0 ? removeInk.Top : BottomOf(spans);
        // New Apply always passes shiftBy: 0. Undo/redo may still shift exact recorded objects.
        var shift = shiftBy ?? 0;
        if (shiftBy is null)
            shift = GateShift(newBottom - oldBottom, SpanLineCount(spans) - Math.Max(1, oldLineCount), lineSpacing);
        var from = new List<Rect>();
        var to = new List<Rect>();
        if (Math.Abs(shift) > 0.4)
        {
            // Never run open-ended ShiftColumn for Apply — only ShiftExact for undo/redo history.
            if (exactShift is not null)
                ShiftExact(page, map, exactShift, shift, from, to);
        }

        var afterBounds = new List<Rect>();
        foreach (var obj in created)
        {
            fpdf_edit.FPDFPageInsertObject(page, obj);
            afterBounds.Add(ViewBounds(map, obj));
        }

        return (true, from, to, shift, afterBounds);
    }

    private static void DestroyCreated(List<FpdfPageobjectT> created)
    {
        foreach (var obj in created)
            fpdf_edit.FPDFPageObjDestroy(obj);
        created.Clear();
    }

    private FpdfPageobjectT? CreateSpanObject(PageSpaceMap map, PdfTextSpan span)
    {
        if (!HasInk(span.Text) || !_editFonts.TryGetValue(span.Style.FontKey, out var font))
            return null;

        var text = fpdf_edit.FPDFPageObjCreateTextObj(_document, font.Font, (float)span.Style.FontSize);
        if (text is null || text.__Instance == IntPtr.Zero)
            throw new InvalidOperationException("PDFium could not create a text object.");

        if (!SetUtf16(text, span.Text))
        {
            fpdf_edit.FPDFPageObjDestroy(text);
            return null;
        }

        var color = span.Style.Color;
        var alpha = (uint)span.Style.Alpha;
        fpdf_edit.FPDFPageObjSetFillColor(text, (uint)((color >> 16) & 255), (uint)((color >> 8) & 255), (uint)(color & 255), alpha);
        var stroke = span.Style.Stroke;
        fpdf_edit.FPDFPageObjSetStrokeColor(text, (uint)((stroke >> 16) & 255), (uint)((stroke >> 8) & 255), (uint)(stroke & 255), alpha);
        if (span.Style.RenderMode > 0 && Enum.IsDefined(typeof(FPDF_TEXT_RENDERMODE), span.Style.RenderMode))
            fpdf_edit.FPDFTextObjSetTextRenderMode(text, (FPDF_TEXT_RENDERMODE)span.Style.RenderMode);

        map.Apply(text, new Point(span.X, span.Baseline), new Vector(1, 0), new Vector(0, -1));
        return text;
    }

    /// <summary>
    /// Same-line edits must not shove the column. Wrap growth is clamped to lineDelta × spacing ± one line.
    /// </summary>
    private static double GateShift(double raw, int lineDelta, double lineSpacing)
    {
        var spacing = Math.Max(lineSpacing, 1);
        if (lineDelta == 0 && Math.Abs(raw) < 1.25 * spacing)
            return 0;

        var expected = lineDelta * spacing;
        var slack = spacing;
        return Math.Clamp(raw, expected - slack, expected + slack);
    }

    private static int SpanLineCount(IReadOnlyList<PdfTextSpan> spans)
    {
        if (spans.Count == 0)
            return 1;
        var lines = new HashSet<long>();
        foreach (var span in spans)
            lines.Add((long)Math.Round(span.Baseline * 10));
        return Math.Max(1, lines.Count);
    }

    private void ShiftColumn(
        FpdfPageT page, PageSpaceMap map, double oldBottom, double shift,
        double columnLeft, double columnRight, double pageHeight, IReadOnlyList<Rect>? clearDecorations,
        List<Rect> from, List<Rect> to)
    {
        var delta = map.PerPointY * shift;
        foreach (var obj in CollectTextObjects(page, map))
        {
            if (obj.Form is not null || obj.Bounds.Top < oldBottom - 1)
                continue;
            if (obj.Bounds.Right <= columnLeft || obj.Bounds.Left >= columnRight)
                continue;
            if (obj.Bounds.Bottom + shift > pageHeight + 36)
                continue;

            from.Add(obj.Bounds);
            fpdf_edit.FPDFPageObjTransform(obj.Obj, 1, 0, 0, 1, delta.X, delta.Y);
            to.Add(ViewBounds(map, obj.Obj));
        }

        var count = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = 0; i < count; i++)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is null || obj.__Instance == IntPtr.Zero || fpdf_edit.FPDFPageObjGetType(obj) != PageObjectPath)
                continue;
            var bounds = ViewBounds(map, obj);
            if (clearDecorations is not null && Matches(bounds, clearDecorations))
                continue;
            if (bounds.Top < oldBottom - 1)
                continue;
            if (bounds.Right <= columnLeft || bounds.Left >= columnRight)
                continue;
            if (bounds.Bottom + shift > pageHeight + 36)
                continue;

            from.Add(bounds);
            fpdf_edit.FPDFPageObjTransform(obj, 1, 0, 0, 1, delta.X, delta.Y);
            to.Add(ViewBounds(map, obj));
        }
    }

    private void ShiftExact(
        FpdfPageT page, PageSpaceMap map, IReadOnlyList<Rect> targets, double shift,
        List<Rect> from, List<Rect> to)
    {
        var delta = map.PerPointY * shift;
        foreach (var obj in CollectTextObjects(page, map))
        {
            if (obj.Form is not null || !Matches(obj.Bounds, targets))
                continue;
            from.Add(obj.Bounds);
            fpdf_edit.FPDFPageObjTransform(obj.Obj, 1, 0, 0, 1, delta.X, delta.Y);
            to.Add(ViewBounds(map, obj.Obj));
        }

        var count = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = 0; i < count; i++)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is null || obj.__Instance == IntPtr.Zero || fpdf_edit.FPDFPageObjGetType(obj) != PageObjectPath)
                continue;
            var bounds = ViewBounds(map, obj);
            if (!Matches(bounds, targets))
                continue;
            from.Add(bounds);
            fpdf_edit.FPDFPageObjTransform(obj, 1, 0, 0, 1, delta.X, delta.Y);
            to.Add(ViewBounds(map, obj));
        }
    }

    private List<Rect> TargetsInInk(FpdfPageT page, PageSpaceMap map, Rect ink)
    {
        var match = ink.Inflate(1);
        var targets = new List<Rect>();
        foreach (var obj in CollectTextObjects(page, map))
        {
            if (obj.Form is not null || !match.Contains(obj.Bounds.Center))
                continue;
            targets.Add(obj.Bounds);
        }

        return targets;
    }

    private void RemovePaths(FpdfPageT page, PageSpaceMap map, IReadOnlyList<Rect>? exact)
    {
        if (exact is null || exact.Count == 0)
            return;

        var count = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = count - 1; i >= 0; i--)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is null || obj.__Instance == IntPtr.Zero || fpdf_edit.FPDFPageObjGetType(obj) != PageObjectPath)
                continue;
            var bounds = ViewBounds(map, obj);
            if (!Matches(bounds, exact))
                continue;
            if (fpdf_edit.FPDFPageRemoveObject(page, obj) == 0)
                continue;
            fpdf_edit.FPDFPageObjDestroy(obj);
        }
    }

    private (List<Rect> Bounds, List<string> Fingerprints) CollectSourceTargets(
        FpdfPageT page, FpdfTextpageT textPage, PageSpaceMap map, Rect ink)
    {
        var match = ink.Inflate(1);
        var bounds = new List<Rect>();
        var fingerprints = new List<string>();
        foreach (var obj in CollectTextObjects(page, map))
        {
            if (obj.Form is not null || !match.Contains(obj.Bounds.Center))
                continue;
            bounds.Add(obj.Bounds);
            fingerprints.Add(ReadFingerprint(obj.Obj, textPage));
        }

        return (bounds, fingerprints);
    }

    private static bool MatchesSource(
        TextObj obj, IReadOnlyList<Rect> removeBounds, IReadOnlyList<string> fingerprints, FpdfTextpageT? textPage)
    {
        if (!Matches(obj.Bounds, removeBounds))
            return false;
        if (fingerprints.Count == 0 || textPage is null || PdfHandles.IsNull(textPage))
            return true;
        return FingerprintAllowed(obj.Obj, textPage, fingerprints);
    }

    private static bool FingerprintAllowed(FpdfPageobjectT obj, FpdfTextpageT textPage, IReadOnlyList<string> fingerprints)
    {
        var actual = ReadFingerprint(obj, textPage);
        if (actual.Length == 0)
            return true;
        foreach (var fingerprint in fingerprints)
        {
            if (fingerprint.Length == 0 || fingerprint == actual)
                return true;
        }

        return false;
    }

    private static string ReadFingerprint(FpdfPageobjectT obj, FpdfTextpageT textPage)
    {
        ushort probe = 0;
        var needed = (int)fpdf_edit.FPDFTextObjGetText(obj, textPage, ref probe, 0);
        if (needed <= 1)
            return "";
        var buffer = new ushort[needed];
        var written = (int)fpdf_edit.FPDFTextObjGetText(obj, textPage, ref buffer[0], (ulong)buffer.Length);
        if (written <= 1)
            return "";
        return new string(MemoryMarshal.Cast<ushort, char>(buffer.AsSpan(0, written - 1)));
    }

    private string? Warn(FpdfPageT page, PageSpaceMap map, Rect ink, double pageHeight,
        IReadOnlyList<Rect>? written = null)
    {
        if (ink.Top < -1 || ink.Bottom > pageHeight + 1)
            return "The new text runs off the page.";

        var count = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = 0; i < count; i++)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is null || obj.__Instance == IntPtr.Zero)
                continue;
            var type = fpdf_edit.FPDFPageObjGetType(obj);
            if (type == PageObjectImage)
            {
                if (ViewBounds(map, obj).Intersects(ink))
                    return "The new text overlaps a picture.";
            }
            else if (type == PageObjectText && written is { Count: > 0 } && OverlapsOtherText(ViewBounds(map, obj), written))
            {
                // Commits never push content down, so a paragraph that grew an extra line lands on what follows.
                return "The new text overlaps other text. Undo, then widen the frame or shorten the text.";
            }
        }

        return null;
    }

    /// <summary>
    /// How far right a single line may grow: up to the next text on the same line, the right edge of a
    /// box drawn around it (keeping its left padding), a rule to its right, or the page margin.
    /// </summary>
    private static double FreeLineRight(FpdfPageT page, PageSpaceMap map, Rect line,
        IReadOnlyList<PdfFlowChar> chars, double pageWidth)
    {
        var limit = pageWidth - Math.Clamp(line.Left, 18, 72);
        var bandTop = line.Top + line.Height * 0.2;
        var bandBottom = line.Bottom - line.Height * 0.2;

        foreach (var ch in chars)
        {
            if (ch.IsLineBreak || char.IsWhiteSpace(ch.Value) || ch.Box.Width <= 0)
                continue;
            if (ch.Box.Left >= line.Right + 0.5 && ch.Box.Top < bandBottom && ch.Box.Bottom > bandTop)
                limit = Math.Min(limit, ch.Box.Left - 6);
        }

        var count = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = 0; i < count; i++)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is null || obj.__Instance == IntPtr.Zero || fpdf_edit.FPDFPageObjGetType(obj) != PageObjectPath)
                continue;
            var b = ViewBounds(map, obj);
            if (b.Top >= bandBottom || b.Bottom <= bandTop)
                continue;
            if (b.Left <= line.Left && b.Right >= line.Right + 0.5 && b.Height >= line.Height * 0.8)
                limit = Math.Min(limit, b.Right - Math.Max(2, line.Left - b.Left)); // enclosing box
            else if (b.Left >= line.Right - 0.5)
                limit = Math.Min(limit, b.Left - 4); // rule or box to the right
        }

        return Math.Max(limit, line.Right);
    }

    private static bool OverlapsOtherText(Rect other, IReadOnlyList<Rect> written)
    {
        if (other.Width <= 0 || other.Height <= 0)
            return false;
        foreach (var mine in written)
        {
            // The object we just wrote is in the page too: skip it.
            if (Math.Abs(mine.X - other.X) < 0.05 && Math.Abs(mine.Y - other.Y) < 0.05
                && Math.Abs(mine.Width - other.Width) < 0.05)
                continue;
            var overlap = mine.Intersect(other);
            // Touching ascenders/descenders of neighbouring lines are fine; real overlap is a big share.
            if (overlap.Width > 1 && overlap.Height > Math.Min(mine.Height, other.Height) * 0.35)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Cache key for run styles. Uses BaseName (not empty/"Embedded" alone) so distinct embedded
    /// faces that share a placeholder flow FontName do not collapse into one PdfTextStyle.
    /// </summary>
    private readonly record struct StyleIdentity(
        string Name, double FontSize, bool Bold, bool Italic, int Color, PdfFlowFontKind Kind);

    private void BuildParagraphText(
        PdfEditParagraph paragraph,
        List<TextObj> objects,
        Dictionary<StyleIdentity, PdfTextStyle> styles,
        List<PdfTextGlyph> glyphs,
        List<PdfTextRun> runs,
        List<PdfTextSpan> visual)
    {
        var text = new StringBuilder();
        PdfTextStyle? style = null;

        void Flush()
        {
            if (text.Length > 0 && style is not null)
                runs.Add(new PdfTextRun(text.ToString(), style));
            text.Clear();
        }

        PdfTextStyle StyleOf(PdfFlowChar ch)
        {
            var identity = StyleIdentityOf(ch, objects);
            if (styles.TryGetValue(identity, out var known))
                return known;
            known = StyleFrom(ch, objects);
            styles[identity] = known;
            return known;
        }

        void Append(char value, PdfTextStyle charStyle, Rect box, double baseline, int line, bool keepVisual)
        {
            if (value == ' ')
            {
                if (text.Length == 0 || text[^1] == ' ')
                    return;
                style ??= charStyle;
                text.Append(' ');
                glyphs.Add(Glyph(" ", style, box, baseline, line));
                return;
            }

            if (style is not null && text.Length > 0 && style != charStyle)
                Flush();
            if (text.Length == 0)
                style = charStyle;
            text.Append(value);
            glyphs.Add(Glyph(value.ToString(), charStyle, box, baseline, line));
            if (keepVisual)
                visual.Add(new PdfTextSpan(value.ToString(), charStyle, box.Left, baseline));
        }

        for (var li = 0; li < paragraph.Lines.Count; li++)
        {
            var chars = paragraph.Lines[li].Chars;
            var end = chars.Count;
            while (end > 0 && char.IsWhiteSpace(chars[end - 1].Value))
                end--;
            var start = 0;
            while (start < end && char.IsWhiteSpace(chars[start].Value))
                start++;
            if (start >= end)
                continue;

            if (text.Length > 0)
            {
                var next = chars[start].Value;
                var joined = text.Length >= 2 && text[^1] is '-' or '\u00AD' && char.IsLetter(text[^2]) && char.IsLower(next);
                if (joined)
                {
                    text.Length--;
                    if (glyphs.Count > 0 && glyphs[^1].Text is "-" or "\u00AD")
                        glyphs.RemoveAt(glyphs.Count - 1);
                }
                else
                {
                    var gap = new Rect(paragraph.Lines[li - 1].Right, paragraph.Lines[li].Top, 4, Math.Max(paragraph.LineSpacing, 1));
                    Append(' ', StyleOf(chars[start]), gap, paragraph.Lines[li - 1].Baseline, li - 1, keepVisual: false);
                }
            }

            for (var i = start; i < end; i++)
            {
                var value = chars[i].Value == '\u00A0' ? ' ' : chars[i].Value;
                if (value == '\t')
                    value = ' ';
                if (char.IsControl(value))
                    continue;
                var charStyle = StyleOf(chars[i]);
                visual.Add(new PdfTextSpan(value.ToString(), charStyle, chars[i].Box.Left, paragraph.Lines[li].Baseline));
                Append(value, charStyle, chars[i].Box, paragraph.Lines[li].Baseline, li, keepVisual: false);
            }
        }

        Flush();
    }

    private static PdfTextGlyph Glyph(string text, PdfTextStyle style, Rect box, double baseline, int line) =>
        new(text, style, box.Left, baseline, Math.Max(box.Width, 0.05), box, line);

    private StyleIdentity StyleIdentityOf(PdfFlowChar ch, List<TextObj> objects)
    {
        var source = FindTextSource(ch, objects);
        var baseName = source is null ? "" : FontBaseName(source);
        var bold = ch.Style.Bold || PdfFlowLayout.NameImpliesBold(baseName);
        var italic = ch.Style.Italic || PdfFlowLayout.NameImpliesItalic(baseName);
        var flowName = ch.Style.FontName;
        string name;
        if (!string.IsNullOrWhiteSpace(flowName)
            && !string.Equals(flowName, "Embedded", StringComparison.OrdinalIgnoreCase))
            name = flowName;
        else if (!string.IsNullOrWhiteSpace(baseName))
            name = baseName;
        else
            name = string.IsNullOrWhiteSpace(flowName) ? "Embedded" : flowName;
        return new StyleIdentity(name, ch.Style.FontSize, bold, italic, ch.Style.Color, ch.Style.Kind);
    }

    private static TextObj? FindTextSource(PdfFlowChar ch, List<TextObj> objects)
    {
        foreach (var obj in objects)
        {
            if (obj.Bounds.Contains(ch.Box.Center) || obj.Bounds.Intersects(ch.Box))
                return obj;
        }

        return null;
    }

    private static string FontBaseName(TextObj source)
    {
        var handle = fpdf_edit.FPDFTextObjGetFont(source.Obj);
        if (handle is null || handle.__Instance == IntPtr.Zero)
            return "";
        // CID/variable faces often have an empty BaseFont; FamilyName still carries Anthropic Serif etc.
        var family = FamilyName(handle);
        if (!string.IsNullOrWhiteSpace(family))
            return family;
        var baseName = BaseName(handle);
        if (!string.IsNullOrWhiteSpace(baseName))
            return baseName;
        // Last resort: read the OpenType name table from embedded bytes.
        return OpenTypeName(FontBytes(handle));
    }

    private static (int Flags, int Weight) FontFaceMetrics(TextObj source)
    {
        var handle = fpdf_edit.FPDFTextObjGetFont(source.Obj);
        if (handle is null || handle.__Instance == IntPtr.Zero)
            return (0, 0);
        var flags = fpdf_edit.FPDFFontGetFlags(handle);
        var weight = fpdf_edit.FPDFFontGetWeight(handle);
        if (weight <= 0)
            weight = OpenTypeWeight(FontBytes(handle));
        return (flags, weight);
    }

    /// <summary>Reads OpenType/TTF name IDs 4 (full), 6 (PostScript), then 1 (family).</summary>
    private static string OpenTypeName(byte[] data)
    {
        if (data.Length < 12)
            return "";
        try
        {
            var names = ReadOpenTypeNames(data);
            if (names.TryGetValue(6, out var ps) && !string.IsNullOrWhiteSpace(ps))
                return ps;
            if (names.TryGetValue(4, out var full) && !string.IsNullOrWhiteSpace(full))
                return full;
            if (names.TryGetValue(1, out var family) && !string.IsNullOrWhiteSpace(family))
                return family;
        }
        catch
        {
            // Corrupt or non-sfnt embed — ignore.
        }

        return "";
    }

    /// <summary>
    /// Code points a TrueType/OpenType font maps to a real glyph, from its Unicode cmap.
    /// Null when the bytes are not sfnt or the cmap is too large to matter (unknown: trust PDFium).
    /// An empty set means the font has no Unicode cmap, so nothing can be written with it.
    /// </summary>
    internal static HashSet<int>? ReadCmapCoverage(byte[] data)
    {
        if (data.Length < 12)
            return null;
        var scaler = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
        if (scaler is not (0x00010000 or 0x4F54544F or 0x74727565))
            return null;
        try
        {
            int U16(int o) => (data[o] << 8) | data[o + 1];
            long U32(int o) => ((long)data[o] << 24) | ((long)data[o + 1] << 16) | ((long)data[o + 2] << 8) | data[o + 3];

            var result = new HashSet<int>();
            if (FindOpenTypeTable(data, 0x636D6170) is not { } cmap) // 'cmap'
                return result;

            int? fmt4 = null, fmt12 = null;
            var count = U16(cmap + 2);
            for (var i = 0; i < count; i++)
            {
                var rec = cmap + 4 + i * 8;
                if (rec + 8 > data.Length)
                    break;
                var platform = U16(rec);
                var encoding = U16(rec + 2);
                var sub = cmap + (int)U32(rec + 4);
                if (sub + 4 > data.Length)
                    continue;
                var unicode = platform == 0 || (platform == 3 && encoding is 1 or 10);
                if (!unicode)
                    continue;
                var format = U16(sub);
                if (format == 12)
                    fmt12 ??= sub;
                else if (format == 4)
                    fmt4 ??= sub;
            }

            if (fmt12 is { } t12)
            {
                var groups = U32(t12 + 12);
                for (var g = 0; g < groups; g++)
                {
                    var o = t12 + 16 + g * 12;
                    if (o + 12 > data.Length)
                        break;
                    var start = U32(o);
                    var end = U32(o + 4);
                    var glyph = U32(o + 8);
                    if (end < start || end - start > 0x10000 || result.Count > 200_000)
                        return null;
                    for (var cp = start; cp <= end; cp++)
                    {
                        if (glyph + (cp - start) != 0)
                            result.Add((int)cp);
                    }
                }

                return result;
            }

            if (fmt4 is { } t4)
            {
                var segX2 = U16(t4 + 6);
                var ends = t4 + 14;
                var starts = ends + segX2 + 2;
                var deltas = starts + segX2;
                var ranges = deltas + segX2;
                for (var s = 0; s < segX2 / 2; s++)
                {
                    var end = U16(ends + s * 2);
                    var start = U16(starts + s * 2);
                    var delta = U16(deltas + s * 2);
                    var rangeAt = ranges + s * 2;
                    var range = U16(rangeAt);
                    for (var cp = start; cp <= end && cp != 0xFFFF; cp++)
                    {
                        int glyph;
                        if (range == 0)
                            glyph = (cp + delta) & 0xFFFF;
                        else
                        {
                            var at = rangeAt + range + (cp - start) * 2;
                            if (at + 2 > data.Length)
                                continue;
                            glyph = U16(at);
                            if (glyph != 0)
                                glyph = (glyph + delta) & 0xFFFF;
                        }

                        if (glyph != 0)
                            result.Add(cp);
                    }
                }
            }

            return result;
        }
        catch (IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static int OpenTypeWeight(byte[] data)
    {
        if (data.Length < 12)
            return 0;
        try
        {
            var names = ReadOpenTypeNames(data);
            foreach (var value in names.Values)
            {
                if (value.Contains("Bold", StringComparison.OrdinalIgnoreCase)
                    || value.Contains("Black", StringComparison.OrdinalIgnoreCase)
                    || value.Contains("Heavy", StringComparison.OrdinalIgnoreCase))
                    return 700;
                if (value.Contains("Semibold", StringComparison.OrdinalIgnoreCase)
                    || value.Contains("DemiBold", StringComparison.OrdinalIgnoreCase)
                    || value.Contains("Semi Bold", StringComparison.OrdinalIgnoreCase))
                    return 600;
            }

            // OS/2.usWeightClass at a well-known offset after finding the table.
            var os2 = FindOpenTypeTable(data, 0x4F532F32); // 'OS/2'
            if (os2 is { } off && off + 6 <= data.Length)
                return (data[off + 4] << 8) | data[off + 5];
        }
        catch
        {
            // ignore
        }

        return 0;
    }

    private static Dictionary<int, string> ReadOpenTypeNames(byte[] data)
    {
        var result = new Dictionary<int, string>();
        var nameOff = FindOpenTypeTable(data, 0x6E616D65); // 'name'
        if (nameOff is not { } table)
            return result;
        if (table + 6 > data.Length)
            return result;
        var count = (data[table + 2] << 8) | data[table + 3];
        var stringOffset = (data[table + 4] << 8) | data[table + 5];
        var storage = table + stringOffset;
        for (var i = 0; i < count; i++)
        {
            var rec = table + 6 + i * 12;
            if (rec + 12 > data.Length)
                break;
            var platform = (data[rec] << 8) | data[rec + 1];
            var encoding = (data[rec + 2] << 8) | data[rec + 3];
            var nameId = (data[rec + 6] << 8) | data[rec + 7];
            var length = (data[rec + 8] << 8) | data[rec + 9];
            var offset = (data[rec + 10] << 8) | data[rec + 11];
            if (length <= 0 || storage + offset + length > data.Length)
                continue;
            if (nameId is not (1 or 4 or 6))
                continue;
            if (result.ContainsKey(nameId))
                continue;
            var slice = data.AsSpan(storage + offset, length);
            string text;
            if (platform == 3 || (platform == 0) || encoding == 1)
                text = Encoding.BigEndianUnicode.GetString(slice);
            else
                text = Encoding.ASCII.GetString(slice);
            if (!string.IsNullOrWhiteSpace(text))
                result[nameId] = text.Trim('\0', ' ');
        }

        return result;
    }

    private static int? FindOpenTypeTable(byte[] data, int tag)
    {
        if (data.Length < 12)
            return null;
        // WOFF / CFF wrappers — only raw sfnt.
        var scaler = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
        if (scaler is not (0x00010000 or 0x4F54544F or 0x74727565)) // OTTO / true
            return null;
        var numTables = (data[4] << 8) | data[5];
        for (var i = 0; i < numTables; i++)
        {
            var rec = 12 + i * 16;
            if (rec + 16 > data.Length)
                break;
            var t = (data[rec] << 24) | (data[rec + 1] << 16) | (data[rec + 2] << 8) | data[rec + 3];
            if (t != tag)
                continue;
            var offset = (data[rec + 8] << 24) | (data[rec + 9] << 16) | (data[rec + 10] << 8) | data[rec + 11];
            if (offset > 0 && offset < data.Length)
                return offset;
        }

        return null;
    }

    /// <summary>
    /// PDFium leaves BaseFont/FamilyName/FontData empty for some CID/variable embeds.
    /// Fall back to /FontName entries declared in the PDF file (e.g. AnthropicSerifVariable-Text-Semibold).
    /// </summary>
    private IReadOnlyList<string> PdfDeclaredFontNames()
    {
        if (_pdfDeclaredFonts is not null)
            return _pdfDeclaredFonts;
        try
        {
            if (string.IsNullOrWhiteSpace(FilePath) || !File.Exists(FilePath))
            {
                _pdfDeclaredFonts = [];
                return _pdfDeclaredFonts;
            }

            var ascii = Encoding.ASCII.GetString(File.ReadAllBytes(FilePath));
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         ascii, @"/(?:FontName|BaseFont)\s*/([^\s\[\]/]+)"))
            {
                var name = m.Groups[1].Value;
                var plus = name.IndexOf('+');
                if (plus is > 0 and <= 7)
                    name = name[(plus + 1)..];
                if (name.Length > 0)
                    set.Add(name);
            }

            _pdfDeclaredFonts = set.ToArray();
        }
        catch
        {
            _pdfDeclaredFonts = [];
        }

        return _pdfDeclaredFonts;
    }

    private string InferFaceFromPdfCatalog(PdfFlowFontKind kind, bool preferBold)
    {
        static bool IsMono(string n)
        {
            var x = n.ToLowerInvariant();
            return x.Contains("mono") || x.Contains("consol") || x.Contains("courier") || x.Contains("menlo");
        }

        static bool IsSerif(string n)
        {
            var x = n.ToLowerInvariant();
            return x.Contains("serif") || x.Contains("times") || x.Contains("georgia") || x.Contains("garamond")
                   || x.Contains("cambria") || x.Contains("roman") || x.Contains("anthropic");
        }

        static bool IsSans(string n)
        {
            var x = n.ToLowerInvariant();
            return x.Contains("sans") || x.Contains("arial") || x.Contains("helvetica") || x.Contains("calibri");
        }

        var names = PdfDeclaredFontNames();
        IEnumerable<string> pool = kind switch
        {
            PdfFlowFontKind.Mono => names.Where(IsMono),
            PdfFlowFontKind.Sans => names.Where(IsSans),
            _ => names.Where(IsSerif)
        };
        var list = pool.ToList();
        if (list.Count == 0)
            return "";
        if (preferBold)
        {
            var bold = list.FirstOrDefault(PdfFlowLayout.NameImpliesBold);
            if (!string.IsNullOrEmpty(bold))
                return bold!;
        }
        else
        {
            var regular = list.FirstOrDefault(n => !PdfFlowLayout.NameImpliesBold(n));
            if (!string.IsNullOrEmpty(regular))
                return regular!;
        }

        return list[0];
    }

    private PdfTextStyle StyleFrom(PdfFlowChar ch, List<TextObj> objects)
    {
        var source = FindTextSource(ch, objects);
        var baseName = source is null ? "" : FontBaseName(source);

        var bold = ch.Style.Bold || PdfFlowLayout.NameImpliesBold(baseName);
        var italic = ch.Style.Italic || PdfFlowLayout.NameImpliesItalic(baseName);
        // Panel display name: never leave the "Embedded" placeholder when BaseName or Kind can help.
        var flowName = ch.Style.FontName;
        string display;
        if (!string.IsNullOrWhiteSpace(flowName)
            && !string.Equals(flowName, "Embedded", StringComparison.OrdinalIgnoreCase))
            display = flowName;
        else if (!string.IsNullOrWhiteSpace(baseName))
            display = PdfFlowLayout.DisplayFontName(baseName, ch.Style.Kind);
        else
            display = PdfFlowLayout.DisplayFontName(flowName, ch.Style.Kind);

        var style = ch.Style with { FontName = display, Bold = bold, Italic = italic };
        var key = source is null
            ? GetLiberation(style.Kind, style.Bold, style.Italic).Key
            : Register(source, style);
        return new PdfTextStyle(display, EffectiveFontSize(source, ch.Style.FontSize), bold, italic,
            Underline: false, Strikethrough: false, ch.Style.Color,
            source?.FillStroke ?? ch.Style.Color, source?.Alpha ?? 255, ch.Style.Kind, key, source?.RenderMode ?? 0);
    }

    /// <summary>
    /// PDFium reports the Tf size, ignoring the text matrix and CTM. Chrome/Skia PDFs draw
    /// "12 Tf" inside a 0.75 scale (really 9pt), and many PDFs use "1 Tf" with a 12x matrix.
    /// Replacement text is written with an unscaled matrix, so it needs the drawn size.
    /// </summary>
    private static double EffectiveFontSize(TextObj? source, double size)
    {
        if (source is null)
            return size;
        var m = new FS_MATRIX_();
        if (fpdf_edit.FPDFPageObjGetMatrix(source.Obj, m) == 0)
            return size;
        var scale = Math.Sqrt(m.C * m.C + m.D * m.D);
        if (double.IsNaN(scale) || scale < 0.01 || Math.Abs(scale - 1) < 0.005)
            return size;
        var effective = size * scale;
        return effective is >= 1 and <= 1000 ? Math.Round(effective * 10) / 10 : size;
    }

    private string Register(TextObj source, PdfFlowRunStyle style)
    {
        var handle = fpdf_edit.FPDFTextObjGetFont(source.Obj);
        var embedded = handle is not null && handle.__Instance != IntPtr.Zero && fpdf_edit.FPDFFontGetIsEmbedded(handle) == 1;
        var baseName = handle is null ? "" : BaseName(handle);
        var family = StandardFamily(baseName);
        var data = handle is null || !embedded ? [] : FontBytes(handle);
        FpdfFontT? font = null;
        if (data.Length > 0)
        {
            font = LoadBytes(data);
            if (font is not null && font.__Instance != IntPtr.Zero && ReadCmapCoverage(data) is { } coverage)
                _fontCoverage[font.__Instance] = coverage;
        }
        if ((font is null || font.__Instance == IntPtr.Zero) && family is not null)
            font = LoadStandard(FaceName(family, style.Bold, style.Italic));
        if (font is null || font.__Instance == IntPtr.Zero)
            return GetLiberation(style.Kind, style.Bold, style.Italic).Key;

        var key = "f" + ++_editFontId;
        // Keep style.FontName (display) on the EditFont; SystemFamily stays null unless this is a standard face load.
        _editFonts[key] = new EditFont(key, font, style.FontName, style.Bold, style.Italic, family);
        return key;
    }

    private PdfTextStyle Resolve(PdfTextStyle style, string text, ISet<string> notes)
    {
        if (text.Length == 0)
            return style;

        string? systemFamily = null;
        if (style.FontKey.StartsWith("sys:", StringComparison.Ordinal))
            systemFamily = style.FontKey["sys:".Length..];
        else if (_editFonts.TryGetValue(style.FontKey, out var system) && system.SystemFamily is not null)
            systemFamily = system.SystemFamily;

        if (systemFamily is not null)
        {
            var family = systemFamily;
            var (edit, note) = GetSystem(family, style.Bold, style.Italic);
            if (note is not null)
                notes.Add(note);
            var resolved = style with { FontKey = edit.Key, FontName = edit.Name };
            if (CanEncode(edit.Font, style.FontSize, text))
                return resolved;
            var liberation = GetLiberation(style.Kind, style.Bold, style.Italic);
            notes.Add($"{liberation.Name} for {family}");
            return resolved with { FontKey = liberation.Key, FontName = liberation.Name };
        }

        if (_editFonts.TryGetValue(style.FontKey, out var current)
            && current.Bold == style.Bold && current.Italic == style.Italic
            && CanEncode(current.Font, style.FontSize, text))
            return style;

        if (_editFonts.TryGetValue(style.FontKey, out var source) && source.StandardFamily is { } familyName)
        {
            var face = FaceName(familyName, style.Bold, style.Italic);
            var standard = GetStandard(face, style.Bold, style.Italic, familyName);
            if (CanEncode(standard.Font, style.FontSize, text))
                return style with { FontKey = standard.Key, FontName = face };
        }

        var fallback = GetLiberation(style.Kind, style.Bold, style.Italic);
        if (!string.Equals(fallback.Name, style.FontName, StringComparison.OrdinalIgnoreCase))
            notes.Add($"{fallback.Name} for {style.FontName}");
        return style with { FontKey = fallback.Key, FontName = fallback.Name };
    }

    private (EditFont Font, string? Note) GetSystem(string family, bool bold, bool italic)
    {
        foreach (var font in _editFonts.Values)
        {
            if (font.SystemFamily == family && font.Bold == bold && font.Italic == italic)
                return (font, null);
        }

        var path = SystemFontCatalog.FindFile(family, bold, italic, out var usedFallback);
        string? note = null;
        if (path is null)
        {
            note = $"Could not load {family}; using Liberation.";
            return (GetLiberation(PdfFlowLayout.GuessFontKind(family, 0), bold, italic), note);
        }

        if (usedFallback)
            note = $"{family} has no {(bold && italic ? "bold italic" : bold ? "bold" : "italic")} face; using regular.";

        var bytes = File.ReadAllBytes(path);
        var loaded = LoadBytes(bytes);
        if (loaded is null || loaded.__Instance == IntPtr.Zero)
        {
            note = $"Could not load {family}; using Liberation.";
            return (GetLiberation(PdfFlowLayout.GuessFontKind(family, 0), bold, italic), note);
        }

        var key = "f" + ++_editFontId;
        var edit = new EditFont(key, loaded, family, bold && !usedFallback, italic && !usedFallback, null)
        {
            SystemFamily = family
        };
        _editFonts[key] = edit;
        return (edit, note);
    }

    private EditFont GetStandard(string face, bool bold, bool italic, string family)
    {
        foreach (var font in _editFonts.Values)
        {
            if (font.StandardFace == face)
                return font;
        }

        var loaded = LoadStandard(face);
        var key = "f" + ++_editFontId;
        var edit = new EditFont(key, loaded, face, bold, italic, family) { StandardFace = face };
        _editFonts[key] = edit;
        return edit;
    }

    private EditFont GetLiberation(PdfFlowFontKind kind, bool bold, bool italic)
    {
        var file = LiberationFile(kind, bold, italic);
        foreach (var font in _editFonts.Values)
        {
            if (font.StandardFace == file)
                return font;
        }

        var loaded = LoadBytes(FaceBytes(file)) ?? throw new InvalidOperationException($"The font {file} could not be loaded.");
        var key = "f" + ++_editFontId;
        var name = kind switch
        {
            PdfFlowFontKind.Serif => "Liberation Serif",
            PdfFlowFontKind.Mono => "Liberation Mono",
            _ => "Liberation Sans"
        };
        if (bold && italic)
            name += " Bold Italic";
        else if (bold)
            name += " Bold";
        else if (italic)
            name += " Italic";
        var edit = new EditFont(key, loaded, name, bold, italic, null) { StandardFace = file };
        _editFonts[key] = edit;
        return edit;
    }

    private double WidthOf(PdfTextStyle style, string text)
    {
        if (text.Length == 0 || !_editFonts.TryGetValue(style.FontKey, out var font))
            return Math.Max(style.FontSize * 0.5, 1) * text.Length;
        return Measure(font.Font, style.FontSize, text);
    }

    private bool CanEncode(FpdfFontT font, double size, string text)
    {
        if (_fontCoverage.TryGetValue(font.__Instance, out var coverage))
        {
            for (var i = 0; i < text.Length; i++)
            {
                int cp = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    cp = char.ConvertToUtf32(text[i], text[++i]);
                if (cp < 0x20 && cp != '\t')
                    continue;
                if (!coverage.Contains(cp))
                    return false;
            }
        }

        var obj = fpdf_edit.FPDFPageObjCreateTextObj(_document, font, (float)size);
        if (obj is null || obj.__Instance == IntPtr.Zero)
            return false;
        try
        {
            return SetUtf16(obj, text);
        }
        finally
        {
            fpdf_edit.FPDFPageObjDestroy(obj);
        }
    }

    private double Measure(FpdfFontT font, double size, string text)
    {
        if (text.Length == 0)
            return 0;

        // Layout needs advance widths: PDFium draws each span at its own origin with real advances.
        // Ink boxes drop side bearings, which packs words (and per-letter caret boxes) too tightly.
        var advance = AdvanceWidth(font, size, text);
        if (advance > 0.01)
            return advance;

        var end = text.Length;
        while (end > 0 && text[end - 1] == ' ')
            end--;

        var width = 0.0;
        if (end > 0)
        {
            width = InkWidth(font, size, text[..end]);
            if (width <= 0.01)
                width = size * 0.5 * end;
        }

        if (end < text.Length)
            width += SpaceWidth(font, size) * (text.Length - end);
        return width;
    }

    /// <summary>
    /// Advance width of <paramref name="text"/>: ink of "n{text}n" minus ink of "nn". The bracket
    /// glyphs' fixed side bearings cancel out, leaving the text's own advances (spaces included).
    /// Returns 0 when no bracket glyph is drawable in this font.
    /// </summary>
    private double AdvanceWidth(FpdfFontT font, double size, string text)
    {
        var key = (font.__Instance, (int)Math.Round(size * 10));
        if (!_advanceBrackets.TryGetValue(key, out var bracket))
        {
            bracket = (' ', 0);
            foreach (var candidate in "nHIo")
            {
                var s = candidate.ToString();
                if (!CanEncode(font, size, s))
                    continue;
                var pair = InkWidth(font, size, s + s);
                if (pair > InkWidth(font, size, s) + 0.01)
                {
                    bracket = (candidate, pair);
                    break;
                }
            }

            _advanceBrackets[key] = bracket;
        }

        if (bracket.Glyph == ' ')
            return 0;
        var b = bracket.Glyph.ToString();
        var width = InkWidth(font, size, b + text + b) - bracket.PairInk;
        return width > 0 ? width : 0;
    }

    private double SpaceWidth(FpdfFontT font, double size)
    {
        var key = (font.__Instance, (int)Math.Round(size * 10));
        if (_spaceWidths.TryGetValue(key, out var cached))
            return cached;

        var width = InkWidth(font, size, "n n") - InkWidth(font, size, "nn");
        if (width < size * 0.08 || width > size * 0.8)
            width = size * 0.28;
        _spaceWidths[key] = width;
        return width;
    }

    private double InkWidth(FpdfFontT font, double size, string text)
    {
        var obj = fpdf_edit.FPDFPageObjCreateTextObj(_document, font, (float)size);
        if (obj is null || obj.__Instance == IntPtr.Zero)
            return 0;
        try
        {
            if (!SetUtf16(obj, text))
                return 0;
            float left = 0, bottom = 0, right = 0, top = 0;
            if (fpdf_edit.FPDFPageObjGetBounds(obj, ref left, ref bottom, ref right, ref top) == 0)
                return 0;
            return Math.Max(0, right - left);
        }
        finally
        {
            fpdf_edit.FPDFPageObjDestroy(obj);
        }
    }

    private FpdfFontT LoadStandard(string face)
    {
        var font = fpdf_edit.FPDFTextLoadStandardFont(_document, face);
        if (font is null || font.__Instance == IntPtr.Zero)
            throw new InvalidOperationException($"The font {face} could not be loaded.");
        return font;
    }

    private FpdfFontT? LoadBytes(byte[] data)
    {
        if (data.Length == 0)
            return null;
        unsafe
        {
            fixed (byte* pin = data)
            {
                var font = fpdf_edit.FPDFTextLoadFont(_document, pin, (uint)data.Length, FontTrueType, 0);
                return font is null || font.__Instance == IntPtr.Zero ? null : font;
            }
        }
    }

    private static byte[] FontBytes(FpdfFontT font)
    {
        ulong needed = 0;
        unsafe
        {
            if (fpdf_edit.FPDFFontGetFontData(font, null, 0, ref needed) == 0 || needed == 0 || needed > 32_000_000)
                return [];
            var data = new byte[needed];
            fixed (byte* pin = data)
            {
                if (fpdf_edit.FPDFFontGetFontData(font, pin, needed, ref needed) == 0)
                    return [];
            }

            return data;
        }
    }

    private static string BaseName(FpdfFontT font)
    {
        var buffer = new byte[256];
        unsafe
        {
            fixed (byte* pin = buffer)
            {
                var length = fpdf_edit.FPDFFontGetBaseFontName(font, (sbyte*)pin, (ulong)buffer.Length);
                if (length <= 1)
                    return "";
                return Encoding.UTF8.GetString(buffer, 0, (int)Math.Min(length - 1, (ulong)buffer.Length));
            }
        }
    }

    private static string FamilyName(FpdfFontT font)
    {
        var buffer = new byte[256];
        unsafe
        {
            fixed (byte* pin = buffer)
            {
                var length = fpdf_edit.FPDFFontGetFamilyName(font, (sbyte*)pin, (ulong)buffer.Length);
                if (length <= 1)
                    return "";
                return Encoding.UTF8.GetString(buffer, 0, (int)Math.Min(length - 1, (ulong)buffer.Length));
            }
        }
    }

    private byte[] FaceBytes(string file)
    {
        if (_faceBytes.TryGetValue(file, out var cached))
            return cached;
        using var stream = AssetLoader.Open(new Uri($"avares://OpenPdfStudio/Assets/Fonts/{file}"));
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        _faceBytes[file] = bytes;
        return bytes;
    }

    private void CloseEditFonts()
    {
        foreach (var font in _editFonts.Values)
            fpdf_edit.FPDFFontClose(font.Font);
        _editFonts.Clear();
        _faceBytes.Clear();
        _spaceWidths.Clear();
    }

    private List<TextObj> CollectTextObjects(TextPage text)
    {
        var list = new List<TextObj>();
        Walk(text.Page, null, text, null, list);
        return list;
    }

    private List<TextObj> CollectTextObjects(FpdfPageT page, PageSpaceMap map)
    {
        var list = new List<TextObj>();
        var count = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = 0; i < count; i++)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is null || obj.__Instance == IntPtr.Zero)
                continue;
            AddObject(obj, null, bounds => bounds, map, list, forms: true);
        }

        return list;
    }

    private void Walk(FpdfPageT page, FpdfPageobjectT? form, TextPage text, FpdfPageobjectT? node, List<TextObj> list)
    {
        if (node is null)
        {
            var count = fpdf_edit.FPDFPageCountObjects(page);
            for (var i = 0; i < count; i++)
            {
                var obj = fpdf_edit.FPDFPageGetObject(page, i);
                if (obj is null || obj.__Instance == IntPtr.Zero)
                    continue;
                Consider(obj, null, text, list);
            }

            return;
        }

        var inner = fpdf_edit.FPDFFormObjCountObjects(node);
        for (var i = 0; i < inner; i++)
        {
            var obj = fpdf_edit.FPDFFormObjGetObject(node, (ulong)i);
            if (obj is null || obj.__Instance == IntPtr.Zero)
                continue;
            Consider(obj, node, text, list);
        }
    }

    private void Consider(FpdfPageobjectT obj, FpdfPageobjectT? form, TextPage text, List<TextObj> list)
    {
        var type = fpdf_edit.FPDFPageObjGetType(obj);
        if (type == PageObjectForm && form is null)
        {
            Walk(text.Page, form, text, obj, list);
            return;
        }

        if (type != PageObjectText)
            return;

        float left = 0, bottom = 0, right = 0, top = 0;
        if (fpdf_edit.FPDFPageObjGetBounds(obj, ref left, ref bottom, ref right, ref top) == 0)
            return;
        var a = PageToDevice(text, left, top);
        var b = PageToDevice(text, right, bottom);
        uint r = 0, g = 0, bcol = 0, alpha = 255, sr = 0, sg = 0, sb = 0, sa = 255;
        fpdf_edit.FPDFPageObjGetFillColor(obj, ref r, ref g, ref bcol, ref alpha);
        fpdf_edit.FPDFPageObjGetStrokeColor(obj, ref sr, ref sg, ref sb, ref sa);
        var mode = (int)fpdf_edit.FPDFTextObjGetTextRenderMode(obj);
        list.Add(new TextObj(obj, form, new Rect(a, b).Normalize(), (int)((r << 16) | (g << 8) | bcol),
            (int)((sr << 16) | (sg << 8) | sb), (byte)Math.Clamp(alpha, 0, 255), mode));
    }

    private void AddObject(FpdfPageobjectT obj, FpdfPageobjectT? form, Func<Rect, Rect> view, PageSpaceMap map, List<TextObj> list, bool forms)
    {
        var type = fpdf_edit.FPDFPageObjGetType(obj);
        if (type == PageObjectForm && forms && form is null)
        {
            var inner = fpdf_edit.FPDFFormObjCountObjects(obj);
            for (var i = 0; i < inner; i++)
            {
                var child = fpdf_edit.FPDFFormObjGetObject(obj, (ulong)i);
                if (child is null || child.__Instance == IntPtr.Zero)
                    continue;
                AddObject(child, obj, view, map, list, forms: false);
            }

            return;
        }

        if (type != PageObjectText)
            return;
        list.Add(new TextObj(obj, form, ViewBounds(map, obj), 0, 0, 255, 0));
    }

    private static Rect ViewBounds(PageSpaceMap map, FpdfPageobjectT obj)
    {
        float left = 0, bottom = 0, right = 0, top = 0;
        if (fpdf_edit.FPDFPageObjGetBounds(obj, ref left, ref bottom, ref right, ref top) == 0)
            return default;
        var points = new[]
        {
            map.ToView(left, bottom), map.ToView(right, bottom), map.ToView(left, top), map.ToView(right, top)
        };
        var minX = points[0].X;
        var minY = points[0].Y;
        var maxX = points[0].X;
        var maxY = points[0].Y;
        foreach (var point in points)
        {
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }

        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    private readonly record struct ContentEdit<T>(bool Write, T Result);

    private Task<T> EditContent<T>(int pageIndex, Func<FpdfPageT, PageSpaceMap, ContentEdit<T>> edit) =>
        _worker.InvokeAsync(() =>
        {
            ThrowIfDisposed();
            if (pageIndex < 0 || pageIndex >= _pageSizes.Length)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            ForgetPage(pageIndex);
            var page = fpdfview.FPDF_LoadPage(_document, pageIndex);
            if (PdfHandles.IsNull(page))
                throw new InvalidOperationException($"Page {pageIndex + 1} could not be loaded.");

            try
            {
                var result = edit(page, PageSpaceMap.For(page, _pageSizes[pageIndex]));
                if (result.Write && fpdf_edit.FPDFPageGenerateContent(page) == 0)
                    throw new InvalidOperationException("PDFium could not update the page content.");
                return result.Result;
            }
            finally
            {
                fpdfview.FPDF_ClosePage(page);
            }
        });

    private static bool SetUtf16(FpdfPageobjectT text, string value)
    {
        if (value.Length == 0)
            return false;
        var chars = new ushort[value.Length + 1];
        MemoryMarshal.Cast<char, ushort>(value.AsSpan()).CopyTo(chars);
        return fpdf_edit.FPDFTextSetText(text, ref chars[0]) != 0;
    }

    private static bool Matches(Rect bounds, IReadOnlyList<Rect> targets)
    {
        foreach (var target in targets)
        {
            if (Math.Abs(bounds.X - target.X) < TextMatchSlop && Math.Abs(bounds.Y - target.Y) < TextMatchSlop
                && Math.Abs(bounds.Width - target.Width) < TextMatchSlop && Math.Abs(bounds.Height - target.Height) < TextMatchSlop)
                return true;
        }

        return false;
    }

    private static bool HasInk(string text)
    {
        foreach (var c in text)
        {
            if (c is not ('\n' or '\r'))
                return true;
        }

        return false;
    }

    private static double BottomOf(IReadOnlyList<PdfTextSpan> spans)
    {
        var bottom = double.MinValue;
        foreach (var span in spans)
            bottom = Math.Max(bottom, span.Baseline + span.Style.FontSize * 0.3);
        return bottom;
    }

    private static int CaretAt(IReadOnlyList<PdfTextGlyph> glyphs, Point point)
    {
        if (glyphs.Count == 0)
            return 0;
        var best = 0;
        var bestDist = double.MaxValue;
        for (var i = 0; i < glyphs.Count; i++)
        {
            if (glyphs[i].Text == "\n")
                continue;
            var box = glyphs[i].Box;
            var dx = point.X < box.Left ? box.Left - point.X : point.X > box.Right ? point.X - box.Right : 0;
            var dy = point.Y < box.Top ? box.Top - point.Y : point.Y > box.Bottom ? point.Y - box.Bottom : 0;
            var dist = dx * dx + dy * dy;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }

        return point.X > glyphs[best].Box.Center.X ? best + 1 : best;
    }

    private static string? StandardFamily(string baseName)
    {
        var plus = baseName.IndexOf('+');
        if (plus is > 0 and <= 7)
            baseName = baseName[(plus + 1)..];
        if (baseName is "Helvetica" or "Helvetica-Bold" or "Helvetica-Oblique" or "Helvetica-BoldOblique")
            return "Helvetica";
        if (baseName is "Times-Roman" or "Times-Bold" or "Times-Italic" or "Times-BoldItalic")
            return "Times";
        if (baseName is "Courier" or "Courier-Bold" or "Courier-Oblique" or "Courier-BoldOblique")
            return "Courier";
        return null;
    }

    private static string FaceName(string family, bool bold, bool italic) => family switch
    {
        "Times" => (bold, italic) switch
        {
            (true, true) => "Times-BoldItalic",
            (true, false) => "Times-Bold",
            (false, true) => "Times-Italic",
            _ => "Times-Roman"
        },
        "Courier" => (bold, italic) switch
        {
            (true, true) => "Courier-BoldOblique",
            (true, false) => "Courier-Bold",
            (false, true) => "Courier-Oblique",
            _ => "Courier"
        },
        _ => (bold, italic) switch
        {
            (true, true) => "Helvetica-BoldOblique",
            (true, false) => "Helvetica-Bold",
            (false, true) => "Helvetica-Oblique",
            _ => "Helvetica"
        }
    };

    private static string LiberationFile(PdfFlowFontKind kind, bool bold, bool italic)
    {
        var family = kind switch
        {
            PdfFlowFontKind.Serif => "LiberationSerif",
            PdfFlowFontKind.Mono => "LiberationMono",
            _ => "LiberationSans"
        };
        var style = (bold, italic) switch
        {
            (true, true) => "BoldItalic",
            (true, false) => "Bold",
            (false, true) => "Italic",
            _ => "Regular"
        };
        return family + "-" + style + ".ttf";
    }

    private static string JoinMessage(string lead, string? substitution, string? warning)
    {
        var message = lead;
        if (!string.IsNullOrEmpty(substitution))
            message += " " + substitution;
        if (!string.IsNullOrEmpty(warning))
            message += " " + warning;
        return message;
    }

    /// <summary>Moves the caret to the glyph under a point. A click past the glyph's centre puts it after that glyph.</summary>
    public static int TextCaretAt(IReadOnlyList<PdfTextGlyph> glyphs, Point point) => CaretAt(glyphs, point);

    private sealed class EditFont(string key, FpdfFontT font, string name, bool bold, bool italic, string? standardFamily)
    {
        public string Key { get; } = key;
        public FpdfFontT Font { get; } = font;
        public string Name { get; } = name;
        public bool Bold { get; } = bold;
        public bool Italic { get; } = italic;
        public string? StandardFamily { get; } = standardFamily;
        public string? StandardFace { get; init; }
        public string? SystemFamily { get; init; }
    }

    private sealed class TextObj(FpdfPageobjectT obj, FpdfPageobjectT? form, Rect bounds, int stroke, int fillStroke, byte alpha, int renderMode)
    {
        public FpdfPageobjectT Obj { get; } = obj;
        public FpdfPageobjectT? Form { get; } = form;
        public Rect Bounds { get; } = bounds;
        public int Stroke { get; } = stroke;
        public byte Alpha { get; } = alpha;
        public int RenderMode { get; } = renderMode;
        public int FillStroke { get; } = fillStroke;
    }
}
