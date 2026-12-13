# Northlight object stream + `content::StaticObject` — recovered from Control_DX12.exe

Source: static analysis of `Control_DX12.exe` (Game_rmdwin10_f.exe, FileVersion 0.0.518.2177, build 2025‑03‑23).
Addresses below are image VAs (ImageBase 0x140000000). Everything here is implemented in
`Code/Formats/ObjectStream.cs` and exercised by `Tests/FormatTests/ObjectStreamTest.cs`.

Correction to `exe_findings.md`: the per‑class serialisers **are** in the exe. Only the stream primitives
(`r::FileStream::operator>>`, `r::BufferedMemoryStream::read`, `r::ObjectStreamProcessorBase::pushContext/popContext`,
`r::StringHash64`, `r::GlobalID`, `r::makeStringCRC32`) are imported from `rl_rmdwin10_f.dll`.

## 1. Context framing (`pushContext` / `popContext`)

Writer wrappers 0x1400660d0 (push) and 0x140066010 (pop); readers 0x1400663a0 (BufferedMemoryStream) and 0x140066b10
(FileStream); array skipper 0x1401cdf70.

```
u32 magic          0xD34DB33F  (legacy files: 0xDEADBEEF, no headerVersion field)
i32 headerVersion  2 (writer constant). 1 = one extra u32 follows classVersion.
u32 totalLength    from the leading magic to the end of the trailer, inclusive
u32 typeCrc        r::makeStringCRC32(className, 0)
i32 classVersion   must be inside the class' (min,max); the reader stores it as the "stream version" used by gates
…payload…
u32 magic          trailer (popContext writes it, then seeks back and patches totalLength)
```

* Length is patched as `endPos − startPos` where startPos is the magic position: `totalLength` is the whole block.
* The reader's popContext re-reads the trailer and errors if `pos − start != totalLength` ("exiting" / overrun).
* Arrays: `i32 count` followed by `count` blocks (0x1401cdf70 skips `count` blocks by `totalLength − (12|8)`).
* Processor flag `+0x370` selects a *compact* mode (only `i32 classVersion` per context, no magic/length/crc). The exe
  only sets it to 1 in save-game/ReloadLayer paths (0x1402c7384, 0x1402d2643); content loading leaves it 0.
* Polymorphic reads: if `isTypeCRCCorrect` fails the reader asks `r::ClassFactory::getTypeInfo(typeCrc)` — so a
  stream can carry heterogeneous objects, identified purely by `typeCrc`.
* **Even primitive members get a context**: `operator>>(ObjectStreamProcessor&, r::ResourceID&)` (0x140286e40 /
  0x140286cd0) pushes a context with `(typeId = ResourceID::getTypeIDStatic(), min=1, max=1)`, reads one u64, pops.
  So a ResourceID member is a 32‑byte block: 20 header + 8 payload + 4 trailer.

Type id = CRC‑32 of the class name. Each class has a lazy getter (`r::makeStringCRC32(name, 0)`, e.g. StaticObject
0x140b5a600). The polynomial/init cannot be read from the exe; `Crc32.Variant` keeps Standard / NoFinalXor / InitZero /
Castagnoli tables and `LevelProbe` prints which variant matches real data (`CRC variant hits:`).

## 2. `content::StaticObject` (serialiser vtable at 0x140eee500)

Readers: 0x140b65620 (BufferedMemoryStream, header mode), 0x140339720 (FileStream, header mode),
0x140b65280 (FileStream, no headers — version supplied externally). Writers 0x140b66970/0x140b66c90/0x140b66fc0.
JSON writer 0x140b673d0 gives the member names. Accepted class versions **10..19** (pushContext args 0x13 / 0xa).

| # | gate (classVersion ≥) | wire | member | notes |
|---|---|---|---|---|
| 1 | always | 12 × f32 | `m_mTransform` | `m::Matrix4x3Template<float>`, read as 12 consecutive floats (helper 0x14011a910 / 0x14011b1a0). Treated as 3 axis rows + translation row; probe reports plausibility. |
| 2 | always | ResourceID block (32 B) | `m_ridStreamedCollisionPackage` | FNV‑1a‑64 (`r::StringHash64`) of a path |
| 3 | always | ResourceID block (32 B) | `m_ridRenderMesh` | the `.binfbx` to draw |
| 4 | 4 | u32 | `m_uFlags.uFlags` | default 0 |
| 5 | 11 | u8 bool | `m_bIsReflectionObject` | |
| 6 | 12 | u32 | `m_uTransparentRenderClass` | default 2 |
| 7 | 12 | f32 | `m_fTransparentRenderOffset` | |
| 8 | 13 | u32 | `m_uUmbraID` | default 0xFFFFFFFF |
| 9 | 14 | GlobalID | `m_pHierarchyLODParent` | `operator>>(BufferedMemoryStream&, GlobalID&)` is in the DLL; size unproven (8 or 16). The reader tries 8, then 16, and keeps the one that lands exactly on the trailer. |
| 10 | 14 | u8 bool | `m_bIsHierarchyLODMesh` | |
| 11 | 15 | String | `m_strMaterialSet` | `r::String` = u32 length + bytes (assumed, validated by trailer alignment); runtime keeps `StringHash64` of it |
| 12 | 17 | f32 | `m_fLodScaleOverride` | default 1.0 |

