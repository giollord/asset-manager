# Tasks

## 1. Page title in the app bar

- [x] 1.1 Add a scoped `PageTitleState` and render "Asset Manager / <title>" in `MainLayout`'s app bar (D1); verify with a `MainLayoutTests` case that navigating to Sources shows "Asset Manager / Sources"
- [x] 1.2 Set the title from Dashboard, Browse, Collections, Sources, Import, Jobs, Settings and NotFound, and remove their `Typo.h4` page headings; verify with a bUnit test per page that no `h4` page title is rendered and the app bar title matches
- [x] 1.3 Check that the title text stays in the window drag region (not `no-drag`), and verify by dragging the window by the title in the desktop app (manual check, noted in the PR)

## 2. Sources tree and scrolling

- [x] 2.1 Add `ParentId` to `SourceCount` in `CatalogStatsService.ComputeSourcesAsync`; verify with a `CatalogStatsTests` case on nested sources
- [x] 2.2 Replace the flat list on `Sources.razor` with a collapsible tree (D2): expand/collapse, ancestors of the selected source expanded, filter that keeps matching branches; verify with `SourcesPageTests` for nested display, collapse, filter and deep-link selection
- [x] 2.3 Make the tree pane sticky, full height below the app bar and independently scrolling, with the details scrolling in the content area (D2, `app.css`); verify with a bUnit markup assertion on the pane classes and a manual check with a long source list and long details

## 3. Browse source filter

- [x] 3.1 Write a failing `BrowseTests` case: picking two same-named "Unity Sample" sources in turn changes `SourceId` in the query/URL and the results (D3)
- [x] 3.2 Label sources with their parent path in tree order, and fix the selection (switch to an id-keyed autocomplete if `MudSelect` still matches by text); verify that the 3.1 test passes and that "Show assets" from Sources preselects the labelled entry

## 4. Backups

- [x] 4.1 Add `SingleInstance` and `ResumeOnStart` per-type options to `JobQueue` (D5); verify with `JobQueueTests`: a second enqueue returns the existing id, and an interrupted non-resumable job becomes Cancelled ("interrupted") at start
- [x] 4.2 Register `catalog.backup` as single-instance and non-resumable; upgrade a pending automatic request to manual; show "A backup is already running" in `BackupSettings`; verify with `BackupSettingsTests` and `CatalogBackupTests`
- [x] 4.3 Implement the pinned-snapshot chunked file copy with byte progress, `BackgroundIo` yielding and cancellation, plus the stepped backup API fallback (D4); verify with `CatalogBackupTests`: consistent copy while another connection writes, cancel within 2 s leaves no files, progress reaches the total, fallback path used when the WAL stays non-empty
- [x] 4.4 Clean up leftover `<catalog>-*.amdb.tmp` and `-journal` files at startup and before each backup, without listing them; verify with a `CatalogBackupTests` case
- [x] 4.5 Time a backup of a copy of the 2.3 GB catalog on the E: drive and record the result in the PR (manual check against "Copy speed")

## 5. AI resume and queue numbers

- [x] 5.1 Make `EnrichSelectionAsync` process only `Pending` ids and start `Done` at `payload − pending`; do the same for the import item pass (D6); verify with an `Ai` test that resumes a half-done job and asserts no request for enriched assets and the done/total
- [x] 5.2 Compute `AiQueue.StatusAsync` from the active AI jobs' persisted progress, with "waiting without a job" coverage per job (D7); verify with tests matching the spec scenarios "Queue matches the job" and "Numbers after a restart"
- [x] 5.3 Add "Enrich now" and "Clear" for uncovered pending assets to the Jobs page AI panel; verify with `JobsPageTests`

## 6. Kenney render correctness

- [x] 6.1 Add Kenney `roadTile_242`/`roadTile_250` (glTF and OBJ+MTL, CC0) as test fixtures, and a test that converts them through `ModelAnalyzer` → `GlbWriter` and checks per-primitive material names and colours against the source files (D8)
- [x] 6.2 Find the root cause among D8's hypotheses (sidedness, colour space, material index mapping, cross-file keys) and fix each confirmed one, with a regression test for each; record the findings in design.md under D8
- [x] 6.3 Re-render the two tiles through the preview renderer and compare them visually with Kenney's `Preview.png`; attach before/after thumbnails to the PR

## 7. Small images enlarged with sharp pixels

- [x] 7.1 Add the `.preview-image`/`.preview-pixelated` styles and apply them on `AssetCard`, `AssetDetailsDrawer`, `OriginalViewer` and the turntables, choosing pixelated when the natural size is below the display box (D9); verify with bUnit tests that an 8×8 image gets the pixelated class and a 512×512 one does not
- [x] 7.2 Make `spriteViewer.js` upscale small sheets to fit; verify manually with an 8×8 tile and a 16×8 sprite

## 8. Model card hover turntable

- [x] 8.1 Return only the primary ring's views from `PreviewQueries` for cards; verify with a `ModelTurntableTests` case for 3×8 renders and for renders from older settings
- [x] 8.2 Add `cardTurntable.js` (pointer x → azimuth over the image, ring animation when the pointer is on the card but off the image, primary view on leave) and wire it into `AssetCard`, including the Space spin (D10); verify with a bUnit test of the wiring and a manual check of the three hover scenarios

## 9. 3D viewer: view modes and axes indicator

