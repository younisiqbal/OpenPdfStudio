using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OpenPdfStudio.Services.Ocr;
using PDFiumCore;

namespace OpenPdfStudio.Services.Pdf;

/// <summary>Builds a PDF with one page per image using PDFium.</summary>
public static class ImagePdfBuilder
{
    private const int BitmapFormatBgra = 4;
    private const double ScreenDpi = 96;
    private const double PointsPerInch = 72;
    /// <summary>Letter width — pages larger than this are scaled down to fit.</summary>
    private const double MaxWidthPoints = 612;
    /// <summary>Letter height — pages larger than this are scaled down to fit.</summary>
    private const double MaxHeightPoints = 792;
    private const string StandardFont = "Helvetica";
    private const double TextAscent = 0.8;
    private const double MinFontSize = 4;

    /// <summary>
    /// Decodes each image, then writes a new PDF at <paramref name="outputPath"/> with one page per image.
    /// When <paramref name="useOcr"/> is true, each page also gets an invisible text layer from <paramref name="ocrEngine"/>.
    /// </summary>
    public static async Task BuildAsync(
        IReadOnlyList<string> imagePaths,
        string outputPath,
        bool useOcr = false,
        IOcrEngine? ocrEngine = null,
        IProgress<(int Done, int Total, string Phase)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (imagePaths is null || imagePaths.Count == 0)
            throw new ArgumentException("At least one image is required.", nameof(imagePaths));
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("A save path is required.", nameof(outputPath));
        if (useOcr && ocrEngine is null)
            throw new ArgumentNullException(nameof(ocrEngine), "An OCR engine is required when OCR is enabled.");

        var images = new PdfImageData[imagePaths.Count];
        var ocrPages = useOcr ? new OcrPageResult[imagePaths.Count] : null;

        for (var i = 0; i < imagePaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((i, imagePaths.Count, "read"));
            var path = imagePaths[i];
            try
            {
                images[i] = await Task.Run(() => Decode(path), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"Could not read \"{Path.GetFileName(path)}\".\n\n{ex.Message}", ex);
            }

            if (useOcr)
            {
                progress?.Report((i, imagePaths.Count, "ocr"));
                try
                {
                    ocrPages![i] = await ocrEngine!.RecognizeAsync(path, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidOperationException(
                        $"OCR failed on \"{Path.GetFileName(path)}\".\n\n{ex.Message}", ex);
                }
            }
        }

        progress?.Report((imagePaths.Count, imagePaths.Count, "write"));

        await PdfiumWorker.Instance.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteDocument(images, ocrPages, outputPath);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads an image file as straight (not premultiplied) BGRA pixels.</summary>
    public static PdfImageData Decode(string path)
    {
        using var bitmap = new Bitmap(path);
        return ToStraightBgra(bitmap);
    }

    private static void WriteDocument(
        IReadOnlyList<PdfImageData> images,
        IReadOnlyList<OcrPageResult>? ocrPages,
        string path)
    {
        var document = fpdf_edit.FPDF_CreateNewDocument();
        if (PdfHandles.IsNull(document))
            throw new InvalidOperationException("PDFium could not create a new document.");

        try
        {
            for (var i = 0; i < images.Count; i++)
                AddImagePage(document!, i, images[i], ocrPages?[i]);

            WriteAtomically(document!, path);
        }
        finally
        {
            fpdfview.FPDF_CloseDocument(document);
        }
    }

    private static void AddImagePage(
        FpdfDocumentT document,
        int index,
        PdfImageData image,
        OcrPageResult? ocr)
    {
        var (pageWidth, pageHeight) = PageSizePoints(image.Width, image.Height);
        var page = fpdf_edit.FPDFPageNew(document, index, pageWidth, pageHeight);
        if (PdfHandles.IsNull(page))
            throw new InvalidOperationException($"PDFium could not create page {index + 1}.");

        try
        {
            var size = new Size(pageWidth, pageHeight);
            var map = PdfDocumentSession.PageSpaceMap.For(page, size);

            InsertFullPageImage(document, page, map, image, pageWidth, pageHeight);

            if (ocr is { Words.Count: > 0 })
                InsertInvisibleText(document, page, map, image, pageWidth, pageHeight, ocr);

            if (fpdf_edit.FPDFPageGenerateContent(page) == 0)
                throw new InvalidOperationException("PDFium could not update the page content.");
        }
        finally
        {
            fpdfview.FPDF_ClosePage(page);
        }
    }

    private static void InsertFullPageImage(
        FpdfDocumentT document,
        FpdfPageT page,
        PdfDocumentSession.PageSpaceMap map,
        PdfImageData image,
        double pageWidth,
        double pageHeight)
    {
        var handle = GCHandle.Alloc(image.Bgra, GCHandleType.Pinned);
        try
        {
            var bitmap = fpdfview.FPDFBitmapCreateEx(image.Width, image.Height, BitmapFormatBgra,
                handle.AddrOfPinnedObject(), image.Width * 4);
            if (PdfHandles.IsNull(bitmap))
                throw new InvalidOperationException("PDFium could not allocate the image.");

            try
            {
                var picture = fpdf_edit.FPDFPageObjNewImageObj(document);
                if (picture is null || picture.__Instance == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium could not create an image object.");

                if (fpdf_edit.FPDFImageObjSetBitmap(null, 0, picture, bitmap) == 0)
                {
                    fpdf_edit.FPDFPageObjDestroy(picture);
                    throw new InvalidOperationException("PDFium could not store the image.");
                }

                var bounds = new Rect(0, 0, pageWidth, pageHeight);
                map.Apply(picture, bounds.BottomLeft, new Vector(bounds.Width, 0), new Vector(0, -bounds.Height));
                fpdf_edit.FPDFPageInsertObject(page, picture);
            }
            finally
            {
                fpdfview.FPDFBitmapDestroy(bitmap);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private static void InsertInvisibleText(
        FpdfDocumentT document,
        FpdfPageT page,
        PdfDocumentSession.PageSpaceMap map,
        PdfImageData image,
        double pageWidth,
        double pageHeight,
        OcrPageResult ocr)
    {
        var scaleX = pageWidth / Math.Max(1, image.Width);
        var scaleY = pageHeight / Math.Max(1, image.Height);

        foreach (var word in ocr.Words)
        {
            if (string.IsNullOrWhiteSpace(word.Text))
                continue;

            var fontSize = Math.Max(MinFontSize, word.Height * scaleY);
            var text = fpdf_edit.FPDFPageObjNewTextObj(document, StandardFont, (float)fontSize);
            if (text is null || text.__Instance == IntPtr.Zero)
                continue;

            var chars = new ushort[word.Text.Length + 1];
            MemoryMarshal.Cast<char, ushort>(word.Text.AsSpan()).CopyTo(chars);
            fpdf_edit.FPDFTextSetText(text, ref chars[0]);
            fpdf_edit.FPDFPageObjSetFillColor(text, 0, 0, 0, 255);
            fpdf_edit.FPDFTextObjSetTextRenderMode(text, FPDF_TEXT_RENDERMODE.FPDF_TEXTRENDERMODE_INVISIBLE);

            var left = word.X * scaleX;
            var top = word.Y * scaleY;
            var baseline = new Point(left, top + fontSize * TextAscent);
            map.Apply(text, baseline, new Vector(1, 0), new Vector(0, -1));
            fpdf_edit.FPDFPageInsertObject(page, text);
        }
    }

    /// <summary>Maps pixel size to points at 96 DPI, then shrinks to fit Letter if needed.</summary>
    private static (double Width, double Height) PageSizePoints(int pixelWidth, int pixelHeight)
    {
        var width = Math.Max(1, pixelWidth) * PointsPerInch / ScreenDpi;
        var height = Math.Max(1, pixelHeight) * PointsPerInch / ScreenDpi;
        var scale = Math.Min(1, Math.Min(MaxWidthPoints / width, MaxHeightPoints / height));
        return (width * scale, height * scale);
    }

    private static PdfImageData ToStraightBgra(Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        if (size.Width < 1 || size.Height < 1)
            throw new InvalidOperationException("The image has no pixels.");

        using var target = new WriteableBitmap(size, new Vector(ScreenDpi, ScreenDpi),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        var pixels = new byte[size.Width * size.Height * 4];

        using (var frame = target.Lock())
        {
            bitmap.CopyPixels(frame);
            var rowBytes = size.Width * 4;
            for (var y = 0; y < size.Height; y++)
                Marshal.Copy(frame.Address + y * frame.RowBytes, pixels, y * rowBytes, rowBytes);
        }

        for (var i = 0; i < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3];
            if (alpha is 0 or 255)
                continue;

            pixels[i] = (byte)Math.Min(255, pixels[i] * 255 / alpha);
            pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] * 255 / alpha);
            pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] * 255 / alpha);
        }

        return new PdfImageData(size.Width, size.Height, pixels);
    }

    private static void WriteAtomically(FpdfDocumentT document, string path)
    {
        var fullPath = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(fullPath)!,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                PdfSaver.Save(document, stream);

            File.Move(temp, fullPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
