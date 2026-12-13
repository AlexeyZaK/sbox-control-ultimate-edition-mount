using System.Text;
using Control.Formats;

static class T
{
	static int fails = 0;
	static void Check( bool ok, string what ) { Console.WriteLine( (ok ? "  ok   " : "  FAIL ") + what ); if ( !ok ) fails++; }

	static void Main()
	{
		TestRmdp();
		TestDds();
		TestBinFbx();
		TestLz4();
		if ( !Pack2Test.Run() ) fails++;
		if ( !LevelTest.Run() ) fails++;
		if ( !ObjectStreamTest.Run() ) fails++;
		if ( !RidResolverTest.Run() ) fails++;
		if ( !PackMetaTest.Run() ) fails++;
		if ( !EntitiesTest.Run() ) fails++;
		if ( Environment.GetEnvironmentVariable( "WRITE_SAMPLE" ) is { } sample ) { File.WriteAllBytes( sample, LevelTest.BuildSyntheticRmdl( out _, ObjectStreamTest.BuildPart( out _ ) ) ); Console.WriteLine( "sample written to " + sample ); }
		Console.WriteLine( fails == 0 ? "ALL PASSED" : $"{fails} FAILED" );
		Environment.Exit( fails );
	}

	// ---- RMDP: build a .bin exactly as rmdp.py reads it ----
	static void TestRmdp()
	{
		Console.WriteLine( "rmdp" );
		var names = new MemoryStream();
		int NameOff( string s ) { int o = (int)names.Position; var b = Encoding.ASCII.GetBytes( s + "\0" ); names.Write( b ); return o; }

		var ms = new MemoryStream(); var w = new BinaryWriter( ms );
		w.Write( (byte)0 ); w.Write( 9 ); w.Write( 2 ); w.Write( 2 ); // LE, version, dirs, files
		while ( ms.Position < 0x9D ) w.Write( (byte)0 );
		// dirs: qqiqiqq (idx, parent, 0, name_off, 0, ?, ?)
		w.Write( 0L ); w.Write( -1L ); w.Write( 0 ); w.Write( -1L ); w.Write( 0 ); w.Write( 0L ); w.Write( 0L );
		int texturesOff = NameOff( "textures" );
		w.Write( 1L ); w.Write( 0L ); w.Write( 0 ); w.Write( (long)texturesOff ); w.Write( 0 ); w.Write( 0L ); w.Write( 0L );
		// files: qqiqqq + 16 pad (idx, dir, 0, name_off, content_off, content_len)
		var payloadA = Encoding.ASCII.GetBytes( "AAAA-payload" ); var payloadB = Encoding.ASCII.GetBytes( "BB" );
		int aOff = NameOff( "a.tex" ), bOff = NameOff( "b.binfbx" );
		w.Write( 0L ); w.Write( 1L ); w.Write( 0 ); w.Write( (long)aOff ); w.Write( 0L ); w.Write( (long)payloadA.Length ); w.Write( new byte[16] );
		w.Write( 1L ); w.Write( 0L ); w.Write( 0 ); w.Write( (long)bOff ); w.Write( (long)payloadA.Length ); w.Write( (long)payloadB.Length ); w.Write( new byte[16] );
		w.Write( new byte[44] );
		w.Write( names.ToArray() );

		var pkg = RmdpPackage.Parse( "data_pc/ep100-000-generic.bin", "data_pc/ep100-000-generic.rmdp", ms.ToArray() );
		Check( pkg.Entries.Count == 2, $"entries = {pkg.Entries.Count}" );
		var paths = pkg.Entries.Select( e => e.Path ).ToList();
		Console.WriteLine( "       " + string.Join( ", ", paths ) );
		Check( paths.Any( p => p.EndsWith( "textures/a.tex" ) ), "dir path joined" );
		Check( paths.Contains( "b.binfbx" ) || paths.Any( p => p.EndsWith( "/b.binfbx" ) ), "root file" );
		Check( pkg.IsPlatformSpecific, "platform specific" );
		var rmdp = new MemoryStream( payloadA.Concat( payloadB ).ToArray() );
		var a = pkg.Entries.First( e => e.Path.EndsWith( "a.tex" ) );
		Check( Encoding.ASCII.GetString( RmdpPackage.ReadEntry( rmdp, a ) ) == "AAAA-payload", "ReadEntry a" );
		var b = pkg.Entries.First( e => e.Path.EndsWith( "b.binfbx" ) );
		Check( Encoding.ASCII.GetString( RmdpPackage.ReadEntry( rmdp, b ) ) == "BB", "ReadEntry b" );
	}

