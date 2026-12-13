# Control (Northlight) mount for s&box

A game mount addon that lets s&box read **Control Ultimate Edition** (Steam AppId 870780) straight from its install
folder and expose the game's textures and models as `mount://control/...` resources. Nothing is extracted or
copied; the player must own the game on Steam.

It merges three community projects into one C# addon:

| Source | What was taken | Where it lives now |
|---|---|---|
| [profMagija/control-unpack](https://github.com/profMagija/control-unpack) (Python) | `.bin` / `.rmdp` package layout (`rmdp.py`, `file_formats.md`) | `Code/Formats/Rmdp.cs` |
| [Kwizatz/control-modding](https://github.com/Kwizatz/control-modding) | `.binfbx` model format (Readme + Blender importer parse order) | `Code/Formats/BinFbx.cs` |
| [Scobalula/Janitor](https://github.com/Scobalula/Janitor) (C#, GPL-3) | Pack2 `.rmdtoc` layout (used by Alan Wake 2 / FBC: Firebreak / Control Resonant, **not** by Control UE) | `Code/Formats/Pack2.cs` (clean-room port, see licence note) |
| [GrzybDev/NorthlightTools](https://github.com/GrzybDev/NorthlightTools) | `.rmdp` directory record layout (the u32 at a file record is the CRC-32 of its lowercased name) | `Code/Formats/Rmdp.cs`, `Research/` |
| [K3rhos/alan_wake](https://github.com/K3rhos/alan_wake) | s&box mount conventions for an older Remedy engine: default lighting, light placement (spots shine down local +Z) | `Code/Resource/LevelLoader.cs`, `CellSceneLoader.cs` |
| [Facepunch/sbox-mounts](https://github.com/Facepunch/sbox-mounts) | Mount/loader structure, shader skeleton (Serious Engine 3 template) | `Code/GameMount.cs`, `Code/Resource/*`, `Assets/shaders/control.shader` |

The game executable is used only as a **reference** during development (static analysis of the serialisers, see `Research/`); nothing from it is needed at runtime and nothing is redistributed — the mount reads your installed data files.

## Layout

```
ControlMount/
├─ ControlMount.sbproj            Type "mount", Ident "control"
├─ .editorconfig                  tabs + CRLF like the official mounts
├─ Assets/shaders/control.shader  standardmaterial approximation (colour + BC5 normal + smoothness)
├─ Code/
│  ├─ Assembly.cs                 global usings
│  ├─ GameMount.cs                ControlMount : BaseGameMount — finds packages, builds the file index, registers resources
│  ├─ Formats/                    engine-independent parsers (no Sandbox dependency, unit-tested)
│  │  ├─ BinaryUtil.cs            ByteReader
│  │  ├─ Rmdp.cs                  RmdpPackage / RmdpEntry — .bin index + .rmdp blob reads
│  │  ├─ BinFbx.cs                BinFbxFile — header, joints, materials, submeshes, vertex decode
│  │  ├─ Dds.cs                   DdsImage — legacy + DX10 headers, BC1-7, mip packing
│  │  ├─ Pack2.cs                 Pack2Toc / Pack2Entry / Lz4 — .rmdtoc for newer Northlight games
│  │  ├─ Rmdl.cs                  RmdlFile — .rmdl level container splitter (rmdl.py port)
│  │  ├─ Northlight.cs            Fnv, TaggedBlob, StringScanner, TransformScanner, PlacementScanner (heuristic fallback)
│  │  └─ ObjectStream.cs          Crc32/TypeIds, ObjectBlock/ObjectStream (context framing), StaticObject schema, StaticObjectExtractor
│  └─ Resource/
│     ├─ TextureLoader.cs         DdsTextureLoader (.tex/.dds → Texture), WavSoundLoader
│     ├─ Materials.cs             binfbx material → Material (control.shader)
│     ├─ ModelLoader.cs           BinFbxModelLoader (.binfbx → Model with LODs, bones, collision)
│     └─ LevelLoader.cs           RmdlSceneLoader (.rmdl → Scene of ModelRenderers from StaticObject blocks; heuristic fallback)
├─ Tests/FormatTests/             dotnet console project: synthetic round-trip tests for the Formats/ parsers
├─ Tests/LevelProbe/              dotnet CLI: inspect real .rmdl files from your install, plus an exe string/hash oracle
├─ Build/                         builds the precompiled mount dll (package.local.control.dll) for <sbox>/mounts/Control/
└─ dist/mounts/Control/           ready-to-drop-in mount folder (dll + Assets)
```

## How it works

1. **Initialize** – `context.IsAppInstalled(870780)`, then look for `*.bin` files with an `.rmdp` twin under
   `data/`, `data_pc/` and the install root. Control ships generic packages (`ep100-000-generic`, `ep999-000-generic`,
   per-episode `ep1xx-...`) plus `-pc` variants with platform-specific textures.
2. **Mount** – every `.bin` is parsed (`RmdpPackage.Parse`), entries are merged into one path→entry dictionary with
   platform (`-pc` / `data_pc`) packages overriding the generic ones. Registered resource types:
   * `.binfbx` → `ResourceType.Model` (`BinFbxModelLoader`)
   * `.tex`, `.dds` → `ResourceType.Texture` (`DdsTextureLoader`)
   * `.wav` → `ResourceType.Sound` (plain PCM only)
   * `.rmdl` → `ResourceType.Scene` (`RmdlSceneLoader`, heuristic — see Levels below)
3. **Textures** – `.tex` is just DDS. The header is parsed, the compressed mips are repacked smallest-first and
   uploaded with `Texture.Create(w, h, format).WithData(...).WithMips(n)`. Unknown formats fall through to
   `TextureLoader.FromDds`.
4. **Models** – `BinFbxFile.Parse` + `Decode` produce positions / normals / tangents / UV0 / UV1 / colours / 4 bone
   weights per submesh; `BinFbxModelLoader` converts to s&box space, flips winding, builds one `Mesh` per submesh
   per LOD (first 4 LODs), adds bones from the inverse-bind matrices, and a trace + collision mesh (static props) or
   a collision box (characters). Materials come from `ControlMaterials.Get`, which resolves `g_sColorMap`,
   `g_sNormalMap`, `g_sSmoothnessMap` texture uniforms through the mount's file index (exact path, then
   `runtimedata/`-stripped, then file-name match) and reads `g_fSmoothness` / `g_fMetalness` / render-mode flags.

### Coordinate conversion

Control is Y-up, metres. The loader uses the Blender importer's axis matrix
`((-1,0,0),(0,0,-1),(0,1,0))`, i.e. `s&box = (-x, -z, y) * 39.37`, and reverses triangle winding because that
transform has a negative determinant. **This is the first thing to eyeball in-game** — if props come out mirrored,
swap the sign on `x` in `BinFbxModelLoader.ToSbox` and remove the winding flip.

## Levels

Control's levels are `data/worlds/gameworld/episodes/<episode>/`: `tasks.bin` (RMDL container; its
`cid_staticobject.bin` part holds every static mesh placement of the episode as `content::StaticObject` records,
type id `0x8326629B`, with two `r::ResourceID` children `0x1BFC72D5`), `episode.bin`, `grid.bin`, and ~900–1600
`EPxxx_yyy.bin` streaming cells that hold Umbra occlusion tiles, navmesh and AI grids (no placements). The mount
exposes one scene per episode (`awe`, `containment`, `expedition`, `foundation`, `hub`, `maintenance`, `research`).

Loading a scene parses every cell on a background thread, then on the main thread:

1. materialises a **start area** around the densest cell within the eager budgets (`MaxPlacements`,
   `MaxUniqueModels`, `BuildSeconds`) and puts a spawn point there;
2. lays out every other placement as a lightweight **placeholder** (transform + mesh path, no renderer), grouped
   per cell, for streaming.

### Streaming while you play

`ControlCellStreamer` (in the dll) materialises cells within `Distance` (default 4000 units ≈ 100 m) of the camera:
models are converted asynchronously, a few at a time, renderers/colliders are attached within a per-frame
millisecond budget, and cells far behind are switched off. Components inside a mount dll may not survive the scene
round trip in every setup, so the same component ships as **`GameCode/ControlStreamer.cs`** — copy it into your game
project's `Code` folder; whichever instance starts first takes over, so having both is safe. The log line
`[Control] streamer: N cells, M props to stream` tells you it is running.

### `mounts/Control/control.json`

| key | default | meaning |
|---|---|---|
| `StreamDistance` | 10000 | s&box units (≈250 m) from the camera within which cells are materialised; cells 1.3× further out are switched off |
| `StreamDetail` | 600 | size-aware streaming: a prop whose bounding radius × scale is ≥ this many units (≈15 m) is shown out to `StreamDistance`; smaller props out to `StreamDistance × sqrt(radius/StreamDetail)` (min 12%), so walls reach ~100 m, furniture ~60 m, clutter ~30 m, and props toggle off again 1.3× beyond that |
| `Streaming` | 1 | 0 = no placeholders, eager spawn only |
| `MaxPlaceholders` | 60000 | placeholders laid out for streaming (nearest cells to the start area first) |
| `MaxPlacements` | 4000 | eagerly materialised objects in the start area |
| `MaxUniqueModels` | 60 | distinct meshes converted eagerly (each is a binfbx + texture decode on the main thread) |
| `CellRadius` | 0 | start area: 0 = grow around the densest cell until `MaxPlacements`; N = fixed radius in cells; -1 = whole level |
| `BuildSeconds` | 30 | hard stop for the eager phase |
| `GridUnits` | 1024 | streaming cell size in s&box units (placements are grouped on this grid) |
| `ParseCells` | 0 | 1 = also scan every EPxxx_yyy.bin cell |
| `AllParts` | 0 | 1 = scan every part of every file, not only `cid_staticobject.bin` |
| `Entities` | 1 | also place `content::GenericEntity` → `MeshComponent` meshes (doors, furniture, props that are not StaticObjects) |
| `Lights` | 1 | place the level's point/spot lights (`MaxLights` 6000, `LightsPerCell` 40). Brightness = `LightScale` 0.6 × intensity^`LightGamma` 0.5, at most `LightCap` 10; a light reaches where intensity/d² drops to `RangeThreshold` 0.05 (never beyond its own range or `MaxRange` 25 m); `MinIntensity` 0.02 skips the dimmest; `SpotAxis` 1 = spots shine down local +Z (-1, 2 = -Y, 3, -3); `LightColourOrder` 0 auto / 1 RGBA / 2 BGRA |
| `Ambient` | 0.03 | ambient floor; `Sun` 0 = directional light intensity (0 = none); `Sky` 0 = flat white background like the game's void (1 = day skybox); `SkyLight` 0 = whether that skybox lights the scene |
| `HashProbe` | 1 | brute-force hash probe (spellings × algorithms) if the package ids don't resolve the mesh ids |

Mesh references in level files are 64-bit `r::ResourceID`s. They are not hashes of the path: the mapping lives in the
`.packmeta` next to each package (`Code/Formats/PackMeta.cs`): a NUL-separated name table, a record offset table, a
sorted id index and per-resource records of `0xD34DB33F` objects, where the `r::ResourceID` object is the resource's id
and `0x35AE54C1` objects hold `{ kind, fileIndex }`.
