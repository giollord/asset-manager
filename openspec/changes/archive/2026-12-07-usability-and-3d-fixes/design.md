# Design

## Context

This change bundles 17 items; see proposal.md. Findings from the code and the user's live data (`E:\AssetManager\data`) shape the fixes:

- **Backups.** `CatalogBackupService.BackupAsync` runs `SqliteConnection.BackupDatabase` in one step inside `Task.Run(..., ct)`. Once started, the token is never checked again, so a running backup cannot be cancelled.
  - The log shows a 2.3 GB catalog taking about 4.5 minutes (13:58:55 → 14:03:30).
  - `BackupStartupTask` enqueues a new job whenever a backup is due. `JobQueue` also resumes an interrupted `catalog.backup` job on start, so one start can run two backups back to back. The backup folder holds `…-134912-auto.amdb.tmp` and `…-140330-auto.amdb.tmp` (with `-journal`) left over from interrupted runs.
- **AI resume.** Job 12 `ai.enrich` "AI enrichment of 57258 assets" has been `Running` since 2026-11-28 and is resumed at each start. `ImportEnricher.EnrichSelectionAsync` → `EnrichAssetsAsync` processes every id in the payload, whatever its `AiStatus`. Each resume therefore starts at 0 / 57,258 and enriches the already enriched 44,871 assets again.
- **AI queue vs jobs.** `AiQueue.StatusAsync` counts all `AiStatus.Pending` assets in the catalog (18,743). Its completed and failed counts live in memory and reset on restart. The job shows its own `Done/Total` from the restarted run. The two never agree.
- **Sources.**
  - `SourceCount` has no parent id, although `ComputeSourcesAsync` already loads `ParentSourceId`.
  - The Sources page renders a flat `MudList` in a pane with `max-height: calc(100vh - 140px)`.
  - The Browse source `MudSelect<long?>` lists flat names. The live catalog has 8 "Unity Sample" and 4 "Tiled Sample" sources, each nested in a different Kenney pack, plus pairs of same-named sources (for example ids 182/183, one with 0 assets).
- **Kenney renders.** For `roadTile_242`/`roadTile_250` the catalog has three assets each: glTF and OBJ from the zip, and OBJ from the nested unitypackage. The stored glTF thumbnails show overlapping, flickering faces and a dark strip that looks like a road across the water of `roadTile_242`, although that file has only the materials Grass, Stone and Water. The OBJ thumbnail of `roadTile_250` loses the Stone/Asphalt contrast.
  - Pipeline: Assimp import (`ModelAnalyzer`, `Triangulate | SortByPrimitiveType`) → `GlbWriter` (writes `ColorDiffuse` straight into `baseColorFactor`) → three.js in WebView (`modelRenderer.js` forces `m.side = THREE.DoubleSide` on every material).
- **Previews in the UI.** Images use `max-width/max-height: 100%`, so small images are never enlarged. Only `spriteViewer.js` knows `pixelated`.
- **Card hover.** `AssetCard.StartCycling` cycles through all views (every ring) every 700 ms while the pointer is anywhere over the preview.
- **Reveal.** `AssetExporter.RevealablePathAsync` returns only the outer file on disk, and `WindowsShellService.RevealAsync` runs `explorer /select,"<path>"`.
- **No migration.** The user will clear the catalog and re-import, so schema changes need a new EF migration for fresh catalogs but no data migration. Existing migrations stay as they are.

## Goals / Non-Goals

**Goals:**
- Fix the five reported bugs (backups, AI resume, AI numbers, Kenney renders, Browse source filter), with root causes found and covered by tests.
- Deliver the UI and 3D viewer improvements inside the existing MudBlazor + three.js stack, with no new dependencies.

**Non-Goals:**
- Migrating existing catalogs to the variant model. Old catalogs keep working, but their duplicate format assets stay until re-import.
- Grouping format variants across different sources (for example a zip and the unitypackage nested in it).
- Changing stored previews for view modes or atlas switching. Both are viewer-only until the user chooses "Use for this model".
- A full scene-graph inspector or per-mesh toggles in the viewer.

