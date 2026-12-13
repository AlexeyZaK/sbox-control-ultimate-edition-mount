#!/usr/bin/env python3
"""Synthetic fixtures for the format tests: LZO vectors and a tiny cooked UE3 package (plain and chunk-compressed).

Nothing here comes from the game; the package is built from the public UE3 layout the reader implements.
Run:  python3 make_fixtures.py   (needs `pip install python-lzo`)
"""
import os, random, struct, lzo

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "fixtures")
os.makedirs(OUT, exist_ok=True)

# ---------------------------------------------------------------- LZO vectors
random.seed(7)
vectors = []
vectors.append(b"")
vectors.append(b"a")
vectors.append(b"hello hello hello hello world" * 40)
vectors.append(bytes(random.getrandbits(8) for _ in range(5000)))
vectors.append((b"0123456789abcdef" * 64 + bytes(random.getrandbits(8) for _ in range(300))) * 20)
vectors.append(bytes([0] * 70000))
big = bytearray()
while len(big) < 131072:
    big += bytes(random.getrandbits(8) for _ in range(random.randint(1, 40)))
    big += big[random.randint(0, max(0, len(big) - 1)):][:random.randint(1, 300)]
vectors.append(bytes(big[:131072]))
with open(os.path.join(OUT, "lzo_vectors.bin"), "wb") as f:
    f.write(struct.pack("<I", len(vectors)))
    for v in vectors:
        c = lzo.compress(v, 9, False) if v else b""
        f.write(struct.pack("<II", len(v), len(c)))
        f.write(v)
        f.write(c)
print("lzo vectors:", [(len(v)) for v in vectors])

# ---------------------------------------------------------------- UE3 package
TAG = 0x9E2A83C1
VERSION, LICENSEE = 801, 30

def fstr(s):
    b = s.encode("latin1") + b"\0"
    return struct.pack("<i", len(b)) + b

names = []
def N(s):
    if s not in names:
        names.append(s)
    return names.index(s)
def fname(s, num=0):
    return struct.pack("<ii", N(s), num)

# Imports: (class package, class name, outer index, name)
imports = []
def I(cls_pkg, cls, outer, name):
    imports.append((cls_pkg, cls, outer, name))
    return -len(imports)
pkg_core = I("Core", "Package", 0, "Core")
pkg_engine = I("Core", "Package", 0, "Engine")
cls_StaticMesh = I("Core", "Class", pkg_engine, "StaticMesh")
cls_Texture2D = I("Core", "Class", pkg_engine, "Texture2D")
cls_Material = I("Core", "Class", pkg_engine, "Material")
cls_MIC = I("Core", "Class", pkg_engine, "MaterialInstanceConstant")
cls_SMA = I("Core", "Class", pkg_engine, "StaticMeshActor")
cls_SMC = I("Core", "Class", pkg_engine, "StaticMeshComponent")
cls_SMCA = I("Core", "Class", pkg_engine, "StaticMeshCollectionActor")
cls_Level = I("Core", "Class", pkg_engine, "Level")
cls_PlayerStart = I("Core", "Class", pkg_engine, "PlayerStart")
cls_TexSample = I("Core", "Class", pkg_engine, "MaterialExpressionTextureSample")
pkg_other = I("Core", "Package", 0, "OtherPackage")
imp_mesh_other = I("Engine", "StaticMesh", pkg_other, "SM_FromOther")
imp_tex_other = I("Engine", "Texture2D", pkg_other, "T_Other_D")

# Exports: list of dicts; data filled later
exports = []
def E(cls, outer, name, flags=0, data=b""):
    exports.append({"cls": cls, "outer": outer, "name": name, "flags": flags, "data": data})
    return len(exports)

HAS_STACK = 0x02000000

# property helpers -------------------------------------------------
def prop(name, ptype, payload, array_index=0, struct_name=None, enum_name=None):
    out = fname(name) + fname(ptype) + struct.pack("<ii", len(payload), array_index)
    if ptype == "StructProperty":
        out += fname(struct_name)
    if ptype == "ByteProperty":
        out += fname(enum_name or "None")
    return out + payload
