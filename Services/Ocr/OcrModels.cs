using System.Collections.Generic;

namespace OpenPdfStudio.Services.Ocr;

/// <summary>Which OCR backend the user prefers.</summary>
public enum OcrEngineKind
{
    Tesseract,
    Paddle
}

/// <summary>One recognized word in image pixel space (top-left origin).</summary>
public sealed record OcrWord(string Text, double X, double Y, double Width, double Height);

/// <summary>OCR output for one image / page.</summary>
public sealed record OcrPageResult(IReadOnlyList<OcrWord> Words, float MeanConfidence = 0);
