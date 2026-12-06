# Proposal

## Why

Daily use of the app on a real library (E:\AssetManager, about 63,000 assets, a 2.3 GB catalog) turned up a batch of bugs and rough edges. Backups take minutes, cannot be cancelled and pile up. AI enrichment starts over after every restart. The AI queue and the AI jobs show different numbers. Some Kenney models render wrongly, and the same model shipped in several formats appears several times. On top of that, the Sources page, the page headers, small images and the 3D inspection tools need work. The user plans to clear the catalog and re-import everything, so no migration of existing catalogs is needed.

## What Changes

**Layout and navigation**
- The page title moves out of the page body into the app bar, as "Asset Manager / <Page>". The pages no longer have their own big heading.
- The Sources page shows sources as a collapsible tree that follows source nesting (archive → nested package → …), with expand/collapse and a filter that keeps the matching branches.
- On the Sources page the tree pane stays in place and scrolls on its own. The page's (content area's) scroll moves only the details on the right.
- The Browse "Source" filter shows each source with its parent path, so sources that share a name (for example the four "Unity Sample" packages) can be told apart. Choosing any of them filters by exactly that source.
- "Show in Explorer" opens the file explorer inside the archive when Explorer can browse it (for example `E:\Packs\Pack.zip\Models\tree.fbx`). Otherwise it selects the outermost file it can reach. It is also offered in the card context menu, and the full path (including container steps) can be copied.

- The import form clears as soon as an import starts, so more imports can be queued while earlier ones run. The page lists the queued, running and finished imports with their progress and results; imports reach the catalog one after another.

**Jobs and data bugs**
- Backups become cancellable, report byte progress, and are much faster: a file copy under a pinned read snapshot replaces the single-step SQLite online backup. Only one backup job can be pending or running at a time. An interrupted backup is not resumed; the startup schedule decides again. Leftover `.tmp` files from interrupted backups are cleaned up.
- An interrupted AI enrichment job continues with the assets still pending, and its done count includes the assets finished before the restart. Already enriched assets are not enriched again.
- Sources already in the catalog without a pack summary (for example imported with "No AI") can get one afterwards: the AI pack pass ("Pack summary only" on import) runs for them, for all such sources or for one source and its nested sources, without enriching the individual assets.
- The AI queue panel and the AI jobs use the same numbers. Pending assets that no AI job covers are shown as such, with actions to enrich them or clear them.
- Kenney models (for example `roadTile_242`, `roadTile_250`) render their own geometry with their own material colours. This means no back-face artifacts, no geometry from other files, and material colours in the correct colour space.

**Previews and 3D**
- Images smaller than their display area (for example 8×8 px tiles) are scaled up to fit, with sharp pixels (nearest-neighbour, no smoothing), in cards, details and viewers.
- On Browse cards of models, the horizontal pointer position over the preview picks the azimuth on the thumbnail's ring, with no dragging. The views animate around that ring only while the pointer is on the card but off the preview image.
- The orientation editor gets a small axes indicator to the left of the rotation buttons. It shows the X, Y and Z axes in red, green and blue, rotates with the model, and the rotation buttons use the same colours.
- **BREAKING (catalog content)**: one model in several formats in one source (for example `house_type10.fbx`, `.obj`, `.gltf`) becomes one asset with format variants. It has one set of tags, description, previews and orientation, and the variants are aligned so that they render the same way.
- STL models (and other formats without materials or texture coordinates) never get texture matching and are never flagged "textures missing".
- When a pack has several interchangeable texture atlases (for example Synty `_Texture_01_A`, `_02_A`, …), the 3D viewer lets the user switch between them. The user can also make the chosen atlas the model's texture.
- 3D viewer view modes:
  - geometry: solid, solid + wireframe, wireframe only, with a wireframe colour that contrasts with the background
  - colour: textured, material colours, plain grey
  - faces: both sides, front side only, front side with back faces drawn as a magenta checkerboard
- Asset details of a 3D model show the stored renders at once and load the original in the background when it is available. If the user has not touched the preview by then, the details switch to the live 3D view.

## Capabilities

### New Capabilities
- `model-viewer`: the interactive 3D viewer of a model's original: view modes, texture-atlas switching, the axes indicator, and when the details show the live viewer instead of the stored renders.
- `model-variants`: grouping of the same model shipped in several file formats within one source into one asset, and how its variants are chosen, aligned, rendered and exported.

### Modified Capabilities
- `app-shell`: page titles in the app bar, the Sources page as a collapsible tree with an independently scrolling pane.
- `asset-search`: Browse source filter labels and behaviour; model-card hover inspection (pointer-position azimuth, ring-only animation).
- `asset-previews`: small images shown enlarged with sharp pixels; no texture matching for formats without materials or UVs (STL); renders that match the file's own geometry and material colours.
- `asset-export`: reveal in Explorer inside archives, from the context menu as well, and copying the full container path.
- `catalog-backup`: cancellable, faster backups with progress; a single backup job at a time; no resume of interrupted backups; temp file cleanup.
- `ai-enrichment`: resuming AI work continues with the remaining assets instead of starting over; pack summaries can be run for sources after their import.
- `asset-import`: imports can be queued from the import page; results stay until dismissed.
- `job-progress`: the AI queue panel and AI jobs show consistent numbers; pending assets without a job are surfaced.

## Impact

- **UI** (`AssetManager.Shared`):
  - `Layout/MainLayout.razor` (app bar title), all pages' headings
  - `Pages/Sources.razor` (tree, scroll), `Pages/Browse.razor` (source filter), `Pages/Jobs.razor` (AI queue)
  - `Components/AssetCard.razor`, `AssetDetailsDrawer.razor`, `ModelViewer.razor`, `ModelTurntable.razor`, `AssetContextMenu.razor`, `OriginalViewer.razor`
  - `wwwroot/js/modelRenderer.js`, `turntable.js`, `app.css`
- **Data/Jobs**:
  - `CatalogBackupService` / `CatalogBackupJob` / `BackupStartupTask`
  - `JobQueue` (single-instance job types, non-resumable job types)
  - `CatalogStatsService.SourcesAsync` (parent ids)
  - `AiQueue`, `ImportEnricher.EnrichSelectionAsync`
- **Import/Processing**:
  - new format-variant grouping step in staging (`ImportStager`, `CompanionResolver`)
  - model variant alignment (`ModelAnalyzer`/`OrientationProbe`)
  - `GlbWriter` material colours and face sidedness
  - `TextureMatcher`/`ModelHandler` skip for STL
  - `AssetExporter.RevealablePathAsync`, `WindowsShellService.RevealAsync`
- **Domain/schema**: `AssetFile` gets a variant role and a per-variant alignment rotation. The catalog schema changes without a migration path for old catalogs, so the user clears the catalog and re-imports.
- **Tests**: new and updated tests under `AssetManager.Tests` (Data, Processing, Ui, Ai).
