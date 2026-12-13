> **CORRECTION (later findings):** the 64-bit `r::ResourceID`s in level data are *not* FNV-1a-64 of the path — they are
> opaque ids whose names live only in the `.packmeta` files (see `Code/Formats/PackMeta.cs`). Record type ids are CRC-32 of the
> lowercased type name. The notes below are kept as the original exe analysis.

# Control_DX12.exe — static analysis notes

> **Correction (second pass):** the statement below that the serialisers live only in the DLLs is wrong. The exe
> contains the per-class read/write/JSON code for the `content::*` types (e.g. `content::StaticObject` readers at
> 0x140b65620 / 0x140339720 / 0x140b65280, serialiser vtable 0x140eee500); only the stream primitives are imported.
> The recovered framing and field tables are in `staticobject_schema.md` and implemented in `Code/Formats/ObjectStream.cs`.


Analysed 2026-12-13 from the user-supplied copy. No code was executed; `pefile`, `capstone`, `strings` only.
The binary itself is **not** stored in this repository, only derived tables.

## Identity

| | |
|---|---|
| SHA-1 | `0b47757394baca313c9dc792b9f9755ace962b79` |
| SHA-256 | `9441db3ae75b267abd989846ad0895e3fe24abcc0f06e58f93c34fc8d4736506` |
| Size | 20,472,320 bytes, PE32+ x64, 6 sections, not packed (`.text` entropy 6.27) |
| Link time | 2025-03-23 20:15:46 UTC |
| Version resource | FileVersion 0.0.518.2177, ChangeList 5182177, PublishDate 3/23/2025, CompanyName *Remedy Entertainment Plc.*, BranchRoot `w:\p7\main` |
| Original name | `Game_rmdwin10_f.exe` (PDB `W:\p7\main\code\remedy\bin\v141\RmdWin10\Final\Game_rmdwin10_f.pdb`) |
| Authenticode | **none** — Remedy does not sign this binary, so provenance cannot be proven by signature. Everything else (build metadata, imports, unpacked layout, PDB path) is consistent with a genuine Remedy "Final" build. |

Verdict: nothing wrong with it. It is a real, unmodified-looking March 2025 Control build.

## The exe is only half the oracle

`Game_rmdwin10_f.exe` imports the engine from sibling DLLs:

```
app_rmdwin10_f.dll  bonsai_rmdwin10_f.dll  coregame_rmdwin10_f.dll  coreshared_rmdwin10_f.dll
d3d_rmdwin10_f.dll  input_rmdwin10_f.dll   loc_rmdwin10_f.dll       navigation_rmdwin10_f.dll
network_rmdwin10_f.dll  physics_rmdwin10_f.dll  platform_rmdwin10_f.dll  puppet_rmdwin10_f.dll
renderer_rmdwin10_f.dll  rl_rmdwin10_f.dll  snd_rmdwin10_f.dll  ui_rmdwin10_f.dll  CoherentUIGT.dll
```

The serialisation primitives (`r::` namespace: stream reader, `readVersion`, `ResourceID`, `StringHash64`,
`ClassTypeInfo`) are *called through the import table* — they live in `coreshared_rmdwin10_f.dll`, and the
runtime component readers (`coregame::MeshComponentState` etc.) in `coregame_rmdwin10_f.dll`. To finish the
level schema those two DLLs are needed alongside the exe.

## Serialisation format (confirmed from code)

Reader functions at `0x140066190`, `0x1400663a0`, `0x140066970`, `0x1401cdf70`; writer at `0x140065e9b`.

* Two magics are accepted: `0xDEADBEEF` (legacy) and `0xD34DB33F`.
* Record header: `D34DB33F` → `{u32 magic, u32 version, u32 totalLength}` (12 bytes);
  `DEADBEEF` → `{u32 magic, u32 totalLength}` (8 bytes). `totalLength` includes the header.
  Code at `0x1401ce04f`: `headerSize = (magic == D34DB33F) ? 12 : 8; skip(totalLength - headerSize)`.
* Records nest. `0x1400663a0` is `readVersion(min, max)`: reads a u32, asserts `min <= v <= max`, pushes it on a
  version stack (`this+0x328`, linked through `+0x28`). So every class serialises itself **by hand** with a version
  number — this is *not* a generic reflected property list. There is no registry to dump; each class's read
  function must be followed individually.