## Decisions

### D1. Page title in the app bar via Blazor sections
Each page renders `<AppPageTitle Title="…" />`. It sets the window title (`PageTitle`) and fills a `SectionContent` named `page-title`. `MainLayout` puts the matching `SectionOutlet` after "Asset Manager / " in the app bar, and the `Typo.h4` headings are removed from the pages. The separator hides when no page set a title (`:has` rule in `app.css`). The title text stays in the app bar's drag region; only buttons are `no-drag`.
- *Alternative*: a scoped title-state service. Rejected: it needs DI in every page test, while sections are built in and work when a page is rendered without the layout.
- *Alternative*: derive the title from the route. Rejected: detail views may later want "Sources / <name>".

### D2. Sources tree from `SourceCount` with `ParentId`
- Add `ParentId` to `SourceCount`. The page builds the tree client-side with a `MudTreeView`.
- Expanded state lives in the page and is seeded from the selected source's ancestor chain.
- Filtering keeps a node if it or any descendant matches, and auto-expands matches.

Layout: the page becomes a two-column flex. The left pane is `position: sticky; top: 0` with `height` equal to the content area height (the same calc as `.browse-filters`) and `overflow-y: auto`. The right column flows in the content scroll container. This reuses the Browse approach (design D3 of the earlier change) instead of adding a second scroll container for the details.

### D3. Browse source filter uses tree order and path labels
The labels come from the same `ParentId` data: `A › B › C`, with long middle parts elided. Items are ordered depth-first.

For the "does not change filter" part, a bUnit test picks two same-named entries in turn.

**Finding.** With identical labels and identical asset counts (as in the live catalog: every "Unity Sample (12)"), the value binding still switches the `SourceId` and the results. The selected text stays the same, though, and the assets of the copies look alike, so the change cannot be seen. Unique path labels (items and `ToStringFunc` for the shown value) fix what the user saw. The test covers both the labels and the switch.

### D4. Backups: pinned-snapshot file copy instead of the one-step online backup
Steps:
1. `PRAGMA wal_checkpoint(TRUNCATE)` on a separate connection, with a few retries.
2. Open a read-only connection, `BEGIN` and read one row, which pins a read snapshot.
3. Check that the WAL is empty (`-wal` size 0, or `PRAGMA wal_checkpoint(PASSIVE)` reports 0 frames). If not, end the transaction and retry up to N times, then fall back to (6).
4. While that read transaction is open, no checkpoint can write into the main file past the reader's snapshot. A checkpoint copies only frames up to the oldest reader's mark, which is 0. So the main file is stable, and new writes go to the WAL.
5. Copy the main file to `.tmp` with a 4 MB buffered sequential copy. Check `ct` and report bytes after each chunk, and go through `BackgroundIo` so the window's reads keep priority. Then end the transaction, open the copy, run `PRAGMA journal_mode=DELETE` and `PRAGMA quick_check`, and rename.
6. Fallback: `sqlite3_backup_step` in 1,024-page steps from a connection that holds the read transaction, checking `ct` between steps. This is cancellable and gives progress, but is slower.

Cancellation deletes `.tmp` and `-journal`.
- *Alternative*: `VACUUM INTO`. It is compact, but slower (it rebuilds every index), and it can only be cancelled through `sqlite3_interrupt`.
- *Alternative*: the online backup with page steps alone. SQLite restarts the backup whenever another connection writes, which never finishes while AI writes continuously.

### D5. Single-instance and non-resumable job types
`JobQueue` gets per-type options:
- `SingleInstance`: `EnqueueAsync` returns the id of an existing pending or running job of that type.
- `ResumeOnStart = false`: interrupted jobs of that type are set to `Cancelled` with the error "interrupted".