Between fields 4 and 5 the readers call `fixup(kind, 0)` callbacks for versions <5, <7, <8 and 10..18 — those do
not consume stream bytes.

Runtime object layout (for reference): transform +0x00, collision rid +0x30, mesh rid +0x38, flags +0x40, bool +0x44,
render class +0x48, offset +0x4c, umbra +0x50, matset hash +0x58, lod scale +0x60, GlobalID +0x68 (0x20 bytes incl.
spinlock byte at +0x18), bool +0x88.

## 3. Surrounding classes (same technique)

* `content::EntityBatch` v1..7 (reader 0x140b16bb0, JSON 0x140b16cc0): `m_vecStaticObjects` (v≥2),
  `m_vecGenericEntities` (v≥1), `m_vecTrackedEntities` (v≥5), `m_vecProxyLODs` (v≥7), `m_vecDecals` (v≥3),
  `m_vecVolumes` (v≥4), `m_arrResources` (v≥6). The `m_vec*` arrays are `i32 count` + `count` **GlobalID references**
  (array reader 0x140ab7780 → element reader 0x140acb120 → `operator>>(…, GlobalID&)`), not inline objects. The objects
  themselves live in a pool keyed by GlobalID (`coregame::GenericEntityUtils::fixPointers(ObjectIDMap, DataPoolMap, …)`).
* `content::StreamingUnit` v1: `m_pEntityBatch` (GlobalID), `m_bPreloadOnly` (u8).
* `content::GenericEntity` v1..4 (reader 0x140be0ac0): base block `r::ContentEntityBase`, `m_mTransform` (12 f32),
  v≥2 `m_strBlueprint` (String), `m_vecComponents` (GlobalID array), v≥3 `m_fInstantiationDistance` (f32),
  v≥4 `m_uCustomTags` (u32).
* `content::TransformComponent` v1: base `content::GenericComponent` block (`m_eCreationRole`), `m_tLocal`,
  `m_gidParentTransform` (GlobalID).
* `content::MeshComponent`: `m_eCreationRole`, `m_resourceMesh`, `m_bIsReflectionObject`, `m_eTransparentSortCategory`,
  `m_fTransparentSortOffset`, `m_strMaterialSet`, `m_bDisableAsShadowCaster`, `m_fLodScaleOverride`.
* `content::CellInfo` v1: `m_uX`, `m_uZ`, `m_iLowDetailFoliageCount`, `m_iHighDetailFoliageCount` (4 × u32).
* `content::LowDetailCellInfo` v5: `m_boundBox` (r::BoundBox block). `content::HighDetailCellInfo` v2: empty.
* `content::PersistentLevelBlock` v12: `m_boundBox`, `m_gid` (GlobalID).
* Cell file names: `%sHD%03d_%03d.bin`, `%sLD%03d_%03d.bin`, `%sEP%03d_%03d.bin` under `%s\levels\%s\` (dev layout);
  shipped builds carry the same streams inside `.rmdl` parts.

## 4. What the loader does with this

`StaticObjectExtractor.Extract(part)` scans every byte offset for a valid block (magic + sane header + matching
trailer), keeps blocks whose `typeCrc` is `content::StaticObject` under any CRC variant **or** whose shape is
"48 bytes + two 32‑byte ResourceID blocks with the same typeCrc", parses them with the table above, and resolves
`m_ridRenderMesh` against FNV‑1a‑64 of every spelling of every `.binfbx` path in the mounted packages
(`Fnv.PathVariants`). `RmdlSceneLoader` spawns one `ModelRenderer` per resolved placement; parts with no
StaticObject blocks fall back to the heuristic `PlacementScanner`.

## 5. Still unverified against real data (the probe reports each)

1. CRC‑32 variant of `r::makeStringCRC32` → `CRC variant hits`.
2. Matrix4x3 row order (translation last vs first) → `matrix layout: N/M look like …`.
3. GlobalID wire size (8 vs 16) → `GlobalID size guesses`.
4. `r::String` encoding (u32 length prefix assumed) → shows up as non‑zero `trailing bytes` if wrong.
5. Exact string hashed into `m_ridRenderMesh` (path spelling / case / prefix) → `meshes resolved` count.
