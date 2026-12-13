# Grand Theft Auto IV mount for s&box

A game mount addon that lets s&box read **Grand Theft Auto IV: The Complete Edition** (Steam AppId 12210; Episodes
from Liberty City 12220 also picked up) straight from its install folder and expose Liberty City's models as
`mount://gta4/...` resources and its placement files as scenes. Nothing is extracted or copied, no game data or keys
are bundled; the player must own the game.

> **Status: early.** Verified on a Complete Edition 1.2.0.59 install: the key is found, all 258 archives open,
> drawables decode through their vertex declarations and Liberty City streams in. Still rough: fragment props are
> approximate, water is a flat plane, no vehicles, peds, animation, audio, time-of-day or traffic.

## Clean room

GTA IV tooling is almost all GPL (SparkIV / RageLib, OpenRAGE). None of that code is used here. Everything in
`Code/Formats/` was written from the published format descriptions:

| Format | Source of the layout | Reader |
|---|---|---|
| `.img` v3 archive (+ AES-256-ECB ×16 directory encryption) | GTAMods wiki *IMG archive*, *Cryptography* | `ImgArchive.cs`, `ArchiveKey.cs` |
| RSC5 resource container (zlib, system/graphics segments, pointer nibbles) | GTAMods wiki, Sanny Builder `rsc_en.txt` | `Rsc.cs` |
| `.wtd` texture dictionary (`pgDictionary<grcTexturePC>`) | `rsc_en.txt` struct dump | `Wtd.cs` |
| `.wdr` drawable (`gtaDrawable`: shader group, LOD models, vertex declarations) and `.wdd` dictionaries | GTAMods wiki *WDR*, `rsc_en.txt` | `Wdr.cs`, `Wdd.cs` |
| `.wft` fragments (drawables located by their published vtable value, or by shape) | GTAMods wiki *VTable* | `Wft.cs` |
| `.wpl` binary placements | GTAMods wiki *WPL* | `Wpl.cs` |
| `.ide` item definitions | GTAMods wiki *IDE* | `Ide.cs` |

**The archive key is never shipped.** The game's IMG directories are encrypted with a 32-byte key that lives in
`GTAIV.exe` / `EFLC.exe`. At mount time the player's own executable is read, the key is located (known per-build
offsets first, then a scan) and verified against the publicly documented SHA-1 fingerprint, and it stays in memory
only. Without a verifiable key the encrypted archives are skipped and the log says so.

## Layout

```
GtaIVMount/
├─ Assets/shaders/gta4.shader     RAGE gta_default/normal/spec approximation (diffuse, normal, spec→roughness, vertex colour, alpha test)
├─ Code/
│  ├─ Assembly.cs                 global usings
│  ├─ GameMount.cs                Gta4Mount : BaseGameMount — install, key, archives, index, resource registration, lookups
│  ├─ InstallFolder.cs            IInstallFolder: Steam (via s&box) or a path from mounts/GTAIV/install_path.txt / SBOX_GTA4_PATH
│  ├─ Formats/                    engine-independent readers (no Sandbox dependency beyond Vector3; unit-tested)
│  │  ├─ Bin.cs                   little-endian helpers, Jenkins one-at-a-time hash
│  │  ├─ ArchiveKey.cs            key from the executable, AES-256-ECB ×16 block decrypt
│  │  ├─ ImgArchive.cs            IMG v3 header/table (plain or encrypted), sector reads
│  │  ├─ Rsc.cs                   RSC5: flags → segment sizes, inflate, pointer resolution, collections, strings
│  │  ├─ Wtd.cs                   texture dictionary: names, sizes, D3D formats, mip chains
│  │  ├─ Wdr.cs                   drawable: shaders + texture params, LODs, models, geometries, vertex declarations
│  │  ├─ Wdd.cs                   drawable dictionary entries
│  │  ├─ Wft.cs                   fragments: main drawable, or merged undamaged children
│  │  ├─ Wpl.cs                   placements: instances (with LOD chain), interiors; other sections skipped by size
│  │  └─ Ide.cs                   objs / tobj / txdp
│  ├─ Resource/
│  │  ├─ Settings.cs              mounts/GTAIV/gta4.json tunables
│  │  ├─ Textures.cs              dictionary → Texture conversion, texture lookup chain
│  │  ├─ Materials.cs             shader preset + textures → Material (gta4.shader), cached per mount
│  │  ├─ ModelLoader.cs           WdrModelLoader: drawable → Model (LODs, collision from LOD 0)
│  │  └─ MapSceneLoader.cs        placements → Scene (cells, placeholders, start area, spawn, lighting, streamer)
│  └─ Streaming/Gta4Streamer.cs   per-frame streaming of placeholders around the camera
├─ GameCode/Gta4Streamer.cs       same streamer for game projects (namespace Gta4.Game)
├─ Tests/FormatTests/             dotnet console project: synthetic encrypted IMG, RSC5 wtd/wdr/wdd, wpl, ide round trips
├─ Build/                         builds the precompiled mount dll (package.local.gta4.dll)
└─ dist/mounts/GTAIV/             drop-in mount folder: gta4.json + Assets (dll is a build output, not committed)
```

