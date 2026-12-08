using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using OpenPdfStudio.Services.Convert;
using OpenPdfStudio.Services.Pdf.Text;
using PDFiumCore;

namespace OpenPdfStudio.Services.Pdf;

public sealed partial class PdfDocumentSession
{
    private const double GlyphBaselineBand = 0.35;

    private PdfTextLayout LayoutGlyphLineRuns(PdfTextDraft draft, IReadOnlyList<PdfTextRun> runs)
    {
        var notes = new HashSet<string>(StringComparer.Ordinal);
        var originX = draft.GlyphSources.Count > 0 ? draft.GlyphSources[0].X : draft.Frame.FirstLineLeft;
        var baseline = draft.GlyphSources.Count > 0 ? draft.GlyphSources[0].Baseline : draft.Frame.FirstBaseline;
        var edited = string.Concat(runs.Select(r => r.Text.Replace("\n", "", StringComparison.Ordinal)));
        var originals = draft.GlyphSources;
        if (originals.Count > 0 && edited.Length > 0)
        {
            var aligned = AlignGlyphLine(originals, edited, draft);
            if (aligned is { Count: > 0 })
            {
                var sample = string.Concat(aligned.Select(a => a.Text));
                var draw0 = ResolveGlyphLineDrawStyle(originals[0].Style, sample.Length > 0 ? sample : "A", notes);
                var glyphs = new List<PdfTextGlyph>();
                var spans = new List<PdfTextSpan>();
                var x = originX;
                Rect? bounds = null;
                foreach (var item in aligned)
                {
                    var draw = item.Style with
                    {
                        FontKey = draw0.FontKey,
                        FontName = draw0.FontName,
                        FontSize = draw0.FontSize,
                        Kind = draw0.Kind,
                        Bold = draw0.Bold,
                        Italic = draw0.Italic,
                        Color = draw0.Color
                    };
                    var width = Math.Max(WidthOf(draw, item.Text), draw.FontSize * 0.45);
                    var top = baseline - draw.FontSize * 0.82;
                    var box = new Rect(x, top, width, Math.Max(draw.FontSize * 1.15, 1));
                    glyphs.Add(new PdfTextGlyph(item.Text, draw, x, baseline, width, box, 0));
                    spans.Add(new PdfTextSpan(item.Text, draw, x, baseline));
                    bounds = bounds is { } have ? have.Union(box) : box;
                    x += width;
                }

                var area = bounds ?? new Rect(originX, baseline - 12, 1, 14);
                var message = notes.Count > 0 ? "Substituted " + string.Join(", ", notes) + "." : null;
                return new PdfTextLayout(glyphs, spans, area, message);
            }
        }

        return PdfTextReflow.LayoutGlyphLine(runs, originX, baseline, (style, text) =>
        {
            var resolved = Resolve(style, text, notes);
            var width = Math.Max(WidthOf(resolved, text), resolved.FontSize * 0.4);
            return new PdfTextReflow.Measure(width, resolved);
        }, notes);
    }

