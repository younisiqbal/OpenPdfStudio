using System;
using System.Collections.Generic;
using System.Text;

namespace OpenPdfStudio.Services.Pdf.Text;

/// <summary>The paragraph being typed. Positions are flat indexes into <see cref="Text"/>.</summary>
public sealed class PdfTextBuffer
{
    private readonly PdfTextStyle _fallback;

    public PdfTextBuffer(IReadOnlyList<PdfTextRun> runs, int caret)
    {
        Runs = [];
        foreach (var run in runs)
        {
            if (run.Text.Length == 0)
                continue;
            if (Runs.Count > 0 && Runs[^1].Style == run.Style)
                Runs[^1] = Runs[^1] with { Text = Runs[^1].Text + run.Text };
            else
                Runs.Add(run);
        }

        _fallback = Runs.Count > 0 ? Runs[0].Style : runs.Count > 0 ? runs[0].Style : throw new ArgumentException("A paragraph needs a style.", nameof(runs));
        if (Runs.Count == 0)
            Runs.Add(new PdfTextRun("", _fallback));

        Caret = Math.Clamp(caret, 0, Length);
        Anchor = -1;
    }

    public List<PdfTextRun> Runs { get; }
    public int Caret { get; private set; }
    public int Anchor { get; private set; }
    public bool Changed { get; private set; }
    public bool HasSelection => Anchor >= 0 && Anchor != Caret;
    public int Length => Text.Length;
    public string Text => Flatten();

    public PdfTextStyle StyleAtCaret
    {
        get
        {
            var (run, _) = Locate(Math.Clamp(Caret, 0, Math.Max(0, Length)));
            return Runs[run].Style;
        }
    }

    public void Insert(string value) => Insert(value, null);

    public void MoveCaret(int caret, bool extend)
    {
        caret = Math.Clamp(caret, 0, Length);
        if (extend)
            Anchor = Anchor < 0 ? Caret : Anchor;
        else
            Anchor = -1;
        Caret = caret;
    }

    public void SelectAll()
    {
        Anchor = 0;
        Caret = Length;
    }

    public void Backspace()
    {
        if (HasSelection)
        {
            DeleteSelection();
            return;
        }

        if (Caret == 0)
            return;

        RemoveRange(Caret - 1, Caret);
        Caret--;
        Anchor = -1;
        Changed = true;
    }

    public void Delete()
    {
        if (HasSelection)
        {
            DeleteSelection();
            return;
        }

        if (Caret >= Length)
            return;

        RemoveRange(Caret, Caret + 1);
        Anchor = -1;
        Changed = true;
    }

    public bool Restyle(Func<PdfTextStyle, PdfTextStyle> change)
    {
        if (HasSelection)
        {
            var start = Math.Min(Anchor, Caret);
            var end = Math.Max(Anchor, Caret);
            var (run, _) = Locate(start);
            var updated = change(Runs[run].Style);
            if (updated == Runs[run].Style)
                return false;
            var selected = Text[start..end];
            RemoveRange(start, end);
            Caret = start;
            Anchor = -1;
            Insert(selected, updated);
            Anchor = start;
            Caret = start + selected.Length;
            return true;
        }

        var (index, _) = Locate(Math.Clamp(Caret, 0, Math.Max(0, Length)));
        var updatedStyle = change(Runs[index].Style);
        if (updatedStyle == Runs[index].Style)
            return false;
        Runs[index] = Runs[index] with { Style = updatedStyle };
        Changed = true;
        return true;
    }

    /// <summary>Marks the buffer dirty without changing characters (wrap width, alignment, spacing).</summary>
    public void MarkChanged() => Changed = true;

    private void Insert(string value, PdfTextStyle? style)
    {
        if (string.IsNullOrEmpty(value))
            return;

        if (HasSelection)
            DeleteSelection();

        var (run, index) = Locate(Caret);
        var current = Runs[run];
        var used = style ?? current.Style;
        if (used == current.Style || current.Text.Length == 0)
        {
            Runs[run] = current with { Text = current.Text.Insert(index, value), Style = used };
        }
        else
        {
            var before = current.Text[..index];
            var after = current.Text[index..];
            Runs.RemoveAt(run);
            var insertAt = run;
            if (before.Length > 0)
                Runs.Insert(insertAt++, current with { Text = before });
            Runs.Insert(insertAt++, new PdfTextRun(value, used));
            if (after.Length > 0)
                Runs.Insert(insertAt, current with { Text = after });
        }

        Caret += value.Length;
        Anchor = -1;
        Changed = true;
    }

    private void DeleteSelection()
    {
        var start = Math.Min(Anchor, Caret);
        var end = Math.Max(Anchor, Caret);
        RemoveRange(start, end);
        Caret = start;
        Anchor = -1;
        Changed = true;
    }

    private void RemoveRange(int start, int end)
    {
        var flat = 0;
        var next = new List<PdfTextRun>();
        foreach (var run in Runs)
        {
            var runStart = flat;
            var runEnd = flat + run.Text.Length;
            flat = runEnd;
            if (run.Text.Length == 0 || runEnd <= start || runStart >= end)
            {
                if (run.Text.Length > 0)
                    next.Add(run);
                continue;
            }

            var keepBefore = Math.Max(0, start - runStart);
            var keepAfter = Math.Max(0, runEnd - end);
            if (keepBefore > 0)
                next.Add(run with { Text = run.Text[..keepBefore] });
            if (keepAfter > 0)
                next.Add(run with { Text = run.Text[^keepAfter..] });
        }

        Runs.Clear();
        foreach (var run in next)
        {
            if (Runs.Count > 0 && Runs[^1].Style == run.Style)
                Runs[^1] = Runs[^1] with { Text = Runs[^1].Text + run.Text };
            else
                Runs.Add(run);
        }

        if (Runs.Count == 0)
            Runs.Add(new PdfTextRun("", _fallback));
    }

    private (int Run, int Index) Locate(int flat)
    {
        var left = flat;
        for (var i = 0; i < Runs.Count; i++)
        {
            if (left <= Runs[i].Text.Length)
                return (i, left);
            left -= Runs[i].Text.Length;
        }

        return (Runs.Count - 1, Runs[^1].Text.Length);
    }

    private string Flatten()
    {
        var text = new StringBuilder();
        foreach (var run in Runs)
            text.Append(run.Text);
        return text.ToString();
    }
}
