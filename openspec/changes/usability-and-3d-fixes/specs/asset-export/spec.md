## MODIFIED Requirements

### Requirement: Open original
The user SHALL be able to open an asset's original. Images, audio and 3D models SHALL open in an in-app viewer: the 3D viewer is interactive and can orbit, and audio plays at full length. When a 3D model's original is not available and not stored in the catalog, the in-app 3D viewer SHALL show the model's stored renders as a turntable (see asset-search "Inline audio and model inspection") with a note that the original is unavailable, instead of only an error. The user SHALL also be able to open the original in the operating system's default application, or reveal it in the file explorer (see "Show in Explorer"). Originals inside containers SHALL be extracted to the temporary cache first.

#### Scenario: View model in app
- **WHEN** the user opens a 3D model asset whose original is available
- **THEN** an interactive textured 3D view of the full model is shown

#### Scenario: Open archived file externally
- **WHEN** the user opens externally a texture that lives inside a zip
- **THEN** the texture is extracted to the cache and opened with the default application

#### Scenario: View model with the drive detached
- **WHEN** the user opens the 3D view of a model whose drive is detached and which is not stored in the catalog
- **THEN** the turntable of its stored renders is shown with a note that the original is not available, and dragging turns it

## ADDED Requirements

### Requirement: Show in Explorer
"Show in Explorer" SHALL open the file explorer at the asset's primary file and select it, going into containers as deep as the file explorer can browse them, such as zip archives. Where the chain reaches a container the explorer cannot open, such as a `.unitypackage` or an archive inside an archive, it SHALL select that container's file instead. It SHALL be offered in the asset details and in the card context menu.

#### Scenario: File inside a zip
- **WHEN** the user chooses "Show in Explorer" for `E:\Packs\Pack.zip|Models/tree.fbx`
- **THEN** Explorer opens the `Models` folder inside `Pack.zip` with `tree.fbx` selected

#### Scenario: File inside a package in a zip
- **WHEN** the asset's file is `E:\Kenney\road-tiles.zip|Unity package/roadPack_unity.unitypackage|Assets/3D Road Tiles/roadTile_242.obj`
- **THEN** Explorer opens the `Unity package` folder inside `road-tiles.zip` with `roadPack_unity.unitypackage` selected

#### Scenario: Plain file
- **WHEN** the asset's file is a plain file on disk
- **THEN** Explorer opens its folder with the file selected

#### Scenario: From the grid
- **WHEN** the user right-clicks a card and chooses "Show in Explorer"
- **THEN** Explorer opens as in the asset details, and the selection is unchanged

#### Scenario: Drive detached
- **WHEN** the asset's drive is not attached
- **THEN** "Show in Explorer" is disabled, and its note says that the drive is not attached

### Requirement: Copy the full path
The asset details and the card context menu SHALL offer "Copy path". It SHALL put the primary file's full path on the clipboard as text, with each container step written as a folder, for example `E:\Packs\Pack.zip\Models\tree.fbx`.

#### Scenario: Nested path
- **WHEN** the user copies the path of `roadTile_242.obj` from the package inside the zip
- **THEN** the clipboard holds `E:\Kenney\road-tiles.zip\Unity package\roadPack_unity.unitypackage\Assets\3D Road Tiles\roadTile_242.obj`
