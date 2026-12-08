using System.Threading;
using System.Threading.Tasks;

namespace OpenPdfStudio.Services.Ocr;

/// <summary>Pluggable OCR backend. Tesseract ships with the app; others may install later.</summary>
public interface IOcrEngine
{
    OcrEngineKind Kind { get; }
    string DisplayName { get; }

    /// <summary>False when the engine needs an optional pack that is not installed yet.</summary>
    bool IsAvailable { get; }

    Task<OcrPageResult> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default);
}
