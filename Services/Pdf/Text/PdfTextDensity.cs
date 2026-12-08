using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;

namespace OpenPdfStudio.Services.Pdf.Text;

/// <summary>Page metrics used to choose GlyphLine vs ParagraphRebuild.</summary>
public readonly record struct PdfTextDensityMetrics(
    int TextObjectCount,
    int VisibleCharCount,
    double Ratio,
    double MedianWidth,
    double MedianFontSize);

/// <summary>Detects dense absolute layouts (markdown→PDF: one text object per glyph).</summary>
public static class PdfTextDensity
{
    public static PdfTextDensityMetrics Measure(
        IReadOnlyList<Rect> textObjectBounds,
        IReadOnlyList<double> textObjectFontSizes,
        int visibleCharCount)
    {
        var count = textObjectBounds.Count;
        var ratio = count / (double)Math.Max(1, visibleCharCount);
        var medianWidth = Median(textObjectBounds.Select(b => b.Width));
        var medianSize = Median(textObjectFontSizes);
        return new PdfTextDensityMetrics(count, visibleCharCount, ratio, medianWidth, medianSize);
    }

    /// <summary>
    /// Prefer GlyphLine when the page looks like absolute per-glyph text. Uncertain dense
    /// pages must not use ParagraphRebuild (that path destroys markdown→PDF layouts).
    /// </summary>
    public static PdfTextEditMode Detect(PdfTextDensityMetrics m)
    {
        if (m.TextObjectCount > 200 && m.Ratio is >= 0.75 and <= 1.35)
            return PdfTextEditMode.GlyphLine;

        var size = Math.Max(m.MedianFontSize, 1);
        if (m.TextObjectCount > 80
            && (m.MedianWidth <= 14 || m.MedianWidth <= size * 1.2)
            && m.Ratio >= 0.55)
            return PdfTextEditMode.GlyphLine;

        return PdfTextEditMode.ParagraphRebuild;
    }

    private static double Median(IEnumerable<double> values)
    {
        var list = values.Where(v => v > 0).OrderBy(v => v).ToList();
        if (list.Count == 0)
            return 0;
        var mid = list.Count / 2;
        return list.Count % 2 == 0 ? (list[mid - 1] + list[mid]) / 2 : list[mid];
    }
}
