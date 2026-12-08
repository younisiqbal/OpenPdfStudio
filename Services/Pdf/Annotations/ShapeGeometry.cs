using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using OpenPdfStudio.Models;

namespace OpenPdfStudio.Services.Pdf.Annotations;

/// <summary>Geometry helpers for draw tools (bounds, cloud scallops, arc samples).</summary>
public static class ShapeGeometry
{
    public static Rect BoundsOf(IReadOnlyList<Point> points, double pad = 0)
    {
        if (points.Count == 0)
            return default;

        var minX = points.Min(p => p.X);
        var minY = points.Min(p => p.Y);
        var maxX = points.Max(p => p.X);
        var maxY = points.Max(p => p.Y);
        return new Rect(minX - pad, minY - pad, Math.Max(0.5, maxX - minX) + pad * 2, Math.Max(0.5, maxY - minY) + pad * 2);
    }

    public static IReadOnlyList<Point> Offset(IReadOnlyList<Point> points, Vector delta) =>
        points.Select(p => p + delta).ToList();

    public static IReadOnlyList<Point> ScaleToBounds(IReadOnlyList<Point> points, Rect oldBounds, Rect newBounds)
    {
        if (points.Count == 0 || oldBounds.Width <= 0 || oldBounds.Height <= 0)
            return points;

        var sx = newBounds.Width / oldBounds.Width;
        var sy = newBounds.Height / oldBounds.Height;
        return points.Select(p => new Point(
            newBounds.X + (p.X - oldBounds.X) * sx,
            newBounds.Y + (p.Y - oldBounds.Y) * sy)).ToList();
    }

    public static IReadOnlyList<Point> LinePoints(Point a, Point b) => [a, b];

    public static IReadOnlyList<Point> RectPoints(Rect box) =>
        [box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft];

    /// <summary>Samples an ellipse outline inside <paramref name="box"/>.</summary>
    public static IReadOnlyList<Point> OvalPoints(Rect box, int segments = 48)
    {
        var cx = box.Center.X;
        var cy = box.Center.Y;
        var rx = box.Width / 2;
        var ry = box.Height / 2;
        var points = new List<Point>(segments);
        for (var i = 0; i < segments; i++)
        {
            var t = Math.PI * 2 * i / segments;
            points.Add(new Point(cx + rx * Math.Cos(t), cy + ry * Math.Sin(t)));
        }

        return points;
    }

    /// <summary>Three-point circular arc through start, mid, end — sampled for Ink storage.</summary>
    public static IReadOnlyList<Point> ArcThrough(Point a, Point b, Point c, int samples = 32)
    {
        if (!TryCircle(a, b, c, out var center, out var radius))
            return [a, b, c];

        var a1 = Math.Atan2(a.Y - center.Y, a.X - center.X);
        var a2 = Math.Atan2(b.Y - center.Y, b.X - center.X);
        var a3 = Math.Atan2(c.Y - center.Y, c.X - center.X);
        var sweep = Sweep(a1, a2, a3);
        var points = new List<Point>(samples + 1);
        for (var i = 0; i <= samples; i++)
        {
            var t = a1 + sweep * i / samples;
            points.Add(new Point(center.X + radius * Math.Cos(t), center.Y + radius * Math.Sin(t)));
        }

        return points;
    }

    /// <summary>Cloud border: scalloped path around a polygon (or rectangle vertices).</summary>
    public static IReadOnlyList<Point> CloudOutline(IReadOnlyList<Point> vertices, double bump = 6, int perEdge = 4)
    {
        if (vertices.Count < 2)
            return vertices;

        var result = new List<Point>();
        for (var i = 0; i < vertices.Count; i++)
        {
            var p0 = vertices[i];
            var p1 = vertices[(i + 1) % vertices.Count];
            var edge = p1 - p0;
            var len = Math.Sqrt(edge.X * edge.X + edge.Y * edge.Y);
            if (len < 0.1)
                continue;

            var dir = new Vector(edge.X / len, edge.Y / len);
            var normal = new Vector(-dir.Y, dir.X);
            result.Add(p0);
            for (var k = 1; k <= perEdge; k++)
            {
                var t = k / (double)(perEdge + 1);
                var along = p0 + dir * (len * t);
                var wave = Math.Sin(t * Math.PI) * bump;
                result.Add(along + normal * wave);
            }
        }

        return result;
    }

    public static Rect InflateForStroke(Rect bounds, double strokeWidth) =>
        bounds.Inflate(Math.Max(2, strokeWidth));

    public static PdfAnnotation WithGeometry(PdfAnnotation annotation, IReadOnlyList<Point> points, double strokePad = 0)
    {
        var bounds = BoundsOf(points, Math.Max(strokePad, annotation.Style.BorderWidth));
        return annotation with { Points = points, Bounds = bounds, Modified = DateTimeOffset.Now };
    }

    public static double DistanceToPath(IReadOnlyList<Point> points, Point point)
    {
        if (points.Count == 0)
            return double.MaxValue;
        if (points.Count == 1)
            return Dist(points[0], point);

        var best = double.MaxValue;
        for (var i = 1; i < points.Count; i++)
            best = Math.Min(best, DistToSegment(point, points[i - 1], points[i]));
        return best;
    }

    public static List<Point> EraseNear(IReadOnlyList<Point> points, Point center, double radius)
    {
        var r2 = radius * radius;
        return points.Where(p =>
        {
            var dx = p.X - center.X;
            var dy = p.Y - center.Y;
            return dx * dx + dy * dy > r2;
        }).ToList();
    }

    private static double Dist(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        var len2 = ab.X * ab.X + ab.Y * ab.Y;
        if (len2 < 1e-8)
            return Dist(p, a);
        var t = Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / len2, 0, 1);
        return Dist(p, a + ab * t);
    }

    private static bool TryCircle(Point a, Point b, Point c, out Point center, out double radius)
    {
        center = default;
        radius = 0;
        var d = 2 * (a.X * (b.Y - c.Y) + b.X * (c.Y - a.Y) + c.X * (a.Y - b.Y));
        if (Math.Abs(d) < 1e-6)
            return false;

        var a2 = a.X * a.X + a.Y * a.Y;
        var b2 = b.X * b.X + b.Y * b.Y;
        var c2 = c.X * c.X + c.Y * c.Y;
        var ux = (a2 * (b.Y - c.Y) + b2 * (c.Y - a.Y) + c2 * (a.Y - b.Y)) / d;
        var uy = (a2 * (c.X - b.X) + b2 * (a.X - c.X) + c2 * (b.X - a.X)) / d;
        center = new Point(ux, uy);
        var dx = a.X - center.X;
        var dy = a.Y - center.Y;
        radius = Math.Sqrt(dx * dx + dy * dy);
        return radius > 0.5;
    }

    private static double Sweep(double a1, double a2, double a3)
    {
        double Norm(double a)
        {
            while (a <= -Math.PI) a += Math.PI * 2;
            while (a > Math.PI) a -= Math.PI * 2;
            return a;
        }

        var toMid = Norm(a2 - a1);
        var toEnd = Norm(a3 - a1);
        if (toMid * toEnd < 0)
            toEnd += Math.Sign(toMid) * Math.PI * 2;
        if (Math.Abs(toEnd) < 1e-6)
            toEnd = Math.Sign(toMid) * Math.PI * 2;
        return toEnd;
    }
}