* Stream object layout (reader `this`): `+0x340` → buffer `{+0x128 begin, +0x138 cursor, +0x148 end}`,
  `+0x370` = "is writing" flag, `+0x328` = current version.
* Hashes: FNV-1a 32 inlined ~970× (offset `0x811C9DC5`, prime `0x01000193`), FNV-1a 64 ~70× (used by
  `r::StringHash64`, which `r::ResourceID` wraps — resource references are 64-bit FNV-1a of the path). No CRC32,
  xxHash or Murmur constants anywhere.

## Class ID enum (`cid_table.tsv`, 190 entries)

Extracted from a `{const char* name, u64 value}` table at file offset `0x123c118` (12 identical copies, one per
`OSPEnum` instance). Level-relevant ids:

| id | name | probably |
|---|---|---|
| 130 | `CID_STATICOBJECT` | static mesh placements (`content::StaticObject`) |
| 147 | `CID_ENTITYBATCH` | entity/component batches (`entities.bin`) |
| 157 | `CID_GENERICENTITY` / 228 `CID_GENERICCOMPONENT` | ECS entities + components |
| 156 / 143 | `CID_POINTLIGHT` / `CID_SPOTLIGHT` | lights |
| 201 / 158 / 182 | `CID_CELLINFO` / `CID_LOWDETAILCELLINFO` / `CID_HIGHDETAILCELLINFO` | streaming cells |
| 231 | `CID_COLLAPSEDLODMESH` | HLOD meshes |
| 165 | `CID_SOLIDBSP` | collision BSP |
| 206 / 234 | `CID_UMBRATILEBLOCK` / `CID_UMBRAVALIDIDS` | Umbra occlusion (matches control-unpack's umbratile.py) |
| 227 | `CID_LIGHTPROBEBLOCK` | light probes |
| 233 / 212 | `CID_AIGRIDBLOCK` / `CID_GWNPATHFINDINGBLOCK` | nav data |
| 221 | `CID_DECAL`, 235 `CID_MATERIAL`, 135 `CID_FOLIAGEDATA`, 136 `CID_LV3` | |

## Level file names seen in code

`entities.bin`, `scripts.bin`, `quest.bin` (one function, `0x140562a2d`), `episode.bin` + `grid.bin`
(`0x1404d9ea0`, `0x1404da7b0`), `global\cid_globalversion.bin` (`0x140654610`). Save-game side:
`%s\levels\%s\%s*.bin`, `%sEP%03d_%03d.bin`, `%sHD%03d_%03d.bin`, `%sLD%03d_%03d.bin`, `Global.bin`,
`Persistent.bin`. Expect `.rmdl` parts to carry names like these — `LevelProbe` prints them.

Fallback resources: `data\objects\hardcoded\helpers_missingmesh.binfbx` / `.binskeleton`, `data\objects\hardcoded\sky.binfbx`.

## Type names (`exe_type_names.txt`, 1012 entries)

699 `content::*` editor-side types (what gets serialised into level data), plus `coregame::*State` runtime
twins, `exporter::*`, `lv3::*`, `rend::*`. Transform/mesh-relevant: `content::TransformComponent`,
`content::MeshComponent`, `content::StaticObject`, `content::StaticHierarchyModifierComponent`,
`content::PointLightComponent`, `content::SpotLightComponent`, `content::AreaLightComponent`,
`content::DirectionalLightComponent`, `content::UmbraOccluderComponent`, `content::UmbraGateComponent`.

## What to do next

1. Run `Tests/LevelProbe` on a real `.rmdl` — the part names will map onto the list above.
2. Provide `coregame_rmdwin10_f.dll` and `coreshared_rmdwin10_f.dll` to locate `content::StaticObject` /
   `content::MeshComponent` / `content::TransformComponent` readers; their `readVersion(min,max)` calls and field
   reads give the exact record layout.
3. In the meantime the heuristic scanner should prefer **64-bit** hash hits (`ResourceID` = FNV-1a-64 of the path)
   and look inside `entities.bin` / static-object parts first.