    private PdfTextEditStart BeginGlyphLine(
        int pageIndex, Point point, Size size, TextPage text, PageSpaceMap map,
        List<TextObj> pageObjects, List<TextObj> styleObjects, List<PdfFlowChar> flowChars)
    {
        var candidates = new List<(TextObj Obj, string Fingerprint, double FontSize)>();
        foreach (var obj in pageObjects)
        {
            if (obj.Form is not null || obj.Bounds.Width <= 0 || obj.Bounds.Height <= 0)
                continue;
            float fontSize = 0;
            fpdf_edit.FPDFTextObjGetFontSize(obj.Obj, ref fontSize);
            if (fontSize <= 0)
                fontSize = (float)Math.Max(obj.Bounds.Height * 0.85, 4);
            candidates.Add((obj, ReadFingerprint(obj.Obj, text.Text), fontSize));
        }

        if (candidates.Count == 0)
            return new PdfTextEditStart(PdfTextProbeKind.Miss, null, null, 0);

        // Nearest object whose bounds (inflated) contain the click, else nearest center.
        (TextObj Obj, string Fingerprint, double FontSize)? hit = null;
        var best = double.MaxValue;
        foreach (var c in candidates)
        {
            if (c.Obj.Bounds.Inflate(2).Contains(point))
            {
                var d = DistanceSq(point, c.Obj.Bounds.Center);
                if (d < best)
                {
                    best = d;
                    hit = c;
                }
            }
        }

        if (hit is null)
        {
            foreach (var c in candidates)
            {
                var d = DistanceSq(point, c.Obj.Bounds.Center);
                if (d < best)
                {
                    best = d;
                    hit = c;
                }
            }
        }

        if (hit is null)
            return new PdfTextEditStart(PdfTextProbeKind.Miss, null, null, 0);

        var seed = hit.Value;
        var band = Math.Max(seed.FontSize * GlyphBaselineBand, 1.5);
        var baseline = seed.Obj.Bounds.Bottom; // top-left view: glyph bottom ≈ baseline
        var line = candidates
            .Where(c => Math.Abs(c.Obj.Bounds.Bottom - baseline) <= band)
            .OrderBy(c => c.Obj.Bounds.Left)
            .ToList();

        if (line.Count == 0)
            return new PdfTextEditStart(PdfTextProbeKind.Miss, null, null, 0);

        // Refuse rotated: centers deviate from a horizontal line.
        if (line.Count >= 3)
        {
            var ys = line.Select(c => c.Obj.Bounds.Center.Y).ToList();
            if (ys.Max() - ys.Min() > Math.Max(seed.FontSize * 0.45, 3))
                return new PdfTextEditStart(PdfTextProbeKind.Rotated, "Rotated text can't be edited.", null, 0);
        }

        var styles = new Dictionary<StyleIdentity, PdfTextStyle>();
        var sources = new List<PdfGlyphSource>();
        var glyphs = new List<PdfTextGlyph>();
        var textBuilder = new StringBuilder();
        PdfTextStyle? runStyle = null;
        Rect? ink = null;
        foreach (var (obj, fingerprint, fontSize) in line)
        {
            var unicode = fingerprint.Length > 0 ? fingerprint : "?";
            // One object may contain multiple chars in rare cases; take first for absolute glyph PDFs.
            if (unicode.Length > 1)
                unicode = unicode[..1];

            var meta = MatchFlowFontMeta(flowChars, obj.Bounds, unicode);
            if (string.IsNullOrWhiteSpace(meta.RawName))
                meta = ReadGlyphFontMeta(text, map, obj.Bounds.Center);
            var style = StyleFromTextObj(obj, styleObjects, fontSize, styles, meta);
            runStyle ??= style;
            var baselineY = obj.Bounds.Bottom;
            var width = Math.Max(obj.Bounds.Width, 0.05);
            sources.Add(new PdfGlyphSource(obj.Bounds, fingerprint, unicode, style, obj.Bounds.Left, baselineY, width));
            glyphs.Add(new PdfTextGlyph(unicode, style, obj.Bounds.Left, baselineY, width, obj.Bounds, 0));
            textBuilder.Append(unicode);
            ink = ink is { } have ? have.Union(obj.Bounds) : obj.Bounds;
        }

        if (sources.Count == 0 || ink is not { } cover)
            return new PdfTextEditStart(PdfTextProbeKind.Form, "This text can't be rewritten.", null, 0);

        var style0 = RefineKindByPitch(runStyle!, sources);
        // Unify face/weight/size across the line (first glyph may be a short digit with smaller ink).
        var lineBold = sources.Any(s => s.Style.Bold) || style0.Bold;
        var lineItalic = sources.Any(s => s.Style.Italic) || style0.Italic;
        var lineSize = Math.Max(style0.FontSize, cover.Height);
        style0 = style0 with { Bold = lineBold, Italic = lineItalic, FontSize = lineSize };
        for (var i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            sources[i] = s with
            {
                Style = s.Style with
                {
                    Kind = style0.Kind,
                    FontName = style0.FontName,
                    FontSize = style0.FontSize,
                    Bold = style0.Bold,
                    Italic = style0.Italic
                }
            };
            glyphs[i] = glyphs[i] with { Style = sources[i].Style };
        }

        var runs = new List<PdfTextRun> { new(textBuilder.ToString(), style0) };
        var visual = sources.Select(s => new PdfTextSpan(s.Unicode, s.Style, s.X, s.Baseline)).ToList();
        // Grow into empty space: page margin, or the next object to the right on this baseline.
        // (Old limit was ink+½em, so any insert always failed commit.)
        var pageMargin = Math.Max(style0.FontSize, 8);
        var freeRight = size.Width - pageMargin;
        foreach (var c in candidates)
        {
            if (c.Obj.Bounds.Left < cover.Right + 0.5)
                continue;
            if (Math.Abs(c.Obj.Bounds.Bottom - baseline) > band * 2)
                continue;
            freeRight = Math.Min(freeRight, c.Obj.Bounds.Left - 2);
        }

        var rightLimit = Math.Max(cover.Right + Math.Max(style0.FontSize * 0.5, 2), freeRight);
        var frame = new PdfTextFrame(cover.Left, Math.Max(rightLimit, cover.Left + 4), cover.Left,
            sources[0].Baseline, Math.Max(style0.FontSize * 1.2, 1), PdfFlowAlignment.Left);

        var draft = new PdfTextDraft
        {
            PageIndex = pageIndex,
            EditMode = PdfTextEditMode.GlyphLine,
            Frame = frame,
            Original = new PdfTextPlacement(visual, cover),
            SourceBounds = sources.Select(s => s.Bounds).ToList(),
            SourceFingerprints = sources.Select(s => s.Fingerprint).ToList(),
            GlyphSources = sources,
            LineRightLimit = rightLimit,
            Runs = runs,
            OriginalGlyphs = glyphs,
            ColumnLeft = cover.Left - 8,
            ColumnRight = rightLimit,
            PageWidth = size.Width,
            PageHeight = size.Height
        };

        return new PdfTextEditStart(PdfTextProbeKind.Ready,
            "Editing absolute text (line mode).", draft, CaretAt(glyphs, point));
    }