def p_bool(name, v):
    return fname(name) + fname("BoolProperty") + struct.pack("<ii", 0, 0) + bytes([1 if v else 0])
def p_float(name, v): return prop(name, "FloatProperty", struct.pack("<f", v))
def p_int(name, v): return prop(name, "IntProperty", struct.pack("<i", v))
def p_obj(name, v): return prop(name, "ObjectProperty", struct.pack("<i", v))
def p_name(name, v): return prop(name, "NameProperty", fname(v))
def p_enum(name, enum, v): return prop(name, "ByteProperty", fname(v), enum_name=enum)
def p_vec(name, x, y, z): return prop(name, "StructProperty", struct.pack("<fff", x, y, z), struct_name="Vector")
def p_rot(name, p, y, r): return prop(name, "StructProperty", struct.pack("<iii", p, y, r), struct_name="Rotator")
def p_objarray(name, items): return prop(name, "ArrayProperty", struct.pack("<i", len(items)) + b"".join(struct.pack("<i", i) for i in items))
def p_structarray(name, elems):  # elems: list of bytes (tagged lists, each terminated)
    return prop(name, "ArrayProperty", struct.pack("<i", len(elems)) + b"".join(elems))
NONE = None
def end(): return fname("None")
def obj(props, native=b"", stack=False, component=False):
    pre = b""
    if stack:
        # FStateFrame (v801): Node, StateNode, ProbeMask (u32), LatentAction (u16), StateStack(count 0), Offset (Node != 0)
        pre = struct.pack("<iiIH", 5, 5, 0, 0) + struct.pack("<i", 0) + struct.pack("<i", 0)
    if component:
        pre += struct.pack("<i", -3)  # TemplateOwnerClass
    return pre + struct.pack("<i", -1) + b"".join(props) + end() + native

# Mesh data ---------------------------------------------------------
def packed_normal(x, y, z, w=1.0):
    def q(v): return max(0, min(255, int(round((v + 1) * 127.5))))
    return bytes([q(x), q(y), q(z), q(w)])
def half(v):
    return struct.pack("<e", v)

def build_lod(verts, tris, sections, num_uv=1, color=False, tail=b""):
    """verts: list of (pos, normal, tangent, uv); sections: list of (material, first, ntris, minv, maxv, matindex)."""
    out = b""
    # RawTriangles bulk (unused)
    out += struct.pack("<IiiI", 0x20, 0, 0, 0)
    # Elements
    out += struct.pack("<i", len(sections))
    for (mat, first, ntris, minv, maxv, mi) in sections:
        out += struct.pack("<iIIIiiiii", mat, 1, 1, 1, first, ntris, minv, maxv, mi)
        out += struct.pack("<i", 0)  # Fragments array (empty)
        out += tail
    n = len(verts)
    # PositionVertexBuffer
    out += struct.pack("<IIii", 12, n, 12, n)
    for (p, nrm, tan, uv) in verts:
        out += struct.pack("<fff", *p)
    # StaticMeshVertexBuffer
    stride = 8 + 4 * num_uv
    out += struct.pack("<IIIII", num_uv, stride, n, 0, 0)  # NumTexCoords, Stride, NumVertices, bUseFullPrecisionUVs, bUsePackedPosition
    out += struct.pack("<ii", stride, n)
    for (p, nrm, tan, uv) in verts:
        out += packed_normal(*tan) + packed_normal(*nrm)
        for c in range(num_uv):
            out += half(uv[0] + c) + half(uv[1])
    # ColorVertexBuffer
    if color:
        out += struct.pack("<II", 4, n) + struct.pack("<ii", 4, n) + b"".join(bytes([10, 20, 30, 255]) for _ in verts)
    else:
        out += struct.pack("<II", 0, 0)
    out += struct.pack("<I", n)
    # Index buffer
    idx = [i for t in tris for i in t]
    out += struct.pack("<ii", 2, len(idx)) + b"".join(struct.pack("<H", i) for i in idx)
    # WireframeIndexBuffer (empty) + whatever follows in a real file
    out += struct.pack("<ii", 2, 0)
    return out

