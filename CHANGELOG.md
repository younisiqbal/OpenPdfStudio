# Changelog

All notable changes to OpenPdfStudio are listed here.

## [Unreleased]

### Fixes

- Edit Text: edited paragraphs no longer have words running together; layout now uses real glyph advances instead of ink widths
- Edit Text: replacement text keeps the original size when the page scales its text (for example PDFs printed from a browser)
- Edit Text: characters missing from a PDF's embedded font subset no longer vanish; the run switches to a bundled font and the status says so
- Edit Text: clicking the last line of a paragraph edits the whole paragraph, including paragraphs with 1.5 line spacing
- Edit Text: a one-line field (such as an email on an invoice) grows into free space on its line instead of wrapping over the next line, and a warning appears if new text overlaps other text

## [0.6.0] - 2026-12-08

### Convert and OCR

- Create a PDF from images (PNG, JPEG, BMP, GIF, WebP) from Home, the Home tab, or File > Create PDF from Images
- Optional OCR embeds invisible text so image PDFs are searchable; Tesseract is the default, with Enhanced (PaddleOCR) installable from Settings on Windows

### Editing and annotations

- Edit Text tool for in-place page text edits, with Liberation fonts bundled for reliable embedding
- Draw shapes (rectangle, oval, polygon, cloud, arrow, line, polyline, arc) and pencil ink as PDF annotations
- Format panel and undo coverage for the new annotation kinds

### Updates

- Check for updates from Help or File; daily silent check against GitHub Releases, with a Windows setup path when a newer build is available

## [0.5.0] - 2026-11-13

### Compare

- Side-by-side PDF compare from Home, with Sync for linked scroll
- Text diffs on the page: **Differences** highlights changed words in red on both panes; **Matching** highlights shared words in green; optional no highlights
- **Whole documents** or **Selected pages** scope (pick left/right page, Use current, Compare)
- Sync in selected-pages mode keeps vertical position without forcing the same page index
- Redesigned Compare toolbar (two rows, clearer secondary buttons)
- Launch with `--compare left.pdf right.pdf`; second-instance handoff supports compare
- Fix crash when opening the Compare file picker dialog

## [0.4.1] - 2026-11-13

- Show the assembly/build version in the UI (footer and About)
- Remove the Add Comments card from the Home screen

## [0.4.0] - 2026-11-12

- PDF to Word and Word to PDF conversion
- Foxit-style document ribbon

## [0.3.0] - 2026-11-12

- Rebuild document view around a two-row command bar
- Custom title bar with square corners
- Hide app chrome on the home screen
- Light New Task home redesign and Recent sidebar
- Open PDFs dropped onto the window
- Organize pages inside the document tab
- Organize, Split, and Merge on the Edit ribbon
- Page layouts, bookmarks, snapshot, settings, and page tools

## [0.2.0] - 2026-10-28

- Word-style ribbon and customizable left rail
- Comment tools (notes, typewriter, text boxes, markup) with hover bar and colours
- Installers that register PDF opening (portable zips kept)
- Page context menu, paste/save, Read Mode, Full Screen, Print
- Page rulers (Ctrl+R)
- Find box, top search, and Advanced Search
- Move viewer tools and thumbnails to the left rail

## [0.1.0] - 2026-10-09

- Initial product website and release workflows
- Core PDF viewing and early studio features
