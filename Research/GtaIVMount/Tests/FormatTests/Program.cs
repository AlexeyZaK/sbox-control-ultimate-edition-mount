using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Gta4.Formats;

/// <summary>
/// Round-trip tests on synthetic files built to the documented layouts (no game data involved): an encrypted IMG v3
/// archive, an RSC5 texture dictionary, an RSC5 drawable with a vertex declaration, a binary placement file, an IDE
/// file, and the key-from-executable scan. Run: dotnet run -c Release
/// </summary>
static class T
{
	static int fails;
	static void Check( bool ok, string what ) { Console.WriteLine( (ok ? "  ok   " : "  FAIL ") + what ); if ( !ok ) fails++; }

	static void Main()
	{
		TestHashes();
		TestKeyScan();
		TestImg();
		TestRscAndWtd();
		TestWdr();
		TestWdd();
		TestWft();
		TestWpl();
		TestIde();
		Console.WriteLine( fails == 0 ? "ALL PASSED" : $"{fails} FAILED" );
		Environment.Exit( fails );
	}

	// ---- helpers -------------------------------------------------------------------------------------------

	sealed class Seg
	{
		public readonly MemoryStream Ms = new();
		public readonly BinaryWriter W;
		public Seg() { W = new BinaryWriter( Ms ); }
		public int Pos => (int)Ms.Position;
		public void Align( int n ) { while ( Ms.Position % n != 0 ) W.Write( (byte)0 ); }
		public int At( int pos ) { int old = Pos; Ms.Position = pos; return old; }
		public byte[] Bytes( int pad ) { var b = Ms.ToArray(); Array.Resize( ref b, pad ); return b; }
	}

	const uint Sys = 0x50000000, Gpu = 0x60000000;

	/// <summary>RSC5 file: header + one zlib stream of system then graphics segments, flags encoding the padded sizes.</summary>
	static byte[] BuildRsc( uint version, byte[] sys, byte[] gpu )
	{
		int sysPages = (sys.Length + 255) / 256, gpuPages = (gpu.Length + 255) / 256;
		Array.Resize( ref sys, sysPages * 256 ); Array.Resize( ref gpu, gpuPages * 256 );
		uint flags = (uint)sysPages | ((uint)gpuPages << 15); // shifts 0 → page size 256
		var ms = new MemoryStream(); var w = new BinaryWriter( ms );
		w.Write( RscFile.Magic ); w.Write( version ); w.Write( flags );
		using ( var z = new ZLibStream( ms, CompressionLevel.Optimal, true ) ) { z.Write( sys ); z.Write( gpu ); }
		return ms.ToArray();
	}

	static void TestHashes()
	{
		Console.WriteLine( "hashes" );
		// Jenkins one-at-a-time, lower-cased: published reference values.
		Check( JenkinsHash.OfLower( "" ) == 0, "empty = 0" );
		Check( JenkinsHash.OfLower( "a" ) == 0xCA2E9442, $"'a' = 0x{JenkinsHash.OfLower( "a" ):X8} (expect 0xCA2E9442)" );
		Check( JenkinsHash.OfLower( "DiffuseSampler" ) == JenkinsHash.OfLower( "diffusesampler" ), "case-insensitive" );
		Check( JenkinsHash.Exact( "A" ) != JenkinsHash.OfLower( "A" ), "exact differs from lower-cased" );
		Check( WtdFile.Key( "textures\\Foo_Bar.dds" ) == "foo_bar", "texture key strips folder, extension, case" );
	}

	static void TestKeyScan()
	{
		Console.WriteLine( "key scan" );
		var fake = new byte[0x20000];
		RandomNumberGenerator.Fill( fake );
		Check( ArchiveKey.FromExecutable( fake, "fake.exe" ) is null, "random executable yields no key" );
		Check( ArchiveKey.FromExecutable( null, "x" ) is null, "null input" );
		Check( ArchiveKey.Unverified( new byte[32] ) is not null, "unverified test key" );
	}