    private readonly record struct GlyphFontMeta(string RawName, int Flags, int Weight);

    /// <summary>
    /// FPDFFontGetBaseFontName is empty for many CID/variable faces (Anthropic Serif, etc.).
    /// FPDFTextGetFontInfo returns the real PostScript name used for kind/weight.
    /// </summary>
    /// <summary>
    /// Flow extraction already resolved Anthropic Serif / Semibold via FPDFTextGetFontInfo.
    /// Match that style onto each page-object glyph by char + proximity.
    /// </summary>
    private static GlyphFontMeta MatchFlowFontMeta(List<PdfFlowChar> flowChars, Rect bounds, string unicode)
    {
        if (flowChars.Count == 0)
            return default;

        char? want = unicode.Length > 0 ? unicode[0] : null;
        PdfFlowRunStyle? best = null;
        var bestDist = double.MaxValue;
        var center = bounds.Center;
        // First pass: same char + nearby. Second: any nearby char (glyph PDF unicode can be empty).
        for (var pass = 0; pass < 2 && best is null; pass++)
        {
            foreach (var c in flowChars)
            {
                if (c.IsLineBreak || char.IsWhiteSpace(c.Value) || c.Box.Width < 0.1)
                    continue;
                if (pass == 0 && want is { } ch && c.Value != ch)
                    continue;
                if (Math.Abs(c.Box.Center.Y - center.Y) > Math.Max(bounds.Height, 6) * 2)
                    continue;
                if (Math.Abs(c.Box.Center.X - center.X) > Math.Max(bounds.Width, 6) * 3)
                    continue;
                var d = DistanceSq(center, c.Box.Center);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = c.Style;
                }
            }
        }

        if (best is null || bestDist > 400)
            return default;

