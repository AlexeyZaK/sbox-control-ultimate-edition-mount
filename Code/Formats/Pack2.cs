using System.Buffers.Binary;

namespace Control.Formats;

/// <summary>
/// Reader for Northlight "Pack2" table-of-contents files (<c>.rmdtoc</c>) used by the newer Remedy titles
/// (Alan Wake 2, FBC: Firebreak, Control Resonant). Control Ultimate Edition does not ship these, so this is here for
/// the day the mount grows a second Steam app id. Layout ported from Scobalula's Janitor (GPL-3.0), rewritten from
/// scratch against the on-disk format; no Janitor code is linked.
/// </summary>
public sealed class Pack2Toc
{
	public const uint Magic = 0x52544F43; // "COTR"
	public const int HeaderSize = 0x1000;

	public string TocPath { get; private set; }
	public int Version { get; private set; }
	/// <summary>Blob file paths (relative to the toc's folder) referenced by chunk descriptors.</summary>
	public List<string> References { get; } = new();
	public List<string> Classes { get; } = new();
	public List<Pack2Entry> Files { get; } = new();

	public static bool LooksLike( ReadOnlySpan<byte> data ) => data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian( data ) == Magic;

	/// <summary>
	/// Parse a toc. <paramref name="readAt"/> must return exactly <c>length</c> bytes from <c>offset</c> in the toc file;
	/// we take a delegate so the caller can keep using the engine's file system.
	/// </summary>
	public static Pack2Toc Parse( string tocPath, byte[] header, Func<long, int, byte[]> readAt )
	{
		if ( header.Length < HeaderSize ) throw new FormatException( "rmdtoc: header shorter than 0x1000" );
		if ( !LooksLike( header ) ) throw new FormatException( "rmdtoc: bad magic" );

		int I32( int o ) => BinaryPrimitives.ReadInt32LittleEndian( header.AsSpan( o ) );

		var toc = new Pack2Toc { TocPath = tocPath, Version = I32( 4 ) };
		int buffersOffset = I32( 8 );
		int buffersBytes = I32( 12 );
		int referenceOffset = I32( 16 ), referenceCount = I32( 20 );
		int directoryOffset = I32( 24 ), directoryCount = I32( 28 );
		int fileOffset = I32( 32 ), fileCount = I32( 36 );
		int stringOffset = I32( 40 ), stringSize = I32( 44 );
		int classOffset = I32( 48 ), classCount = I32( 52 );
		int metaOffset = I32( 56 ), metaSize = I32( 60 );
		int bufferInfoOffset = I32( 80 ), bufferInfoSize = I32( 84 );

		// The buffer table describes the chunks that, decompressed and concatenated, form the TOC body.
		var table = header.AsSpan( buffersOffset, buffersBytes );
		int total = 0;
		for ( int i = 0; i < table.Length; )
		{
			total += BinaryPrimitives.ReadInt32LittleEndian( table[(i + 8)..] );
			i += 8 * ((table[i] & 15) + 2);
		}

		var body = new byte[total];
		int consumed = 0;
		for ( int i = 0; i < table.Length; )
		{
			i += UnpackChunk( table[i..], out _, out var offset, out var compressed, out var decompressed, out var isLz4 );
			var raw = readAt( offset, compressed );
			if ( isLz4 ) Lz4.DecompressBlock( raw, body.AsSpan( consumed, decompressed ) );
			else raw.AsSpan( 0, decompressed ).CopyTo( body.AsSpan( consumed ) );
			consumed += decompressed;
		}

		var r = new ByteReader( body );
		string Str( int offset, int length ) => System.Text.Encoding.UTF8.GetString( body, offset, length );

		int referenceSize = toc.Version >= 3 ? 24 : 16;
		for ( int i = 0; i < referenceCount; i++ )
		{
			int o = referenceOffset + i * referenceSize;
			r.Seek( o );
			int nameOffset = r.I32();
			int nameLength = r.I32();
			toc.References.Add( Str( stringOffset + nameOffset, nameLength ) );
		}

		for ( int i = 0; i < classCount; i++ )
		{
			r.Seek( classOffset + i * 8 );
			int nameOffset = r.I32();
			int nameLength = r.I32();
			toc.Classes.Add( Str( stringOffset + nameOffset, nameLength ) );
		}

		// Directories: 7 ints each.
		var dirNames = new string[directoryCount];
		var dirs = new (int FirstDir, int DirCount, int FirstFile, int FileCount)[directoryCount];
		for ( int i = 0; i < directoryCount; i++ )
		{
			r.Seek( directoryOffset + i * 28 );
			r.I32(); // tree level
			int firstDir = r.I32(), dirCountChildren = r.I32(), firstFile = r.I32(), fileCountChildren = r.I32();
			int nameOffset = r.I32(), nameLength = r.I32();
			dirNames[i] = Str( stringOffset + nameOffset, nameLength );
			dirs[i] = (firstDir, dirCountChildren, firstFile, fileCountChildren);
		}

		// Files: 8 ints each.
		var files = new Pack2Entry[fileCount];
		for ( int i = 0; i < fileCount; i++ )
		{
			r.Seek( fileOffset + i * 32 );
			int bufInfoOff = r.I32(), bufInfoSize = r.I32();
			r.I32(); // id
			int nameOffset = r.I32(), nameLength = r.I32();
			int size = r.I32();
			int metaOff = r.I32(), metaLen = r.I32();

			files[i] = new Pack2Entry
			{
				Toc = toc,
				Name = Str( stringOffset + nameOffset, nameLength ),
				Size = size,
				MetaData = body.AsSpan( metaOffset + metaOff, metaLen ).ToArray(),
				Chunks = body.AsSpan( bufferInfoOffset + bufInfoOff, bufInfoSize ).ToArray(),
			};
		}

		// Resolve full paths through the directory tree.
		var dirParent = new int[directoryCount];
		Array.Fill( dirParent, -1 );
		var fileDir = new int[fileCount];
		Array.Fill( fileDir, -1 );
		for ( int i = 0; i < directoryCount; i++ )
		{
			var d = dirs[i];
			for ( int j = 0; j < d.DirCount; j++ ) if ( d.FirstDir + j < directoryCount ) dirParent[d.FirstDir + j] = i;
			for ( int j = 0; j < d.FileCount; j++ ) if ( d.FirstFile + j < fileCount ) fileDir[d.FirstFile + j] = i;
		}

		var dirPaths = new string[directoryCount];
		string DirPath( int i )
		{
			if ( i < 0 ) return "";
			if ( dirPaths[i] is not null ) return dirPaths[i];
			var parent = DirPath( dirParent[i] );
			var name = dirNames[i].Replace( '\\', '/' ).Trim( '/' );
			return dirPaths[i] = parent.Length == 0 ? name : (name.Length == 0 ? parent : $"{parent}/{name}");
		}

		for ( int i = 0; i < fileCount; i++ )
		{
			var dir = DirPath( fileDir[i] );
			files[i].Path = dir.Length == 0 ? files[i].Name : $"{dir}/{files[i].Name}";
			toc.Files.Add( files[i] );
		}

		return toc;
	}