	static void TestImg()
	{
		Console.WriteLine( "img v3" );
		var files = new (string Name, int Type, byte[] Data)[]
		{
			("alpha.wdr", 0x6E, Encoding.ASCII.GetBytes( "DRAWABLE-DATA" )),
			("beta.wtd", 0x08, new byte[3000]),
			("readme.txt", 0x01, Encoding.ASCII.GetBytes( "hi" )),
		};
		files[1].Data[0] = 0xAB; files[1].Data[2999] = 0xCD;

		var names = new MemoryStream();
		var table = new MemoryStream(); var tw = new BinaryWriter( table );
		int sector = 2048;
		int headerSectors = 1; // header + table fit in one sector
		int next = headerSectors;
		var payloads = new List<(int Sector, byte[] Data)>();
		foreach ( var f in files )
		{
			int blocks = (f.Data.Length + sector - 1) / sector;
			tw.Write( f.Type == 0x01 ? f.Data.Length : 0x11223344 ); // generic: byte size; resource: flags
			tw.Write( f.Type );
			tw.Write( (uint)next );
			tw.Write( (ushort)blocks );
			tw.Write( (ushort)0 );
			names.Write( Encoding.ASCII.GetBytes( f.Name + "\0" ) );
			payloads.Add( (next, f.Data) );
			next += blocks;
		}
		var tableBytes = table.ToArray().Concat( names.ToArray() ).ToArray();
		var header = new MemoryStream(); var hw = new BinaryWriter( header );
		hw.Write( ImgArchive.Magic ); hw.Write( 3 ); hw.Write( files.Length ); hw.Write( tableBytes.Length ); hw.Write( (ushort)16 ); hw.Write( (ushort)0 );

		byte[] Assemble( byte[] head, byte[] tab )
		{
			var ms = new MemoryStream();
			ms.Write( head ); ms.Write( tab );
			foreach ( var (sec, data) in payloads ) { ms.Position = sec * sector; ms.Write( data ); }
			ms.SetLength( next * sector );
			return ms.ToArray();
		}

		// Plain archive.
		var plain = Assemble( header.ToArray(), tableBytes );
		var img = ImgArchive.Parse( "plain.img", new MemoryStream( plain ), null );
		Check( !img.Encrypted && img.Entries.Count == 3, $"plain: {img.Entries.Count} entries" );
		Check( img.Entries[0].Name == "alpha.wdr" && img.Entries[0].ResourceType == 0x6E, "names and types" );
		Check( img.Entries[0].Size == 2048, $"resource size = padded sector ({img.Entries[0].Size})" );
		Check( img.Entries[2].Size == 2, $"generic size = byte count ({img.Entries[2].Size})" );
		var ms2 = new MemoryStream( plain );
		Check( Encoding.ASCII.GetString( ImgArchive.Read( ms2, img.Entries[2] ) ) == "hi", "read generic" );
		var beta = ImgArchive.Read( ms2, img.Entries[1] );
		Check( beta.Length == 4096 && beta[0] == 0xAB && beta[2999] == 0xCD, "read resource (2 sectors)" );

		// Encrypted archive: header and table go through AES-256-ECB sixteen times (partial tail in the clear).
		var keyBytes = new byte[32]; RandomNumberGenerator.Fill( keyBytes );
		using var aes = Aes.Create(); aes.Key = keyBytes; aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None;
		byte[] Encrypt( byte[] data )
		{
			int full = data.Length / 16 * 16;
			var head = data[..full];
			for ( int i = 0; i < 16; i++ ) head = aes.EncryptEcb( head, PaddingMode.None );
			return head.Concat( data[full..] ).ToArray();
		}
		var enc = Assemble( Encrypt( header.ToArray() ), Encrypt( tableBytes ) );
		Check( BitConverter.ToUInt32( enc, 0 ) != ImgArchive.Magic, "encrypted magic is hidden" );
		bool threw = false;
		try { ImgArchive.Parse( "enc.img", new MemoryStream( enc ), null ); } catch ( InvalidDataException ) { threw = true; }
		Check( threw, "encrypted without key → error" );
		var dec = ImgArchive.Parse( "enc.img", new MemoryStream( enc ), ArchiveKey.Unverified( keyBytes ) );
		Check( dec.Encrypted && dec.Entries.Count == 3 && dec.Entries[1].Name == "beta.wtd", "decrypted header + table" );
		Check( dec.Entries[0].Offset == 2048 && dec.Entries[1].Offset == 4096, "offsets in sectors" );
	}