        // Reconstruct a raw-ish name so NameImpliesBold still sees Semibold when present.
        var raw = best.Bold && !PdfFlowLayout.NameImpliesBold(best.FontName)
            ? best.FontName + "-Semibold"
            : best.FontName;
        var weight = best.Bold ? BoldWeight : 400;
        var flags = best.Italic ? FontFlagItalic : 0;
        if (best.Kind == PdfFlowFontKind.Serif)
            flags |= 0x2; // FontFlagSerif
        if (best.Kind == PdfFlowFontKind.Mono)
            flags |= 0x1;
        return new GlyphFontMeta(raw, flags, weight);
    }

    private GlyphFontMeta ReadGlyphFontMeta(TextPage text, PageSpaceMap map, Point viewCenter)
    {
        var nameBuffer = Marshal.AllocHGlobal(256);
        try
        {
            // Bounds are PageSpaceMap view points; GetCharIndexAtPos wants page space (not DeviceToPage).
            var pagePt = map.ToPage(viewCenter);
            var index = fpdf_text.FPDFTextGetCharIndexAtPos(text.Text, pagePt.X, pagePt.Y, 4, 4);
            if (index < 0)
            {
                var retry = map.ToPage(viewCenter + new Vector(0, -1));
                index = fpdf_text.FPDFTextGetCharIndexAtPos(text.Text, retry.X, retry.Y, 6, 6);
            }

            if (index < 0)
                return default;

            var flags = 0;
            var length = fpdf_text.FPDFTextGetFontInfo(text.Text, index, nameBuffer, 256, ref flags);
            var raw = length > 1
                ? Marshal.PtrToStringUTF8(nameBuffer, (int)Math.Min(length - 1, 255)) ?? ""
                : "";
            var weight = fpdf_text.FPDFTextGetFontWeight(text.Text, index);
            return new GlyphFontMeta(raw, flags, weight);
        }
        finally
        {
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    private PdfTextStyle StyleFromTextObj(
        TextObj source, List<TextObj> styleObjects, double fontSize, Dictionary<StyleIdentity, PdfTextStyle> cache,
        GlyphFontMeta meta = default)
    {
        // Prefer richer style object (fill colors) when the same bounds exist in the text-page walk.
        var rich = styleObjects.FirstOrDefault(o =>
            Math.Abs(o.Bounds.X - source.Bounds.X) < TextMatchSlop
            && Math.Abs(o.Bounds.Y - source.Bounds.Y) < TextMatchSlop
            && Math.Abs(o.Bounds.Width - source.Bounds.Width) < TextMatchSlop);
        var obj = rich ?? source;
        var baseName = FontBaseName(obj);
        var (faceFlags, faceWeight) = FontFaceMetrics(obj);
        // Prefer real family (FPDFFontGetFamilyName) / FontInfo over empty BaseFont placeholders.
        var rawName = !string.IsNullOrWhiteSpace(baseName) && !baseName.Equals("Embedded", StringComparison.OrdinalIgnoreCase)
            ? baseName
            : !string.IsNullOrWhiteSpace(meta.RawName) && !meta.RawName.Equals("Embedded", StringComparison.OrdinalIgnoreCase)
                ? meta.RawName
                : "";
        var flags = faceFlags != 0 ? faceFlags : meta.Flags;
        var weight = faceWeight > 0 ? faceWeight : meta.Weight;
        // Glyph ink height tracks the drawn em better than GetFontSize on variable faces.
        var size = fontSize > 0.5 ? fontSize : Math.Max(obj.Bounds.Height * 0.98, 8);
        if (obj.Bounds.Height > 1)
        {
            var inkSize = obj.Bounds.Height;
            if (Math.Abs(size - inkSize) > 0.75)
                size = inkSize;
        }

        // PDFium often cannot name CID/variable embeds; use /FontName from the PDF catalog.
        var kind = GuessGlyphLineFontKind(rawName, flags);
        if (string.IsNullOrWhiteSpace(rawName))
        {
            var preferBold = weight >= BoldWeight || size >= 11 || obj.Bounds.Height >= 10;
            rawName = InferFaceFromPdfCatalog(kind, preferBold);
            if (string.IsNullOrWhiteSpace(rawName) && kind == PdfFlowFontKind.Serif)
                rawName = InferFaceFromPdfCatalog(PdfFlowFontKind.Serif, preferBold: true);
            kind = GuessGlyphLineFontKind(rawName, flags);
        }

        var bold = weight >= BoldWeight
                   || (flags & FontFlagForceBold) != 0
                   || PdfFlowLayout.NameImpliesBold(rawName);
        var italic = (flags & FontFlagItalic) != 0 || PdfFlowLayout.NameImpliesItalic(rawName);

        var display = string.IsNullOrWhiteSpace(rawName)
            ? PdfFlowLayout.DisplayFontName("", kind)
            : PdfFlowLayout.DisplayFontName(rawName, kind);
        var identity = new StyleIdentity(display, size, bold, italic, obj.FillStroke, kind);
        if (cache.TryGetValue(identity, out var known))
            return known;

        var flow = new PdfFlowRunStyle(display, size, bold, italic, obj.FillStroke) { Kind = kind };
        var key = Register(obj, flow);
        known = new PdfTextStyle(display, size, bold, italic, false, false, obj.FillStroke,
            obj.Stroke, obj.Alpha, kind, key, obj.RenderMode);
        cache[identity] = known;
        return known;
    }

    /// <summary>
    /// Glyph-line face kind. Unknown proportional faces default to Serif (markdown body),
    /// not Sans — GuessFontKind's Sans default was rewriting headings to Arial.
    /// </summary>
    private static PdfFlowFontKind GuessGlyphLineFontKind(string baseName, int flags = 0)
    {
        var kind = PdfFlowLayout.GuessFontKind(baseName ?? "", flags);
        if (kind == PdfFlowFontKind.Mono)
            return kind;

        var name = (baseName ?? "").ToLowerInvariant();
        if (name.Contains("sans") || name.Contains("arial") || name.Contains("helvetica")
            || name.Contains("calibri") || name.Contains("verdana") || name.Contains("tahoma"))
            return PdfFlowFontKind.Sans;

        if (kind == PdfFlowFontKind.Serif
            || name.Contains("serif") || name.Contains("times") || name.Contains("georgia")
            || name.Contains("cambria") || name.Contains("garamond") || name.Contains("roman")
            || name.Contains("liberation") || name.Contains("dejavu") || name.Contains("noto")
            || name.Contains("anthropic"))
            return PdfFlowFontKind.Serif;

        // Empty / subset junk names: prefer serif for body/headings on plan-style PDFs.
        return PdfFlowFontKind.Serif;
    }

    /// <summary>
    /// If pitches are nearly uniform and the face name is ambiguous, treat as monospace (badge/code).
    /// Never demote a clearly named serif/sans face — glyph-per-object PDFs often have even slots.
    /// </summary>
    private static PdfTextStyle RefineKindByPitch(PdfTextStyle style, IReadOnlyList<PdfGlyphSource> sources)
    {
        if (style.Kind != PdfFlowFontKind.Mono)
        {
            var named = (style.FontName ?? "").ToLowerInvariant();
            if (named.Contains("serif") || named.Contains("times") || named.Contains("georgia")
                || named.Contains("arial") || named.Contains("helvetica") || named.Contains("sans")
                || named.Contains("anthropic") || named.Contains("liberation") || named.Contains("noto")
                || named.Contains("dejavu") || named.Contains("cambria"))
                return style;
        }

        if (sources.Count < 4)
            return style;
        var pitches = new List<double>();
        for (var i = 0; i < sources.Count - 1; i++)
        {
            var d = sources[i + 1].X - sources[i].X;
            if (d > 0.05)
                pitches.Add(d);
        }

        if (pitches.Count < 3)
            return style;
        var mean = pitches.Average();
        if (mean < 0.05)
            return style;
        var variance = pitches.Sum(p => (p - mean) * (p - mean)) / pitches.Count;
        var cv = Math.Sqrt(variance) / mean;
        if (cv > 0.14)
            return style;

        var display = PdfFlowLayout.DisplayFontName(style.FontName, PdfFlowFontKind.Mono);
        return style with { Kind = PdfFlowFontKind.Mono, FontName = display };
    }

    private ContentEdit<PdfTextCommit> CommitGlyphLine(
        FpdfPageT page, PageSpaceMap map, PdfTextDraft draft, IReadOnlyList<PdfTextRun> runs)
    {
        var pathsBefore = CountPaths(page);
        var formsBefore = CountForms(page);
        var original = draft.GlyphSources;
        if (original.Count == 0)
            return new ContentEdit<PdfTextCommit>(false, new PdfTextCommit(false, "This text can't be rewritten.", null));

        var edited = string.Concat(runs.Select(r => r.Text.Replace("\n", "", StringComparison.Ordinal)));
        var originalText = string.Concat(original.Select(s => s.Unicode));
        if (edited == originalText)
            return new ContentEdit<PdfTextCommit>(false, new PdfTextCommit(false, "No changes.", null));

        var textPage = fpdf_text.FPDFTextLoadPage(page);
        if (PdfHandles.IsNull(textPage))
            return new ContentEdit<PdfTextCommit>(false, new PdfTextCommit(false, "This text can't be rewritten.", null));

        try
        {
            var live = CollectTextObjects(page, map);
            // Never rematch/delete glyphs outside this line — loose matches were wiping the page.
            var linePad = draft.Original.Ink.Inflate(Math.Max(original[0].Style.FontSize * 2, 10));
            var claimed = new HashSet<nint>();
            var rematched = new List<TextObj?>(original.Count);
            foreach (var source in original)
            {
                TextObj? found = null;
                foreach (var obj in live)
                {
                    if (obj.Form is not null)
                        continue;
                    if (claimed.Contains(obj.Obj.__Instance))
                        continue;
                    if (!linePad.Intersects(obj.Bounds) && !linePad.Contains(obj.Bounds.Center))
                        continue;
                    if (!Matches(obj.Bounds, [source.Bounds]))
                        continue;
                    var fp = ReadFingerprint(obj.Obj, textPage);
                    var fpOk = source.Fingerprint.Length == 0 || fp.Length == 0
                        || fp == source.Fingerprint
                        || (fp.Length > 0 && source.Fingerprint.Length > 0
                            && fp[0] == source.Fingerprint[0]
                            && Math.Abs(obj.Bounds.Left - source.Bounds.Left) < 0.75
                            && Math.Abs(obj.Bounds.Bottom - source.Bounds.Bottom) < 0.75);
                    if (!fpOk)
                        continue;
                    found = obj;
                    break;
                }

                if (found is not null)
                    claimed.Add(found.Obj.__Instance);
                rematched.Add(found);
            }

            var missing = rematched.Count(o => o is null);
            if (missing > Math.Max(1, original.Count / 4))
            {
                return new ContentEdit<PdfTextCommit>(false,
                    new PdfTextCommit(false, "This text can't be rewritten.", null));
            }

            var finals = AlignGlyphLine(original, edited, draft);
            if (finals is null)
            {
                return new ContentEdit<PdfTextCommit>(false, new PdfTextCommit(false,
                    "This character isn't in the embedded font.", null));
            }

            var originX = original[0].X;
            var baseline = original[0].Baseline;
            var notes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in finals)
            {
                var resolved = Resolve(item.Style, item.Text, notes);
                item.Style = resolved;
                item.Advance = GlyphAdvance(item, original, resolved);
            }

            // Mutating or removing existing glyphs + GenerateContent wipes glyph-dense
            // markdown PDFs. Cover the old line, then insert one run that matches face/size.
            _ = rematched;
            var seed = original[0].Style;
            var fullText = string.Concat(finals.Select(f => f.Text));
            var drawStyle = ResolveGlyphLineDrawStyle(seed, fullText, notes);
            var measuredFull = Math.Max(WidthOf(drawStyle, fullText), drawStyle.FontSize * 0.45 * Math.Max(fullText.Length, 1));
            if (originX + measuredFull > draft.LineRightLimit + Math.Max(seed.FontSize, 4))
            {
                return new ContentEdit<PdfTextCommit>(false, new PdfTextCommit(false,
                    "Line would overflow; shorten text or cancel.", null));
            }

            var lineHeight = Math.Max(seed.FontSize * 1.25, draft.Original.Ink.Height + 2);
            var coverWidth = Math.Max(measuredFull, draft.Original.Ink.Width) + 4;
            var cover = new Rect(originX - 1, baseline - lineHeight + 1, coverWidth, lineHeight + 2);
            cover = cover.Union(draft.Original.Ink.Inflate(1));
            InsertWhiteout(page, map, cover);

            var afterBounds = new List<Rect>();
            var span = new PdfTextSpan(fullText, drawStyle, originX, baseline);
            var created = CreateSpanObject(map, span);
            if (created is null)
                throw new InvalidOperationException("PDFium could not create a text object.");
            fpdf_edit.FPDFPageInsertObject(page, created);
            var box = ViewBounds(map, created);
            if (box.Width < 0.5)
                box = new Rect(originX, baseline - drawStyle.FontSize * 0.82, measuredFull,
                    Math.Max(drawStyle.FontSize * 1.15, 1));
            afterBounds.Add(box);

            var pathsAfter = CountPaths(page);
            if (pathsAfter < pathsBefore || pathsAfter > pathsBefore + 2)
                throw new InvalidOperationException("The edit would have changed page graphics.");
            if (CountForms(page) != formsBefore)
                throw new InvalidOperationException("The edit would have dropped page form content.");

            var afterInk = afterBounds.Count == 0
                ? draft.Original.Ink
                : afterBounds.Aggregate((a, b) => a.Union(b));
            var afterSpans = finals.Select(f => new PdfTextSpan(f.Text, f.Style, 0, baseline)).ToList();
            // Fill X from afterBounds when possible.
            for (var i = 0; i < afterSpans.Count && i < afterBounds.Count; i++)
                afterSpans[i] = afterSpans[i] with { X = afterBounds[i].Left };

            var message = JoinMessage("Text updated.", notes.Count > 0 ? "Substituted " + string.Join(", ", notes) + "." : null, null);
            var revision = new PdfTextRevision(draft.PageIndex, draft.Original,
                new PdfTextPlacement(afterSpans, afterInk), 0, draft.ColumnLeft, draft.ColumnRight,
                [], [], [], draft.SourceBounds, afterBounds);
            return new ContentEdit<PdfTextCommit>(true, new PdfTextCommit(true, message, revision));
        }
        finally
        {
            fpdf_text.FPDFTextClosePage(textPage);
        }
    }

    private sealed class GlyphFinal
    {
        public required string Text;
        public required PdfTextStyle Style;
        public int? OldIndex;
        public double Advance;
    }

    /// <summary>
    /// Pick a drawable face for whole-line recreate. Embedded CID/variable subsets (e.g. Anthropic
    /// Serif) often report a wrong BaseFont and draw the wrong metrics when reused for new text —
    /// prefer Liberation/system of the same kind and weight so size/weight stay stable.
    /// </summary>
    private PdfTextStyle ResolveGlyphLineDrawStyle(PdfTextStyle seed, string text, ISet<string> notes)
    {
        var size = seed.FontSize > 0.5 ? seed.FontSize : 12;
        // Variable/web serifs often report a smaller em than their ink; nudge bold headings up.
        if (seed.Bold && seed.Kind == PdfFlowFontKind.Serif)
            size *= 1.06;
        var candidate = seed with { FontSize = size };
        var faceName = seed.FontName ?? "";

        // Reuse embedded only when it is a normal installable face (not variable/CID subset junk).
        var embedOk = _editFonts.TryGetValue(seed.FontKey, out var embedded)
                      && CanEncode(embedded.Font, size, text)
                      && IsReusableDrawFace(faceName, embedded.Name);
        if (embedOk)
            return candidate;

        // Anthropic / variable serifs: prefer installed Times New Roman (same weight) over Liberation.
        var preferSystem = faceName.Contains("Anthropic", StringComparison.OrdinalIgnoreCase)
                           || faceName.Contains("Variable", StringComparison.OrdinalIgnoreCase);
        if (preferSystem || seed.Kind == PdfFlowFontKind.Serif)
        {
            var sysFace = seed.Kind switch
            {
                PdfFlowFontKind.Serif => "Times New Roman",
                PdfFlowFontKind.Sans => "Arial",
                _ => "Consolas"
            };
            var (sysPref, notePref) = GetSystem(sysFace, seed.Bold, seed.Italic);
            if (CanEncode(sysPref.Font, size, text))
            {
                if (notePref is not null)
                    notes.Add(notePref);
                else if (!string.Equals(sysPref.Name, faceName, StringComparison.OrdinalIgnoreCase))
                    notes.Add($"{sysPref.Name} for {faceName}");
                return candidate with { FontKey = sysPref.Key, FontName = sysPref.Name };
            }
        }

        var liberation = GetLiberation(seed.Kind, seed.Bold, seed.Italic);
        if (CanEncode(liberation.Font, size, text))
        {
            if (!string.Equals(liberation.Name, faceName, StringComparison.OrdinalIgnoreCase))
                notes.Add($"{liberation.Name} for {faceName}");
            return candidate with { FontKey = liberation.Key, FontName = liberation.Name };
        }

        throw new InvalidOperationException("This character isn't in the embedded font.");
    }

    private static bool IsReusableDrawFace(string displayName, string editName)
    {
        var n = $"{displayName} {editName}".ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(n))
            return false;
        // Variable / custom web fonts and empty BaseFont placeholders do not redraw reliably.
        if (n.Contains("variable") || n.Contains("anthropic") || n.Contains("embedded"))
            return false;
        return n.Contains("liberation") || n.Contains("times") || n.Contains("arial")
               || n.Contains("courier") || n.Contains("consol") || n.Contains("helvetica")
               || n.Contains("dejavu") || n.Contains("noto") || n.Contains("georgia");
    }

    /// <summary>
    /// Horizontal pitch to the next glyph. Prefer original X deltas (ink width is often narrower
    /// than the slot, which stacked characters after whiteout+recreate).
    /// </summary>
    private double GlyphAdvance(GlyphFinal item, IReadOnlyList<PdfGlyphSource> original, PdfTextStyle resolved)
    {
        if (item.OldIndex is { } idx && idx >= 0 && idx < original.Count)
            return OriginalPitch(original, idx, resolved);

        var measured = Math.Max(WidthOf(resolved, item.Text), resolved.FontSize * 0.4);
        if (original.Count >= 2)
        {
            var median = MedianPitch(original);
            if (median > 0.05)
                return Math.Clamp(measured, median * 0.55, median * 1.65);
        }

        return measured;
    }

    private static double OriginalPitch(IReadOnlyList<PdfGlyphSource> original, int index, PdfTextStyle resolved)
    {
        if (index + 1 < original.Count)
        {
            var delta = original[index + 1].X - original[index].X;
            if (delta > 0.05)
                return delta;
        }

        var ink = Math.Max(original[index].Width, 0.05);
        var fallback = Math.Max(resolved.FontSize * 0.5, ink);
        return Math.Max(ink, fallback * 0.85);
    }

    private static double MedianPitch(IReadOnlyList<PdfGlyphSource> original)
    {
        if (original.Count < 2)
            return original.Count == 1 ? Math.Max(original[0].Width, 0.05) : 0;
        var pitches = new List<double>(original.Count - 1);
        for (var i = 0; i < original.Count - 1; i++)
        {
            var d = original[i + 1].X - original[i].X;
            if (d > 0.05)
                pitches.Add(d);
        }

        if (pitches.Count == 0)
            return Math.Max(original[0].Width, 0.05);
        pitches.Sort();
        return pitches[pitches.Count / 2];
    }

    /// <summary>LCS-based align of original glyph sources to edited characters.</summary>
    private static List<GlyphFinal>? AlignGlyphLine(
        IReadOnlyList<PdfGlyphSource> original, string edited, PdfTextDraft draft)
    {
        var a = original.Select(s => s.Unicode).ToArray();
        var b = edited.Select(c => c.ToString()).ToArray();
        var n = a.Length;
        var m = b.Length;
        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        for (var j = m - 1; j >= 0; j--)
            dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);

        var ops = new List<(char Op, int Ai, int Bi)>();
        var ii = 0;
        var jj = 0;
        while (ii < n && jj < m)
        {
            if (a[ii] == b[jj])
            {
                ops.Add(('=', ii, jj));
                ii++;
                jj++;
            }
            else if (dp[ii + 1, jj] >= dp[ii, jj + 1])
            {
                ops.Add(('d', ii, -1));
                ii++;
            }
            else
            {
                ops.Add(('i', -1, jj));
                jj++;
            }
        }

        while (ii < n)
        {
            ops.Add(('d', ii, -1));
            ii++;
        }

        while (jj < m)
        {
            ops.Add(('i', -1, jj));
            jj++;
        }

        var styleFallback = original[0].Style;
        var finals = new List<GlyphFinal>();
        foreach (var (op, ai, bi) in ops)
        {
            if (op == 'd')
                continue;
            if (op == '=')
            {
                finals.Add(new GlyphFinal { Text = b[bi], Style = original[ai].Style, OldIndex = ai });
            }
            else if (op == 'i')
            {
                var style = finals.Count > 0 ? finals[^1].Style : styleFallback;
                finals.Add(new GlyphFinal { Text = b[bi], Style = style, OldIndex = null });
            }
        }

        // Turn '=' that changed via equal unicode into keep; replacements when LCS misses:
        // Re-scan: if same index count and we used only insert/delete, fine.
        // Handle pure replacements when lengths equal but LCS fragmented:
        if (n == m && finals.Count == m)
        {
            for (var i = 0; i < m; i++)
            {
                if (finals[i].OldIndex is null)
                    finals[i].OldIndex = i < n ? i : null;
                finals[i].Style = original[Math.Min(i, n - 1)].Style;
                finals[i].Text = b[i];
            }
        }

        return finals;
    }

    private static int CountForms(FpdfPageT page)
    {
        var count = 0;
        var n = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = 0; i < n; i++)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is not null && obj.__Instance != IntPtr.Zero
                && fpdf_edit.FPDFPageObjGetType(obj) == PageObjectForm)
                count++;
        }

        return count;
    }

    private static void InsertWhiteout(FpdfPageT page, PageSpaceMap map, Rect viewBounds)
    {
        var tl = map.ToPage(viewBounds.TopLeft);
        var br = map.ToPage(viewBounds.BottomRight);
        var path = fpdf_edit.FPDFPageObjCreateNewPath((float)tl.X, (float)tl.Y);
        if (path is null || path.__Instance == IntPtr.Zero)
            throw new InvalidOperationException("PDFium could not create a cover path.");
        fpdf_edit.FPDFPathLineTo(path, (float)br.X, (float)tl.Y);
        fpdf_edit.FPDFPathLineTo(path, (float)br.X, (float)br.Y);
        fpdf_edit.FPDFPathLineTo(path, (float)tl.X, (float)br.Y);
        fpdf_edit.FPDFPathClose(path);
        fpdf_edit.FPDFPathSetDrawMode(path, 1, 0);
        fpdf_edit.FPDFPageObjSetFillColor(path, 255, 255, 255, 255);
        fpdf_edit.FPDFPageInsertObject(page, path);
    }

    private static int CountPaths(FpdfPageT page)
    {
        var count = 0;
        var n = fpdf_edit.FPDFPageCountObjects(page);
        for (var i = 0; i < n; i++)
        {
            var obj = fpdf_edit.FPDFPageGetObject(page, i);
            if (obj is not null && obj.__Instance != IntPtr.Zero
                && fpdf_edit.FPDFPageObjGetType(obj) == PageObjectPath)
                count++;
        }

        return count;
    }

    private static double DistanceSq(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }
}
