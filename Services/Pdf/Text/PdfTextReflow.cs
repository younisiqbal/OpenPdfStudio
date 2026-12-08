using System;
using System.Collections.Generic;
using Avalonia;
using OpenPdfStudio.Services.Convert;

namespace OpenPdfStudio.Services.Pdf.Text;

/// <summary>Wraps runs into a paragraph frame. The measurer returns the width of text in the given style.</summary>
public static class PdfTextReflow
{
    public readonly record struct Measure(double Width, PdfTextStyle Style);

    public static PdfTextLayout Layout(
        IReadOnlyList<PdfTextRun> runs,
        PdfTextFrame frame,
        Func<PdfTextStyle, string, Measure> measure,
        ISet<string>? substitutions)
    {
        if (runs.Count == 0)
            throw new ArgumentException("A paragraph needs a run.", nameof(runs));

        var glyphs = new List<PdfTextGlyph>();
        var spans = new List<PdfTextSpan>();
        var lineSpans = new List<PdfTextSpan>();
        var line = 0;
        var baseline = frame.FirstBaseline;
        var x = frame.FirstLineLeft;
        var limit = frame.Right;
        var lineStart = frame.FirstLineLeft;
        var hard = false;
        Rect? bounds = null;

        void Advance(bool justifyLine)
        {
            var widths = new double[lineSpans.Count];
            var width = 0.0;
            for (var i = 0; i < lineSpans.Count; i++)
            {
                widths[i] = measure(lineSpans[i].Style, lineSpans[i].Text).Width;
                width += widths[i];
            }

            var align = frame.Alignment;
            if (align == PdfFlowAlignment.Justify && (!justifyLine || hard))
                align = PdfFlowAlignment.Left;

            var room = Math.Max(0, limit - lineStart);
            var shift = align switch
            {
                PdfFlowAlignment.Center => Math.Max(0, (room - width) / 2),
                PdfFlowAlignment.Right => Math.Max(0, room - width),
                _ => 0
            };
            var spaces = 0;
            if (align == PdfFlowAlignment.Justify && width < room)
            {
                foreach (var span in lineSpans)
                    spaces += Count(span.Text, ' ');
            }

            var extra = spaces > 0 ? (room - width) / spaces : 0;
            var cursor = lineStart + shift;
            for (var i = 0; i < lineSpans.Count; i++)
            {
                var span = lineSpans[i] with { X = cursor };
                spans.Add(span);
                foreach (var glyph in Expand(span, widths[i], line, measure, extra))
                {
                    glyphs.Add(glyph);
                    bounds = bounds is { } have ? have.Union(glyph.Box) : glyph.Box;
                    cursor = glyph.X + glyph.Width;
                }
            }

            lineSpans.Clear();
            line++;
            baseline += Math.Max(frame.LineSpacing, 1);
            lineStart = frame.Left;
            x = frame.Left;
            limit = frame.Right;
            hard = false;
        }

        foreach (var run in runs)
        {
            var sample = run.Text.Replace("\n", "");
            var resolved = sample.Length == 0 ? run.Style : measure(run.Style, sample).Style;
            if (substitutions is not null && !string.Equals(resolved.FontName, run.Style.FontName, StringComparison.Ordinal))
                substitutions.Add($"{resolved.FontName} for {run.Style.FontName}");

            foreach (var token in Tokens(run.Text))
            {
                if (token == "\n")
                {
                    hard = true;
                    var endX = x;
                    var endBaseline = baseline;
                    var endLine = line;
                    Advance(justifyLine: false);
                    var box = new Rect(endX, Top(endBaseline, resolved), 0.1, Height(resolved));
                    glyphs.Add(new PdfTextGlyph("\n", resolved, endX, endBaseline, 0, box, endLine));
                    bounds = bounds is { } have ? have.Union(box) : box;
                    continue;
                }

                var width = measure(resolved, token).Width;
                if (x > lineStart + 0.5 && x + width > limit + 2 && token.TrimEnd(' ').Length > 0)
                    Advance(justifyLine: true);

                lineSpans.Add(new PdfTextSpan(token, resolved, x, baseline));
                x += width;
            }
        }

        if (lineSpans.Count > 0)
            Advance(justifyLine: false);

        var area = bounds ?? new Rect(frame.Left, Top(frame.FirstBaseline, runs[0].Style), 1, Height(runs[0].Style));
        var message = substitutions is { Count: > 0 } ? "Substituted " + string.Join(", ", substitutions) + "." : null;
        return new PdfTextLayout(glyphs, spans, area, message);
    }