	/// <summary>A pgDictionary&lt;grcTexturePC&gt; with one 4×4 DXT1 texture (2 mips) and one 2×2 A8R8G8B8.</summary>
	static (byte[] Rsc, byte[] Dxt, byte[] Bgra) BuildWtd()
	{
		var sys = new Seg(); var gpu = new Seg();
		// graphics: dxt1 4x4 (8 bytes) + 2x2 (8 bytes), then bgra 2x2 (16 bytes)
		var dxt = new byte[16]; for ( int i = 0; i < 16; i++ ) dxt[i] = (byte)(i + 1);
		var bgra = new byte[16]; for ( int i = 0; i < 16; i++ ) bgra[i] = (byte)(0x80 + i);
		int dxtAt = gpu.Pos; gpu.W.Write( dxt );
		gpu.Align( 16 );
		int bgraAt = gpu.Pos; gpu.W.Write( bgra );

		// system: root (0x20) | hashes | pointer array | tex objects | names
		sys.W.Write( new byte[0x20] );
		int hashes = sys.Pos; sys.W.Write( JenkinsHash.OfLower( "brick" ) ); sys.W.Write( JenkinsHash.OfLower( "sign" ) );
		int ptrs = sys.Pos; sys.W.Write( 0 ); sys.W.Write( 0 );
		int nameA = sys.Pos; sys.W.Write( Encoding.ASCII.GetBytes( "brick\0" ) );
		int nameB = sys.Pos; sys.W.Write( Encoding.ASCII.GetBytes( "sign.dds\0" ) );
		sys.Align( 16 );
		int texA = WriteTexture( sys, nameA, 4, 4, (uint)WtdFormat.DXT1, 8, 2, dxtAt );
		int texB = WriteTexture( sys, nameB, 2, 2, (uint)WtdFormat.A8R8G8B8, 8, 1, bgraAt );
		// patch root + pointer array
		int end = sys.At( 0x10 ); sys.W.Write( Sys | (uint)hashes ); sys.W.Write( (ushort)2 ); sys.W.Write( (ushort)2 );
		sys.W.Write( Sys | (uint)ptrs ); sys.W.Write( (ushort)2 ); sys.W.Write( (ushort)2 );
		sys.At( ptrs ); sys.W.Write( Sys | (uint)texA ); sys.W.Write( Sys | (uint)texB );
		sys.At( end );
		return (BuildRsc( 8, sys.Ms.ToArray(), gpu.Ms.ToArray() ), dxt, bgra);
	}

	static int WriteTexture( Seg sys, int name, int w, int h, uint format, int stride, int mips, int data )
	{
		int at = sys.Pos;
		var b = new byte[0x50];
		b[0x09] = 1; // depth
		BitConverter.GetBytes( Sys | (uint)name ).CopyTo( b, 0x14 );
		BitConverter.GetBytes( (ushort)w ).CopyTo( b, 0x1C );
		BitConverter.GetBytes( (ushort)h ).CopyTo( b, 0x1E );
		BitConverter.GetBytes( format ).CopyTo( b, 0x20 );
		BitConverter.GetBytes( (ushort)stride ).CopyTo( b, 0x24 );
		b[0x26] = 0; b[0x27] = (byte)mips;
		BitConverter.GetBytes( Gpu | (uint)data ).CopyTo( b, 0x48 );
		sys.W.Write( b );
		return at;
	}

	static void TestRscAndWtd()
	{
		Console.WriteLine( "rsc5 + wtd" );
		var (bytes, dxt, bgra) = BuildWtd();
		Check( RscFile.LooksLike( bytes ), "magic" );
		var rsc = RscFile.Parse( bytes );
		Check( rsc.Version == 8 && rsc.System.Length == 256 && rsc.Graphics.Length == 256, $"segments {rsc.System.Length}/{rsc.Graphics.Length}" );
		var wtd = WtdFile.Parse( rsc );
		Check( wtd.Textures.Count == 2 && wtd.Hashes.Count == 2, $"{wtd.Textures.Count} textures" );
		var a = wtd.Textures[0];
		Check( a.Name == "brick" && a.Width == 4 && a.Format == WtdFormat.DXT1 && a.Levels == 2, a.ToString() );
		Check( a.LevelSize( 0 ) == 8 && a.LevelSize( 1 ) == 8, $"dxt1 level sizes {a.LevelSize( 0 )}/{a.LevelSize( 1 )}" );
		var px = wtd.Pixels( a, out int levels );
		Check( levels == 2 && px.SequenceEqual( dxt ), "dxt1 mip chain bytes" );
		var b = wtd.Textures[1];
		Check( b.Name == "sign.dds" && WtdFile.Key( b.Name ) == "sign" && b.Format == WtdFormat.A8R8G8B8 && b.BytesPerPixel == 4, b.ToString() );
		var pb = wtd.Pixels( b, out levels );
		Check( levels == 1 && pb.SequenceEqual( bgra ), "bgra bytes" );

		// System-only parse must still give names and headers from a truncated file.
		var head = bytes[..Math.Min( bytes.Length, 12 + 64 )];
		try
		{
			var partial = RscFile.Parse( head, systemOnly: true );
			var wtd2 = WtdFile.Parse( partial );
			Check( wtd2.Textures.Count == 2 && wtd2.Textures[0].Name == "brick", "system-only parse of a truncated resource" );
		}
		catch ( Exception e ) { Check( false, $"system-only parse threw {e.GetType().Name}: {e.Message}" ); }
	}

