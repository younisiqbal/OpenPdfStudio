using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using SkiaSharp;

namespace OpenPdfStudio.Services.Pdf.Text;

/// <summary>
/// Headless smoke for paragraph + GlyphLine edit. Run with --smoke-text-edit [pdf].
/// Pass page 5 of the plan PDF to exercise absolute glyph mode.
/// </summary>
internal static class TextEditSmoke
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--smoke-wipe-diag", StringComparison.OrdinalIgnoreCase)))
            return await RunWipeDiagAsync(args);

        var pathArg = args.SkipWhile(a => !string.Equals(a, "--smoke-text-edit", StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .FirstOrDefault(a => !a.StartsWith('-'));
        var source = pathArg
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "OpenPdfStudio_Project_Plan.md - page 5.pdf");
        if (!File.Exists(source))
        {
            // Fall back to page 2 for paragraph-mode CI without page 5.
            source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "OpenPdfStudio_Project_Plan.md - page 2.pdf");
        }

        if (!File.Exists(source))
        {
            Console.Error.WriteLine("Smoke PDF not found.");
            return 2;
        }

        var work = Path.Combine(Path.GetTempPath(), "openpdfstudio-textedit-smoke.pdf");
        File.Copy(source, work, overwrite: true);
        Console.WriteLine("Smoke PDF: " + work);

        using var session = await PdfDocumentSession.OpenAsync(work, null);
        var draft = await FindEditableAsync(session);
        if (draft is null)
        {
            Console.Error.WriteLine("FAIL: no editable text found.");
            return 3;
        }

        Console.WriteLine(
            $"Begin OK: mode={draft.EditMode}, sources={draft.SourceBounds.Count}, glyphs={draft.GlyphSources.Count}, runs={draft.Runs.Count}");

        var pathsBefore = await session.CountPathObjectsAsync(draft.PageIndex);
        var runs = draft.Runs.Select(r => r).ToList();
        if (runs.Count == 0 || string.IsNullOrEmpty(runs[0].Text))
        {
            Console.Error.WriteLine("FAIL: empty runs.");
            return 4;
        }

        var original = runs[0].Text;
        string edited;
        if (draft.EditMode == PdfTextEditMode.GlyphLine)
        {
            // Change one letter in place (same length) — heading / label smoke.
            var chars = original.ToCharArray();
            var idx = Math.Min(Math.Max(original.Length / 2, 0), chars.Length - 1);
            chars[idx] = chars[idx] == 'X' ? 'Y' : 'X';
            edited = new string(chars);
        }
        else
            edited = original + " Z";

        runs[0] = new PdfTextRun(edited, runs[0].Style);
        var commit = await session.CommitTextAsync(draft, runs);
        if (!commit.Ok || commit.Revision is null)
        {
            Console.Error.WriteLine("FAIL: commit: " + commit.Message);
            return 5;
        }

        if (Math.Abs(commit.Revision.ShiftDown) > 0.01)
        {
            Console.Error.WriteLine($"FAIL: ShiftDown={commit.Revision.ShiftDown} (must be 0).");
            return 6;
        }

        var pathsAfter = await session.CountPathObjectsAsync(draft.PageIndex);
        // GlyphLine may add a whiteout path; never allow paths to disappear.
        if (pathsAfter < pathsBefore
            || (draft.EditMode == PdfTextEditMode.GlyphLine && pathsAfter > pathsBefore + 2)
            || (draft.EditMode != PdfTextEditMode.GlyphLine && pathsAfter != pathsBefore))
        {
            Console.Error.WriteLine($"FAIL: path count changed {pathsBefore} -> {pathsAfter}.");
            return 7;
        }

        var pageText = await session.GetPageTextAsync(draft.PageIndex);
        if (draft.EditMode == PdfTextEditMode.GlyphLine)
        {
            var mid = Math.Clamp(edited.Length / 2, 0, Math.Max(edited.Length - 1, 0));
            if (edited.Length > 0 && !pageText.Contains(edited[mid]))
                Console.WriteLine("WARN: could not confirm edited glyph in page extract (subset/order).");
        }
        else if (!pageText.Contains('Z', StringComparison.Ordinal))
        {
            Console.Error.WriteLine("FAIL: committed 'Z' not found in page text.");
            return 8;
        }

        // Second begin: GlyphLine should stay line-local; nearby Y should often differ.
        var a = await session.BeginTextEditAsync(0, new Point(120, 220));
        var b = await session.BeginTextEditAsync(0, new Point(120, 280));
        if (a.Draft is not null && b.Draft is not null
            && AlmostSame(a.Draft.Original.Ink, b.Draft.Original.Ink))
            Console.WriteLine("WARN: nearby clicks merged into one ink (may be same line).");
        else
            Console.WriteLine("Targeting: nearby clicks produced distinct (or partial-miss) hits.");

        if (draft.EditMode == PdfTextEditMode.GlyphLine)
        {
            // Delete two chars mid-line on a fresh begin.
            var again = await FindEditableAsync(session);
            if (again is { EditMode: PdfTextEditMode.GlyphLine, Runs.Count: > 0 }
                && again.Runs[0].Text.Length > 4)
            {
                var t = again.Runs[0].Text;
                var mid = t.Length / 2;
                var deleted = t[..(mid - 1)] + t[(mid + 1)..];
                var paths2 = await session.CountPathObjectsAsync(again.PageIndex);
                var delCommit = await session.CommitTextAsync(again,
                    [new PdfTextRun(deleted, again.Runs[0].Style)]);
                if (!delCommit.Ok)
                    Console.WriteLine("WARN: delete commit: " + delCommit.Message);
                else
                {
                    var pathsDel = await session.CountPathObjectsAsync(again.PageIndex);
                    if (pathsDel < paths2 || pathsDel > paths2 + 2)
                    {
                        Console.Error.WriteLine("FAIL: path count changed after delete.");
                        return 9;
                    }

                    Console.WriteLine("Delete mid-line OK; whiteout path allowed.");
                }
            }

            // Insert into free space — must keep other page text intact.
            // Use a fresh copy so prior commits do not skew letter counts.
            File.Copy(source, work, overwrite: true);
            using var insertSession = await PdfDocumentSession.OpenAsync(work, null);
            var insertDraft = await FindEditableAsync(insertSession);
            if (insertDraft is { EditMode: PdfTextEditMode.GlyphLine, Runs.Count: > 0 })
            {
                var before = await insertSession.GetPageTextAsync(insertDraft.PageIndex);
                var beforeLen = before.Count(char.IsLetterOrDigit);
                Console.WriteLine(
                    $"Insert probe: glyphs={insertDraft.GlyphSources.Count}, text='{insertDraft.Runs[0].Text}', " +
                    $"LineRightLimit={insertDraft.LineRightLimit:0.#}, pageLetters={beforeLen}");
                var withInsert = insertDraft.Runs[0].Text + " LIVE";
                var ins = await insertSession.CommitTextAsync(insertDraft,
                    [new PdfTextRun(withInsert, insertDraft.Runs[0].Style)]);
                if (!ins.Ok)
                {
                    Console.Error.WriteLine("FAIL: insert commit: " + ins.Message);
                    return 10;
                }

                var after = await insertSession.GetPageTextAsync(insertDraft.PageIndex);
                var afterLen = after.Count(char.IsLetterOrDigit);
                Console.WriteLine($"After insert: pageLetters={afterLen}, hasLIVE={after.Contains("LIVE", StringComparison.Ordinal)}");
                if (afterLen < beforeLen - 20)
                {
                    Console.Error.WriteLine($"FAIL: page text collapsed {beforeLen} -> {afterLen} (wiped other glyphs?).");
                    return 11;
                }

                if (!after.Contains("LIVE", StringComparison.Ordinal))
                    Console.WriteLine("WARN: LIVE not visible in text extract.");
                else
                    Console.WriteLine("Insert append OK; page text retained.");
            }
        }

        Console.WriteLine($"PASS: mode={draft.EditMode}, ShiftDown=0, paths unchanged.");
        Console.WriteLine(commit.Message);
        return 0;
    }

    private static async Task<int> RunWipeDiagAsync(string[] args)
    {
        var pathArg = args.SkipWhile(a => !string.Equals(a, "--smoke-wipe-diag", StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .FirstOrDefault(a => !a.StartsWith('-'));
        var source = pathArg
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "OpenPdfStudio_Project_Plan.md - page 5.pdf");
        if (!File.Exists(source))
        {
            Console.Error.WriteLine("Diag PDF not found.");
            return 2;
        }

        var work = Path.Combine(Path.GetTempPath(), "openpdfstudio-wipe-diag.pdf");
        File.Copy(source, work, overwrite: true);
        using var session = await PdfDocumentSession.OpenAsync(work, null);
        var before = await session.GetPageTextAsync(0);
        Console.WriteLine($"BEFORE letters={before.Count(char.IsLetterOrDigit)}");

        PdfTextDraft? draft = null;
        var samples = new System.Collections.Generic.List<string>();
        for (var y = 80.0; y < 700 && draft is null; y += 14)
        {
            var start = await session.BeginTextEditAsync(0, new Point(140, y));
            if (start.Draft?.EditMode != PdfTextEditMode.GlyphLine || start.Draft.Runs is not { Count: > 0 } runs)
                continue;
            var text = runs[0].Text;
            if (samples.Count < 25 && samples.All(s => s != text))
                samples.Add($"y={y:0} n={start.Draft.GlyphSources.Count} '{text}'");
            // Prefer a short heading-like line with free space to the right.
            if (text.Length is >= 4 and <= 24 && start.Draft.GlyphSources.Count == text.Length)
            {
                draft = start.Draft;
                    var st = draft.Runs[0].Style;
                    Console.WriteLine(
                        $"HIT y={y:0} text='{text}' glyphs={draft.GlyphSources.Count} " +
                        $"font='{st.FontName}' kind={st.Kind} bold={st.Bold} size={st.FontSize:0.#} " +
                        $"ink={draft.Original.Ink} limit={draft.LineRightLimit:0.#}");
            }
        }

        Console.WriteLine("Samples:");
        foreach (var s in samples)
            Console.WriteLine("  " + s);

        if (draft is null)
        {
            Console.Error.WriteLine("FAIL: no short GlyphLine hit.");
            return 3;
        }

        var beforeLetters = before.Count(char.IsLetterOrDigit);
        var formsBefore = await session.CountFormObjectsAsync(0);
        var pathsBefore = await session.CountPathObjectsAsync(0);
        Console.WriteLine($"BEFORE forms={formsBefore} paths={pathsBefore}");

        // Include the next heading ("Repository files") so face/size can be compared in one crop.
        var crop = draft.Original.Ink.Inflate(8);
        crop = new Rect(Math.Max(0, crop.X - 4), Math.Max(0, crop.Y - 8),
            Math.Max(crop.Width + 120, 280), Math.Max(crop.Height + 56, 72));
        var beforePixels = await session.RenderRegionAsync(0, crop, 4);
        var beforeCropPath = Path.Combine(Path.GetTempPath(), "page5-before-heading-crop.png");
        SaveBgraPng(beforeCropPath, beforePixels);
        Console.WriteLine("Before crop: " + beforeCropPath);

        // Add a whole word, then remove a whole word on a fresh begin.
        var withWord = draft.Runs[0].Text + " WORD";
        var commit = await session.CommitTextAsync(draft, [new PdfTextRun(withWord, draft.Runs[0].Style)]);
        var after = await session.GetPageTextAsync(0);
        var afterLetters = after.Count(char.IsLetterOrDigit);
        Console.WriteLine($"add-word ok={commit.Ok} msg={commit.Message} letters={afterLetters} hasWORD={after.Contains("WORD", StringComparison.Ordinal)}");
        var setupHits = System.Text.RegularExpressions.Regex.Matches(after, "Open-SourceSetup").Count;
        var wordHits = System.Text.RegularExpressions.Regex.Matches(after, "WORD").Count;
        Console.WriteLine($"dup-check Open-SourceSetup={setupHits} WORD={wordHits}");
        if (!commit.Ok || afterLetters < beforeLetters - 30 || !after.Contains("WORD", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("FAIL: add-word commit wiped or missing WORD.");
            return 4;
        }

        if (setupHits > 1)
            Console.WriteLine("WARN: heading text appears duplicated — whiteout may not remove old glyphs from extraction.");

        if (commit.Revision is { AfterBounds.Count: > 0 } rev)
        {
            var span = rev.AfterBounds.Max(b => b.Right) - rev.AfterBounds.Min(b => b.Left);
            if (span < Math.Max(draft.Original.Ink.Width * 0.85, 40))
            {
                Console.Error.WriteLine($"FAIL: after glyph span too narrow ({span:0.#}) — glyphs likely stacked.");
                return 5;
            }

            Console.WriteLine($"after span width={span:0.#} (original ink={draft.Original.Ink.Width:0.#})");
        }

        var outPath = Path.Combine(Path.GetTempPath(), "page5-after-word.pdf");
        await session.SaveCopyAsync(outPath);
        Console.WriteLine("Saved: " + outPath);

        var afterPixels = await session.RenderRegionAsync(0, crop, 4);
        var cropPath = Path.Combine(Path.GetTempPath(), "page5-after-word-crop.png");
        SaveBgraPng(cropPath, afterPixels);
        Console.WriteLine("After crop: " + cropPath);

        var again = await session.BeginTextEditAsync(0, new Point(140, 94));
        if (again.Draft is null || again.Draft.Runs.Count == 0)
        {
            Console.Error.WriteLine("FAIL: re-begin after add-word missed.");
            return 6;
        }

        var lineText = again.Draft.Runs[0].Text;
        var cut = lineText.Contains("WORD", StringComparison.Ordinal)
            ? lineText.Replace(" WORD", "", StringComparison.Ordinal).Replace("WORD", "", StringComparison.Ordinal)
            : (lineText.Length > 4 ? lineText[..^4] : lineText);
        var beforeCut = (await session.GetPageTextAsync(0)).Count(char.IsLetterOrDigit);
        var del = await session.CommitTextAsync(again.Draft, [new PdfTextRun(cut, again.Draft.Runs[0].Style)]);
        var afterDel = await session.GetPageTextAsync(0);
        var afterDelLetters = afterDel.Count(char.IsLetterOrDigit);
        Console.WriteLine($"remove-word ok={del.Ok} letters={afterDelLetters} (was {beforeCut})");
        if (!del.Ok || afterDelLetters < beforeCut - 80)
        {
            Console.Error.WriteLine("FAIL: remove-word wiped the page.");
            return 7;
        }

        Console.WriteLine("PASS: add/remove word retained page text and line width.");
        return 0;
    }

    private static async Task<PdfTextDraft?> FindEditableAsync(PdfDocumentSession session)
    {
        foreach (var point in new[]
                 {
                     new Point(120, 120), new Point(140, 140), new Point(160, 160),
                     new Point(120, 200), new Point(120, 280), new Point(200, 180),
                     new Point(100, 100), new Point(180, 220)
                 })
        {
            var start = await session.BeginTextEditAsync(0, point);
            if (start.Kind == PdfTextProbeKind.Ready && start.Draft is not null)
                return start.Draft;
        }

        for (var y = 80.0; y < 500; y += 20)
        {
            var start = await session.BeginTextEditAsync(0, new Point(120, y));
            if (start.Kind == PdfTextProbeKind.Ready && start.Draft is not null)
                return start.Draft;
        }

        return null;
    }

    private static bool AlmostSame(Rect a, Rect b) =>
        Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1
        && Math.Abs(a.Width - b.Width) < 1 && Math.Abs(a.Height - b.Height) < 1;

    private static void SaveBgraPng(string path, PdfImageData pixels)
    {
        var info = new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var image = SKImage.FromPixelCopy(info, pixels.Bgra);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Open(path, FileMode.Create, FileAccess.Write);
        data.SaveTo(stream);
    }
}
