using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenPdfStudio.Services.Ocr;

/// <summary>Discovers OCR engines and resolves the active one from preferences.</summary>
public static class OcrEngineCatalog
{
    private static readonly Lazy<IReadOnlyList<IOcrEngine>> Engines = new(() =>
    [
        new TesseractOcrEngine(),
        new PaddleOcrEngine()
    ]);

    public static IReadOnlyList<IOcrEngine> All => Engines.Value;

    public static IOcrEngine? TryGet(OcrEngineKind kind) =>
        All.FirstOrDefault(e => e.Kind == kind);

    /// <summary>
    /// Preferred engine from settings, or Tesseract if that engine is missing/unavailable.
    /// </summary>
    public static IOcrEngine GetActive()
    {
        var preferred = TryGet(ViewerPreferences.OcrEngine);
        if (preferred is { IsAvailable: true })
            return preferred;

        var tesseract = TryGet(OcrEngineKind.Tesseract);
        if (tesseract is { IsAvailable: true })
            return tesseract;

        throw new InvalidOperationException(
            "No OCR engine is available. Reinstall OpenPdfStudio or restore the tessdata folder.");
    }

    public static string ActiveDisplayName
    {
        get
        {
            try { return GetActive().DisplayName; }
            catch (InvalidOperationException) { return "None"; }
        }
    }
}