`catalog.backup` uses both. When a manual request finds a pending automatic payload, it upgrades that payload to manual. The UI shows "A backup is already running" when the returned id is an existing job. The cleanup of leftover `.tmp` files runs in `BackupStartupTask` and before each backup. It matches only `<catalogName>-*.amdb.tmp` and the matching `-journal`.

### D6. AI jobs resume from what is still pending
Resuming does not need to store a cursor: the `Pending` status already records what is left.
- `EnrichSelectionAsync` filters the payload ids to `AiStatus == Pending`.
- It sets the stage total to the payload count, and the initial done count to `payload − pending`.
- The import AI item pass works the same way. It already queries pending assets; it only needs to start `Done` at the number of assets already enriched in its session.
- Failed counts are persisted per job (the existing `Errors` column and `JobItemErrors` rows), so they survive a restart.

### D7. AI queue numbers come from the jobs
`AiQueue.StatusAsync` computes:
- **Pending**: the `Pending` assets, as now.
- **Covered**: the sum of `Total − Done` over active `ai.*` jobs and import jobs in AI stages.
- **Waiting without a job**: pending minus covered, shown only when above 0. Coverage is computed per job from its payload ids or session sources, not by subtraction, so the count is never negative.
- **Completed/Failed**: summed from the active AI jobs' persisted progress, instead of the in-memory counters.
- **Rate**: stays in memory. It is a speed and may restart after a restart.

"Enrich now" calls `ReenrichService.StartAsync` with exactly the uncovered pending ids. "Clear" sets them to `NotEnriched`.

