using Dishonored.Formats;

// Format tests against synthetic fixtures (see make_fixtures.py). Run: dotnet run -c Release
var dir = Path.Combine( AppContext.BaseDirectory, "../../../fixtures" );
if ( !Directory.Exists( dir ) ) dir = "fixtures";
int failed = 0;
void Check( bool ok, string what ) { Console.WriteLine( $"{(ok ? "ok  " : "FAIL")} {what}" ); if ( !ok ) failed++; }
void Run( string name, Action a ) { try { a(); } catch ( Exception e ) { Check( false, $"{name}: {e}" ); } }

Run( "lzo", () =>
{
	var d = File.ReadAllBytes( Path.Combine( dir, "lzo_vectors.bin" ) );
	int p = 0;
	int count = BitConverter.ToInt32( d, p ); p += 4;
	for ( int i = 0; i < count; i++ )
	{
		int ulen = BitConverter.ToInt32( d, p ), clen = BitConverter.ToInt32( d, p + 4 ); p += 8;
		var plain = d[p..(p + ulen)]; p += ulen;
		var comp = d[p..(p + clen)]; p += clen;
		if ( ulen == 0 ) { Check( Lzo.Decompress( comp, 0 ).Length == 0, "lzo empty" ); continue; }
		var got = Lzo.Decompress( comp, ulen );
		Check( got.AsSpan().SequenceEqual( plain ), $"lzo vector {i} ({ulen} → {clen} bytes)" );
	}
} );

var expected = File.ReadAllLines( Path.Combine( dir, "expected.txt" ) ).Select( l => l.Split( ' ' ) ).ToDictionary( a => a[0], a => a[1] );
int E( string k ) => int.Parse( expected[k] );

UnrealPackage Open( string file ) => new UnrealPackage( Path.GetFileNameWithoutExtension( file ), File.OpenRead( Path.Combine( dir, file ) ) );

foreach ( var file in new[] { "test_plain.upk", "test_extra8.upk", "test_lzo.upk", "test_full.upk" } )
{
	Run( file, () =>
	{
		var pkg = Open( file );
		Check( pkg.Version == 801 && pkg.LicenseeVersion == 30, $"{file}: version {pkg.Version}/{pkg.LicenseeVersion}" );
		Check( pkg.Names.Length == E( "names" ) && pkg.Imports.Length == E( "imports" ) && pkg.Exports.Length == E( "exports" ), $"{file}: tables {pkg}" );
		Check( pkg.Exports[E( "mesh_export" )].ClassName == "StaticMesh" && pkg.Exports[E( "mesh_export" )].ObjectName == "SM_Quad", $"{file}: mesh export resolved ({pkg.Exports[E( "mesh_export" )]})" );
		Check( file != "test_extra8.upk" || pkg.ExportExtraBytes == 8, $"{file}: export padding {pkg.ExportExtraBytes}" );
		Check( pkg.FullName( -pkg.Imports.Length + 1 ) == "OtherPackage.SM_FromOther" && pkg.ImportPackage( -pkg.Imports.Length + 1 ) == "OtherPackage", $"{file}: import path {pkg.FullName( -pkg.Imports.Length + 1 )}" );
	} );
}

