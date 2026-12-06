# model-variants Specification

## Purpose
Treats one 3D model that a pack ships in several file formats (for example FBX, OBJ and glTF copies of `house_type10`) as a single catalog asset. Covers how the format variants are recognised, which one represents the asset, how they are aligned to render alike, and how they are exported.

## Requirements

### Requirement: Format variants form one asset
An import SHALL make one 3D model asset from model files of one source that have the same file name without extension (ignoring case) and the same geometry. Geometry is the same when the triangle counts and the bounding-box proportions agree within a small tolerance, after units, scale and orientation are normalised. Files that share a name but not their geometry SHALL stay separate assets.

#### Scenario: Kenney pack in three formats
- **WHEN** a pack has `Models/FBX format/house_type10.fbx`, `Models/OBJ format/house_type10.obj` (with its `.mtl`) and `Models/GLB format/house_type10.glb`
- **THEN** one asset "house_type10" is created, with the three model files as its format variants and the `.mtl` as a companion of the OBJ variant

#### Scenario: Same name, different model
- **WHEN** a source has `Forest/Tree.fbx` with 2,000 triangles and `Desert/Tree.fbx` with 300 triangles
- **THEN** they stay two separate assets

#### Scenario: Different sources
- **WHEN** `roadTile_250.obj` is in a zip and another copy is in a `.unitypackage` nested in that zip, which is its own source
- **THEN** each source has its own asset; variants are only grouped within one source

### Requirement: One representative variant
Each multi-format asset SHALL have one primary variant, used for metadata, previews, AI enrichment and the 3D viewer. The primary SHALL be the variant with the richest material data, preferring glTF/GLB, then FBX, then other formats with materials, then OBJ, and STL last. Previews SHALL be rendered once, from the primary.

#### Scenario: STL and FBX
- **WHEN** an asset has an FBX and an STL variant
- **THEN** the FBX is the primary, and the previews show its materials

#### Scenario: One set of metadata
- **WHEN** the user opens the details of an asset with three format variants
- **THEN** it has one name, one description, one tag list and one set of previews, and the files list shows all three formats

### Requirement: Variants render alike
The variants of one asset SHALL be shown with the same orientation and framing. At import, each non-primary variant SHALL get the axis-aligned alignment that best matches its geometry to the primary's. The asset's orientation, whether decided by metadata, the AI or the user, SHALL apply to every variant on top of that alignment.

#### Scenario: Z-up FBX and Y-up glTF
- **WHEN** an asset's glTF primary is Y-up and its FBX variant was exported Z-up
- **THEN** both variants appear upright and facing the same way in the 3D viewer

#### Scenario: User rotation shared
- **WHEN** the user rotates the asset +90° about X and saves
- **THEN** every variant shows the same rotation when viewed, and only one set of previews is re-rendered

### Requirement: Choosing a variant in the viewer
The 3D viewer of a multi-format asset SHALL let the user switch the variant it shows. It SHALL start with the primary.

#### Scenario: Look at the OBJ
- **WHEN** the user switches the viewer of "house_type10" from GLB to OBJ
- **THEN** the OBJ variant is shown with the same orientation and framing as the GLB

### Requirement: Variants in search and export
Text search SHALL match the file names and paths of every variant. Copy, extract, drag-out and Unity export SHALL include every variant with its companion files. The details SHALL list the asset's formats.

#### Scenario: Extract all formats
- **WHEN** the user extracts "house_type10" to a folder
- **THEN** the FBX, the OBJ with its `.mtl`, and the GLB are written

#### Scenario: Search by format path
- **WHEN** the user searches for "OBJ format"
- **THEN** assets with a variant under an `OBJ format` folder are found

### Requirement: Variants and duplicates
Duplicate detection SHALL treat a variant group as one item. The group SHALL be skipped as a duplicate when its primary variant's file is already cataloged; otherwise it SHALL be imported whole as a new asset.

#### Scenario: Re-import the same pack
- **WHEN** a pack already imported with grouped variants is imported again unchanged
- **THEN** no asset is added and the groups are listed as skipped duplicates
