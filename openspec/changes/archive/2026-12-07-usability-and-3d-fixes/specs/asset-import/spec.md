## ADDED Requirements

### Requirement: Queueing imports
Starting an import SHALL clear the import form at once, so the user can choose and start further imports while earlier ones run. The import page SHALL list every import that is queued, running, or has results not dismissed, newest first, each with its progress and its cancel, resume and dismiss actions.

#### Scenario: Dropping files during an import
- **WHEN** files are dropped on the app while an import runs
- **THEN** they are added to the import form

### Requirement: Queued imports reach the catalog in order
Imports SHALL reach the catalog one at a time, in the order they were started. An import SHALL NOT start reading its inputs while an earlier import that is still running has not been committed or cancelled, so duplicate detection sees the earlier imports' assets. AI enrichment of a committed import MAY run while the next import reads its inputs.

#### Scenario: Queue a second import
- **WHEN** the user starts an import of folder A and then, while A generates previews, adds folder B and starts it
- **THEN** the form is empty after each start, the list shows A running and B waiting, and B starts reading folder B once A's assets are in the catalog

#### Scenario: Same files queued twice
- **WHEN** the user queues two imports of the same folder without "include files that are already cataloged"
- **THEN** the second import skips the files as duplicates of the first

#### Scenario: Earlier import interrupted
- **WHEN** an earlier import stopped with an error before its commit and a later one is queued
- **THEN** the later import does not wait for it

## MODIFIED Requirements

### Requirement: Import results
After the commit, the import page SHALL show a summary of the import. The summary SHALL include:
- the number of assets added per source
- the sources replaced by a new version, with their updated, added and removed counts
- the skipped items with their reasons: scripts, duplicates, unsupported, ignored folders, errors

The summary SHALL stay available after an app restart until the user dismisses it. Starting another import SHALL NOT dismiss it.

#### Scenario: Skipped items listed
- **WHEN** a folder contains `.cs` scripts and a corrupt zip
- **THEN** the import results list them as skipped, with the reasons "script (noted)" and "cannot open archive"

#### Scenario: Open the imported assets
- **WHEN** the user opens a source from the import results
- **THEN** the catalog shows that source's assets, where they can be edited, re-enriched or deleted

#### Scenario: Results of queued imports
- **WHEN** the user queued three imports and all three finished
- **THEN** the import page shows the results of all three until each is dismissed