## Install

1. Build (needs the .NET 11 SDK and the s&box managed assemblies in `~/sbox-refs` or `$(SboxRefs)`):
   ```
   cd Build && dotnet build -c Release        # → ../dist/mounts/GTAIV/package.local.gta4.dll
   ```
2. Copy `dist/mounts/GTAIV/` to `<s&box>/mounts/GTAIV/` (dll, `gta4.json`, `Assets/shaders/gta4.shader`).
3. Tell it where the game is. `dist/mounts/GTAIV/install_path.txt` is shipped pointing at `S:\Grand Theft Auto IV`;
   edit it to your folder (the one containing `GTAIV.exe`, `pc/` and `common/`, or its parent - both work). This
   file, or the `SBOX_GTA4_PATH` environment variable, **overrides Steam detection**, so it works for Family Sharing
   installs, other library drives and non-Steam copies. Delete the file to fall back to Steam's own install lookup.
4. In the editor the mount shows up as **Grand Theft Auto IV**: models under their archive paths
   (`mount://gta4/gtaiv/pc/data/maps/manhat/manhat01/<model>.wdr.vmdl`), scenes under `maps/<root>/...`:
   `liberty_city` is every placement file of that game root at once, and there is one scene per map area
   (`manhat`, `jersey`, `bronx`, `brook`, ...). Set `PerFileScenes: 1` to also get one scene per `.wpl` segment.

## How it works

1. **Initialize** – `IsAppInstalled(12210 | 12220)` (or the override folder), count `*.img`.
2. **Mount** –
   * read `GTAIV.exe` / `EFLC.exe` → `ArchiveKey.FromExecutable`;
   * parse every `.img` (`ImgArchive.Parse`; encrypted directories decrypted with the key), register each entry under
     `<img path without .img>/<entry name>`; loose `.ide/.wpl/.wdr/.wtd/.wdd` files too;
   * parse all `.ide` files → model name → (txd, draw distance, flags); name hashes (`JenkinsHash.OfLower`) → names;
   * register every `.wdr` as a Model; index every `.wdd` (system segment only) and register each entry as
     `<wdd path>/<name>.wdr`;
   * register one Scene per game root plus one per `.wpl`.
3. **Model load** – read the entry, inflate the RSC5, decode the drawable: for each LOD/model/geometry the vertex
   declaration (or the fixed 36/52-byte layout) is decoded into position / normal / tangent / uv0 / uv1 / colour,
   indices are a u16 triangle list. GTA IV is Z-up metres: positions × 39.37, no axis swap. LOD 0 becomes the
   trace + collision mesh (foliage/decal shaders excluded). LOD distances come from the drawable when sane.
4. **Materials** – the shader preset name (`gta_normal_spec.sps`, `gta_trees.sps`, ...) picks alpha test / two sided /
   roughness; `DiffuseSampler`, `BumpSampler`, `SpecSampler` are looked up by name: the drawable's embedded
   dictionary, then the model's IDE txd and its `txdp` parents, then (once, lazily) an index of every dictionary's
   texture names. DXT1/3/5 → `DXT1/3/5`, A8R8G8B8/X8R8G8B8 → `BGRA8888`, L8 → `I8`, mips smallest first.