def quad_mesh(material_ref):
    # A unit square in XY facing +Z, UE3 winding (clockwise seen from +Z in a left-handed frame)
    verts = [((0, 0, 0), (0, 0, 1), (1, 0, 0), (0, 0)), ((100, 0, 0), (0, 0, 1), (1, 0, 0), (1, 0)),
             ((100, 100, 0), (0, 0, 1), (1, 0, 0), (1, 1)), ((0, 100, 0), (0, 0, 1), (1, 0, 0), (0, 1))]
    tris = [(0, 1, 2), (0, 2, 3)]
    lod0 = build_lod(verts, tris, [(material_ref, 0, 2, 0, 3, 0)], num_uv=2, color=True)
    lod1 = build_lod(verts[:3], [(0, 1, 2)], [(material_ref, 0, 1, 0, 2, 0)], tail=b"\x01")
    native = struct.pack("<fff fff f", 50, 50, 0, 50, 50, 1, 70.7) + struct.pack("<i", 0)
    # fake kDOP: a couple of bulk arrays with junk that must not be mistaken for buffers
    native += struct.pack("<ii", 6, 3) + bytes(range(18)) + struct.pack("<ii", 8, 2) + bytes(16)
    native += struct.pack("<i", 18)  # InternalVersion
    native += struct.pack("<i", 2) + lod0 + lod1
    native += struct.pack("<i", 0) * 4
    return native

