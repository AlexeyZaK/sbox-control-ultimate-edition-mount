using System.Text;
using Control.Formats;

static class Pack2Test
{
	// Minimal LZ4 block *encoder* for the test: emit everything as literals (valid LZ4).
	static byte[] Lz4Literals( byte[] data )
	{
		var o = new List<byte>();
		int len = data.Length;
		o.Add( (byte)(Math.Min( len, 15 ) << 4) );
		if ( len >= 15 ) { int rem = len - 15; while ( rem >= 255 ) { o.Add( 255 ); rem -= 255; } o.Add( (byte)rem ); }
		o.AddRange( data );
		return o.ToArray();
	}

	public static bool Run()
	{
		// TOC body layout
		var body = new MemoryStream(); var w = new BinaryWriter( body );
		var strings = new MemoryStream();
		int S( string s ) { int off = (int)strings.Position; strings.Write( Encoding.UTF8.GetBytes( s ) ); return off; }

		int refName = S( "test.rmdblob" ), rootName = S( "" ), texName = S( "textures" ), fileName = S( "wall_d.tex" ), clsName = S( "r::Texture" );
		var payload = Encoding.ASCII.GetBytes( "hello from a blob" );
		var chunk = new byte[16]; // type 16 = LZ4, blobIndex 0, offset 0 (packed >> 24), decomp, comp
		var compressed = Lz4Literals( payload );
		chunk[0] = 16; chunk[1] = 0; BitConverter.GetBytes( payload.Length ).CopyTo( chunk, 8 ); BitConverter.GetBytes( compressed.Length ).CopyTo( chunk, 12 );

		int referenceOffset = (int)body.Position; w.Write( refName ); w.Write( "test.rmdblob".Length ); w.Write( 0L ); // v3 = 24 bytes
		int directoryOffset = (int)body.Position;
		w.Write( 0 ); w.Write( 1 ); w.Write( 1 ); w.Write( 0 ); w.Write( 0 ); w.Write( rootName ); w.Write( 0 );
		w.Write( 1 ); w.Write( 0 ); w.Write( 0 ); w.Write( 0 ); w.Write( 1 ); w.Write( texName ); w.Write( "textures".Length );
		int fileOffset = (int)body.Position;
		w.Write( 0 ); w.Write( chunk.Length ); w.Write( 42 ); w.Write( fileName ); w.Write( "wall_d.tex".Length ); w.Write( payload.Length ); w.Write( 0 ); w.Write( 0 );
		int stringOffset = (int)body.Position; w.Write( strings.ToArray() ); int stringSize = (int)strings.Length;
		int classOffset = (int)body.Position; w.Write( clsName ); w.Write( "r::Texture".Length );
		int metaOffset = (int)body.Position;
		int bufferInfoOffset = (int)body.Position; w.Write( chunk );
		var bodyBytes = body.ToArray();
		var bodyCompressed = Lz4Literals( bodyBytes );

		// header 0x1000 + body at 0x1000
		var header = new byte[0x1000];
		void H( int o, int v ) => BitConverter.GetBytes( v ).CopyTo( header, o );
		H( 0, unchecked((int)0x52544F43) ); H( 4, 3 );
		int tableOff = 0x100; H( 8, tableOff ); H( 12, 16 );
		H( 16, referenceOffset ); H( 20, 1 ); H( 24, directoryOffset ); H( 28, 2 ); H( 32, fileOffset ); H( 36, 1 );
		H( 40, stringOffset ); H( 44, stringSize ); H( 48, classOffset ); H( 52, 1 ); H( 56, metaOffset ); H( 60, 0 ); H( 80, bufferInfoOffset ); H( 84, chunk.Length );
		long packed = ((long)0x1000 << 24); BitConverter.GetBytes( packed ).CopyTo( header, tableOff ); header[tableOff] = 16; header[tableOff + 1] = 0;
		H( tableOff + 8, bodyBytes.Length ); H( tableOff + 12, bodyCompressed.Length );
		var file = header.Concat( bodyCompressed ).ToArray();

		var toc = Pack2Toc.Parse( "x/test.rmdtoc", header, ( off, len ) => file.AsSpan( (int)off, len ).ToArray() );
		bool ok = true;
		void Check( bool c, string what ) { Console.WriteLine( (c ? "  ok   " : "  FAIL ") + what ); ok &= c; }
		Console.WriteLine( "pack2" );
		Check( toc.Version == 3 && toc.References.Count == 1 && toc.References[0] == "test.rmdblob", $"refs {string.Join( ",", toc.References )}" );
		Check( toc.Classes.Count == 1 && toc.Classes[0] == "r::Texture", "classes" );
		Check( toc.Files.Count == 1 && toc.Files[0].Path == "textures/wall_d.tex", $"path {toc.Files.FirstOrDefault()?.Path}" );
		var data = toc.Files[0].Read( ( blob, off, len ) => compressed.AsSpan( (int)off, len ).ToArray() );
		Check( Encoding.ASCII.GetString( data ) == "hello from a blob", $"read '{Encoding.ASCII.GetString( data )}'" );
		return ok;
	}
}
