# model-viewer Specification

## Purpose
Defines the interactive 3D viewer of a model's original: the view modes it offers, switching between a pack's texture atlases, the axes indicator used while correcting orientation, and when asset details show the live viewer instead of the stored renders.

## Requirements

### Requirement: Geometry view mode
The 3D viewer SHALL offer three geometry modes:
- solid (the default)
- solid with wireframe
- wireframe only

The wireframe colour SHALL contrast with the viewer background in both the light and the dark theme.

#### Scenario: Wireframe only
- **WHEN** the user picks "Wireframe" in the 3D viewer
- **THEN** only the model's edges are drawn, and no filled faces are shown

#### Scenario: Wireframe in the dark theme
- **WHEN** the app uses the dark theme and the user picks "Solid + wireframe"
- **THEN** the wireframe lines are drawn in a light colour that stands out from both the background and the faces

### Requirement: Colour view mode
The 3D viewer SHALL offer three colour modes:
- textured (the default): textures and material colours as the previews use them
- material colours: material colours without textures
- grey: one neutral grey material for every face

#### Scenario: Material colours only
- **WHEN** the user picks "Colours" for a textured model
- **THEN** the model is drawn with its materials' base colours and without any texture

#### Scenario: Grey
- **WHEN** the user picks "Grey"
- **THEN** every face is drawn in the same neutral grey, with lighting

### Requirement: Face side view mode
The 3D viewer SHALL offer three face modes:
- both sides (the default)
- front side only, with back faces not drawn
- front side, with back faces drawn as a magenta checkerboard

#### Scenario: Find flipped faces
- **WHEN** the user picks "Back faces in magenta" for a model with some inverted faces
- **THEN** the inverted faces show a magenta checkerboard where the camera sees their back, and correct faces look as usual

#### Scenario: Front side only
- **WHEN** the user picks "Front side only"
- **THEN** faces seen from behind are not drawn

### Requirement: View modes persist
The chosen geometry, colour and face modes SHALL apply to every 3D viewer in the app. They SHALL be kept across viewer openings and app restarts. They SHALL NOT change stored previews.

#### Scenario: Mode kept
- **WHEN** the user sets "Wireframe" and "Grey", closes the viewer, and opens another model after restarting the app
- **THEN** the other model is shown in wireframe and grey

### Requirement: Switchable texture atlases
When a model's base-colour texture belongs to a set of interchangeable atlases in the same source, the 3D viewer SHALL list the set and let the user switch the texture shown. Atlases are interchangeable when they have the same size and names that differ only in a trailing variant number or letter. Switching SHALL NOT change the asset until the user chooses "Use for this model".

#### Scenario: Synty colour variants
- **GIVEN** a Synty pack with `PolygonCity_Texture_01_A.png`, `PolygonCity_Texture_02_A.png` and `PolygonCity_Texture_03_A.png`, all 2048×2048, and a model textured with `_01_A`
- **WHEN** the user opens the model's 3D view and picks `_02_A`
- **THEN** the model is shown with `_02_A`, and its stored previews and textures are unchanged

#### Scenario: Keep the chosen atlas
- **WHEN** the user picks `_03_A` and chooses "Use for this model"
- **THEN** `_03_A` is attached as the model's base colour with origin "user", the textures are marked user-edited, and the previews are re-rendered

#### Scenario: No variants
- **WHEN** the model's texture has no interchangeable atlas in the source
- **THEN** the viewer shows no atlas switch

### Requirement: Axes indicator while editing orientation
The orientation editor SHALL show a small axes indicator to the left of the rotation buttons. The indicator SHALL show the model's X, Y and Z axes in red, green and blue. It SHALL turn with every rotation step, from the same viewpoint as the preview shown above it. The buttons for each axis SHALL use that axis's colour.

#### Scenario: Rotate about X
- **WHEN** the user presses "X +90°"
- **THEN** the indicator's green Y and blue Z axes turn 90° about the red X axis, together with the model in the preview

#### Scenario: Coloured buttons
- **WHEN** the orientation editor is shown
- **THEN** the X buttons are red, the Y buttons green and the Z buttons blue, matching the indicator

#### Scenario: Orbiting the live view
- **WHEN** the live 3D viewer is shown and the user orbits the camera
- **THEN** the indicator turns with the camera, so its axes keep matching the model on screen

### Requirement: Details switch to the live 3D view
A 3D model's details SHALL show the stored renders at once. When the original is available, the live viewer SHALL load in the background. The details SHALL switch to the live viewer once it is ready, unless the user has already interacted with the renders. If the original cannot be loaded, the renders SHALL stay without an error.

#### Scenario: Original available
- **WHEN** the user opens the details of a model whose drive is attached and does not touch the preview
- **THEN** the stored renders show immediately, and the interactive 3D view replaces them once the model has loaded

#### Scenario: User already turning the renders
- **WHEN** the user starts dragging the renders before the original has loaded
- **THEN** the renders stay, and the "3D view" button becomes available once the model has loaded

#### Scenario: Original unavailable
- **WHEN** the model's drive is detached and the asset is not stored in the catalog
- **THEN** the stored renders stay, with no error message and no loading indicator left behind

#### Scenario: Another asset opened meanwhile
- **WHEN** the user opens a different asset before the first model has loaded
- **THEN** the first model's load is abandoned and does not replace the new asset's preview