Run( "objects", () =>
{
	var pkg = Open( "test_lzo.upk" );

	// Static mesh
	var mo = UnrealObject.Load( pkg, pkg.Exports[E( "mesh_export" )] );
	Check( mo.Int( "LightMapResolution" ) == 32 && mo.Layout == "plain", $"mesh props {mo}" );
	var mesh = StaticMesh.Parse( mo );
	Check( mesh.Lods.Count == 2, $"mesh LODs {mesh.Lods.Count}" );
	var lod = mesh.Lods[0];
	Check( lod.VertexCount == 4 && lod.Indices.Length == 6 && lod.TexCoords.Length == 2 && lod.Colors is not null, $"lod0 {lod.VertexCount} verts, {lod.Indices.Length} idx, {lod.TexCoords.Length} uv, layout {lod.Layout}" );
	Check( lod.Sections.Count == 1 && lod.Sections[0].Material == E( "mic_export" ) + 1 && lod.Sections[0].NumTriangles == 2 && lod.Sections[0].MaxVertexIndex == 3, $"lod0 sections {lod.Sections.Count}: mat {lod.Sections[0].Material}, tris {lod.Sections[0].NumTriangles}" );
	Check( MathF.Abs( lod.Positions[3] - 100f ) < 1e-5f && MathF.Abs( lod.TexCoords[1][2] - 2f ) < 1e-3f && MathF.Abs( lod.Normals[2] - 1f ) < 0.01f, $"lod0 data pos {lod.Positions[3]} uv1 {lod.TexCoords[1][2]} nz {lod.Normals[2]}" );
	Check( mesh.Lods[1].VertexCount == 3 && mesh.Lods[1].Sections.Count == 1 && mesh.Lods[1].Sections[0].NumTriangles == 1, $"lod1 {mesh.Lods[1].VertexCount} verts, sections {mesh.Lods[1].Sections.Count}" );
	Check( MathF.Abs( mesh.BoundsRadius - 70.7f ) < 0.01f, $"bounds radius {mesh.BoundsRadius}" );

	// Textures
	var to = UnrealObject.Load( pkg, pkg.Exports[E( "tex_d_export" )] );
	var tex = Texture2D.Parse( to );
	Check( tex.SizeX == 8 && tex.Format == "PF_DXT1" && tex.Mips.Count == E( "tex_d_mips" ) && tex.Mips[0].Data.InlineOffset > 0 && tex.Mips[0].Data.SizeOnDisk == 32, $"texture {tex.Name} {tex.SizeX}x{tex.SizeY} {tex.Format} mips {tex.Mips.Count} inline@{tex.Mips[0].Data.InlineOffset}" );
	var tr = Texture2D.Parse( UnrealObject.Load( pkg, pkg.Exports[E( "tex_r_export" )] ) );
	Check( tr.Mips.Count == E( "tex_r_mips" ) && tr.Mips[0].Width == 128 && tr.Mips[0].Data.IsExternal && tr.Mips[2].Data.InlineLength == 512 && tr.Mips[2].Data.InlineOffset > 0 && tr.Mips[^1].Width == 1, $"realistic texture: {tr.Mips.Count} mips, mip0 external {tr.Mips[0].Data.IsExternal}, mip2 inline {tr.Mips[2].Data.InlineLength} B @{tr.Mips[2].Data.InlineOffset}, last {tr.Mips[^1].Width}x{tr.Mips[^1].Height}" );
	// Dishonored parameter naming: own D_/N_/S_/O_ values beat inherited placeholders and variation slots.
	MaterialTextureRef R( string param, string tex, int depth ) => new() { Parameter = param, TextureName = tex, Depth = depth };
	var cls = new MaterialInfo();
	cls.Textures.AddRange( new[] { R( "N_NormalMap_texture", "crate_01_n", 0 ), R( "S_Specular_texture", "crate_01_s", 0 ), R( "D_diffuse_texture", "crate_01_d", 0 ), R( "S2_specular_variation_texture", "diffuse_D", 1 ), R( "DN_DetailNormal_Mask_Texture", "diffuse_D", 1 ), R( "E_Emissive_Blinking_Texture", "bubbles_02_d", 1 ), R( "O_Opacity_mask", "crate_01_o", 0 ) } );
	MaterialInfo.Classify( cls, null );
	Check( cls.Diffuse?.TextureName == "crate_01_d" && cls.Normal?.TextureName == "crate_01_n" && cls.Specular?.TextureName == "crate_01_s" && cls.Opacity?.TextureName == "crate_01_o", $"classify by prefix: diffuse {cls.Diffuse}, normal {cls.Normal}, spec {cls.Specular}, opacity {cls.Opacity}" );
	var cls2 = new MaterialInfo();
	cls2.Textures.AddRange( new[] { R( "N_NormalMap_texture", "normalmap_N", 1 ), R( "D_diffuse_texture", "diffuse_D", 1 ), R( "D2_Diffuse_variation_mask", "wall_rgbm", 0 ), R( "D_diffuse_texture", "stone_var_d", 0 ) } );
	MaterialInfo.Classify( cls2, null );
	Check( cls2.Diffuse?.TextureName == "stone_var_d" && cls2.Normal?.TextureName == "normalmap_N", $"classify placeholders: diffuse {cls2.Diffuse}, normal {cls2.Normal}" );
	var tn = Texture2D.Parse( UnrealObject.Load( pkg, pkg.Exports[E( "tex_n_export" )] ) );
	Check( tn.IsNormalMap && tn.Format == "PF_DXT5", $"normal map {tn.Compression} {tn.Format}" );
	var tx = Texture2D.Parse( UnrealObject.Load( pkg, pkg.Exports[E( "tex_x_export" )] ) );
	Check( tx.TextureFileCache == "Textures" && tx.Mips[0].Data.IsExternal && tx.Mips[0].Data.OffsetInFile == 4096, $"external texture cache {tx.TextureFileCache} @{tx.Mips[0].Data.OffsetInFile}" );
	var tfc = File.ReadAllBytes( Path.Combine( dir, "Textures.tfc" ) );
	var mip0 = tx.Mips[0].Data.Unpack( tfc.AsSpan( (int)tx.Mips[0].Data.OffsetInFile, tx.Mips[0].Data.SizeOnDisk ), "tfc" );
	Check( Convert.ToHexString( mip0 ).ToLowerInvariant() == expected["tex_x_mip0"], "external mip bytes" );

	// Materials
	UnrealPackage resolve( string n ) => null;
	bool? isNormal( UnrealPackage p, int idx ) { var (o, e) = MaterialInfo.Locate( p, idx, resolve ); if ( e is null ) return null; return UnrealObject.Load( o, e ).EnumValue( "CompressionSettings" )?.Contains( "Normal" ); }
	var mat = MaterialInfo.Resolve( pkg, E( "mat_export" ) + 1, resolve, isNormal );
	Check( mat.Masked && mat.TwoSided && mat.Textures.Count == 2 && mat.Diffuse?.TextureName == "T_Wall_D" && mat.Normal?.TextureName == "T_Wall_N", $"material {mat.Chain}: {mat.BlendMode} textures [{string.Join( ",", mat.Textures )}] diffuse {mat.Diffuse} normal {mat.Normal}" );
	var mic = MaterialInfo.Resolve( pkg, E( "mic_export" ) + 1, resolve, isNormal );
	Check( mic.Masked && mic.Diffuse?.TextureName == "T_Other_D" && mic.Normal?.TextureName == "T_Wall_N", $"instance {mic.Chain}: diffuse {mic.Diffuse} normal {mic.Normal} ({mic.Textures.Count} textures)" );

	// Level
	var stats = new Level.Stats();
	var placements = Level.Placements( pkg, stats );
	Check( stats.Components == 4 && placements.Count == 3 && stats.Hidden == 1, $"level: {stats}" );
	var sma = placements.First( p => p.ActorClass == "StaticMeshActor" );
	Check( sma.Source == "actor" && sma.Materials.Length == 1 && MathF.Abs( sma.CullDistance - 5000f ) < 0.1f, $"actor placement source {sma.Source}, cull {sma.CullDistance}" );
	var m = sma.Matrix;
	Check( MathF.Abs( m[12] - 1000 ) < 1e-3f && MathF.Abs( m[13] - 2000 ) < 1e-3f && MathF.Abs( m[0] ) < 1e-3f && MathF.Abs( m[1] - 2f ) < 1e-3f, $"actor matrix: yaw 90°, scale 2 → row0 ({m[0]:0.###},{m[1]:0.###},{m[2]:0.###}) origin ({m[12]},{m[13]},{m[14]})" );
	var coll = placements.Where( p => p.ActorClass == "StaticMeshCollectionActor" ).ToList();
	Check( coll.Count == 2 && coll.All( p => p.Source == "collection" ) && MathF.Abs( coll[0].Matrix[12] - 10 ) < 1e-3f && MathF.Abs( coll[1].Matrix[0] - 3f ) < 1e-3f && coll[1].Mesh < 0, $"collection placements {coll.Count}: {string.Join( "; ", coll.Select( p => $"{p.Component} src={p.Source} m12={p.Matrix[12]} mesh={p.Mesh}" ) )}" );
	var starts = Level.PlayerStarts( pkg );
	Check( starts.Count == 1 && starts[0].Y == -60, $"player starts {starts.Count}" );
	Check( stats.Errors.Count == 0, $"level errors: {string.Join( "; ", stats.Errors )}" );
} );

Run( "lzo chunk inflate", () =>
{
	var full = File.ReadAllBytes( Path.Combine( dir, "test_full.upk" ) );
	var plain = File.ReadAllBytes( Path.Combine( dir, "test_plain.upk" ) );
	var got = UnrealPackage.InflateChunk( full, UnrealPackage.CompressionLzo, plain.Length, "full" );
	Check( got.AsSpan().SequenceEqual( plain ), "fully compressed file inflates to the plain file" );
} );

Console.WriteLine( failed == 0 ? "ALL PASSED" : $"{failed} FAILED" );
return failed == 0 ? 0 : 1;
