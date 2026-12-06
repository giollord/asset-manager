## ADDED Requirements

### Requirement: Page title in the app bar
The app bar SHALL show the current page after the app name, as "Asset Manager / <Page>", for example "Asset Manager / Sources". The pages SHALL NOT repeat their title as a heading in the page body. Section headings inside a page stay. The app bar title SHALL keep working as part of the window's drag area.

#### Scenario: Open Sources
- **WHEN** the user opens the Sources page
- **THEN** the app bar reads "Asset Manager / Sources", and the page content starts with the source list and details, without a "Sources" heading

#### Scenario: Every page
- **WHEN** the user opens Dashboard, Browse, Collections, Import, Jobs or Settings
- **THEN** the app bar shows that page's name after "Asset Manager /", and no page shows its own title heading

#### Scenario: Drag by the title
- **WHEN** the user drags the window by the page title in the desktop app
- **THEN** the window moves

### Requirement: Sources as a tree
The Sources page SHALL list sources as a tree that follows nesting: a source nested in another source is shown under it. Each node SHALL show the kind icon, name and asset count, and nodes with children SHALL expand and collapse. Top-level sources SHALL start collapsed, and the path to the selected source SHALL be expanded. Filtering SHALL show matching sources with their ancestors.

#### Scenario: Nested package
- **GIVEN** `kenney_3d-road-tiles.zip` contains `roadPack_unity.unitypackage`, imported as a nested source
- **WHEN** the user expands `kenney_3d-road-tiles` in the tree
- **THEN** `roadPack_unity` is shown under it, indented, with its own asset count

#### Scenario: Collapse
- **WHEN** the user collapses an expanded source
- **THEN** its nested sources are hidden, and the source stays selectable

#### Scenario: Filter keeps the path
- **WHEN** the user filters for "Unity Sample"
- **THEN** each matching "Unity Sample" source is shown under its expanded ancestors, and sources without a match in their branch are hidden

#### Scenario: Open a nested source by link
- **WHEN** the user opens `sources/<id>` of a nested source, for example from Browse or a breadcrumb
- **THEN** the tree expands the path to it, selects it and scrolls it into view

### Requirement: Sources tree scrolls on its own
On the Sources page, the tree pane SHALL stay in place and fill the height below the app bar. It SHALL scroll on its own when the tree is longer than that. The page's scrolling SHALL move only the selected source's details on the right.

#### Scenario: Long details
- **WHEN** a source's details are longer than the window and the user scrolls the page
- **THEN** the details move, and the tree pane stays where it is

#### Scenario: Long tree
- **WHEN** the tree has more sources than fit in the window and the user scrolls over the tree
- **THEN** only the tree scrolls, and the details stay where they are