	// ---- DDS: DX10 BC7 8x8 with 4 mips + legacy DXT1 ----
	static void TestDds()
	{
		Console.WriteLine( "dds" );
		var ms = new MemoryStream(); var w = new BinaryWriter( ms );
		w.Write( 0x20534444u ); w.Write( 124 ); w.Write( 0x1 | 0x2 | 0x4 | 0x1000 | 0x20000 | 0x80000 ); w.Write( 8 ); w.Write( 8 ); w.Write( 16 ); w.Write( 0 ); w.Write( 4 );
		w.Write( new byte[44] );
		w.Write( 32 ); w.Write( 0x4 ); w.Write( Encoding.ASCII.GetBytes( "DX10" ) ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 );
		w.Write( 0x1000 | 0x400000 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 );
		w.Write( 99 ); w.Write( 3 ); w.Write( 0 ); w.Write( 1 ); w.Write( 0 ); // DXGI_FORMAT_BC7_UNORM_SRGB, texture2d
		// mips: 8x8 = 4 blocks*16 = 64; 4x4 = 16; 2x2 = 16; 1x1 = 16
		for ( int i = 0; i < 64; i++ ) w.Write( (byte)1 );
		for ( int i = 0; i < 16; i++ ) w.Write( (byte)2 );
		for ( int i = 0; i < 16; i++ ) w.Write( (byte)3 );
		for ( int i = 0; i < 16; i++ ) w.Write( (byte)4 );
		var dds = DdsImage.Parse( ms.ToArray() );
		Check( dds.Format == DdsPixelFormat.BC7 && dds.IsSrgb, $"format {dds.Format} srgb={dds.IsSrgb}" );
		Check( dds.Width == 8 && dds.MipCount == 4, $"{dds.Width}x{dds.Height} mips={dds.MipCount}" );
		Check( dds.MipSize( 0 ) == 64 && dds.MipSize( 3 ) == 16, $"mip sizes {dds.MipSize( 0 )},{dds.MipSize( 1 )},{dds.MipSize( 3 )}" );
		var packed = dds.PackMipsSmallestFirst( out var n );
		Check( n == 4 && packed.Length == 112 && packed[0] == 4 && packed[^1] == 1, $"smallest first n={n} len={packed.Length} first={packed[0]} last={packed[^1]}" );

		ms = new MemoryStream(); w = new BinaryWriter( ms );
		w.Write( 0x20534444u ); w.Write( 124 ); w.Write( 0x1 | 0x2 | 0x4 | 0x1000 ); w.Write( 4 ); w.Write( 4 ); w.Write( 8 ); w.Write( 0 ); w.Write( 1 );
		w.Write( new byte[44] );
		w.Write( 32 ); w.Write( 0x4 ); w.Write( Encoding.ASCII.GetBytes( "DXT1" ) ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 );
		w.Write( 0x1000 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 );
		w.Write( new byte[8] );
		dds = DdsImage.Parse( ms.ToArray() );
		Check( dds.Format == DdsPixelFormat.BC1 && dds.MipSize( 0 ) == 8, $"legacy DXT1 {dds.Format} {dds.MipSize( 0 )}" );
	}

	static void WStr( BinaryWriter w, string s ) { w.Write( s.Length ); w.Write( Encoding.ASCII.GetBytes( s ) ); }

