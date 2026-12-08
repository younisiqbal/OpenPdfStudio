using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models;
using Sdcb.PaddleOCR.Models.Online;

namespace OpenPdfStudio.Services.Ocr;

/// <summary>
/// Optional enhanced OCR. Models download into LocalApplicationData/OpenPdfStudio/ocr/paddle/
/// when the user installs from Settings; recognition uses those files afterward.
/// </summary>
public sealed class PaddleOcrEngine : IOcrEngine
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static FullOcrModel? _cachedModel;

    public OcrEngineKind Kind => OcrEngineKind.Paddle;
    public string DisplayName => "PaddleOCR";

    public static string InstallFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenPdfStudio", "ocr", "paddle");

    private static string ReadyMarkerPath => Path.Combine(InstallFolder, "ready.txt");

    public bool IsAvailable => File.Exists(ReadyMarkerPath);

    public async Task InstallAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report("Preparing PaddleOCR install…");
        Directory.CreateDirectory(InstallFolder);

        try
        {
            progress?.Report("Downloading PaddleOCR models (needs network once)…");
            var model = await DownloadModelAsync(cancellationToken).ConfigureAwait(false);

            progress?.Report("Verifying PaddleOCR…");
            await Task.Run(() =>
            {
                using var all = CreateEngine(model);
                using var probe = new Mat(64, 256, MatType.CV_8UC3, Scalar.White);
                Cv2.PutText(probe, "AB", new Point(20, 40), HersheyFonts.HersheySimplex, 1.2, Scalar.Black, 2);
                _ = all.Run(probe);
            }, cancellationToken).ConfigureAwait(false);

            await File.WriteAllTextAsync(ReadyMarkerPath, DateTime.UtcNow.ToString("O"), cancellationToken)
                .ConfigureAwait(false);
            progress?.Report("PaddleOCR installed.");
        }
        catch
        {
            try
            {
                if (File.Exists(ReadyMarkerPath))
                    File.Delete(ReadyMarkerPath);
            }
            catch
            {
                // Best-effort cleanup of the ready marker only.
            }

            throw;
        }
    }

    public async Task<OcrPageResult> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
            throw new InvalidOperationException(
                "PaddleOCR is not installed. Choose Tesseract in Settings, or click Install… under Enhanced (PaddleOCR).");

        var model = await EnsureModelAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => Recognize(imagePath, model), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<FullOcrModel> EnsureModelAsync(CancellationToken cancellationToken)
    {
        if (_cachedModel is not null)
            return _cachedModel;

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedModel is not null)
                return _cachedModel;

            _cachedModel = await DownloadModelAsync(cancellationToken).ConfigureAwait(false);
            return _cachedModel;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<FullOcrModel> DownloadModelAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(InstallFolder);
        Settings.GlobalModelDirectory = InstallFolder;
        // EnglishV5 matches current Sdcb runtimes better than V3; Blas avoids a known Mkldnn crash on 3.3.x.
        return await OnlineFullModels.EnglishV5.DownloadAsync(cancellationToken).ConfigureAwait(false);
    }

    private static PaddleOcrAll CreateEngine(FullOcrModel model) =>
        new(model, PaddleDevice.Blas())
        {
            AllowRotateDetection = true,
            Enable180Classification = false
        };

    private static OcrPageResult Recognize(string imagePath, FullOcrModel model)
    {
        using var src = Cv2.ImRead(imagePath, ImreadModes.Color);
        if (src.Empty())
            throw new InvalidOperationException($"Could not read image for OCR: {imagePath}");

        using var all = CreateEngine(model);
        var result = all.Run(src);
        var words = new List<OcrWord>();
        var scores = new List<float>();

        foreach (var region in result.Regions)
        {
            var text = region.Text?.Trim();
            if (string.IsNullOrEmpty(text))
                continue;

            var bounds = region.Rect.BoundingRect();
            if (bounds.Width <= 0 || bounds.Height <= 0)
                continue;

            words.Add(new OcrWord(text, bounds.X, bounds.Y, bounds.Width, bounds.Height));
            scores.Add(region.Score);
        }

        var mean = scores.Count > 0 ? scores.Average() : 0f;
        return new OcrPageResult(words, (float)mean);
    }
}
