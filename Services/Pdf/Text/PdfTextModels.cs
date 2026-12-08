using System.Collections.Generic;
using Avalonia;
using OpenPdfStudio.Services.Convert;

namespace OpenPdfStudio.Services.Pdf.Text;

/// <summary>Why a click did not open the text editor, or that it did.</summary>
public enum PdfTextProbeKind
{
    Miss,
    NoText,
    Rotated,
    Form,
    Ready
}

/// <summary>
/// How an edit is committed. <see cref="GlyphLine"/> is for dense absolute layouts
/// (markdown→PDF); <see cref="ParagraphRebuild"/> rewrites a flowing paragraph.
/// </summary>
public enum PdfTextEditMode
{
    ParagraphRebuild,
    GlyphLine
}

/// <summary>
/// One page-level text object on an absolute glyph line. Rematched at commit by bounds + fingerprint
/// (handles do not survive page reload).
/// </summary>
public sealed record PdfGlyphSource(
    Rect Bounds,
    string Fingerprint,
    string Unicode,
    PdfTextStyle Style,
    double X,
    double Baseline,
    double Width);

/// <summary>
/// Style of one run of page text. <paramref name="FontKey"/> names a font the session has loaded.
/// Keys that start with <c>sys:</c> are installed faces the user picked. <paramref name="Color"/> and
/// <paramref name="Stroke"/> are 0xRRGGBB. <paramref name="RenderMode"/> is a PDFium text render mode,
/// or 0 for the default fill.
/// </summary>
public sealed record PdfTextStyle(
    string FontName,
    double FontSize,
    bool Bold,
    bool Italic,
    bool Underline,
    bool Strikethrough,
    int Color,
    int Stroke,
    byte Alpha,
    PdfFlowFontKind Kind,
    string FontKey,
    int RenderMode);

public sealed record PdfTextRun(string Text, PdfTextStyle Style);

/// <summary>Where a paragraph wraps, in top-left page points.</summary>
public readonly record struct PdfTextFrame(
    double Left,
    double Right,
    double FirstLineLeft,
    double FirstBaseline,
    double LineSpacing,
    PdfFlowAlignment Alignment);

/// <summary>One character as drawn. <paramref name="Text"/> is a single character, including a newline.</summary>
public sealed record PdfTextGlyph(
    string Text,
    PdfTextStyle Style,
    double X,
    double Baseline,
    double Width,
    Rect Box,
    int Line);

/// <summary>One text object to write: a word placed on a baseline.</summary>
public sealed record PdfTextSpan(string Text, PdfTextStyle Style, double X, double Baseline);

/// <summary>The objects that paint a paragraph, and the box that contains them.</summary>
public sealed record PdfTextPlacement(IReadOnlyList<PdfTextSpan> Spans, Rect Ink);

/// <summary>Wrapped text plus the caret glyphs. Glyph order matches the run text, including newlines.</summary>
public sealed record PdfTextLayout(
    IReadOnlyList<PdfTextGlyph> Glyphs,
    IReadOnlyList<PdfTextSpan> Spans,
    Rect Bounds,
    string? Substitution);

/// <summary>
/// A paragraph the user is editing. <see cref="Original"/> is what the page shows now.
/// <see cref="Runs"/> is the text being typed.
/// </summary>
public sealed class PdfTextDraft
{
    public required int PageIndex { get; init; }
    public required PdfTextEditMode EditMode { get; init; }
    public required PdfTextFrame Frame { get; set; }
    public required PdfTextPlacement Original { get; init; }
    /// <summary>View bounds of the page-level text objects that paint this paragraph.</summary>
    public required IReadOnlyList<Rect> SourceBounds { get; init; }
    /// <summary>Text fingerprints parallel to <see cref="SourceBounds"/> for safer delete matching.</summary>
    public required IReadOnlyList<string> SourceFingerprints { get; init; }
    /// <summary>Ordered glyph objects for <see cref="PdfTextEditMode.GlyphLine"/> (empty otherwise).</summary>
    public required IReadOnlyList<PdfGlyphSource> GlyphSources { get; init; }
    /// <summary>Right edge of the GlyphLine overflow clamp (user can drag the right grip to grow it).</summary>
    public required double LineRightLimit { get; set; }
    public required List<PdfTextRun> Runs { get; init; }
    public required IReadOnlyList<PdfTextGlyph> OriginalGlyphs { get; init; }
    public required double ColumnLeft { get; set; }
    public required double ColumnRight { get; set; }
    public required double PageWidth { get; init; }
    public required double PageHeight { get; init; }
}

/// <summary>Undo payload for GlyphLine: ordered before/after unicode + bounds for rematch.</summary>
public sealed record PdfGlyphLineRevision(
    int PageIndex,
    IReadOnlyList<PdfGlyphSource> Before,
    IReadOnlyList<PdfGlyphSource> After,
    string BeforeText,
    string AfterText);

public sealed record PdfTextEditStart(PdfTextProbeKind Kind, string? Message, PdfTextDraft? Draft, int Caret);

/// <summary>
/// One committed edit. New applies always use <paramref name="ShiftDown"/> = 0 (no column push).
/// Older revisions may still record a non-zero shift for undo/redo via ShiftExact.
/// <paramref name="AfterBounds"/> are the text objects written for the new paragraph (for undo remove).
/// </summary>
public sealed record PdfTextRevision(
    int PageIndex,
    PdfTextPlacement Before,
    PdfTextPlacement After,
    double ShiftDown,
    double ColumnLeft,
    double ColumnRight,
    IReadOnlyList<Rect> ShiftedFrom,
    IReadOnlyList<Rect> ShiftedTo,
    IReadOnlyList<Rect> Decorations,
    IReadOnlyList<Rect> SourceBounds,
    IReadOnlyList<Rect> AfterBounds);

public sealed record PdfTextCommit(bool Ok, string Message, PdfTextRevision? Revision);