	/// <summary>A drawable: one LOD, one model, one geometry (a quad: 4 verts, 2 tris) with a declared layout, one shader with DiffuseSampler.</summary>
	static byte[] BuildWdr( int root = 0 )
	{
		var sys = new Seg(); var gpu = new Seg();
		// --- graphics: vertices (pos float3, normal float3, colour, uv float2 = 36 bytes), then indices
		int stride = 36;
		var verts = new (float x, float y, float z)[] { (0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0) };
		int vbData = gpu.Pos;
		foreach ( var (x, y, z) in verts )
		{
			gpu.W.Write( x ); gpu.W.Write( y ); gpu.W.Write( z );
			gpu.W.Write( 0f ); gpu.W.Write( 0f ); gpu.W.Write( 1f );
			gpu.W.Write( new byte[] { 0x10, 0x20, 0x30, 0xFF } ); // D3DCOLOR B,G,R,A
			gpu.W.Write( x ); gpu.W.Write( 1f - y );
		}
		gpu.Align( 16 );
		int ibData = gpu.Pos;
		foreach ( ushort i in new ushort[] { 0, 1, 2, 0, 2, 3 } ) gpu.W.Write( i );

		// --- system
		sys.W.Write( new byte[root] );
		int rootAt = sys.Pos;
		sys.W.Write( new byte[0x60] );
		// strings
		int sName = sys.Pos; sys.W.Write( Encoding.ASCII.GetBytes( "gta_default\0" ) );
		int sPreset = sys.Pos; sys.W.Write( Encoding.ASCII.GetBytes( "gta_default.sps\0" ) );
		int tName = sys.Pos; sys.W.Write( Encoding.ASCII.GetBytes( "wall_diffuse\0" ) );
		sys.Align( 16 );
		// decl: usage mask pos|normal|colour|uv0, stride, 4-bit types (pos float3=6, nrm float3=6, col 9, uv float2=5)
		int decl = sys.Pos;
		uint usage = (1u << 0) | (1u << 3) | (1u << 4) | (1u << 6);
		ulong types = (6ul << 0) | (6ul << 12) | (9ul << 16) | (5ul << 24);
		sys.W.Write( usage ); sys.W.Write( (ushort)stride ); sys.W.Write( (ushort)0 ); sys.W.Write( types );
		sys.Align( 16 );
		// vertex buffer object
		int vb = sys.Pos; { var b = new byte[0x20]; BitConverter.GetBytes( (ushort)4 ).CopyTo( b, 4 ); BitConverter.GetBytes( stride ).CopyTo( b, 0x0C ); BitConverter.GetBytes( Sys | (uint)decl ).CopyTo( b, 0x10 ); BitConverter.GetBytes( Gpu | (uint)vbData ).CopyTo( b, 0x18 ); sys.W.Write( b ); }
		// index buffer object
		int ib = sys.Pos; { var b = new byte[0x10]; BitConverter.GetBytes( 6 ).CopyTo( b, 4 ); BitConverter.GetBytes( Gpu | (uint)ibData ).CopyTo( b, 8 ); sys.W.Write( b ); }
		// geometry
		int geo = sys.Pos; { var b = new byte[0x40]; BitConverter.GetBytes( Sys | (uint)vb ).CopyTo( b, 0x0C ); BitConverter.GetBytes( Sys | (uint)ib ).CopyTo( b, 0x1C ); BitConverter.GetBytes( (ushort)stride ).CopyTo( b, 0x3C ); sys.W.Write( b ); }
		int geoPtrs = sys.Pos; sys.W.Write( Sys | (uint)geo );
		int shaderMap = sys.Pos; sys.W.Write( (ushort)0 ); sys.W.Write( (ushort)0 );
		// model
		int model = sys.Pos; { var b = new byte[0x20]; BitConverter.GetBytes( Sys | (uint)geoPtrs ).CopyTo( b, 4 ); BitConverter.GetBytes( (ushort)1 ).CopyTo( b, 8 ); BitConverter.GetBytes( (ushort)1 ).CopyTo( b, 10 ); BitConverter.GetBytes( Sys | (uint)shaderMap ).CopyTo( b, 0x10 ); sys.W.Write( b ); }
		int modelPtrs = sys.Pos; sys.W.Write( Sys | (uint)model );
		int lod0 = sys.Pos; sys.W.Write( Sys | (uint)modelPtrs ); sys.W.Write( (ushort)1 ); sys.W.Write( (ushort)1 );
		// shader: texture parameter object, params, types, name hashes, shaderFx, group
		int texParam = sys.Pos; { var b = new byte[0x20]; BitConverter.GetBytes( Sys | (uint)tName ).CopyTo( b, 0x14 ); sys.W.Write( b ); }
		int paramPtrs = sys.Pos; sys.W.Write( Sys | (uint)texParam );
		int paramTypes = sys.Pos; sys.W.Write( (byte)0 ); sys.Align( 4 );
		int paramHashes = sys.Pos; sys.W.Write( JenkinsHash.OfLower( "DiffuseSampler" ) );
		int fx = sys.Pos; { var b = new byte[0x50]; BitConverter.GetBytes( Sys | (uint)paramPtrs ).CopyTo( b, 0x14 ); BitConverter.GetBytes( 1 ).CopyTo( b, 0x1C ); BitConverter.GetBytes( Sys | (uint)paramTypes ).CopyTo( b, 0x24 ); BitConverter.GetBytes( Sys | (uint)paramHashes ).CopyTo( b, 0x34 ); BitConverter.GetBytes( Sys | (uint)sName ).CopyTo( b, 0x44 ); BitConverter.GetBytes( Sys | (uint)sPreset ).CopyTo( b, 0x48 ); sys.W.Write( b ); }
		int fxPtrs = sys.Pos; sys.W.Write( Sys | (uint)fx );
		int group = sys.Pos; { var b = new byte[0x10]; BitConverter.GetBytes( Sys | (uint)fxPtrs ).CopyTo( b, 8 ); BitConverter.GetBytes( (ushort)1 ).CopyTo( b, 12 ); BitConverter.GetBytes( (ushort)1 ).CopyTo( b, 14 ); sys.W.Write( b ); }
		// root
		int end = sys.At( rootAt + 0x08 ); sys.W.Write( Sys | (uint)group );
		sys.At( rootAt + 0x10 ); sys.W.Write( 0.5f ); sys.W.Write( 0.5f ); sys.W.Write( 0f );
		sys.At( rootAt + 0x20 ); sys.W.Write( 0f ); sys.W.Write( 0f ); sys.W.Write( 0f );
		sys.At( rootAt + 0x30 ); sys.W.Write( 1f ); sys.W.Write( 1f ); sys.W.Write( 0f );
		sys.At( rootAt + 0x40 ); sys.W.Write( Sys | (uint)lod0 );
		sys.At( rootAt + 0x50 ); sys.W.Write( 120f );
		sys.At( end );
		return BuildRsc( 110, sys.Ms.ToArray(), gpu.Ms.ToArray() );
	}