	// ---- binfbx: single triangle, one joint, one material ----
	static void TestBinFbx()
	{
		Console.WriteLine( "binfbx" );
		// attribute buffer (buffer 0): normal BYTE4_SNORM(4) + uv SHORT2_SNORM(4) = 8 per vertex
		var attr = new MemoryStream(); var aw = new BinaryWriter( attr );
		for ( int v = 0; v < 3; v++ ) { aw.Write( (sbyte)0 ); aw.Write( (sbyte)127 ); aw.Write( (sbyte)0 ); aw.Write( (sbyte)0 ); aw.Write( (short)(v * 2048) ); aw.Write( (short)0 ); }
		// vertex buffer (buffer 1): pos FLOAT3 (12) + boneIdx BYTE4_UINT(4) + weight BYTE4_UNORM(4) = 20
		var vb = new MemoryStream(); var vw = new BinaryWriter( vb );
		float[][] pos = { new[] { 0f, 0f, 0f }, new[] { 1f, 0f, 0f }, new[] { 0f, 2f, 0f } };
		for ( int v = 0; v < 3; v++ ) { vw.Write( pos[v][0] ); vw.Write( pos[v][1] ); vw.Write( pos[v][2] ); vw.Write( new byte[] { 0, 0, 0, 0 } ); vw.Write( new byte[] { 255, 0, 0, 0 } ); }
		var ib = new MemoryStream(); var iw = new BinaryWriter( ib ); iw.Write( (ushort)0 ); iw.Write( (ushort)1 ); iw.Write( (ushort)2 );

		var ms = new MemoryStream(); var w = new BinaryWriter( ms );
		w.Write( 0x2Eu ); w.Write( (uint)attr.Length ); w.Write( (uint)vb.Length ); w.Write( 3u ); w.Write( 2u );
		w.Write( attr.ToArray() ); w.Write( vb.ToArray() ); w.Write( ib.ToArray() );
		// skeleton: 1 joint
		w.Write( 1u );
		WStr( w, "root" );
		float[] inv = { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, -1, 0 }; foreach ( var fl in inv ) w.Write( fl );
		w.Write( 0f ); w.Write( 0f ); w.Write( 0f ); w.Write( 1f ); w.Write( -1 );
		// -- rest of header per spec
		w.Write( 0 ); w.Write( 0 ); // reserved
		w.Write( 1f ); // global scale
		w.Write( 1u ); w.Write( 10f ); // LOD thresholds
		w.Write( 1f ); // mirror sign
		w.Write( 0f ); w.Write( 0f ); w.Write( 0f ); w.Write( 2f ); // center + radius
		w.Write( 0f ); w.Write( 0f ); w.Write( 0f ); w.Write( 1f ); w.Write( 2f ); w.Write( 0f ); // min max
		w.Write( 1u ); // lod count
		// materials
		w.Write( 1u );
		w.Write( 7u ); w.Write( new byte[8] ); WStr( w, "mat_chair" ); WStr( w, "standardmaterial" ); WStr( w, "src.fbx" );
		w.Write( new uint[] { 0, 0, 0, 0, 0, 4 }.SelectMany( BitConverter.GetBytes ).ToArray() );
		w.Write( 3u );
		WStr( w, "g_sColorMap" ); w.Write( 9u ); WStr( w, "runtimedata\\textures\\chair_d.tex" );
		WStr( w, "g_fSmoothness" ); w.Write( 0u ); w.Write( 0.25f );
		WStr( w, "g_bAlphaTest" ); w.Write( 0x10u ); w.Write( 1 );
		// material maps: primary, alternates, secondary
		w.Write( 1u ); w.Write( 0u );
		w.Write( 0u );
		w.Write( 0u );
		// visual meshes
		w.Write( 1 );
		w.Write( 0u ); w.Write( 3u ); w.Write( 1u ); w.Write( 0u ); w.Write( 0u ); w.Write( 0u ); w.Write( 0 );
		w.Write( 0f ); w.Write( 0f ); w.Write( 0f ); w.Write( 2f );
		w.Write( 0f ); w.Write( 0f ); w.Write( 0f ); w.Write( 1f ); w.Write( 2f ); w.Write( 0f );
		w.Write( 0 );
		w.Write( (byte)5 );
		// attribute list: (bufferIndex, type, usage, 0) -- file's buffer 0 = VertexBuffer(pos), 1 = AttributeBuffer per importer swap
		w.Write( new byte[] { 0, 0x02, 0, 0 } ); // pos in file-buffer 0
		w.Write( new byte[] { 0, 0x0F, 5, 0 } ); // bone idx
		w.Write( new byte[] { 0, 0x05, 6, 0 } ); // weights
		w.Write( new byte[] { 1, 0x04, 1, 0 } ); // normal in file-buffer 1
		w.Write( new byte[] { 1, 0x07, 2, 0 } ); // uv
		w.Write( -1 ); w.Write( 0f ); w.Write( (byte)0 ); w.Write( 0f );
		// shadow meshes
		w.Write( 0 );
		w.Write( 0u ); w.Write( 1f ); w.Write( 0u );

		BinFbxFile f;
		try { f = BinFbxFile.Parse( ms.ToArray() ); }
		catch ( Exception e ) { Check( false, "parse: " + e.Message ); return; }
		Check( f.Joints.Count == 1, $"joints {f.Joints.Count} name='{f.Joints.FirstOrDefault()?.Name}'" );
		Check( f.Materials.Count == 1 && f.Materials[0].Name == "mat_chair", $"material {f.Materials.FirstOrDefault()?.Name}" );
		Check( f.Materials[0].Texture( "g_sColorMap" ) == "runtimedata\\textures\\chair_d.tex", "texture uniform" );
		Check( f.Materials[0].Float( "g_fSmoothness" ) == 0.25f, "float uniform" );
		Check( f.Materials[0].IsOpaque, "render mode" );
		Check( f.VisualMeshes.Count == 1, $"meshes {f.VisualMeshes.Count}" );
		Check( f.MaterialFor( 0 )?.Name == "mat_chair", "material map" );
		var d = f.Decode( f.VisualMeshes[0] );
		Check( d.VertexCount == 3 && d.Positions[3] == 1f && d.Positions[7] == 2f, $"positions {string.Join( ",", d.Positions )}" );
		Check( d.Normals != null && Math.Abs( d.Normals[1] - 1f ) < 0.01f, $"normals {(d.Normals == null ? "null" : string.Join( ",", d.Normals ))}" );
		Check( d.TexCoords0 != null && Math.Abs( d.TexCoords0[2] - 0.5f ) < 0.01f, $"uv {(d.TexCoords0 == null ? "null" : string.Join( ",", d.TexCoords0 ))}" );
		Check( d.IsSkinned && d.BoneWeights[0] == 1f, "skin" );
		Check( d.Indices.SequenceEqual( new[] { 0, 1, 2 } ), $"indices {string.Join( ",", d.Indices )}" );
		var bp = f.Joints[0].BindPosition;
		Check( Math.Abs( bp.y - 1f ) < 1e-5, $"bind pos {bp}" );
	}

	static void TestLz4()
	{
		Console.WriteLine( "lz4" );
		// "abcabcabcabcXYZ" : literal "abc" then match offset 3 len 9 then literal XYZ
		var block = new List<byte>();
		block.Add( (byte)((3 << 4) | (9 - 4)) ); block.AddRange( Encoding.ASCII.GetBytes( "abc" ) ); block.Add( 3 ); block.Add( 0 );
		block.Add( (byte)(3 << 4) ); block.AddRange( Encoding.ASCII.GetBytes( "XYZ" ) );
		var outp = new byte[15];
		var n = Lz4.DecompressBlock( block.ToArray(), outp );
		Check( n == 15 && Encoding.ASCII.GetString( outp ) == "abcabcabcabcXYZ", $"'{Encoding.ASCII.GetString( outp, 0, n )}'" );
	}
}
