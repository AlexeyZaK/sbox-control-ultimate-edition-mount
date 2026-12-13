# What the Alan Wake s&box mount (K3rhos/alan_wake) teaches about Control's levels

Alan Wake (2010) and Control (2019) are both Northlight/Remedy-engine games. Their level data share names that
Control's executable still contains, so the AW mount is the best template we have for the level container.

## Level layout (AW)

```
data/worlds/{world}/levels/{level}/HD012_032.bin   high detail cell (playable content)
data/worlds/{world}/levels/{level}/LD012_032.bin   low detail cell (distant version)
data/worlds/{world}/levels/{level}/global.bin      level-wide objects
data/worlds/{world}/levels/{level}/persistent.bin  (skipped by the AW mount)
```
Cell = 128 m, cell x covers `(x - 40) * 128 .. +128` m (CellBias 40). Control's exe formats the same names:
`%s\levels\%s\%s*.bin`, `%sHD%03d_%03d.bin`, `%sLD%03d_%03d.bin`, `%sEP%03d_%03d.bin`, `Global.bin`, `Persistent.bin`,
plus `global\cid_globalversion.bin`.

## Cell container (AW `AwCellFile.Read`)

```
u32 count
count × { u32 nameLen; latin1 name[nameLen]; u32 size }
ONE zlib stream → all blobs back to back, in table order
```
Blob names are `cid_<classname>.bin`: `cid_staticobject.bin`, `cid_dynamicobject.bin`, `cid_pointlight.bin`,
`cid_spotlight.bin`, `cid_terraindata.bin`, ... — the CID enum from Control's exe (`cid_table.tsv`:
`CID_STATICOBJECT=130`, `CID_POINTLIGHT=156`, `CID_SPOTLIGHT=143`, `CID_CELLINFO=201`, ...) is the same naming scheme.

`Code/Formats/CellContainer.cs` implements this with compression sniffing (zlib / LZ4 frame / LZ4 block / stored),
since Control may have swapped zlib for the LZ4 it uses in its Pack2 archives.

## Inside `cid_staticobject.bin` (AW)

`u32 version, u32, u32 count, u32 0`, then fixed 77 byte records:
`f32[9] rotation (row-major, rows = local axes), f32[3] position (m, Y-up), u32 collisionId, u32, u32 meshId`.
Resource ids are CRC32 of `data\path`. Control's equivalent is `content::StaticObject` serialised as a
`0xD34DB33F` record (`staticobject_schema.md`) with FNV-1a-64 `r::ResourceID`s — so inside the same blob we expect
our existing record stream, which `StaticObjectExtractor` already parses. If the blob turns out to be fixed records
instead, the log prints its first 64 bytes.

## Coordinates (AW mount)

`sbox = (x, z, y) * 39.3701`, `Rotation.LookAt(forward = (m0, m2, m1), up = (m3, m5, m4))`, mesh winding flipped.
Our model loader uses `(-x, -z, y)`; if props end up mirrored relative to AW's convention, that is the first knob.

## Scene assembly pattern worth copying later

Per-cell `PrefabBuilder` prefab (terrain + `statics`/`dynamic`/`lights` groups, detail groups streamed by distance),
and a `SceneLoader` per area that instantiates every cell prefab, centres the playable cells on the origin, adds
sun/sky and picks a spawn point on open ground.