	static void CheckDrawable( WdrFile wdr, string label )
	{
		Check( wdr.Lods.Count == 1 && wdr.Lods[0].Geometries.Count == 1, $"{label}: {wdr.Lods.Count} LODs" );
		var g = wdr.Lods[0].Geometries[0];
		Check( g.VertexCount == 4 && g.Indices.Length == 6, $"{label}: {g.VertexCount} verts, {g.Indices.Length} indices" );
		Check( g.Layout.StartsWith( "decl" ), $"{label}: layout from declaration ({g.Layout})" );
		Check( g.Positions[3] == 1f && g.Positions[7] == 1f, "positions" );
		Check( g.Normals is not null && g.Normals[2] == 1f, "normals" );
		Check( g.Colors is not null && g.Colors[0] == 0x30 && g.Colors[2] == 0x10, "colour swizzled from D3DCOLOR to RGBA" );
		Check( g.TexCoords0 is not null && g.TexCoords0[2] == 1f && g.TexCoords0[3] == 1f, "uv0" );
		Check( g.Indices.SequenceEqual( new ushort[] { 0, 1, 2, 0, 2, 3 } ), "indices" );
		Check( wdr.Shaders.Count == 1 && wdr.Shaders[0].Preset == "gta_default.sps" && wdr.Shaders[0].Diffuse == "wall_diffuse", $"shader: {wdr.Shaders.FirstOrDefault()}" );
		Check( MathF.Abs( wdr.Lods[0].Distance - 120f ) < 0.01f, "lod distance" );
		Check( wdr.BoundsMax.x == 1f && wdr.Center.y == 0.5f, "bounds" );
	}

