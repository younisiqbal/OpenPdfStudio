using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TesseractOCR;
using TesseractOCR.Enums;
using TesseractOCR.Pix;

namespace OpenPdfStudio.Services.Ocr;

/// <summary>Default OCR engine. Uses the TesseractOCR NuGet package and app-local tessdata.</summary>
public sealed class TesseractOcrEngine : IOcrEngine
{
    public OcrEngineKind Kind => OcrEngineKind.Tesseract;
    public string DisplayName => "Tesseract";
    public bool IsAvailable => Directory.Exists(TessDataPath) &&
                               File.Exists(Path.Combine(TessDataPath, "eng.traineddata"));

    private static string TessDataPath =>
        Path.Combine(AppContext.BaseDirectory, "tessdata");

    public Task<OcrPageResult> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
            throw new InvalidOperationException(
                "Tesseract language data is missing. Reinstall OpenPdfStudio or restore the tessdata folder.");

        return Task.Run(() => Recognize(imagePath), cancellationToken);
    }

    private static OcrPageResult Recognize(string imagePath)
    {
        using var engine = new Engine(TessDataPath, Language.English, EngineMode.Default);
        using var image = Image.LoadFromFile(imagePath);
        using var page = engine.Process(image);

        var words = new List<OcrWord>();
        foreach (var block in page.Layout)
        {
            foreach (var paragraph in block.Paragraphs)
            {
                foreach (var line in paragraph.TextLines)
                {
                    foreach (var word in line.Words)
                    {
                        var text = word.Text?.Trim();
                        if (string.IsNullOrEmpty(text))
                            continue;

                        var box = word.BoundingBox;
                        if (box is null || box.Value.Width <= 0 || box.Value.Height <= 0)
                            continue;

                        var r = box.Value;
                        words.Add(new OcrWord(text, r.X1, r.Y1, r.Width, r.Height));
                    }
                }
            }
        }

        return new OcrPageResult(words, page.MeanConfidence);
    }
}
