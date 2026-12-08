using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPdfStudio.Models;
using OpenPdfStudio.Services;
using OpenPdfStudio.Services.Pdf.Annotations;

namespace OpenPdfStudio.ViewModels;

public partial class DocumentViewModel
{
    public const double NoteSize = 20;
    public const double DefaultTextboxWidth = 160;
    public const double DefaultTextboxHeight = 48;
    private static readonly TimeSpan NewAnnotationMergeWindow = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StyleMergeWindow = TimeSpan.FromMilliseconds(400);

    private readonly AnnotationUndoStack _undo = new();
    private readonly List<AnnotationViewModel> _selected = new();
    private bool _applyingHistory;

    /// <summary>Raised when an in-place text editor should open on a FreeText annotation.</summary>
    public event Action<AnnotationViewModel>? TextEditRequested;

    /// <summary>Raised when the sticky-note pellet should open. Null means hide it.</summary>
    public event Action<AnnotationViewModel?>? NotePopupRequested;

    /// <summary>Raised when the markup mini bar should open. Null means hide it.</summary>
    public event Action<AnnotationViewModel?>? MarkupChromeRequested;

    /// <summary>Raised when the comment ribbon tab should open.</summary>
    public event Action? CommentRibbonRequested;

    public FormatPanelViewModel Format { get; private set; } = null!;
    public IReadOnlyList<AnnotationViewModel> SelectedAnnotations => _selected;
    public AnnotationViewModel? PrimarySelection => _selected.Count > 0 ? _selected[^1] : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNoteTool), nameof(IsTypewriterTool), nameof(IsTextboxTool),
        nameof(IsHighlightTool), nameof(IsUnderlineTool), nameof(IsStrikeOutTool),
        nameof(IsSquigglyTool), nameof(IsLineMarkupTool), nameof(HasAnnotationTool), nameof(IsMarkupTool),
        nameof(IsShapeTool), nameof(IsDragShapeTool), nameof(IsVertexShapeTool), nameof(IsInkTool),
        nameof(IsEraserTool), nameof(IsDrawTool), nameof(IsPencilTool))]
    private AnnotationTool _annotationTool = AnnotationTool.None;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedAnnotationsCommand))]
    private bool _hasSelectedAnnotation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCommentChrome), nameof(ShowFormatPanel))]
    private bool _isFormatPanelOpen;

    public bool IsCommentToolbarVisible => ViewerPreferences.ShowCommentToolbar;
    public bool KeepToolSelected => ViewerPreferences.KeepToolSelected;
    public bool ShowCommentChrome => IsCommentToolbarVisible && !IsPresenting;
    public bool ShowFormatPanel => IsFormatPanelOpen && !IsPresenting;

    public bool IsNoteTool => AnnotationTool == AnnotationTool.Note;
    public bool IsTypewriterTool => AnnotationTool == AnnotationTool.Typewriter;
    public bool IsTextboxTool => AnnotationTool == AnnotationTool.Textbox;
    public bool IsHighlightTool => AnnotationTool == AnnotationTool.Highlight;
    public bool IsUnderlineTool => AnnotationTool == AnnotationTool.Underline;
    public bool IsStrikeOutTool => AnnotationTool == AnnotationTool.StrikeOut;
    public bool IsSquigglyTool => AnnotationTool == AnnotationTool.Squiggly;
    public bool IsLineMarkupTool => IsUnderlineTool || IsStrikeOutTool || IsSquigglyTool;
    public bool HasAnnotationTool => AnnotationTool != AnnotationTool.None;
    public bool IsMarkupTool => AnnotationTool.IsMarkup();
    public bool IsFreetextTool => AnnotationTool is AnnotationTool.Typewriter or AnnotationTool.Textbox;
    public bool IsShapeTool => AnnotationTool.IsShape();
    public bool IsDragShapeTool => AnnotationTool.IsDragShape();
    public bool IsVertexShapeTool => AnnotationTool.IsVertexShape();
    public bool IsInkTool => AnnotationTool.IsInk();
    public bool IsEraserTool => AnnotationTool == AnnotationTool.Eraser;
    public bool IsDrawTool => AnnotationTool.IsShape();
    public bool IsPencilTool => AnnotationTool == AnnotationTool.Pencil;
    public bool IsSelectAnnotationTool => Tool == ViewerTool.SelectAnnotation;
    public bool CanUndo => _undo.CanUndo;
    public bool CanRedo => _undo.CanRedo;

    private void InitAnnotations()
    {
        Format = new FormatPanelViewModel(this);
        _undo.Changed += OnUndoStackChanged;
    }

    private void OnUndoStackChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ToggleCommentToolbar()
    {
        ViewerPreferences.ShowCommentToolbar = !ViewerPreferences.ShowCommentToolbar;
        if (!IsCommentToolbarVisible)
        {
            AnnotationTool = AnnotationTool.None;
            IsFormatPanelOpen = false;
        }
    }

    [RelayCommand]
    private void ToggleKeepToolSelected() =>
        ViewerPreferences.KeepToolSelected = !ViewerPreferences.KeepToolSelected;

    [RelayCommand]
    private void OpenFormatPanel() => OpenFormat(FormatFocus.All);

    [RelayCommand]
    private void CloseFormatPanel() => IsFormatPanelOpen = false;

    public void OpenFormat(FormatFocus focus)
    {
        Format.Focus = focus;
        IsFormatPanelOpen = true;
        Format.Sync();
    }

    [RelayCommand]
    private void UseSelectAnnotationTool()
    {
        AnnotationTool = AnnotationTool.None;
        Tool = ViewerTool.SelectAnnotation;
        ClearSelection();
    }

    [RelayCommand]
    private async Task UseAnnotationTool(AnnotationTool tool)
    {
        if (AnnotationTool == tool)
        {
            AnnotationTool = AnnotationTool.None;
            Tool = ViewerTool.Hand;
            return;
        }

        AnnotationTool = tool;
        CommentRibbonRequested?.Invoke();
        ClearSelection();
        ClearAnnotationSelection();
        Format.Sync();

        if (tool.IsMarkup() && HasSelection)
            await MarkupSelection(tool.Kind()!.Value.ToString());
    }

    partial void OnAnnotationToolChanged(AnnotationTool value)
    {
        if (value != AnnotationTool.None)
            Tool = ViewerTool.Hand;
        Format.Sync();
    }

    public void FinishAnnotationTool()
    {
        var oneShot = AnnotationTool is AnnotationTool.Note or AnnotationTool.Textbox or AnnotationTool.Typewriter;
        if (oneShot || (!KeepToolSelected && AnnotationTool != AnnotationTool.Eraser))
            AnnotationTool = AnnotationTool.None;
    }

    [RelayCommand]
    private async Task UsePencilSize(string? sizeName)
    {
        var match = AnnotationToolExtensions.PencilSizes.FirstOrDefault(s =>
            string.Equals(s.Name, sizeName, StringComparison.OrdinalIgnoreCase));
        var width = match.Name is null ? 2.5 : match.Width;
        var style = ViewerPreferences.GetAnnotationStyle(AnnotationKind.Pencil);
        ViewerPreferences.SetAnnotationStyle(AnnotationKind.Pencil, style with { BorderWidth = width });
        await UseAnnotationTool(AnnotationTool.Pencil);
    }

    public AnnotationViewModel? HitTestAnnotation(int pageIndex, Point point)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
            return null;

        AnnotationViewModel? markup = null;
        foreach (var annotation in Pages[pageIndex].Annotations.Reverse())
        {
            if (annotation.IsEditing && annotation.Kind != AnnotationKind.Note)
                continue;
            if (!HitBounds(annotation.Model, point))
                continue;
            if (!annotation.Model.IsMarkup)
                return annotation;
            markup ??= annotation;
        }

        return markup;
    }

    public async Task ChangeMarkupKindAsync(AnnotationViewModel annotation, AnnotationKind kind)
    {
        if (!annotation.Model.IsMarkup ||
            kind is not (AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.StrikeOut or AnnotationKind.Squiggly) ||
            annotation.Kind == kind)
            return;

        var before = annotation.Model;
        var after = before with { Kind = kind, Modified = DateTimeOffset.Now };
        try
        {
            var saved = await RewriteKindAsync(annotation, after);
            PushHistory([new AnnotationChange(before, saved)], saved.Id);
            MarkupChromeRequested?.Invoke(annotation);
        }
        catch (Exception)
        {
            _setStatus("Could not change the markup");
        }
    }

    public static bool HitBounds(PdfAnnotation annotation, Point point)
    {
        if (annotation.IsMarkup)
            return annotation.Quads.Any(q => q.Inflate(1).Contains(point));

        if (annotation.Kind.IsPathShape() && annotation.Points.Count >= 2)
        {
            var pad = Math.Max(6, annotation.Style.BorderWidth * 2);
            if (ShapeGeometry.DistanceToPath(annotation.Points, point) <= pad)
                return true;
        }

        return annotation.Bounds.Inflate(annotation.Kind == AnnotationKind.Note ? 2 : 1).Contains(point);
    }

    public static AnnotationHandle HitHandle(PdfAnnotation annotation, Point point, double handleSize)
    {
        if (annotation.Kind is AnnotationKind.Note || annotation.IsMarkup)
            return AnnotationHandle.None;

        var b = annotation.Bounds;
        var h = handleSize;
        (AnnotationHandle Handle, Point At)[] handles =
        [
            (AnnotationHandle.TopLeft, b.TopLeft),
            (AnnotationHandle.Top, new Point(b.Center.X, b.Top)),
            (AnnotationHandle.TopRight, b.TopRight),
            (AnnotationHandle.Right, new Point(b.Right, b.Center.Y)),
            (AnnotationHandle.BottomRight, b.BottomRight),
            (AnnotationHandle.Bottom, new Point(b.Center.X, b.Bottom)),
            (AnnotationHandle.Left, new Point(b.Left, b.Center.Y)),
            (AnnotationHandle.BottomLeft, b.BottomLeft)
        ];

        foreach (var (handle, at) in handles)
        {
            if (new Rect(at.X - h, at.Y - h, h * 2, h * 2).Contains(point))
                return handle;
        }

        return AnnotationHandle.None;
    }

    public void SelectAnnotation(AnnotationViewModel annotation, bool add)
    {
        if (!add)
            ResetAnnotationSelection();

        if (!_selected.Contains(annotation))
        {
            annotation.IsSelected = true;
            _selected.Add(annotation);
        }

        HasSelectedAnnotation = _selected.Count > 0;
        Format.Sync();
        if (!add)
        {
            NotePopupRequested?.Invoke(annotation.Kind == AnnotationKind.Note ? annotation : null);
            MarkupChromeRequested?.Invoke(annotation.Model.IsMarkup || annotation.Model.IsShape ? annotation : null);
        }
    }

    public void ClearAnnotationSelection()
    {
        ResetAnnotationSelection();
        HasSelectedAnnotation = false;
        Format.Sync();
        NotePopupRequested?.Invoke(null);
        MarkupChromeRequested?.Invoke(null);
    }

    private void ResetAnnotationSelection()
    {
        foreach (var annotation in _selected)
            annotation.IsSelected = false;
        _selected.Clear();
    }

    public async Task EnsureAnnotationsAsync(PdfPageViewModel page)
    {
        if (page.AnnotationsLoaded || _disposed)
            return;

        page.AnnotationsLoaded = true;
        try
        {
            var list = await _session.GetAnnotationsAsync(page.Index);
            if (_disposed)
                return;

            page.Annotations.Clear();
            foreach (var model in list)
                page.Annotations.Add(new AnnotationViewModel(model));
        }
        catch (Exception)
        {
            page.AnnotationsLoaded = false;
        }
    }

    public async Task DuplicateAnnotationAsync(AnnotationViewModel source)
    {
        var clone = Offset(source.Model, new Vector(12, 12)) with { Id = PdfAnnotation.NewId() };
        await AddAnnotationAsync(clone);
    }

    public async Task<AnnotationViewModel?> AddAnnotationAsync(PdfAnnotation annotation, bool beginEdit = false)
    {
        try
        {
            var saved = await _session.AddAnnotationAsync(annotation);
            var view = new AnnotationViewModel(saved) { IsNew = beginEdit };
            Pages[saved.PageIndex].Annotations.Add(view);
            PushHistory([new AnnotationChange(null, saved)], saved.Id);
            if (saved.IsMarkup)
                ClearAnnotationSelection();
            else
                SelectAnnotation(view, add: false);
            RefreshPage(Pages[saved.PageIndex]);
            _setStatus($"{saved.Kind.DisplayName()} added");
            if (beginEdit)
                await BeginEditAsync(view);
            FinishAnnotationTool();
            return view;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (Exception)
        {
            _setStatus($"Could not add the {annotation.Kind.DisplayName().ToLowerInvariant()}");
            return null;
        }
    }

    public PdfAnnotation CreateNote(int pageIndex, Point topLeft) => new()
    {
        Id = PdfAnnotation.NewId(),
        PageIndex = pageIndex,
        Kind = AnnotationKind.Note,
        Bounds = new Rect(topLeft, new Size(NoteSize, NoteSize)),
        Author = Environment.UserName,
        Style = ViewerPreferences.GetAnnotationStyle(AnnotationKind.Note)
    };

    public PdfAnnotation CreateTypewriter(int pageIndex, Point topLeft) => new()
    {
        Id = PdfAnnotation.NewId(),
        PageIndex = pageIndex,
        Kind = AnnotationKind.Typewriter,
        Bounds = new Rect(topLeft, new Size(AppearanceBuilder.MinBoxWidth, AppearanceBuilder.LineHeight(ViewerPreferences.GetAnnotationStyle(AnnotationKind.Typewriter)) + AppearanceBuilder.TypewriterPadding * 2)),
        Author = Environment.UserName,
        Style = ViewerPreferences.GetAnnotationStyle(AnnotationKind.Typewriter)
    };

    public PdfAnnotation CreateTextbox(int pageIndex, Rect bounds) => new()
    {
        Id = PdfAnnotation.NewId(),
        PageIndex = pageIndex,
        Kind = AnnotationKind.Textbox,
        Bounds = NormalizeBox(bounds),
        Author = Environment.UserName,
        Style = ViewerPreferences.GetAnnotationStyle(AnnotationKind.Textbox)
    };

    public PdfAnnotation CreateClosedShape(AnnotationKind kind, int pageIndex, Rect bounds)
    {
        var box = NormalizeShapeBox(bounds);
        var style = ViewerPreferences.GetAnnotationStyle(kind);
        var baseAnnot = new PdfAnnotation
        {
            Id = PdfAnnotation.NewId(),
            PageIndex = pageIndex,
            Kind = kind,
            Bounds = box,
            Author = Environment.UserName,
            Style = style
        };

        if (kind is AnnotationKind.Polygon or AnnotationKind.Cloud)
            return ShapeGeometry.WithGeometry(baseAnnot, ShapeGeometry.RectPoints(box));

        return baseAnnot;
    }

    public PdfAnnotation CreateLineShape(AnnotationKind kind, int pageIndex, Point start, Point end)
    {
        var style = ViewerPreferences.GetAnnotationStyle(kind);
        return ShapeGeometry.WithGeometry(new PdfAnnotation
        {
            Id = PdfAnnotation.NewId(),
            PageIndex = pageIndex,
            Kind = kind,
            Bounds = default,
            Author = Environment.UserName,
            Style = style
        }, ShapeGeometry.LinePoints(start, end));
    }

    public PdfAnnotation CreateVertexShape(AnnotationKind kind, int pageIndex, IReadOnlyList<Point> vertices)
    {
        var style = ViewerPreferences.GetAnnotationStyle(kind);
        IReadOnlyList<Point> points = kind == AnnotationKind.Arc && vertices.Count >= 3
            ? ShapeGeometry.ArcThrough(vertices[0], vertices[1], vertices[2])
            : vertices.ToList();
        return ShapeGeometry.WithGeometry(new PdfAnnotation
        {
            Id = PdfAnnotation.NewId(),
            PageIndex = pageIndex,
            Kind = kind,
            Bounds = default,
            Author = Environment.UserName,
            Style = style
        }, points);
    }

    public PdfAnnotation CreatePencil(int pageIndex, IReadOnlyList<Point> stroke)
    {
        var style = ViewerPreferences.GetAnnotationStyle(AnnotationKind.Pencil);
        return ShapeGeometry.WithGeometry(new PdfAnnotation
        {
            Id = PdfAnnotation.NewId(),
            PageIndex = pageIndex,
            Kind = AnnotationKind.Pencil,
            Bounds = default,
            Author = Environment.UserName,
            Style = style
        }, stroke.ToList(), style.BorderWidth);
    }

    public async Task EraseAtAsync(int pageIndex, Point point, double radius)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
            return;

        AnnotationViewModel? hit = null;
        foreach (var annotation in Pages[pageIndex].Annotations.Reverse())
        {
            if (!HitBounds(annotation.Model, point))
                continue;
            hit = annotation;
            break;
        }

        if (hit is null)
            return;

        if (hit.Kind == AnnotationKind.Pencil)
        {
            var before = hit.Model;
            var onStroke = ShapeGeometry.DistanceToPath(before.Points, point) <= radius;
            var next = onStroke ? [] : ShapeGeometry.EraseNear(before.Points, point, radius);
            if (onStroke || next.Count < 2)
            {
                SelectAnnotation(hit, add: false);
                await DeleteSelectedAnnotations();
                return;
            }

            var after = ShapeGeometry.WithGeometry(before, next, before.Style.BorderWidth);
            await WriteUpdateAsync(hit, before, after, before.Id + ":erase", StyleMergeWindow);
            return;
        }

        if (hit.Model.IsShape)
        {
            SelectAnnotation(hit, add: false);
            await DeleteSelectedAnnotations();
        }
    }

    [RelayCommand]
    public async Task MarkupSelection(string? kindName)
    {
        if (!Enum.TryParse(kindName, out AnnotationKind kind) ||
            kind is not (AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.StrikeOut or AnnotationKind.Squiggly))
            return;

        if (SelectionPageIndex < 0 || Pages[SelectionPageIndex].SelectionRects is not { Count: > 0 } rects)
        {
            AnnotationTool = kind switch
            {
                AnnotationKind.Underline => AnnotationTool.Underline,
                AnnotationKind.StrikeOut => AnnotationTool.StrikeOut,
                AnnotationKind.Squiggly => AnnotationTool.Squiggly,
                _ => AnnotationTool.Highlight
            };
            CommentRibbonRequested?.Invoke();
            Format.Sync();
            _setStatus("Drag across the text to mark it");
            return;
        }

        var union = rects[0];
        foreach (var rect in rects)
            union = union.Union(rect);

        await AddAnnotationAsync(new PdfAnnotation
        {
            Id = PdfAnnotation.NewId(),
            PageIndex = SelectionPageIndex,
            Kind = kind,
            Bounds = union,
            Quads = rects.ToList(),
            Style = ViewerPreferences.GetAnnotationStyle(kind)
        });
        ClearSelection();
    }

    public async Task BeginEditAsync(AnnotationViewModel annotation)
    {
        if (annotation.Kind == AnnotationKind.Note)
        {
            SelectAnnotation(annotation, add: false);
            return;
        }

        if (annotation.IsEditing)
            return;

        SelectAnnotation(annotation, add: false);
        annotation.IsEditing = true;
        try
        {
            await _session.SetAnnotationHiddenAsync(annotation.PageIndex, annotation.Id, true);
            RefreshPage(Pages[annotation.PageIndex]);
        }
        catch (Exception)
        {
            annotation.IsEditing = false;
            return;
        }

        if (annotation.Model.IsFreeText)
            TextEditRequested?.Invoke(annotation);
    }

    public async Task SaveNoteContentsAsync(AnnotationViewModel annotation, string contents)
    {
        if (annotation.Kind != AnnotationKind.Note)
            return;

        if (annotation.IsNew && string.IsNullOrWhiteSpace(contents))
            return;

        var before = annotation.Model;
        if (before.Contents == contents)
            return;

        var after = before with { Contents = contents, Modified = DateTimeOffset.Now };
        annotation.IsNew = false;
        await WriteUpdateAsync(annotation, before, after, mergeKey: before.Id);
    }

    public async Task SetPopupBoundsAsync(AnnotationViewModel annotation, Rect bounds)
    {
        var before = annotation.Model;
        if (before.PopupBounds == bounds)
            return;

        var after = before with { PopupBounds = bounds, Modified = DateTimeOffset.Now };
        await WriteUpdateAsync(annotation, before, after, before.Id + ":popup", StyleMergeWindow);
    }

    public async Task CloseNoteAsync(AnnotationViewModel annotation, string contents)
    {
        await SaveNoteContentsAsync(annotation, contents);
        annotation.IsNew = false;
    }

    public async Task CommitEditAsync(AnnotationViewModel annotation, string contents)
    {
        if (!annotation.IsEditing)
            return;

        var before = annotation.Model;
        var after = before with { Contents = contents, Modified = DateTimeOffset.Now };
        annotation.IsEditing = false;
        annotation.IsNew = false;
        await WriteUpdateAsync(annotation, before, after, mergeKey: before.Id);
        try
        {
            await _session.SetAnnotationHiddenAsync(annotation.PageIndex, annotation.Id, false);
        }
        catch (Exception) { }

        RefreshPage(Pages[annotation.PageIndex]);
    }

    public async Task CancelEditAsync(AnnotationViewModel annotation, bool deleteIfNew)
    {
        if (!annotation.IsEditing)
            return;

        annotation.IsEditing = false;
        if (deleteIfNew && annotation.IsNew)
        {
            await RemoveAnnotationCoreAsync(annotation, record: true);
            return;
        }

        try
        {
            await _session.SetAnnotationHiddenAsync(annotation.PageIndex, annotation.Id, false);
        }
        catch (Exception) { }

        RefreshPage(Pages[annotation.PageIndex]);
    }

    public async Task<bool> MoveOrResizeAsync(AnnotationViewModel annotation, PdfAnnotation after, PdfAnnotation? before = null)
    {
        before ??= annotation.Model;
        if (after.Kind == AnnotationKind.Note)
            after = after with { Bounds = new Rect(after.Bounds.TopLeft, new Size(NoteSize, NoteSize)) };
        if (before == after)
            return true;

        return await WriteUpdateAsync(annotation, before, after);
    }

    public async Task SetAnnotationHiddenAsync(AnnotationViewModel annotation, bool hidden)
    {
        try
        {
            await _session.SetAnnotationHiddenAsync(annotation.PageIndex, annotation.Id, hidden);
            RefreshPage(Pages[annotation.PageIndex]);
        }
        catch (Exception)
        {
        }
    }

    public async Task MoveSelectedAsync(Vector delta)
    {
        if (_selected.Count == 0 || (delta.X == 0 && delta.Y == 0))
            return;

        var changes = new List<AnnotationChange>();
        foreach (var annotation in _selected.ToList())
        {
            var before = annotation.Model;
            var after = Offset(before, delta);
            changes.Add(new AnnotationChange(before, after));
            annotation.Model = after;
        }

        await CommitUpdatesAsync(changes);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
    private async Task DeleteSelectedAnnotations()
    {
        var selected = _selected.ToList();
        ClearAnnotationSelection();
        var changes = new List<AnnotationChange>();
        foreach (var annotation in selected)
        {
            try
            {
                await _session.RemoveAnnotationAsync(annotation.PageIndex, annotation.Id);
                Pages[annotation.PageIndex].Annotations.Remove(annotation);
                changes.Add(new AnnotationChange(annotation.Model, null));
                RefreshPage(Pages[annotation.PageIndex]);
            }
            catch (Exception)
            {
                _setStatus("Could not delete the annotation");
            }
        }

        if (changes.Count > 0)
        {
            PushHistory(changes);
            _setStatus(changes.Count == 1 ? "Annotation deleted" : $"{changes.Count} annotations deleted");
        }
    }

    public async Task CopyMarkupTextAsync(AnnotationViewModel annotation)
    {
        if (SetClipboardTextAsync is null)
            return;

        try
        {
            string? text;
            if (annotation.Model.IsMarkup)
                text = await _session.GetTextInRectsAsync(annotation.PageIndex, annotation.Model.Quads);
            else if (annotation.Kind is AnnotationKind.Typewriter or AnnotationKind.Textbox)
                text = annotation.Model.Contents;
            else
                return;

            if (string.IsNullOrWhiteSpace(text))
            {
                _setStatus("No text to copy");
                return;
            }

            await SetClipboardTextAsync(text);
            _setStatus($"Copied {text.Length} characters");
        }
        catch (Exception)
        {
            _setStatus("Could not copy the text");
        }
    }

    public Task<Rect> MeasureFreeTextAsync(PdfAnnotation annotation) =>
        _session.MeasureFreeTextAsync(annotation);

    public async Task PatchStyleAsync(Func<AnnotationStyle, AnnotationStyle> patch, string? mergeKey = null, AnnotationViewModel? target = null)
    {
        if (target is not null && !_selected.Contains(target))
            SelectAnnotation(target, add: false);

        if (_selected.Count == 0)
        {
            var kind = AnnotationTool.Kind() ?? target?.Kind;
            if (kind is { } k)
            {
                ViewerPreferences.SetAnnotationStyle(k, patch(ViewerPreferences.GetAnnotationStyle(k)));
                Format.Sync();
            }

            return;
        }

        var changes = new List<AnnotationChange>();
        foreach (var annotation in _selected.ToList())
        {
            var before = annotation.Model;
            var after = before with { Style = patch(before.Style), Modified = DateTimeOffset.Now };
            if (before.Kind == AnnotationKind.Note)
                after = after with { Bounds = new Rect(before.Bounds.TopLeft, new Size(NoteSize, NoteSize)) };
            changes.Add(new AnnotationChange(before, after));
            annotation.Model = after;
        }

        var key = mergeKey is null ? null : mergeKey + ":" + string.Join(',', _selected.Select(a => a.Id));
        await CommitUpdatesAsync(changes, key, StyleMergeWindow);
        if (_selected.Count == 1)
            ViewerPreferences.SetAnnotationStyle(_selected[0].Kind, _selected[0].Model.Style);
        Format.Sync();
    }

    public async Task ArrangeSelectedAsync(AnnotationArrange arrange)
    {
        if (_selected.Count == 0)
            return;

        var items = _selected.Select(a => a.Model).ToList();
        var page = Pages[items[0].PageIndex];
        var pageSize = new Size(page.WidthPoints, page.HeightPoints);
        IReadOnlyList<Rect> next = arrange switch
        {
            AnnotationArrange.PageCenter when items.Count == 1 =>
                [Centered(items[0].Bounds, pageSize)],
            AnnotationArrange.Left => AlignX(items, items.Min(i => i.Bounds.X)),
            AnnotationArrange.Right => AlignX(items, right: items.Max(i => i.Bounds.Right)),
            AnnotationArrange.Center => AlignX(items, center: items.Average(i => i.Bounds.Center.X)),
            AnnotationArrange.Top => AlignY(items, items.Min(i => i.Bounds.Y)),
            AnnotationArrange.Bottom => AlignY(items, bottom: items.Max(i => i.Bounds.Bottom)),
            AnnotationArrange.Middle => AlignY(items, middle: items.Average(i => i.Bounds.Center.Y)),
            AnnotationArrange.DistributeH => Distribute(items, horizontal: true),
            AnnotationArrange.DistributeV => Distribute(items, horizontal: false),
            _ => items.Select(i => i.Bounds).ToList()
        };

        var changes = new List<AnnotationChange>();
        for (int i = 0; i < items.Count; i++)
        {
            var before = items[i];
            var bounds = next[i];
            if (bounds == before.Bounds)
                continue;
            var after = Offset(before, bounds.TopLeft - before.Bounds.TopLeft);
            if (after.Bounds == before.Bounds && after.Points == before.Points)
                continue;
            changes.Add(new AnnotationChange(before, after));
        }

        foreach (var change in changes)
        {
            if (FindAnnotation(change.Id) is { } view)
                view.Model = change.After!;
        }

        await CommitUpdatesAsync(changes);
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private Task Undo() => ApplyStepAsync(_undo.PopUndo(), reverse: true);

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private Task Redo() => ApplyStepAsync(_undo.PopRedo(), reverse: false);

    private Task ApplyStepAsync(EditStep? step, bool reverse) => step switch
    {
        AnnotationEdit edit => ApplyHistoryAsync(edit.Changes, reverse),
        TextEditStep edit => ApplyTextRevisionAsync(edit.Revision, reverse),
        _ => Task.CompletedTask
    };

    private async Task ApplyHistoryAsync(IReadOnlyList<AnnotationChange>? changes, bool reverse)
    {
        if (changes is null || changes.Count == 0)
            return;

        _applyingHistory = true;
        try
        {
            var ordered = reverse ? changes.Reverse() : changes;
            foreach (var change in ordered)
            {
                var to = reverse ? change.Before : change.After;
                var from = reverse ? change.After : change.Before;
                if (to is null && from is not null)
                    await RemoveByIdAsync(from);
                else if (from is null && to is not null)
                    await ReaddAsync(to);
                else if (to is not null)
                    await RewriteAsync(to);
            }
        }
        catch (Exception)
        {
            _setStatus("Could not undo that change");
        }
        finally
        {
            _applyingHistory = false;
            Format.Sync();
        }
    }

    private async Task ReaddAsync(PdfAnnotation annotation)
    {
        var saved = await _session.AddAnnotationAsync(annotation);
        Pages[saved.PageIndex].Annotations.Add(new AnnotationViewModel(saved));
        RefreshPage(Pages[saved.PageIndex]);
    }

    private async Task RemoveByIdAsync(PdfAnnotation annotation)
    {
        await _session.RemoveAnnotationAsync(annotation.PageIndex, annotation.Id);
        if (FindAnnotation(annotation.Id) is { } view)
        {
            view.IsSelected = false;
            _selected.Remove(view);
            Pages[annotation.PageIndex].Annotations.Remove(view);
        }

        HasSelectedAnnotation = _selected.Count > 0;
        RefreshPage(Pages[annotation.PageIndex]);
    }

    private async Task RewriteAsync(PdfAnnotation annotation)
    {
        if (FindAnnotation(annotation.Id) is { } existing && existing.Kind != annotation.Kind)
        {
            await RewriteKindAsync(existing, annotation);
            return;
        }

        var saved = await _session.UpdateAnnotationAsync(annotation);
        if (FindAnnotation(saved.Id) is { } view)
            view.Model = saved;
        RefreshPage(Pages[saved.PageIndex]);
    }

    private async Task<PdfAnnotation> RewriteKindAsync(AnnotationViewModel annotation, PdfAnnotation after)
    {
        await _session.RemoveAnnotationAsync(after.PageIndex, after.Id);
        var saved = await _session.AddAnnotationAsync(after);
        annotation.Model = saved;
        RefreshPage(Pages[saved.PageIndex]);
        return saved;
    }

    private async Task<bool> WriteUpdateAsync(AnnotationViewModel annotation, PdfAnnotation before, PdfAnnotation after, string? mergeKey = null, TimeSpan? mergeWindow = null)
    {
        annotation.Model = after;
        return await CommitUpdatesAsync([new AnnotationChange(before, after)], mergeKey,
            mergeWindow ?? (mergeKey is null ? null : NewAnnotationMergeWindow));
    }

    private async Task<bool> CommitUpdatesAsync(List<AnnotationChange> changes, string? mergeKey = null, TimeSpan? mergeWindow = null)
    {
        if (changes.Count == 0)
            return true;

        try
        {
            foreach (var change in changes)
            {
                if (change.After is null)
                    continue;
                var saved = await _session.UpdateAnnotationAsync(change.After);
                if (FindAnnotation(saved.Id) is { } view)
                    view.Model = saved;
                RefreshPage(Pages[saved.PageIndex]);
            }

            PushHistory(changes, mergeKey, mergeWindow);
            return true;
        }
        catch (Exception)
        {
            _setStatus("Could not update the annotation");
            return false;
        }
    }

    private async Task RemoveAnnotationCoreAsync(AnnotationViewModel annotation, bool record)
    {
        try
        {
            await _session.RemoveAnnotationAsync(annotation.PageIndex, annotation.Id);
            annotation.IsSelected = false;
            _selected.Remove(annotation);
            HasSelectedAnnotation = _selected.Count > 0;
            Pages[annotation.PageIndex].Annotations.Remove(annotation);
            if (record)
                PushHistory([new AnnotationChange(annotation.Model, null)], annotation.Id);
            RefreshPage(Pages[annotation.PageIndex]);
        }
        catch (Exception)
        {
            _setStatus("Could not remove the annotation");
        }
    }

    private void PushHistory(IReadOnlyList<AnnotationChange> changes, string? mergeKey = null, TimeSpan? mergeWindow = null)
    {
        if (_applyingHistory)
            return;

        _undo.Push(changes, mergeKey, mergeWindow);
        IsModified = true;
    }

    private AnnotationViewModel? FindAnnotation(string id)
    {
        foreach (var page in Pages)
        {
            foreach (var annotation in page.Annotations)
            {
                if (annotation.Id == id)
                    return annotation;
            }
        }

        return null;
    }

    public static PdfAnnotation Offset(PdfAnnotation annotation, Vector delta)
    {
        var quads = annotation.Quads.Count == 0 ? annotation.Quads : annotation.Quads.Select(q => new Rect(q.TopLeft + delta, q.Size)).ToList();
        if (annotation.Points.Count > 0)
        {
            return ShapeGeometry.WithGeometry(
                annotation with { Quads = quads },
                ShapeGeometry.Offset(annotation.Points, delta),
                annotation.Style.BorderWidth);
        }

        var bounds = new Rect(annotation.Bounds.TopLeft + delta, annotation.Bounds.Size);
        if (annotation.Kind == AnnotationKind.Note)
            bounds = new Rect(bounds.TopLeft, new Size(NoteSize, NoteSize));
        return annotation with
        {
            Bounds = bounds,
            Quads = quads,
            Modified = DateTimeOffset.Now
        };
    }

    public static PdfAnnotation Resize(PdfAnnotation annotation, AnnotationHandle handle, Point start, Point current)
    {
        var delta = current - start;
        var b = annotation.Bounds;
        var left = b.Left;
        var top = b.Top;
        var right = b.Right;
        var bottom = b.Bottom;
        if (handle is AnnotationHandle.Left or AnnotationHandle.TopLeft or AnnotationHandle.BottomLeft)
            left += delta.X;
        if (handle is AnnotationHandle.Right or AnnotationHandle.TopRight or AnnotationHandle.BottomRight)
            right += delta.X;
        if (handle is AnnotationHandle.Top or AnnotationHandle.TopLeft or AnnotationHandle.TopRight)
            top += delta.Y;
        if (handle is AnnotationHandle.Bottom or AnnotationHandle.BottomLeft or AnnotationHandle.BottomRight)
            bottom += delta.Y;

        var bounds = annotation.IsFreeText
            ? NormalizeBox(new Rect(new Point(left, top), new Point(right, bottom)))
            : NormalizeShapeBox(new Rect(new Point(left, top), new Point(right, bottom)));

        if (annotation.Points.Count > 0)
        {
            var points = ShapeGeometry.ScaleToBounds(annotation.Points, annotation.Bounds, bounds);
            return ShapeGeometry.WithGeometry(annotation, points, annotation.Style.BorderWidth);
        }

        return annotation with { Bounds = bounds, Modified = DateTimeOffset.Now };
    }

    private static Rect NormalizeBox(Rect bounds)
    {
        var width = Math.Max(AppearanceBuilder.MinBoxWidth, Math.Abs(bounds.Width));
        var height = Math.Max(16, Math.Abs(bounds.Height));
        return new Rect(Math.Min(bounds.X, bounds.X + bounds.Width), Math.Min(bounds.Y, bounds.Y + bounds.Height), width, height);
    }

    private static Rect NormalizeShapeBox(Rect bounds)
    {
        var width = Math.Max(4, Math.Abs(bounds.Width));
        var height = Math.Max(4, Math.Abs(bounds.Height));
        return new Rect(Math.Min(bounds.X, bounds.X + bounds.Width), Math.Min(bounds.Y, bounds.Y + bounds.Height), width, height);
    }

    private static Rect Centered(Rect bounds, Size page)
    {
        var x = Math.Max(0, (page.Width - bounds.Width) / 2);
        var y = Math.Max(0, (page.Height - bounds.Height) / 2);
        return new Rect(x, y, bounds.Width, bounds.Height);
    }

    private static List<Rect> AlignX(List<PdfAnnotation> items, double? left = null, double? right = null, double? center = null)
    {
        var result = new List<Rect>(items.Count);
        foreach (var item in items)
        {
            var x = left ?? (right is { } r ? r - item.Bounds.Width : center!.Value - item.Bounds.Width / 2);
            result.Add(new Rect(x, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height));
        }

        return result;
    }

    private static List<Rect> AlignY(List<PdfAnnotation> items, double? top = null, double? bottom = null, double? middle = null)
    {
        var result = new List<Rect>(items.Count);
        foreach (var item in items)
        {
            var y = top ?? (bottom is { } b ? b - item.Bounds.Height : middle!.Value - item.Bounds.Height / 2);
            result.Add(new Rect(item.Bounds.X, y, item.Bounds.Width, item.Bounds.Height));
        }

        return result;
    }

    private static List<Rect> Distribute(List<PdfAnnotation> items, bool horizontal)
    {
        var indexed = items.Select((item, i) => (item, i)).ToList();
        indexed.Sort((a, b) => horizontal
            ? a.item.Bounds.X.CompareTo(b.item.Bounds.X)
            : a.item.Bounds.Y.CompareTo(b.item.Bounds.Y));

        var first = horizontal ? indexed[0].item.Bounds.X : indexed[0].item.Bounds.Y;
        var last = horizontal
            ? indexed[^1].item.Bounds.Right
            : indexed[^1].item.Bounds.Bottom;
        var used = indexed.Sum(t => horizontal ? t.item.Bounds.Width : t.item.Bounds.Height);
        var gap = indexed.Count > 1 ? (last - first - used) / (indexed.Count - 1) : 0;
        var pos = first;
        var placed = new Rect[items.Count];
        foreach (var (item, i) in indexed)
        {
            placed[i] = horizontal
                ? new Rect(pos, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height)
                : new Rect(item.Bounds.X, pos, item.Bounds.Width, item.Bounds.Height);
            pos += (horizontal ? item.Bounds.Width : item.Bounds.Height) + gap;
        }

        return placed.ToList();
    }
}

public enum AnnotationHandle
{
    None,
    Move,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left
}
