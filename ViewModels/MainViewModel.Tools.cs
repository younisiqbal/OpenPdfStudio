using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using OpenPdfStudio.Services;
using OpenPdfStudio.Services.Ocr;
using OpenPdfStudio.Services.Pdf;

namespace OpenPdfStudio.ViewModels;

/// <summary>Page tools: organize, split, merge, and image to PDF.</summary>
public partial class MainViewModel
{
    private bool _isImageToPdf;

    /// <summary>Asks for one or more image files. Returns null on cancel.</summary>
    public Func<Task<IReadOnlyList<string>?>>? PickImagesAsync { get; set; }

    /// <summary>Shows Image to PDF options. Returns null on cancel, otherwise whether OCR is on.</summary>
    public Func<Task<bool?>>? ShowImageToPdfOptionsAsync { get; set; }

    [RelayCommand]
    private async Task OrganizePages()
    {
        if (await EnsureActiveDocumentAsync() is { } document)
            document.EnterOrganize();
    }

    [RelayCommand]
    private async Task ImageToPdf()
    {
        if (_isImageToPdf || PickImagesAsync is null || PickSavePathAsync is null)
            return;

        if (await PickImagesAsync() is not { Count: > 0 } images)
        {
            Status = "Image to PDF cancelled";
            return;
        }

        var useOcr = ViewerPreferences.ImageToPdfUseOcr;
        if (ShowImageToPdfOptionsAsync is not null)
        {
            if (await ShowImageToPdfOptionsAsync() is not { } chosen)
            {
                Status = "Image to PDF cancelled";
                return;
            }

            useOcr = chosen;
        }

        var first = Path.GetFullPath(images[0]);
        var suggested = Path.Combine(
            Path.GetDirectoryName(first) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            images.Count == 1
                ? Path.GetFileNameWithoutExtension(first) + ".pdf"
                : "Images.pdf");

        if (await PickSavePathAsync(suggested, SaveFileType.Pdf) is not { Length: > 0 } picked)
        {
            Status = "Image to PDF cancelled";
            return;
        }

        var target = Path.GetFullPath(picked);
        var name = Path.GetFileName(target);
        if (Documents.Any(d => string.Equals(d.FilePath, target, StringComparison.OrdinalIgnoreCase)))
        {
            Status = "Image to PDF cancelled";
            await ShowError("Could not create PDF",
                $"\"{name}\" is open in a tab. Close it first, or pick a different name.");
            return;
        }

        IOcrEngine? engine = null;
        if (useOcr)
        {
            try
            {
                engine = OcrEngineCatalog.GetActive();
            }
            catch (Exception ex)
            {
                await ShowError("Could not create PDF", ex.Message);
                return;
            }
        }

        _isImageToPdf = true;
        try
        {
            var progress = new Progress<(int Done, int Total, string Phase)>(p =>
            {
                if (p.Done >= p.Total || p.Phase == "write")
                {
                    Status = $"Writing {name}...";
                    return;
                }

                Status = p.Phase == "ocr"
                    ? $"OCR page {p.Done + 1} of {p.Total}..."
                    : $"Reading image {p.Done + 1} of {p.Total}...";
            });

            Status = useOcr
                ? $"OCR page 1 of {images.Count}..."
                : $"Reading image 1 of {images.Count}...";
            await ImagePdfBuilder.BuildAsync(images, target, useOcr, engine, progress);
        }
        catch (Exception ex)
        {
            Status = "Image to PDF failed";
            await ShowError("Could not create PDF", ex.Message);
            return;
        }
        finally
        {
            _isImageToPdf = false;
        }

        await OpenPathAsync(target);
        Status = useOcr
            ? $"Created {name} from {images.Count} image{(images.Count == 1 ? "" : "s")} (OCR)"
            : $"Created {name} from {images.Count} image{(images.Count == 1 ? "" : "s")}";
    }

