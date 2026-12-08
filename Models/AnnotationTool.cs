using System.Collections.Generic;

namespace OpenPdfStudio.Models;

/// <summary>The comment tool that page clicks and drags create annotations with. None leaves the hand or select tool in charge.</summary>
public enum AnnotationTool
{
    None,
    Note,
    Typewriter,
    Textbox,
    Highlight,
    Underline,
    StrikeOut,
    Squiggly,
    Rectangle,
    Oval,
    Polygon,
    Cloud,
    Arrow,
    Line,
    PolyLine,
    Arc,
    Pencil,
    Eraser
}

public static class AnnotationToolExtensions
{
    public static AnnotationKind? Kind(this AnnotationTool tool) => tool switch
    {
        AnnotationTool.Note => AnnotationKind.Note,
        AnnotationTool.Typewriter => AnnotationKind.Typewriter,
        AnnotationTool.Textbox => AnnotationKind.Textbox,
        AnnotationTool.Highlight => AnnotationKind.Highlight,
        AnnotationTool.Underline => AnnotationKind.Underline,
        AnnotationTool.StrikeOut => AnnotationKind.StrikeOut,
        AnnotationTool.Squiggly => AnnotationKind.Squiggly,
        AnnotationTool.Rectangle => AnnotationKind.Rectangle,
        AnnotationTool.Oval => AnnotationKind.Oval,
        AnnotationTool.Polygon => AnnotationKind.Polygon,
        AnnotationTool.Cloud => AnnotationKind.Cloud,
        AnnotationTool.Arrow => AnnotationKind.Arrow,
        AnnotationTool.Line => AnnotationKind.Line,
        AnnotationTool.PolyLine => AnnotationKind.PolyLine,
        AnnotationTool.Arc => AnnotationKind.Arc,
        AnnotationTool.Pencil => AnnotationKind.Pencil,
        _ => null
    };

    public static bool IsMarkup(this AnnotationTool tool) =>
        tool is AnnotationTool.Highlight or AnnotationTool.Underline or AnnotationTool.StrikeOut or AnnotationTool.Squiggly;

    public static bool IsShape(this AnnotationTool tool) =>
        tool is AnnotationTool.Rectangle or AnnotationTool.Oval or AnnotationTool.Polygon or AnnotationTool.Cloud
            or AnnotationTool.Arrow or AnnotationTool.Line or AnnotationTool.PolyLine or AnnotationTool.Arc;

    public static bool IsDragShape(this AnnotationTool tool) =>
        tool is AnnotationTool.Rectangle or AnnotationTool.Oval or AnnotationTool.Arrow or AnnotationTool.Line;

    public static bool IsVertexShape(this AnnotationTool tool) =>
        tool is AnnotationTool.Polygon or AnnotationTool.Cloud or AnnotationTool.PolyLine or AnnotationTool.Arc;

    public static bool IsInk(this AnnotationTool tool) => tool == AnnotationTool.Pencil;

    public static string DisplayName(this AnnotationKind kind) => kind switch
    {
        AnnotationKind.StrikeOut => "Strikeout",
        AnnotationKind.PolyLine => "Polyline",
        _ => kind.ToString()
    };

    public static bool IsShape(this AnnotationKind kind) =>
        kind is AnnotationKind.Rectangle or AnnotationKind.Oval or AnnotationKind.Polygon or AnnotationKind.Cloud
            or AnnotationKind.Arrow or AnnotationKind.Line or AnnotationKind.PolyLine or AnnotationKind.Arc
            or AnnotationKind.Pencil;

    public static bool IsClosedShape(this AnnotationKind kind) =>
        kind is AnnotationKind.Rectangle or AnnotationKind.Oval or AnnotationKind.Polygon or AnnotationKind.Cloud;

    public static bool IsPathShape(this AnnotationKind kind) =>
        kind is AnnotationKind.Line or AnnotationKind.Arrow or AnnotationKind.PolyLine or AnnotationKind.Arc
            or AnnotationKind.Polygon or AnnotationKind.Cloud or AnnotationKind.Pencil;

    /// <summary>Pencil stroke presets in points (BorderWidth).</summary>
    public static IReadOnlyList<(string Name, double Width)> PencilSizes { get; } =
    [
        ("Thin", 1),
        ("Medium", 2.5),
        ("Thick", 4)
    ];
}
