# Dishonored mount for s&box

A game mount addon that lets s&box read **Dishonored** (2012, Unreal Engine 3; Steam AppId 205100 — the Definitive
Edition is the same app) straight from its install folder and expose its static meshes as `mount://dishonored/...`
models and each level area as a scene. Nothing is extracted or copied and no game data is bundled; the player must
own the game.

> **Status: second drop.** First real-install log confirmed the package tables, LZO and class resolution; the object preamble (state frame size for v691+, component template owner) is fixed from it. The package reader, LZO/zlib chunk inflation,
> property lists, textures, materials, static meshes and level placements all pass synthetic round-trip tests
> written from the public UE3 layout; the next step is a log from the real game (see *Trying it*).

## Clean room

UE Viewer / umodel is not open-licence for reuse and none of its code is used here. Everything in `Code/Formats/` was
written from the published descriptions of the Unreal Engine 3 package format and the LZO1X bitstream:

| Format | Source of the layout | Reader |
|---|---|---|
| Package summary, name / import / export tables, compressed chunk table | UE3 package format documentation (Unreal Wiki "Package File Format", UE Explorer notes) | `UnrealPackage.cs` |
| Chunk compression (FCompressedChunkHeader + blocks; zlib / LZO1X) | same; LZO1X bitstream description | `UnrealPackage.cs`, `Lzo.cs` |
| UObject preamble (state frame, component template owner, net index) and tagged property lists | UE3 property serialisation docs; layout cross-checked against the MIT-licensed UELib (Eliot van Uytfanghe) | `UnrealObject.cs` |
| UTexture2D mip chain, FUntypedBulkData (inline / `.tfc` / chunk-compressed) | UE3 texture streaming docs | `Texture2D.cs` |
| UStaticMesh render data (elements, position / tangent / colour vertex buffers, index buffer) | UE3 static mesh rendering docs; located by shape, validated against buffer sizes | `StaticMesh.cs` |
| UMaterial / UMaterialInstanceConstant texture slots | UE3 material docs | `MaterialInfo.cs` |
| Level actors: StaticMeshActor / InterpActor transforms, StaticMeshCollectionActor cached matrices | UE3 actor / component docs | `Level.cs` |

Dishonored is file version 801, licensee 30 (Gildor forum). Arkane's licensee tweaks are unknown in detail, so the
readers are deliberately tolerant: the export table detects per-entry padding, object preambles try the state-frame
variants, and static meshes are found by scanning for the vertex-buffer headers rather than trusting a field list.

## Layout

```
DishonoredMount/
├─ Assets/shaders/dishonored.shader   UE3 material approximation (diffuse, normal incl. DXT5-alpha normals, spec → roughness, alpha test)
├─ Code/
│  ├─ GameMount.cs                    DishonoredMount : BaseGameMount — install, package inventory, model/scene registration, lookups
│  ├─ InstallFolder.cs                Steam (via s&box) or a path from mounts/Dishonored/install_path.txt / SBOX_DISHONORED_PATH
│  ├─ Formats/                        engine-independent readers (unit-tested)
│  ├─ Resource/
│  │  ├─ Settings.cs                  mounts/Dishonored/dishonored.json tunables
│  │  ├─ Textures.cs                  Texture2D → Texture (inline, .tfc, compressed mips)
│  │  ├─ Materials.cs                 MaterialInfo → Material (dishonored.shader), cached per mount
│  │  ├─ ModelLoader.cs               StaticMesh → Model (LODs, per-section winding check, collision from LOD 0)
│  │  └─ LevelSceneLoader.cs          level packages → Scene (cells, placeholders, start area, spawn, lighting, streamer)
│  └─ Streaming/DishonoredStreamer.cs per-frame streaming of placeholders around the camera
├─ GameCode/DishonoredStreamer.cs     same streamer for game projects (namespace Dishonored.Game)
├─ Tests/FormatTests/                 dotnet console project + make_fixtures.py (synthetic LZO vectors and a tiny cooked package)
├─ Build/package.local.dishonored.csproj   precompiled mount dll → dist/mounts/Dishonored/
└─ dist/mounts/Dishonored/            drop-in folder: dll, Assets/, install_path.txt, dishonored.json
```

## Trying it

1. Copy `dist/mounts/Dishonored/` to `<s&box>\mounts\Dishonored\`.
2. The mount finds the game by itself: `SBOX_DISHONORED_PATH`, then `mounts/Dishonored/install_path.txt` if you
   created one (copy `install_path.example.txt`; it is not in the zip so updates never overwrite it), then every
   Steam library in `libraryfolders.vdf`, then the usual folders on each fixed drive. A manual path always wins.
3. Start s&box, open the mounts, enable Dishonored, and open one of the `maps/<area>` scenes.
4. Send the log (`sbox-*.log`). Everything the readers decide is logged: package versions, export padding, which
   preamble variant parsed, mesh layouts, material texture choices, how transforms were obtained, unresolved meshes.

Conventions: Unreal is Z-up left-handed (X forward, Y right), s&box Z-up right-handed (Y left) — Y is mirrored and
units scale by `UnitScale` (0.75 in per uu). Triangle winding is decided per section from the vertex normals.

## Settings (`dishonored.json`)

| Key | Default | Meaning |
|---|---|---|
| UnitScale | 0.75 | s&box units per Unreal unit |
| Streaming / StreamDistance / GridUnits | 1 / 30000 / 1536 | placeholder streaming around the camera |
| MaxPlacements / MaxUniqueModels / BuildSeconds | 2500 / 120 / 25 | eager start-area budget |
| DefaultDraw / MinDraw | 12000 / 1500 | draw distance for meshes without / with a tiny cull distance |
| FlipWinding | 0 | 0 = per section from normals, 1 = force reversed, -1 = force as stored |
| Collision / Translucent / VertexColor | 1 / 1 / 0 | collision from LOD 0; translucent sections alpha-tested (0 = skipped); vertex colour multiply |
| Lods | 3 | mesh LODs imported |
| PerFileScenes / AllPackagesAsMaps | 0 / 0 | one scene per package too; treat every package with a Level export as a map |
| StartX / StartY | — | spawn position in Unreal units (default: first PlayerStart) |
| LogExports / DumpFiles | 0 / 0 | export class histogram per level; package list to mounts/Dishonored/dishonored_files.txt |

## Building

```
cd Build && dotnet build -c Release            # needs .NET 11 SDK and the s&box reference assemblies in ~/sbox-refs
cd Tests/FormatTests && python3 make_fixtures.py && dotnet run -c Release
```

## Known gaps

Skeletal meshes, animations (Sony edgeanim), Wwise audio, lights, terrain, Kismet, decals and particle systems are
not read. Level streaming volumes are ignored: every package of an area is placed at once and streamed by distance.

## v3
Bulk-data payload length follows the engine (element count / compressed chunk), mip chains are found by signature,
imports whose package is not a file are resolved through a global object index, export tables tolerate a stale
depends offset (DLC packages).