	/// <summary>Decode one chunk descriptor; returns the number of bytes it occupies.</summary>
	public static int UnpackChunk( ReadOnlySpan<byte> entry, out int blobIndex, out long offset, out int compressedSize, out int decompressedSize, out bool isLz4 )
	{
		long packed = BinaryPrimitives.ReadInt64LittleEndian( entry );
		offset = packed >> 24;
		blobIndex = entry[1];

		switch ( entry[0] )
		{
			case 0:
				decompressedSize = BinaryPrimitives.ReadInt32LittleEndian( entry[8..] );
				compressedSize = decompressedSize;
				isLz4 = false;
				break;
			case 16:
				decompressedSize = BinaryPrimitives.ReadInt32LittleEndian( entry[8..] );
				compressedSize = BinaryPrimitives.ReadInt32LittleEndian( entry[12..] );
				isLz4 = true;
				break;
			default:
				throw new FormatException( $"rmdtoc: unsupported chunk type 0x{entry[0]:X2}" );
		}

		return 8 * ((entry[0] & 15) + 2);
	}
}

public sealed class Pack2Entry
{
	public Pack2Toc Toc { get; init; }
	public string Name { get; init; }
	public string Path { get; internal set; }
	public int Size { get; init; }
	/// <summary>Raw "PKMD" metadata blob (resource ids, class names).</summary>
	public byte[] MetaData { get; init; }
	/// <summary>Raw chunk descriptors; decode with <see cref="Pack2Toc.UnpackChunk"/>.</summary>
	public byte[] Chunks { get; init; }

	/// <summary>
	/// Reassemble the file. <paramref name="readBlob"/>(referenceIndex, offset, length) returns bytes from one of
	/// <see cref="Pack2Toc.References"/>.
	/// </summary>
	public byte[] Read( Func<int, long, int, byte[]> readBlob )
	{
		var output = new byte[Size];
		int consumed = 0;
		for ( int c = 0; c < Chunks.Length; )
		{
			c += Pack2Toc.UnpackChunk( Chunks.AsSpan( c ), out var blob, out var offset, out var compressed, out var decompressed, out var isLz4 );
			var raw = readBlob( blob, offset, compressed );
			if ( isLz4 ) Lz4.DecompressBlock( raw, output.AsSpan( consumed, decompressed ) );
			else raw.AsSpan( 0, decompressed ).CopyTo( output.AsSpan( consumed ) );
			consumed += decompressed;
		}
		return output;
	}
}

/// <summary>Minimal LZ4 block decoder (raw blocks, no frame header), enough for Pack2 chunks.</summary>
public static class Lz4
{
	public static int DecompressBlock( ReadOnlySpan<byte> input, Span<byte> output )
	{
		int ip = 0, op = 0;

		while ( ip < input.Length )
		{
			byte token = input[ip++];

			// Literals
			int literal = token >> 4;
			if ( literal == 15 )
			{
				byte b;
				do { b = input[ip++]; literal += b; } while ( b == 255 );
			}
			input.Slice( ip, literal ).CopyTo( output[op..] );
			ip += literal;
			op += literal;

			if ( ip >= input.Length ) break; // last sequence has no match

			// Match
			int offset = input[ip] | (input[ip + 1] << 8);
			ip += 2;
			if ( offset == 0 || offset > op ) throw new FormatException( "lz4: bad match offset" );

			int length = token & 15;
			if ( length == 15 )
			{
				byte b;
				do { b = input[ip++]; length += b; } while ( b == 255 );
			}
			length += 4;

			int from = op - offset;
			if ( offset >= length )
			{
				output.Slice( from, length ).CopyTo( output[op..] );
				op += length;
			}
			else
			{
				// Overlapping copy: byte by byte.
				for ( int i = 0; i < length; i++ ) output[op++] = output[from++];
			}
		}

		return op;
	}
}