### D8. Kenney render bug: reproduce, then fix in the writer and renderer
First add a fixture test that renders `roadTile_242`/`roadTile_250` (glTF and OBJ; the files are small and can be checked in under the existing fixtures with Kenney's CC0 licence) through `ModelAnalyzer` → `GlbWriter`. It asserts per-material face counts and colours in the produced GLB against the source file. Hypotheses, in order:

1. **Forced `DoubleSide`.** It draws single-sided SketchUp faces from behind, which gives z-fighting and dark strips. Fix: honour the file's `doubleSided` and default to `FrontSide` for previews. The viewer's face mode (D11) decides interactively.
2. **Colour space.** `Kd`/`ColorDiffuse` are sRGB-ish display colours, but `baseColorFactor` is linear. Fix: convert sRGB → linear for formats whose colours are sRGB (OBJ/MTL, FBX), and pass glTF factors through unchanged.
3. **Material index mapping** in `GlbWriter` after `SortByPrimitiveType`: the primitives' material indices may be off. Assert a per-primitive material name round-trip.
4. **Cross-file contamination** ("merged with others"): check that the extraction cache and the renderer's texture/material maps are keyed per file, not per name such as `Mesh1 Group1 Model_1`, which every SketchUp export shares.

Each confirmed cause gets a test.

**Findings** (task 6.2, with `AssetManager.Tests/Fixtures/Kenney` and `KenneyRenderTests`):
- **Root cause: broken triangulation in the glTF files.** They were written by an early `obj2gltf`, which ear-clipped concave SketchUp faces without the reflex check. Slivers along the curved banks lie outside their face, over the water, and are wound backwards. One whole bank of `roadTile_242` is wound against its normals. The stone tops' signed areas add up to 0 instead of 2.348 m², and the water covers 1.09 m² too much. Forced `DoubleSide` drew all of these triangles and lit the backwards ones from below, so they showed as dark strips and as water over the bank. The OBJ versions are correct. Fix: `WindingRepair` runs on load. Only for a plane group that contains a triangle wound against its normals, it cancels opposite directed edges to recover the face outline, turns each loop to face its normal, and ear-clips it again. It falls back to the original faces when the outline has holes, pinches or overlaps. After the repair, both glTF tiles match the OBJ areas per material and direction.
- **H1 confirmed:** forced `DoubleSide` made the broken triangles visible. The renderer now keeps the material's side. `GlbWriter` writes `doubleSided` from Assimp's two-sided flag, read from its raw byte, because AssimpNetter's `IsTwoSided` misreads glTF's buffer value.
- **H2 confirmed:** the colours were too pale. `Kd` values went into `baseColorFactor` unchanged and were then treated as linear. `GlbWriter` now converts sRGB to linear for every format except glTF, and for glTF written by `obj2gltf`, which copied `Kd` unchanged (`ModelAnalyzer.HasSrgbColors`). Other glTF factors pass through.
- **H3 rejected:** after `SortByPrimitiveType`, each primitive's material name and face count match the source in both formats.
- **H4 not observed:** each render request carries only its own file's GLB and textures. The "merged" look was the overlapping slivers. The wrong orientation of the zip's OBJ copy (rendered upside down) is a per-asset orientation choice, which the variant group's shared orientation (D13) covers.

### D9. Small images: CSS sizing plus `image-rendering`
One `.preview-image` class sets `width: 100%; height: 100%; object-fit: contain`, so small images upscale. For an image whose natural size is below the display box, add `.preview-pixelated` (`image-rendering: pixelated`). The size is known from `ImageInfo` (or `naturalWidth` in JS for turntables). Large images get `image-rendering: auto` for smooth downscaling. Cards, details, `OriginalViewer` and `spriteViewer.js` all use it.
- *Alternative*: re-encode upscaled previews. Rejected: it wastes catalog space and needs a re-import.

### D10. Card hover turntable in JS
A new `cardTurntable.js` handles the card, so it does not need a .NET round trip per pointer move (today `AssetCard` re-renders every 700 ms):
- It loads the primary ring's views once.
- On `pointermove` over the image, it maps x to an azimuth index.
- On `pointerenter` on the card body outside the image, it starts a 700 ms interval over the ring.
- On `pointerleave` of the card, it restores the primary view.

`PreviewQueries` returns the ring for the primary view (`primary / azimuths`) so that only those views are sent. The Space-key spin uses the same ring animation.

### D11. 3D viewer view modes and axes indicator
`modelRenderer.js` gets `setViewMode({ geometry, color, faces })`:
- **Wireframe**: a `LineSegments(WireframeGeometry)` overlay, or `material.wireframe` for wireframe-only. The colour is taken from the theme (`--mud-palette-text-primary`), so it contrasts in both themes.
- **Colour modes**: swap in cloned materials (with/without `map`, or a shared grey `MeshStandardMaterial`).
- **Faces**: `FrontSide` / `DoubleSide`, or `FrontSide` plus a second mesh with a `BackSide` material that uses a generated 8×8 magenta/black checker `DataTexture` in screen-space UVs.

The settings persist in `AppSettings` (`ViewerGeometry`, `ViewerColor`, `ViewerFaces`).

The axes indicator is a tiny second three.js scene (an `AxesHelper` plus X/Y/Z labels) in a 48 px canvas next to the buttons. It is driven by the same orientation quaternion and by the main camera's rotation when the live viewer is shown, or by the primary render's camera (azimuth and elevation from the preview settings) when the renders are shown. The buttons get the axis colours through `Style`, because MudBlazor's palette has no red/green/blue axis colours. This is a layout-level exception consistent with "Stock component library UI".

### D12. Texture atlas variants
`TextureNames` gains `AtlasFamily(name)`: the stripped name with a trailing `_\d+(_[A-Z])?` or `_[A-Z]` variant part removed. For a model's base-colour texture, the candidates are the source's image/texture assets with the same family and identical pixel size. `ViewerRequest` returns them (ids plus names), and the viewer fetches the bytes on switch. "Use for this model" goes through the existing user texture choice path (`ModelTextures`), which marks the textures user-edited and re-renders.

### D13. Format variants: grouping at staging, `Variant` file role
- **Domain.** `AssetFileRole` gains `Variant`. `AssetFile` gains `AlignRotX/Y/Z` (multiples of 90). The primary file keeps role `Primary`. Companions of a variant (for example an `.mtl`) record which variant file they belong to (`AssetFile.VariantOfFileId`).
- **Staging.** After `CompanionResolver` groups each model with its companions, a new `VariantGrouper` buckets the staged model items of one source by lower-cased stem. Within a bucket, items whose `ModelAnalyzer` metadata matches are merged:
  - triangle count within ±2 % (OBJ quads triangulate the same way, and FBX may triangulate a few more n-gons)
  - normalised bounding-box extents sorted by size within 2 %

  The richest format becomes the primary (order: glb/gltf > fbx > dae/3ds/blend… > obj > stl). The others become `Variant` files with their companions.
- **Alignment.** For each variant, pick the one of the 24 axis-aligned rotations that minimises the difference of bounding-box extents and centroid offset against the primary, using the up-axis-corrected bounds from `ModelAnalyzer`. Ties prefer the identity.
- **Previews and AI.** Previews and AI run only on the primary, so tags, description and orientation are naturally shared.
- **Viewer.** `ViewerRequestAsync(assetId, fileId?)` builds the GLB of the chosen variant and applies the alignment plus the asset's orientation.
- **Export.** Export, clipboard and drag-out iterate over all files, as they already do with companions.
- **Duplicates.** Decided on the primary file's hash (spec "Variants and duplicates").
- *Alternative*: keep separate assets and link them as a "variant group". Rejected: tags, descriptions and AI work would still be duplicated, which the user explicitly does not want.

### D14. No texture work for STL
`ModelHandler`/`TextureMatcher` skip a model when its format is in a `NoMaterialFormats` set (`.stl`, `.ply` without UVs, `.off`), or when no mesh has UVs. They never set `TexturesMissing` for such models. This short-circuits before candidate ranking and the AI texture judge. Since STL variants are never primaries when another format exists (D13), a grouped asset's textures come from its richer variant.

### D15. Details auto-switch to the live viewer
`AssetDetailsDrawer` renders the turntable at once and, for models, starts `ViewerRequestAsync` in the background with a per-asset `CancellationTokenSource`.
- The `ModelViewer` is created hidden and becomes visible when its `createViewer` promise resolves, if `_userInteracted` is still false.
- The turntable raises `OnInteract` on the first pointerdown or keydown.
- `OriginalUnavailableException` and other load failures are swallowed silently, and the "3D view" button stays disabled with a tooltip.
- Opening another asset cancels the load (spec scenario "Another asset opened meanwhile").

### D16. Reveal inside containers
`LocationResolver` gains `RevealTarget(Location)`. It walks the container chain from the outside in while each container is a format Explorer can browse as a folder. That is `.zip`; `.7z`, `.rar` and `.tar*` count only on Windows builds that support them (checked through the shell's registered `Folder` handler for the extension, `AssocQueryString`). The result is the path `outer.zip\inner\path\file`, or the first non-browsable container's path. `WindowsShellService.RevealAsync` keeps using `explorer /select,"<path>"`, which works for paths inside zip folders. If Explorer cannot resolve the path, it falls back to selecting the outer file. "Copy path" joins every step with `\`.

### D17. Pack summaries after import

"Pack summary only" exists on import as `AiDepth.PackOnly`; after an import there was no way to get it. A new `ai.summarize-sources` job (`SummarizeSourcesJob`, payload `SourcesPayload`) runs the same per-source pack pass as the import: `ImportEnricher.PackPassAsync`'s per-source body moves into one method both use. "Without a summary" means `Source.Description is null`, the check the import's pack pass already uses to skip sources it finished before a restart, so a resumed job continues with the remaining sources and counts the rest as done. Sources without assets are left out (the pack pass skips them too).

- Asset AI status is left alone: the import marks pending assets "enriched" (input mode none) at pack depth, but here the assets were already settled ("not enriched", "enriched" or "failed"), and changing them would hide them from "Enrich now"/re-enrich. Pack tags (origin import) and style defaults are still applied, as in the import.
- Noted files and documents staged during the import are deleted once its results are dismissed, so a later summary sees the asset file list, the sample thumbnails and the documents next to an archive on disk. The summary can be thinner than at import time; acceptable.
- `SourceSummaryService` picks the sources (all, or a source and its nested sources) and refuses without a usable model, like `ReenrichService`, so nothing is queued that would fail at once.
- UI: the Sources tree pane gets "Summarize N sources with AI" when N > 0; the source details get "Summarize with AI" when the source or a nested one has no summary.

### D18. Queued imports

The import page was a three-step wizard bound to one session, so a second import could start only after the first was committed. Now the form resets as soon as `ImportService.StartAsync` returns, and the page lists the open sessions below it (`OpenSessionsAsync`: running ones and every committed one not dismissed, newest first), each in an `ImportSessionCard` with the progress, cancel/stop-AI, resume, results and dismiss that the wizard steps had.

- Ordering: import jobs run on the CPU pool (2 workers), so two could stage at once, and neither would see the other's assets in duplicate detection. `ImportJob` therefore waits, before scanning, while any session whose job id is lower than its own is still before the commit (scanning, ready or committing) and its job is pending or running. Job id, not session id, so a resumed earlier session does not jump ahead of imports queued after it. A failed or interrupted earlier import (no active job) is not waited for. The waiting job holds a CPU worker; with one import staging and one waiting this leaves no CPU worker for other jobs until the commit, which is acceptable for an import queue that is usually short.
- AI stages are not serialized: they already ran after the commit while the user started the next import.
- Starting an import no longer dismisses earlier results (they could be dismissed before the user saw them); "Dismiss all" clears the finished ones.
- `SyncResults` drops its "wait until the running import is in the catalog" guard: its imports queue the same way.

## Risks / Trade-offs

- [Variant grouping merges two different models that share a stem and similar bounds] → The ±2 % tolerance on triangles and sorted extents is strict. Grouping is limited to one source. The details list the variant files, so a wrong merge is visible. A later "split variant" action is possible, but out of scope.
- [The WAL is never empty because AI writes continuously] → Retry the checkpoint a few times with short pauses between AI saves, then fall back to the stepped backup API (D4), which stays cancellable.
- [`explorer /select` into zip folders behaves differently across Windows versions] → Verify on the user's Windows 11. Fall back to selecting the outer file if Explorer opens the wrong place. The behaviour is covered by a manual check, not a unit test.
- [Removing forced `DoubleSide` hides faces of models with inverted normals in previews] → Respect `doubleSided` from glTF. For formats without that flag, keep `DoubleSide` but fix lighting with flat back-face normals. The final choice depends on what the D8 tests show; both options keep the spec scenario.
- [Changing `SourceCount` and job semantics touches many component tests] → Update the tests together with the code. The UI tests use bUnit with `ComputeOnThreadPool = false`.
- [Catalog schema change] → No data migration: one new EF migration for fresh catalogs, and the user re-imports. Old catalogs open fine, since all new columns are nullable or have defaults.

## Migration Plan

1. Add one EF migration (`AssetFile` variant role/alignment, any new settings rows).
2. Ship. The user deletes `catalog.amdb*` (or creates a new catalog in Settings) and re-imports.
3. Rollback: the previous build cannot open a catalog with the new migration applied. Keep the pre-change backup (manual backup before upgrading).

## Open Questions

- Which extra archive formats Explorer can browse on the user's Windows build (`.7z`/`.rar`/`.tar.gz`)? The registry check answers this at run time; the list only affects how deep the reveal goes.
- Exact tolerances for variant geometry matching (±2 %) may need tuning on real packs (Kenney, Quaternius, Synty) during implementation. The rule in the spec stays the same.
