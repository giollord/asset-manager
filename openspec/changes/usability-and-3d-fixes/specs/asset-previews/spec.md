## MODIFIED Requirements

### Requirement: Materials that need texture matching
Texture matching SHALL work per material. A material SHALL need matching when both hold:
- it has no base-colour texture after the existing resolution (embedded textures, Unity `.mat` references, material paths, same file name), because the referenced file was not found or nothing is referenced
- a mesh using it has texture coordinates

Models whose textures the user edited SHALL NOT be matched. Models in formats that carry no materials or texture coordinates, such as STL, SHALL NOT be matched and SHALL NOT be flagged "textures missing".

#### Scenario: Model without texture coordinates
- **WHEN** a model's meshes have no texture coordinates
- **THEN** no texture matching is done for it

#### Scenario: STL model in a textured pack
- **WHEN** a source has `Rock.stl` next to `Rock.fbx` and `Textures/Rock_Albedo.png`, and the STL is its own asset
- **THEN** no texture is attached or suggested for the STL asset, no AI texture request is made for it, it is not flagged "textures missing", and it renders in the neutral material

## ADDED Requirements

### Requirement: Small images shown enlarged
Wherever an image preview is displayed (Browse cards, asset details, the image viewer, the sprite viewer), an image smaller than its display area SHALL be scaled up to fit the area, keeping its aspect ratio. Upscaling SHALL use nearest-neighbour sampling, so pixels stay sharp. Images larger than the area SHALL be scaled down as before. Stored previews SHALL NOT change.

#### Scenario: 8×8 tile on a card
- **WHEN** an 8×8 px tile is shown on a Browse card with a 136 px high preview area
- **THEN** it is drawn at 136×136 px with hard pixel edges, not at 8×8 px and not blurred

#### Scenario: Non-square small sprite
- **WHEN** a 16×8 px sprite is shown in the details preview
- **THEN** it fills the preview's width at a 2:1 aspect ratio with sharp pixels

#### Scenario: Large image unaffected
- **WHEN** a 512×512 px preview is shown on a card
- **THEN** it is scaled down to fit with normal smoothing

### Requirement: Renders match the model file
The renders of a model SHALL show only the geometry of that model file and its own scene. They SHALL use the material colours the file defines, read in the colour space the format uses. Faces the file defines as single-sided SHALL NOT show their back side through other geometry. A model rendered from one file SHALL NOT be affected by any other file imported in the same run.

#### Scenario: Kenney road tile
- **WHEN** Kenney's `roadTile_250.gltf` (materials Stone and Asphalt) and `roadTile_242.gltf` (Grass, Stone and Water) are imported from `kenney_3d-road-tiles.zip`
- **THEN** `roadTile_250` shows light stone with a grey asphalt road and no water, `roadTile_242` shows grass, stone and water with no asphalt road, and neither shows flickering or overlapping faces

#### Scenario: OBJ colours
- **WHEN** `roadTile_242.obj` with its `.mtl` (`Kd` colours for Grass, Water and Stone) is imported
- **THEN** its renders show the three colours as the `.mtl` defines them, matching the glTF version of the same tile