	static void TestWdr()
	{
		Console.WriteLine( "wdr" );
		var rsc = RscFile.Parse( BuildWdr() );
		Check( rsc.Version == 110, "version" );
		CheckDrawable( WdrFile.Parse( rsc ), "wdr" );

		// Fixed-layout fallback: a declaration that disagrees with the stride.
		var bytes = BuildWdr();
		var rsc2 = RscFile.Parse( bytes );
		// zero the decl's usage mask → not usable → fixed 36-byte layout
		int declGuess = Array.IndexOf( rsc2.System, (byte)0x59 ); // first byte of usage mask 0x59 = 0b1011001
		if ( declGuess >= 0 ) { rsc2.System[declGuess] = 0; }
		var wdr2 = WdrFile.Parse( rsc2 );
		var g2 = wdr2.Lods[0].Geometries[0];
		Check( g2.Layout.StartsWith( "fixed" ) && g2.TexCoords0[2] == 1f, $"fixed-layout fallback ({g2.Layout})" );
	}

	static void TestWdd()
	{
		Console.WriteLine( "wdd" );
		// Dictionary root (0x20) then the drawable at 0x40 within the same system segment.
		var inner = BuildWdr( root: 0x40 );
		var rsc = RscFile.Parse( inner );
		var sys = rsc.System;
		uint hash = JenkinsHash.OfLower( "bm_quad" );
		// put hashes at 0x20, ptr array at 0x30
		BitConverter.GetBytes( hash ).CopyTo( sys, 0x20 );
		BitConverter.GetBytes( Sys | 0x40u ).CopyTo( sys, 0x30 );
		BitConverter.GetBytes( Sys | 0x20u ).CopyTo( sys, 0x10 ); BitConverter.GetBytes( (ushort)1 ).CopyTo( sys, 0x14 ); BitConverter.GetBytes( (ushort)1 ).CopyTo( sys, 0x16 );
		BitConverter.GetBytes( Sys | 0x30u ).CopyTo( sys, 0x18 ); BitConverter.GetBytes( (ushort)1 ).CopyTo( sys, 0x1C ); BitConverter.GetBytes( (ushort)1 ).CopyTo( sys, 0x1E );
		var entries = WddFile.Entries( rsc );
		Check( entries.Count == 1 && entries[0].Hash == hash && entries[0].Offset == 0x40, "dictionary entries" );
		CheckDrawable( WddFile.Drawable( rsc, hash ), "wdd entry" );
	}