5. **Scenes** – `.wpl` instances are resolved by hash to model paths; draw distances from the IDE (× `DrawScale`, floor
   `MinDraw`); rotation from the stored quaternion (inverted by default, `QuatInvert`). Each placement becomes a
   placeholder GameObject (name = model mount path, tags `gta4_prop`, `gta4_lod`, `dd<units>`) under a grid cell
   object (`gta4_cell`, `GridUnits` ≈ 52 m). The densest neighbourhood (or `StartX/StartY` in game metres) is
   materialised up front within `MaxPlacements` / `MaxUniqueModels` / `BuildSeconds`; the rest is streamed by
   `Gta4Streamer` within each object's own draw distance. LOD stand-ins (`LodDepth` ≥ 1) are hidden close up.

## Settings (`mounts/GTAIV/gta4.json`)

| Key | Default | Meaning |
|---|---|---|
| `Streaming` | 1 | placeholders + streamer (0 = materialise the start area only) |
| `MaxPlacements`, `MaxUniqueModels`, `BuildSeconds` | 3000, 80, 25 | start-area budget |
| `MaxPlaceholders` | 250000 | cap on placeholder GameObjects |
| `GridUnits` | 2048 | streaming cell size (units) |
| `StreamDistance` | 60000 | hard ceiling on any draw distance (units; ≈ 1.5 km) |
| `DrawScale`, `MinDraw` | 1.0, 30 | IDE draw distance multiplier and floor (m) |
| `LodDepth` | 1 | 0 = detail objects only, 1 = also their first LOD stand-ins, 2 = ... |
| `QuatInvert` | 1 | negate the placement quaternion's vector part (set 0 if everything is rotated wrong) |
| `FlipWinding` | 0 | reverse triangle winding (set 1 if models are inside out) |
| `Collision` | 1 | collision meshes from LOD 0 |
| `VertexColor` | 0 | multiply albedo by vertex colour |
| `Sun`, `Ambient`, `Sky` | 1.6, 0.12, 1 | default lighting |
| `Water`, `SeaLevel` | 1, 0 | flat sea plane at sea level (m) until `water.dat` is read |
| `Interiors`, `Timed` | 1, 1 | place MLO interiors / time-of-day objects |
| `PerFileScenes` | 0 | also register every `.wpl` streaming segment as its own scene |
| `TextureSearch` | 1 | fall back to a one-off index of all dictionaries for missing textures |
| `StartX`, `StartY` | – | start position in game metres (e.g. Star Junction ≈ -230, 1000) |
| `DumpFiles` | 0 | write the full file list to `mounts/GTAIV/gta4_files.txt` |

## First run – what to look at in `sbox.log`

The mount logs under `[GTAIV]`:

* `Archive key verified from GTAIV.exe @ 0x...` – if instead you see *no archive key found*, the executable is a build
  the offsets table and scan did not recognise (modified/cracked exes will never verify). Encrypted archives are then
  skipped and only unencrypted ones (if any) mount.
* `GTA IV mounted in Ns: A archives (F failed), ... drawables, ... placement files, ... definition files` – F should be
  0; the first few failures are logged with the reason.
* `Extensions: .wdr×N .wtd×N ...` and `Placement files: ...` – a sanity check on what was found.
* Per-model lines (first 12): mesh/LOD counts, the decoded vertex layout and the shader presets with their diffuse
  texture names. If models come out as spikes or garbage, the vertex declaration decoding (`Wdr.cs`, `WdrVertexLayout`)
  is the first suspect; the layout string says which path was used.
* `liberty_city: N placement files ...: X instances → Y placements kept (... without a drawable)` – a large
  "without a drawable" count means hash → name resolution failed (IDE files not found, or the hash variant differs).
* Streamer reports every 10 s.

If anything is systematically off, set `DumpFiles: 1`, grab the log and the file list, and the fix is usually a
one-line offset change.

## Roadmap

* `.wbn` / `.wbd` collision bounds instead of render-mesh collision.
* Fragment bone transforms (children of split fragments are currently merged in bone-local space), `.rpf` archives.
* Real water from `water.dat`, time cycle lighting, `2dfx` lights from the IDE files.
* Vehicles and peds as models (skinned `.wdr`/`.wft` + `.wtd`).

## Licence

MIT (see `LICENSE`). Not affiliated with Rockstar Games or Facepunch. The mount reads a legitimately installed copy
of the game; it contains no game assets and no keys.