    private static IEnumerable<PdfTextGlyph> Expand(
        PdfTextSpan span, double wordWidth, int line, Func<PdfTextStyle, string, Measure> measure, double extraPerSpace)
    {
        var natural = new double[span.Text.Length];
        var sum = 0.0;
        for (var i = 0; i < span.Text.Length; i++)
        {
            natural[i] = measure(span.Style, span.Text[i].ToString()).Width;
            if (span.Text[i] == ' ')
                natural[i] += extraPerSpace;
            sum += natural[i];
        }

        var scale = sum > 0.01 && extraPerSpace == 0 ? wordWidth / sum : 1;
        var x = span.X;
        for (var i = 0; i < span.Text.Length; i++)
        {
            var width = natural[i] * (span.Text[i] == ' ' ? 1 : scale);
            var box = new Rect(x, Top(span.Baseline, span.Style), Math.Max(width, 0.05), Height(span.Style));
            yield return new PdfTextGlyph(span.Text[i].ToString(), span.Style, x, span.Baseline, width, box, line);
            x += width;
        }
    }

    private static IEnumerable<string> Tokens(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\n')
            {
                yield return "\n";
                i++;
                continue;
            }

            var start = i;
            while (i < text.Length && text[i] != '\n' && text[i] != ' ')
                i++;
            while (i < text.Length && text[i] == ' ')
                i++;
            if (i > start)
                yield return text[start..i];
        }
    }

    private static int Count(string text, char value)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (c == value)
                count++;
        }

        return count;
    }

    /// <summary>
    /// Absolute single-line layout: no wrap. Places characters left-to-right from
    /// <paramref name="originX"/> on <paramref name="baseline"/> using measured widths.
    /// </summary>
    public static PdfTextLayout LayoutGlyphLine(
        IReadOnlyList<PdfTextRun> runs,
        double originX,
        double baseline,
        Func<PdfTextStyle, string, Measure> measure,
        ISet<string>? substitutions)
    {
        if (runs.Count == 0)
            throw new ArgumentException("A line needs a run.", nameof(runs));

        var glyphs = new List<PdfTextGlyph>();
        var spans = new List<PdfTextSpan>();
        var x = originX;
        Rect? bounds = null;
        foreach (var run in runs)
        {
            if (run.Text.Length == 0)
                continue;
            var sample = run.Text.Replace("\n", "");
            var resolved = sample.Length == 0 ? run.Style : measure(run.Style, sample[..1]).Style;
            if (substitutions is not null && !string.Equals(resolved.FontName, run.Style.FontName, StringComparison.Ordinal))
                substitutions.Add($"{resolved.FontName} for {run.Style.FontName}");

            foreach (var ch in run.Text)
            {
                if (ch == '\n')
                    continue;
                var text = ch.ToString();
                var width = Math.Max(measure(resolved, text).Width, 0.05);
                var box = new Rect(x, Top(baseline, resolved), width, Height(resolved));
                glyphs.Add(new PdfTextGlyph(text, resolved, x, baseline, width, box, 0));
                spans.Add(new PdfTextSpan(text, resolved, x, baseline));
                bounds = bounds is { } have ? have.Union(box) : box;
                x += width;
            }
        }

        var area = bounds ?? new Rect(originX, Top(baseline, runs[0].Style), 1, Height(runs[0].Style));
        var message = substitutions is { Count: > 0 } ? "Substituted " + string.Join(", ", substitutions) + "." : null;
        return new PdfTextLayout(glyphs, spans, area, message);
    }

    private static double Top(double baseline, PdfTextStyle style) => baseline - style.FontSize * 0.82;
    private static double Height(PdfTextStyle style) => Math.Max(style.FontSize * 1.15, 1);
}