	static void TestWpl()
	{
		Console.WriteLine( "wpl" );
		var ms = new MemoryStream(); var w = new BinaryWriter( ms );
		var counts = new int[16]; counts[0] = 3; counts[3] = 1; counts[8] = 1; counts[15] = 1;
		w.Write( 3 ); foreach ( var c in counts ) w.Write( c );
		void Inst( float x, float y, float z, string model, int lod )
		{
			w.Write( x ); w.Write( y ); w.Write( z );
			w.Write( 0f ); w.Write( 0f ); w.Write( 0.7071f ); w.Write( 0.7071f );
			w.Write( JenkinsHash.OfLower( model ) ); w.Write( 0u ); w.Write( lod ); w.Write( 0u ); w.Write( 0f );
		}
		Inst( 10, 20, 3, "bm_shop", 2 );
		Inst( 11, 20, 3, "bm_shop_sign", 2 );
		Inst( 10, 20, 3, "bm_shop_lod", -1 );
		w.Write( new byte[56] ); // one CARS record
		// MLOP: 24-byte name, flags, 8 pad, pos, quat
		var mlo = new byte[64]; Encoding.ASCII.GetBytes( "int_bank" ).CopyTo( mlo, 0 );
		BitConverter.GetBytes( 5f ).CopyTo( mlo, 36 ); BitConverter.GetBytes( 6f ).CopyTo( mlo, 40 ); BitConverter.GetBytes( 7f ).CopyTo( mlo, 44 ); BitConverter.GetBytes( 1f ).CopyTo( mlo, 60 );
		w.Write( mlo );
		w.Write( new byte[132] ); // BLOK
		var bytes = ms.ToArray();
		Check( WplFile.LooksLike( bytes ), "version 3" );
		var wpl = WplFile.Parse( bytes );
		Check( wpl.Instances.Count == 3, $"{wpl.Instances.Count} instances" );
		Check( wpl.Instances[0].ModelHash == JenkinsHash.OfLower( "bm_shop" ) && wpl.Instances[0].Position.y == 20f, "instance fields" );
		Check( wpl.Instances[0].LodParent == 2 && wpl.Instances[2].LodParent == -1, "lod parent indices" );
		Check( wpl.Instances[0].LodDepth == 0 && wpl.Instances[2].LodDepth == 1, $"lod depth {wpl.Instances[0].LodDepth}/{wpl.Instances[2].LodDepth}" );
		Check( wpl.Interiors.Count == 1 && wpl.Interiors[0].Model == "int_bank" && wpl.Interiors[0].Position.z == 7f, "interior record" );
		Check( wpl.SectionCounts[15] == 1, "block count" );
		var cut = WplFile.Parse( bytes[..100] );
		Check( cut.Instances.Count == 0 && cut.Truncated is not null, $"truncated file → tolerated ({cut.Truncated})" );
		// A wrong later-section size must not lose the instances.
		var bad = bytes[..(68 + 3 * 48 + 10)];
		var kept = WplFile.Parse( bad );
		Check( kept.Instances.Count == 3 && kept.Truncated is not null, "instances kept when a later section runs past the file" );
	}

	static void TestWft()
	{
		Console.WriteLine( "wft" );
		// A fragment is not decoded as such: its drawables are found by vtable. Put a drawable at 0x100 behind junk.
		var rsc = RscFile.Parse( BuildWdr( root: 0x100 ) );
		for ( int i = 0; i < 0x100; i++ ) rsc.System[i] = (byte)(i * 7 + 3);
		BitConverter.GetBytes( WftFile.FragDrawableVtable ).CopyTo( rsc.System, 0x100 );
		var frag = WftFile.Parse( rsc );
		Check( frag.Found == 1 && frag.How == "vtable" && frag.Merged == 0, $"found {frag.Found} by {frag.How}" );
		CheckDrawable( frag.Drawable, "fragment main" );

		// Without a recognisable vtable it falls back to shape.
		var rsc2 = RscFile.Parse( BuildWdr( root: 0x100 ) );
		BitConverter.GetBytes( 0x12345678u ).CopyTo( rsc2.System, 0x100 );
		var frag2 = WftFile.Parse( rsc2 );
		Check( frag2.Found == 1 && frag2.How == "shape", $"found {frag2.Found} by {frag2.How}" );
	}

	static void TestIde()
	{
		Console.WriteLine( "ide" );
		var text = """
			# comment
			objs
			bm_shop, bm_shop_txd, 120, 0
			bm_tall, bm_tall_txd, 2, 100, 300, 0
			bm_tiny, bm_tiny_txd, 2, 0
			end
			tobj
			nt_light, nt_txd, 80, 0, 20, 6
			end
			txdp
			bm_shop_txd, bm_shared
			end
			cars
			x, y, z
			end
			""";
		var ide = IdeFile.Parse( text );
		Check( ide.Objects.Count == 4, $"{ide.Objects.Count} objects" );
		var shop = ide.Objects[0];
		Check( shop.Name == "bm_shop" && shop.Txd == "bm_shop_txd" && shop.DrawDistance == 120f, shop.ToString() );
		Check( ide.Objects[1].DrawDistance == 300f, $"multi-level draw distance = {ide.Objects[1].DrawDistance}" );
		Check( ide.Objects[2].DrawDistance == 2f, $"small draw distance not mistaken for a count = {ide.Objects[2].DrawDistance}" );
		var light = ide.Objects[3];
		Check( light.Timed && light.TimeOn == 20 && light.TimeOff == 6, light.ToString() );
		Check( ide.TxdParents.Count == 1 && ide.TxdParents[0].Parent == "bm_shared", "txdp" );
	}
}