# Texture (DXT1 4x4 with one mip, inline) -------------------------------------
def texture_obj(name, w, h, fmt="PF_DXT1", comp="TC_Default", tfc=None, external=False, realistic=False):
    props = [p_int("SizeX", w), p_int("SizeY", h), p_enum("Format", "EPixelFormat", fmt), p_enum("CompressionSettings", "TextureCompressionSettings", comp)]
    if tfc:
        props.append(p_name("TextureFileCacheName", tfc))
    mips = []
    mw, mh = w, h
    count = 0
    while True:
        bpb = 8 if fmt == "PF_DXT1" else 16
        size = max(1, mw // 4) * max(1, mh // 4) * bpb
        data = bytes((count * 31 + i) & 0xFF for i in range(size))
        mips.append((mw, mh, data))
        count += 1
        if mw == 1 and mh == 1 or (count == 3 and not realistic):
            break
        mw, mh = max(1, mw // 2), max(1, mh // 2)
    native = struct.pack("<IiiI", 0x20, 0, 0, 0)  # SourceArt (unused)
    native += struct.pack("<i", len(mips))
    tfc_blob = b""
    for (mw, mh, data) in mips:
        if external:
            native += struct.pack("<IiiI", 0x01, len(data), len(data), 4096 + len(tfc_blob))
            tfc_blob += data
        elif realistic:
            # some cookers leave size/offset at -1 for inline payloads; the top two levels sit in the cache
            if mw >= w // 2 and w >= 64:
                native += struct.pack("<IiiI", 0x01 | 0x40, len(data), len(data), 4096 + len(tfc_blob))
                tfc_blob += data
            else:
                native += struct.pack("<Iiii", 0x00, len(data), -1, -1) + data
        else:
            native += struct.pack("<IiiI", 0x00, len(data), len(data), 0) + data
        native += struct.pack("<ii", mw, mh)
    native += bytes(16)  # TextureFileCacheGuid
    if realistic:
        native += struct.pack("<i", 0)  # cached PVRTC mips
    return obj(props, native), mips, tfc_blob

# Build exports -------------------------------------------------------------
e_level = E(cls_Level, 0, "PersistentLevel")
e_tex_d = E(cls_Texture2D, 0, "T_Wall_D")
e_tex_n = E(cls_Texture2D, 0, "T_Wall_N")
e_mat = E(cls_Material, 0, "M_Wall")
e_expr1 = E(cls_TexSample, e_mat, "MaterialExpressionTextureSample_0")
e_expr2 = E(cls_TexSample, e_mat, "MaterialExpressionTextureSample_1")
e_mic = E(cls_MIC, 0, "MI_Wall_Red")
e_mesh = E(cls_StaticMesh, 0, "SM_Quad")
e_sma = E(cls_SMA, e_level, "StaticMeshActor_0", HAS_STACK)
e_smc = E(cls_SMC, e_sma, "StaticMeshComponent_0")
e_smca = E(cls_SMCA, e_level, "StaticMeshCollectionActor_0", HAS_STACK)
e_smc1 = E(cls_SMC, e_smca, "StaticMeshComponent_1")
e_smc2 = E(cls_SMC, e_smca, "StaticMeshComponent_2")
e_smc3 = E(cls_SMC, e_smca, "StaticMeshComponent_3")  # hidden
e_ps = E(cls_PlayerStart, e_level, "PlayerStart_0", HAS_STACK)
e_tex_x = E(cls_Texture2D, 0, "T_External_D")
e_tex_r = E(cls_Texture2D, 0, "T_Real_D")

tex_d, mips_d, _ = texture_obj("T_Wall_D", 8, 8)
tex_n, mips_n, _ = texture_obj("T_Wall_N", 4, 4, "PF_DXT5", "TC_NormalmapAlpha")
tex_x, mips_x, tfc_blob = texture_obj("T_External_D", 8, 8, tfc="Textures", external=True)
tex_r, mips_r, tfc_blob_r = texture_obj("T_Real_D", 128, 128, tfc="Textures", realistic=True)
exports[e_tex_d - 1]["data"] = tex_d
exports[e_tex_n - 1]["data"] = tex_n
exports[e_tex_x - 1]["data"] = tex_x
exports[e_tex_r - 1]["data"] = tex_r

exports[e_mat - 1]["data"] = obj([p_enum("BlendMode", "EBlendMode", "BLEND_Masked"), p_bool("TwoSided", True), p_objarray("Expressions", [e_expr1, e_expr2])],
                                 native=struct.pack("<i", 2) + struct.pack("<ii", e_tex_d, e_tex_n) + bytes(24))
exports[e_expr1 - 1]["data"] = obj([p_obj("Texture", e_tex_d)])
exports[e_expr2 - 1]["data"] = obj([p_obj("Texture", e_tex_n)])
tpv = [p_name("ParameterName", "Diffuse") + p_obj("ParameterValue", imp_tex_other) + end()]
exports[e_mic - 1]["data"] = obj([p_obj("Parent", e_mat), p_structarray("TextureParameterValues", tpv)])
exports[e_mesh - 1]["data"] = obj([p_int("LightMapResolution", 32)], native=quad_mesh(e_mic))

exports[e_sma - 1]["data"] = obj([p_obj("StaticMeshComponent", e_smc), p_vec("Location", 1000, 2000, 300), p_rot("Rotation", 0, 16384, 0), p_float("DrawScale", 2.0)], stack=True)
exports[e_smc - 1]["data"] = obj([p_obj("StaticMesh", e_mesh), p_objarray("Materials", [e_mat]), p_float("CachedMaxDrawDistance", 5000.0)], component=True)

def matrix(tx, ty, tz, s=1.0):
    return struct.pack("<16f", s, 0, 0, 0, 0, s, 0, 0, 0, 0, s, 0, tx, ty, tz, 1)
smca_native = struct.pack("<i", 3) + matrix(10, 20, 30) + matrix(-500, 0, 0, 3.0) + matrix(1, 1, 1)
exports[e_smca - 1]["data"] = obj([p_objarray("StaticMeshComponents", [e_smc1, e_smc2, e_smc3])], native=smca_native, stack=True)
exports[e_smc1 - 1]["data"] = obj([p_obj("StaticMesh", e_mesh)], component=True)
exports[e_smc2 - 1]["data"] = obj([p_obj("StaticMesh", imp_mesh_other)], component=True)
exports[e_smc3 - 1]["data"] = obj([p_obj("StaticMesh", e_mesh), p_bool("HiddenGame", True)], component=True)
exports[e_ps - 1]["data"] = obj([p_vec("Location", 50, -60, 70)], stack=True)
exports[e_level - 1]["data"] = obj([], native=bytes(8))

# Make sure every name used by the tables is registered before we lay the table out
for (cp, cn, o, n) in imports:
    N(cp); N(cn); N(n)
for e in exports:
    N(e["name"])
N("None")

def build_package(extra_export_bytes=0):
    # Layout: summary | names | imports | exports | depends | export data
    name_table = b"".join(fstr(n) + struct.pack("<Q", 0x0007001000000000) for n in names)
    import_table = b"".join(fname(cp) + fname(cn) + struct.pack("<i", o) + fname(n) for (cp, cn, o, n) in imports)

    def summary(name_off, exp_off, imp_off, dep_off, header_size, chunks, flags):
        s = struct.pack("<IHH", TAG, VERSION, LICENSEE)
        s += struct.pack("<i", header_size)
        s += fstr("None")
        s += struct.pack("<I", 0x00000001)  # package flags
        s += struct.pack("<ii", len(names), name_off)
        s += struct.pack("<ii", len(exports), exp_off)
        s += struct.pack("<ii", len(imports), imp_off)
        s += struct.pack("<i", dep_off)
        s += struct.pack("<iii", 0, 0, 0)  # import/export guids
        s += struct.pack("<i", 0)  # thumbnail table
        s += bytes(16)  # guid
        s += struct.pack("<i", 1) + struct.pack("<iii", len(exports), len(names), 0)
        s += struct.pack("<II", 10000, 50)  # engine, cooker
        s += struct.pack("<I", flags)
        s += struct.pack("<i", len(chunks)) + b"".join(struct.pack("<IiIi", *c) for c in chunks)
        s += struct.pack("<I", 0)  # package source
        s += struct.pack("<i", 0)  # additional packages to cook
        s += struct.pack("<i", 0)  # texture allocations
        return s

    # Two passes: the summary size depends on nothing variable except the chunk list (0 here).
    base = len(summary(0, 0, 0, 0, 0, [], 0))
    name_off = base
    imp_off = name_off + len(name_table)
    exp_off = imp_off + len(import_table)
    export_entry = 4 * 3 + 8 + 4 + 8 + 8 + 4 + 4 + 16 + 4 + extra_export_bytes
    dep_off = exp_off + export_entry * len(exports)
    data_off = dep_off + 4 * len(exports)
    header_size = data_off

    export_table = b""
    off = data_off
    for e in exports:
        export_table += struct.pack("<iii", e["cls"], 0, e["outer"]) + fname(e["name"]) + struct.pack("<i", 0)
        export_table += struct.pack("<Q", e["flags"]) + struct.pack("<ii", len(e["data"]), off) + struct.pack("<I", 0)
        export_table += struct.pack("<i", 0) + bytes(16) + struct.pack("<I", 0) + bytes(extra_export_bytes)
        off += len(e["data"])
    depends = bytes(4 * len(exports))
    body = name_table + import_table + export_table + depends + b"".join(e["data"] for e in exports)
    plain = summary(name_off, exp_off, imp_off, dep_off, header_size, [], 0) + body
    assert len(plain) == data_off + sum(len(e["data"]) for e in exports)
    return plain, base, body

plain, base, body = build_package()
with open(os.path.join(OUT, "test_plain.upk"), "wb") as f:
    f.write(plain)
plain_extra, _, _ = build_package(extra_export_bytes=8)
with open(os.path.join(OUT, "test_extra8.upk"), "wb") as f:
    f.write(plain_extra)

# Chunk-compressed variant: everything after the summary in LZO chunks of 64 KB with 16 KB blocks.
def compressed_chunk(data, block=16384):
    blocks = [data[i:i + block] for i in range(0, len(data), block)]
    comp = [lzo.compress(b, 9, False) for b in blocks]
    hdr = struct.pack("<IiiI", TAG, block, sum(len(c) for c in comp), len(data))
    hdr += b"".join(struct.pack("<ii", len(c), len(b)) for c, b in zip(comp, blocks))
    return hdr + b"".join(comp)

chunk_size = 65536
pieces = [body[i:i + chunk_size] for i in range(0, len(body), chunk_size)]
compressed = [compressed_chunk(p) for p in pieces]
# Summary grows by 16 bytes per chunk; offsets inside the body are relative to the plain layout so recompute.
def summary_size(nchunks):
    return base + 16 * nchunks
new_base = summary_size(len(pieces))
delta = new_base - base
# Rebuild the package with the shifted offsets by re-running the layout with a padded summary: simplest is to
# regenerate 'plain' with the knowledge that all offsets shift by delta - do it by patching every offset we wrote.
# We instead rebuild from scratch with a summary that already contains the chunk list.
def rebuild_with_chunks():
    # offsets in the body are absolute; we need them computed with the final summary size
    global names
    name_table = b"".join(fstr(n) + struct.pack("<Q", 0x0007001000000000) for n in names)
    import_table = b"".join(fname(cp) + fname(cn) + struct.pack("<i", o) + fname(n) for (cp, cn, o, n) in imports)
    name_off = new_base
    imp_off = name_off + len(name_table)
    exp_off = imp_off + len(import_table)
    export_entry = 4 * 3 + 8 + 4 + 8 + 8 + 4 + 4 + 16 + 4
    dep_off = exp_off + export_entry * len(exports)
    data_off = dep_off + 4 * len(exports)
    export_table = b""
    off = data_off
    for e in exports:
        export_table += struct.pack("<iii", e["cls"], 0, e["outer"]) + fname(e["name"]) + struct.pack("<i", 0)
        export_table += struct.pack("<Q", e["flags"]) + struct.pack("<ii", len(e["data"]), off) + struct.pack("<I", 0)
        export_table += struct.pack("<i", 0) + bytes(16) + struct.pack("<I", 0)
        off += len(e["data"])
    body2 = name_table + import_table + export_table + bytes(4 * len(exports)) + b"".join(e["data"] for e in exports)
    pieces2 = [body2[i:i + chunk_size] for i in range(0, len(body2), chunk_size)]
    comp2 = [compressed_chunk(p) for p in pieces2]
    chunks = []
    uoff = new_base
    coff = new_base
    for p, c in zip(pieces2, comp2):
        chunks.append((uoff, len(p), coff, len(c)))
        uoff += len(p)
        coff += len(c)
    s = struct.pack("<IHH", TAG, VERSION, LICENSEE)
    s += struct.pack("<i", data_off)
    s += fstr("None")
    s += struct.pack("<I", 0x00000001)
    s += struct.pack("<ii", len(names), name_off)
    s += struct.pack("<ii", len(exports), exp_off)
    s += struct.pack("<ii", len(imports), imp_off)
    s += struct.pack("<i", dep_off)
    s += struct.pack("<iii", 0, 0, 0)
    s += struct.pack("<i", 0)
    s += bytes(16)
    s += struct.pack("<i", 1) + struct.pack("<iii", len(exports), len(names), 0)
    s += struct.pack("<II", 10000, 50)
    s += struct.pack("<I", 2)  # LZO
    s += struct.pack("<i", len(chunks)) + b"".join(struct.pack("<IiIi", *c) for c in chunks)
    s += struct.pack("<I", 0) + struct.pack("<i", 0) + struct.pack("<i", 0)
    assert len(s) == new_base, (len(s), new_base)
    return s + b"".join(comp2), body2

compressed_pkg, body2 = rebuild_with_chunks()
with open(os.path.join(OUT, "test_lzo.upk"), "wb") as f:
    f.write(compressed_pkg)

# Fully compressed variant (whole plain file as one chunk stream)
with open(os.path.join(OUT, "test_full.upk"), "wb") as f:
    f.write(compressed_chunk(plain, 32768))

# Texture cache for the external texture
with open(os.path.join(OUT, "Textures.tfc"), "wb") as f:
    f.write(bytes(4096) + tfc_blob)

# Expected values for the test
with open(os.path.join(OUT, "expected.txt"), "w") as f:
    f.write(f"names {len(names)}\nimports {len(imports)}\nexports {len(exports)}\n")
    f.write(f"mesh_export {e_mesh - 1}\ntex_d_export {e_tex_d - 1}\ntex_n_export {e_tex_n - 1}\ntex_x_export {e_tex_x - 1}\ntex_r_export {e_tex_r - 1}\nmic_export {e_mic - 1}\nmat_export {e_mat - 1}\n")
    f.write(f"tex_d_mips {len(mips_d)}\ntex_x_mip0 {mips_x[0][2].hex()}\ntex_r_mips {len(mips_r)}\n")
print("package:", len(plain), "bytes plain,", len(compressed_pkg), "bytes lzo,", len(exports), "exports,", len(names), "names")