    /// <summary>Writes the organized page list into the PDF and replaces the tab's view. Returns false on failure.</summary>
    private async Task<bool> ApplyArrangementAsync(DocumentViewModel document, IReadOnlyList<PageArrangement> pages)
    {
        try
        {
            await document.Session.ArrangePagesAsync(pages);
        }
        catch (Exception ex)
        {
            Status = "Could not change the pages";
            await ShowError("Could not organize pages", ex.Message);
            return false;
        }

        var oldCount = document.PageCount;
        var newIndexOf = pages.Select((p, i) => (p.SourceIndex, i)).Where(x => x.SourceIndex >= 0)
            .ToDictionary(x => x.SourceIndex, x => x.i);
        UserBookmarks.Set(document.FilePath, UserBookmarks.For(document.FilePath)
            .Where(b => newIndexOf.ContainsKey(b.PageIndex))
            .Select(b => b with { PageIndex = newIndexOf[b.PageIndex] }));

        // Every page index the old view holds is stale now, so it is replaced by a fresh view of the same PDF.
        var replacement = CreateDocument(document.Session);
        replacement.IsModified = true;
        var index = Documents.IndexOf(document);
        if (index >= 0)
            Documents[index] = replacement;
        else
            Documents.Add(replacement);
        ActivateDocument(replacement);
        document.Detach();

        var deleted = oldCount - newIndexOf.Count;
        var blanks = pages.Count(p => p.IsBlank);
        var changes = new List<string>();
        if (deleted > 0) changes.Add($"{deleted} deleted");
        if (blanks > 0) changes.Add($"{blanks} blank added");
        Status = changes.Count > 0
            ? $"Pages updated: {string.Join(", ", changes)}, {pages.Count} pages now. Save to keep the changes."
            : "Pages updated. Save to keep the changes.";
        return true;
    }

    [RelayCommand]
    private async Task SplitPdf()
    {
        if (ShowSplitAsync is null || await EnsureActiveDocumentAsync() is not { } document)
            return;

        if (await ShowSplitAsync(document) is not { Count: > 0 } outputs)
        {
            Status = "Split cancelled";
            return;
        }

        try
        {
            for (var i = 0; i < outputs.Count; i++)
            {
                Status = $"Splitting... file {i + 1} of {outputs.Count}";
                await document.Session.ExportPagesAsync(outputs[i].PageIndices, outputs[i].Path);
            }
        }
        catch (Exception ex)
        {
            Status = "Split failed";
            await ShowError("Could not split the PDF", ex.Message);
            return;
        }

        var folder = Path.GetDirectoryName(outputs[0].Path);
        Status = $"Split into {outputs.Count} file{(outputs.Count == 1 ? "" : "s")} in {folder}";
        if (outputs.Count == 1 && ConfirmAsync is not null &&
            await ConfirmAsync("Split complete", $"Saved {Path.GetFileName(outputs[0].Path)}. Open it now?", "Open"))
            await OpenPathAsync(outputs[0].Path);
    }

    [RelayCommand]
    private async Task MergePdfs()
    {
        if (ShowMergeAsync is null)
            return;

        IReadOnlyList<string> initial = ActiveDocument is { } active ? [active.FilePath] : [];
        if (await ShowMergeAsync(initial) is not { Count: >= 2 } files)
        {
            Status = "Merge cancelled";
            return;
        }

        var sessions = new List<PdfDocumentSession>();
        try
        {
            foreach (var file in files)
            {
                Status = $"Opening {Path.GetFileName(file)}...";
                if (await OpenSessionAsync(Path.GetFullPath(file)) is not { } session)
                {
                    Status = "Merge cancelled";
                    return;
                }

                sessions.Add(session);
            }

            var suggested = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(files[0]))!, "Merged.pdf");
            if (PickSavePathAsync is null || await PickSavePathAsync(suggested, SaveFileType.Pdf) is not { Length: > 0 } target)
            {
                Status = "Merge cancelled";
                return;
            }

            if (Documents.Any(d => string.Equals(d.FilePath, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)))
            {
                Status = "Merge cancelled";
                await ShowError("Could not merge", $"\"{Path.GetFileName(target)}\" is open in a tab. Close it first, or pick a different name.");
                return;
            }

            Status = $"Merging {files.Count} files...";
            await PdfDocumentSession.MergeAsync(sessions, target);

            var pageCount = sessions.Sum(s => s.PageCount);
            Status = $"Merged {files.Count} files ({pageCount} pages) into {Path.GetFileName(target)}";
            if (ConfirmAsync is not null &&
                await ConfirmAsync("Merge complete", $"Saved {Path.GetFileName(target)} with {pageCount} pages. Open it now?", "Open"))
                await OpenPathAsync(target);
        }
        catch (Exception ex)
        {
            Status = "Merge failed";
            await ShowError("Could not merge PDFs", ex.Message);
        }
        finally
        {
            foreach (var session in sessions)
                session.Dispose();
        }
    }
}