- [x] 9.1 Add the `ViewerGeometry`, `ViewerColor` and `ViewerFaces` app settings with defaults; verify with a `SettingsTests` round-trip test
- [x] 9.2 Implement `setViewMode` in `modelRenderer.js` (wireframe overlay/only with a theme-contrasting colour, textured/colours/grey, both/front/back-face checker) and a toolbar in `ModelViewer` (D11); verify manually on a model with inverted faces in the light and dark themes, and with a bUnit test that the chosen modes are passed and kept
- [x] 9.3 Add the axes indicator canvas left of the rotation buttons, driven by the orientation and by the viewer camera, and colour the X/Y/Z buttons; verify with a bUnit test of the button colours and the indicator's rotation parameters after "X +90°", plus a manual orbit check

## 10. Details switch to the live 3D view

- [x] 10.1 Load the viewer in the background on opening a model's details, switch when ready unless the user has interacted, stay silently on the renders when the original is unavailable, and cancel on asset change (D15); verify with bUnit tests for all four spec scenarios, using a fake `PreviewService`

## 11. STL and other formats without materials

- [x] 11.1 Skip texture matching, AI texture judging and the "textures missing" flag for formats without materials or UVs (D14); verify with a `Processing` test that imports an STL next to a matching texture and asserts no attachment, suggestion, AI request or flag

## 12. Texture atlas variants

- [x] 12.1 Add `TextureNames.AtlasFamily` and atlas candidates (same family, same size) to the viewer request (D12); verify with unit tests on Synty-style names (`_01_A`, `_02_A`, `_Texture_1`) and negative cases
- [x] 12.2 Add the atlas picker to the viewer and "Use for this model" through the user texture path; verify with a bUnit test that switching does not save, and that "Use for this model" attaches with origin "user" and queues a re-render

## 13. Format variants

- [x] 13.1 Add the `Variant` file role, `VariantOfFileId` and the alignment columns, with one new EF migration; verify with `CatalogSchemaTests`
- [x] 13.2 Implement `VariantGrouper` in staging (same source, same stem, ±2 % triangles and sorted extents, primary by format order) (D13); verify with `Import` tests for the Kenney three-format layout, same name with different geometry, and different sources
- [x] 13.3 Compute the per-variant alignment from the 24 axis-aligned rotations and apply alignment plus orientation in `ViewerRequestAsync(assetId, fileId)`; verify with a `Processing` test that a Z-up FBX variant aligns to a Y-up glTF primary
- [x] 13.4 Add the variant switch to the viewer and the format list to the details; verify with bUnit tests
- [x] 13.5 Include all variants with their companions in copy, extract, drag-out and Unity export, and in full-text indexing of file names/paths; verify with `ExtractDialogTests`/exporter tests and an `AssetSearchTests` case for "OBJ format"
- [x] 13.6 Treat a variant group as one item in duplicate detection (keyed on the primary's hash); verify with a re-import test that skips the groups

## 14. Show in Explorer and copy path

- [x] 14.1 Implement `LocationResolver.RevealTarget` (walk into Explorer-browsable containers, stop at the first non-browsable one) and a full-path formatter (D16); verify with unit tests for plain, zip, zip→unitypackage and detached-drive cases
- [x] 14.2 Add "Show in Explorer" and "Copy path" to the card context menu and the details, disabled with a note when the drive is detached; verify with `AssetContextMenu` bUnit tests and a manual check that Explorer opens inside a zip on Windows 11

## 15. Integration check

- [x] 15.1 Run the full test suite (`dotnet test`) and `openspec validate usability-and-3d-fixes --strict`; both pass
- [x] 15.2 Clear the catalog, re-import the Kenney library and a Synty pack in the desktop app, and check end to end:
  - one asset per multi-format model
  - correct road tile renders
  - Sources tree and title bar
  - hover turntable
  - viewer modes and atlas switch
  - details auto-switch
  - a cancelled and a completed backup
  - an AI job resumed after a restart with consistent queue numbers

  Note the results in the PR.

## 16. Pack summaries after import

- [x] 16.1 Move the per-source pack pass out of `ImportEnricher.PackPassAsync` and add `SummarizeSourcesAsync` plus the `ai.summarize-sources` job (D17); verify with an `Ai` test that summarizes "No AI" sources (descriptions and pack tags set, assets still "not enriched", an already described source sends no request) and one that resumes with only the sources still without a summary
- [x] 16.2 Add `SourceSummaryService` (all sources or a subtree, no model → refuse) and the "Summarize N sources with AI" / "Summarize with AI" actions on the Sources page; verify with service tests for the subtree and the count, and `SourcesPageTests` that the buttons show only when something is left and queue the job

## 17. Queued imports

- [x] 17.1 Make `ImportJob` wait before scanning while an import with a lower job id is still before its commit and its job is active; stop dismissing earlier results on start, and return all undismissed results from `OpenSessionsAsync` (D18); verify with `Import` tests: a second queued import of the same folder skips the files as duplicates, an earlier failed import is not waited for, earlier results stay open
- [x] 17.2 Rework the import page: the form resets after "Start import", drops always go to the form, and an `ImportSessionCard` per open session shows progress, cancel/stop AI, resume, results and dismiss, plus "Dismiss all"; drop the running-import guard in `SyncResults`; verify with `ImportPageTests` (form empty after start, two imports listed, results of both, dismiss) and the existing `SyncResultsTests`

## Workflow follow-up

- Archive the change with the `openspec-archive-change` skill after review.
