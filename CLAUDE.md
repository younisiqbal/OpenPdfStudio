# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

OpenPdfStudio is a cross-platform desktop PDF viewer/editor: a single .NET 10 project (`OpenPdfStudio.csproj`) using Avalonia 12 (Fluent theme) with CommunityToolkit.Mvvm. PDF work goes through PDFiumCore. Word conversion uses DocumentFormat.OpenXml and QuestPDF. OCR uses TesseractOCR, or optionally PaddleOCR (Windows only; its native runtimes are only referenced for `win*` RIDs).

## Commands

```bash
dotnet run                      # run the app (Debug includes Avalonia dev tools)
dotnet build -c Release
dotnet run -- --compare a.pdf b.pdf   # launch straight into Compare
```

If `dotnet` is not on PATH (standalone SDK install on this machine), call `C:\Program Files\dotnet\dotnet.exe` directly.

There is no unit test project and no linter config. Verification is done with headless smoke runs:

- `dotnet run -- --smoke-text-edit [path.pdf]` runs `Services/Pdf/Text/TextEditSmoke.cs`. It opens a temp copy, does a text edit, commits it, and checks the result. The exit code is non-zero on failure. `--smoke-wipe-diag [pdf]` is a related diagnostic. These run before the single-instance check and without a window (`Program.cs`).
- `testdata/` is gitignored and excluded from compilation. Locally it may contain `testdata/ShapeSmoke`, a console project that references the app and round-trips every shape annotation kind (`dotnet run --project testdata/ShapeSmoke -- some.pdf`), plus sample PDFs for Compare.

## Releases

The version lives in `<Version>` in `OpenPdfStudio.csproj`. Pushing a `v*` tag runs `.github/workflows/release.yml`. It publishes self-contained single-file builds for win-x64, linux-x64, and osx-arm64, then packages them: an Inno Setup installer (`packaging/windows/OpenPdfStudio.iss`), a `.deb`, and a `.dmg`. The release notes are the `## [x.y.z]` section of `CHANGELOG.md`, so add a changelog section matching the tag before releasing. `AppUpdateChecker` reads GitHub Releases and expects these asset names.

## Architecture

**PDFium threading is the core constraint.** PDFium is not thread-safe. Every PDFium call must run on the single `PdfiumWorker` thread (`Services/Pdf/PdfiumWorker.cs`) through `InvokeAsync` (high/low priority queues). Never touch an `Fpdf*` handle from another thread. Never block on a worker task from the UI/STA thread, because that deadlocks (the smoke path wraps itself in `Task.Run` for this reason).

**`PdfDocumentSession`** (`Services/Pdf/PdfDocumentSession*.cs`, partial class) is one open PDF. Its public methods are async and marshal onto the worker. It exposes coordinates in PDF points with a **top-left origin**, matching how pages are drawn, and converts to and from PDFium's bottom-left space internally. Each feature has its own partial file:
- `.Annotations`: annotation read/write. App-specific layout and style are stored as JSON under a private annotation key, `OPSData`, alongside the standard keys, so other readers still see normal annotations. Appearance streams are built in `Services/Pdf/Annotations/AppearanceBuilder.cs`.
- `.TextEdit` / `.GlyphLine`: in-place page text editing. Paragraph mode rewraps runs; GlyphLine mode edits absolute-positioned glyph lines. Bundled Liberation fonts (`Assets/Fonts`) are embedded for replacement text.
- `.Pages`: rotate, insert, delete, and reorder pages (Organize).
- `.Convert`: PDF to Word extraction (with `Services/Convert`).
- Saving writes to a temp file next to the target, then replaces it. `PdfSaver` P/Invokes `FPDF_SaveAsCopy` itself because PDFiumCore's binding has the wrong `unsigned long` width on Windows.

Rendering: `PdfPageRenderer` produces bitmaps. `PageBitmapCache` is a UI-thread LRU byte budget in which on-screen pages are pinned.

**MVVM layout.** `MainViewModel` (partials: `.Compare`, `.Convert`, `.Help`, `.Tools`) owns the open `Documents` tabs, the ribbon and rail state, and `CurrentPage` (Home vs document). `DocumentViewModel` (partials: `.Annotations`, `.Bookmarks`, `.Layout`, `.Organize`, `.TextEdit`) owns one session plus its `PdfPageViewModel`s. `ViewLocator` maps `XxxViewModel` to `XxxView` by name, so keep that naming. Dialogs are code-only classes in `Views/Dialogs`. On-page interaction (annotations, text selection, rulers) is drawn by custom controls in `Views/Controls`.

**Undo.** `AnnotationUndoStack` keeps one timeline shared by annotation changes (before/after `PdfAnnotation` snapshots; null means add or delete) and page-text edits.

**Adding an edit command.** It needs an entry in `Models/RailCatalog.cs` (which sets the rail order and pinning) and a button in the ribbon's Edit group (`Views/RibbonBar.axaml`).

**App startup** (`Program.cs`, `App.axaml.cs`): `SingleInstance` forwards a second launch's args (file paths, or a `compare|left|right` payload) to the running instance. `PdfLaunch` parses command-line files and `--compare`. QuestPDF's Community license and font settings are configured in `App.OnFrameworkInitializationCompleted`. On exit, `PdfiumWorker.Shutdown()` must run after documents are disposed.

**Platform-specific code** is guarded with `OperatingSystem.IsWindows()/IsLinux()/IsMacOS()`. Examples are printing (`WindowsPrintService` vs `CupsPrintService`), file association, the update installer path, and system fonts.

**Theming**: colors, icons, and control styles are in `Styles/*.axaml`. Theme variants (Dark, Light, System, Midnight, High Contrast) are in `Themes/AppThemes.cs`. Use the existing resource keys instead of hard-coded colors.

## Conventions

- User-facing features are documented in `README.md` (feature list and shortcut table) and in `CHANGELOG.md` per release. Update both when adding a feature.
- Work happens on the `studio` branch; `main` is the PR target.
