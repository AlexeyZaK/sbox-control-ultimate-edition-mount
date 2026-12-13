using System.IO.Compression;
using System.Text;

namespace Dishonored.Formats;

/// <summary>A name-table entry reference: index into the names plus the numeric suffix ("Foo_3" is Foo with number 4).</summary>
public readonly record struct UName( int Index, int Number )
{
	public const int Size = 8;
}

public sealed class UImport
{
	public string ClassPackage = "";
	public string ClassName = "";
	public int OuterIndex;        // package index (negative = import, positive = export, 0 = none)
	public string ObjectName = "";
	public override string ToString() => $"{ClassName}'{ObjectName}'";
}

public sealed class UExport
{
	public int Index;             // 0-based position in the export table (package index = Index + 1)
	public int ClassIndex;
	public int SuperIndex;
	public int OuterIndex;
	public string ObjectName = "";
	public int ArchetypeIndex;
	public ulong ObjectFlags;
	public int SerialSize;
	public long SerialOffset;
	public uint ExportFlags;
	public string ClassName = "";  // resolved
	public bool HasStack => (ObjectFlags & 0x02000000UL) != 0;
	public override string ToString() => $"{ClassName}'{ObjectName}'";
}

/// <summary>One compressed chunk as listed in the summary: a span of the uncompressed file and where its compressed form lives.</summary>
public readonly record struct UCompressedChunk( long UncompressedOffset, int UncompressedSize, long CompressedOffset, int CompressedSize );

/// <summary>
/// An Unreal Engine 3 package (.upk / .umap / .u). Parses the summary, the name / import / export tables and
/// transparently inflates the compressed chunks (zlib or LZO, per the summary's compression flags) when an export's
/// bytes are requested. Written from the public UE3 package layout; the few version switches cover the 2009–2012
/// range of builds (Dishonored is file version 801, licensee 30).
/// </summary>
public sealed class UnrealPackage : IDisposable
{
	public const uint Tag = 0x9E2A83C1;
	public const int CompressionZlib = 1, CompressionLzo = 2, CompressionLzx = 4;

	public string Name { get; }
	public ushort Version { get; private set; }
	public ushort LicenseeVersion { get; private set; }
	public int HeaderSize { get; private set; }
	public string Folder { get; private set; } = "";
	public uint PackageFlags { get; private set; }
	public uint CompressionFlags { get; private set; }
	public uint EngineVersion { get; private set; }
	public uint CookerVersion { get; private set; }
	public long UncompressedLength { get; private set; }
	public bool FullyCompressed { get; private set; }
	public int ExportExtraBytes { get; private set; }   // licensee padding found per export-table entry (0 for stock UE3)

	public string[] Names = Array.Empty<string>();
	public UImport[] Imports = Array.Empty<UImport>();
	public UExport[] Exports = Array.Empty<UExport>();
	public UCompressedChunk[] Chunks = Array.Empty<UCompressedChunk>();

	int _nameOffset, _exportOffset, _importOffset, _dependsOffset;
	Stream _stream;
	readonly object _lock = new();
	readonly Dictionary<int, byte[]> _chunkCache = new();
	readonly LinkedList<int> _chunkOrder = new();
	const int ChunkCacheMax = 8;

	public UnrealPackage( string name, Stream stream )
	{
		Name = name;
		_stream = stream;
		Parse();
	}

	public void Dispose() { lock ( _lock ) _stream.Dispose(); }

	// ---- raw access (uncompressed address space) -------------------------------------------------------------

	byte[] ReadRaw( long offset, int size )
	{
		var buffer = new byte[size];
		lock ( _lock )
		{
			_stream.Position = offset;
			int total = 0;
			while ( total < size ) { int n = _stream.Read( buffer, total, size - total ); if ( n <= 0 ) break; total += n; }
			if ( total != size ) throw new EndOfStreamException( $"{Name}: wanted {size} bytes at {offset}, got {total} (file is {_stream.Length})" );
		}
		return buffer;
	}

	/// <summary>Bytes of the logical (uncompressed) file.</summary>
	public byte[] Read( long offset, int size )
	{
		if ( size < 0 ) throw new ArgumentOutOfRangeException( nameof( size ) );
		if ( Chunks.Length == 0 ) return ReadRaw( offset, size );
		if ( offset + size <= Chunks[0].UncompressedOffset ) return ReadRaw( offset, size );

		var result = new byte[size];
		long pos = offset;
		int written = 0;
		while ( written < size )
		{
			int ci = ChunkFor( pos );
			if ( ci < 0 )
			{
				// A gap between / before chunks: stored raw at the same offset (the summary itself).
				long gapEnd = Chunks.Where( c => c.UncompressedOffset > pos ).Select( c => c.UncompressedOffset ).DefaultIfEmpty( long.MaxValue ).Min();
				int n = (int)Math.Min( size - written, gapEnd - pos );
				if ( n <= 0 ) throw new InvalidDataException( $"{Name}: offset {pos} is not covered by any compressed chunk" );
				ReadRaw( pos, n ).CopyTo( result, written );
				pos += n; written += n;
				continue;
			}
			var chunk = Chunks[ci];
			var data = ChunkData( ci );
			int inChunk = (int)(pos - chunk.UncompressedOffset);
			int take = Math.Min( size - written, data.Length - inChunk );
			if ( take <= 0 ) throw new InvalidDataException( $"{Name}: chunk {ci} shorter than declared" );
			Buffer.BlockCopy( data, inChunk, result, written, take );
			pos += take; written += take;
		}
		return result;
	}

	int ChunkFor( long uncompressedOffset )
	{
		// Chunks are sorted by uncompressed offset.
		int lo = 0, hi = Chunks.Length - 1;
		while ( lo <= hi )
		{
			int mid = (lo + hi) / 2;
			var c = Chunks[mid];
			if ( uncompressedOffset < c.UncompressedOffset ) hi = mid - 1;
			else if ( uncompressedOffset >= c.UncompressedOffset + c.UncompressedSize ) lo = mid + 1;
			else return mid;
		}
		return -1;
	}

	byte[] ChunkData( int index )
	{
		lock ( _lock )
		{
			if ( _chunkCache.TryGetValue( index, out var cached ) ) return cached;
		}
		var chunk = Chunks[index];
		var compressed = ReadRaw( chunk.CompressedOffset, chunk.CompressedSize );
		var data = InflateChunk( compressed, CompressionFlags, chunk.UncompressedSize, $"{Name} chunk {index}" );
		lock ( _lock )
		{
			_chunkCache[index] = data;
			_chunkOrder.AddLast( index );
			while ( _chunkOrder.Count > ChunkCacheMax ) { _chunkCache.Remove( _chunkOrder.First.Value ); _chunkOrder.RemoveFirst(); }
		}
		return data;
	}

	/// <summary>
	/// Inflate a chunk that starts with an FCompressedChunkHeader (tag, block size, compressed size, uncompressed
	/// size) followed by per-block sizes and the block payloads. Returns exactly <paramref name="expectedSize"/> bytes
	/// when that is positive.
	/// </summary>
	public static byte[] InflateChunk( ReadOnlySpan<byte> src, uint flags, int expectedSize, string debugName )
	{
		if ( src.Length < 16 ) throw new InvalidDataException( $"{debugName}: compressed chunk too short" );
		uint tag = Bin.U32( src, 0 );
		if ( tag != Tag ) throw new InvalidDataException( $"{debugName}: bad chunk tag 0x{tag:X8}" );
		int blockSize = Bin.I32( src, 4 );
		int compressedTotal = Bin.I32( src, 8 );
		int uncompressedTotal = Bin.I32( src, 12 );
		if ( blockSize <= 0 || uncompressedTotal < 0 ) throw new InvalidDataException( $"{debugName}: bad chunk header" );
		int blocks = (int)(((long)uncompressedTotal + blockSize - 1) / blockSize);
		int p = 16;
		var sizes = new (int C, int U)[blocks];
		for ( int i = 0; i < blocks; i++ ) { sizes[i] = (Bin.I32( src, p ), Bin.I32( src, p + 4 )); p += 8; }

		var output = new byte[uncompressedTotal];
		int op = 0;
		for ( int i = 0; i < blocks; i++ )
		{
			var (c, u) = sizes[i];
			if ( c < 0 || p + c > src.Length ) throw new InvalidDataException( $"{debugName}: block {i} overruns the chunk" );
			var block = src.Slice( p, c );
			if ( c == u ) block.CopyTo( output.AsSpan( op ) );
			else InflateBlock( block, flags, output.AsSpan( op, u ), debugName );
			p += c; op += u;
		}
		if ( expectedSize > 0 && uncompressedTotal != expectedSize )
			throw new InvalidDataException( $"{debugName}: chunk inflated to {uncompressedTotal} bytes, summary says {expectedSize}" );
		return output;
	}

	static void InflateBlock( ReadOnlySpan<byte> block, uint flags, Span<byte> dst, string debugName )
	{
		// Trust the summary's flags, but fall back on sniffing: zlib streams start with 0x78.
		bool zlib = (flags & CompressionZlib) != 0 || ((flags & CompressionLzo) == 0 && block.Length > 2 && block[0] == 0x78);
		if ( zlib )
		{
			using var ms = new MemoryStream( block.ToArray() );
			using var z = new ZLibStream( ms, CompressionMode.Decompress );
			int total = 0;
			while ( total < dst.Length ) { int n = z.Read( dst[total..] ); if ( n <= 0 ) break; total += n; }
			if ( total != dst.Length ) throw new InvalidDataException( $"{debugName}: zlib block inflated to {total} of {dst.Length} bytes" );
			return;
		}
		if ( (flags & CompressionLzx) != 0 && (flags & CompressionLzo) == 0 ) throw new NotSupportedException( $"{debugName}: LZX compression (Xbox 360) is not supported" );
		Lzo.Decompress( block.ToArray(), dst.Length ).CopyTo( dst );
	}

	// ---- parsing --------------------------------------------------------------------------------------------

	void Parse()
	{
		var head = ReadRaw( 0, (int)Math.Min( _stream.Length, 4096 ) );
		if ( head.Length < 32 || Bin.U32( head, 0 ) != Tag ) throw new InvalidDataException( $"{Name}: not an Unreal package (tag 0x{(head.Length >= 4 ? Bin.U32( head, 0 ) : 0):X8})" );

		// A "fully compressed" file is one FCompressedChunkHeader stream wrapping the whole package: its second
		// dword is the block size (a power of two ≥ 64 KB) where a summary has version/licensee words.
		int second = Bin.I32( head, 4 );
		if ( second >= 0x1000 && (second & (second - 1)) == 0 && Bin.I32( head, 8 ) > 0 && Bin.I32( head, 8 ) <= _stream.Length )
		{
			FullyCompressed = true;
			var all = ReadRaw( 0, (int)_stream.Length );
			var inflated = InflateChunk( all, 0, 0, Name );
			lock ( _lock ) { _stream.Dispose(); _stream = new MemoryStream( inflated, false ); }
			head = ReadRaw( 0, Math.Min( inflated.Length, 4096 ) );
		}

		int p = 4;
		Version = Bin.U16( head, p ); LicenseeVersion = Bin.U16( head, p + 2 ); p += 4;
		if ( Version < 500 || Version > 900 ) throw new InvalidDataException( $"{Name}: package version {Version}/{LicenseeVersion} is outside the UE3 range this reader knows" );
		HeaderSize = Bin.I32( head, p ); p += 4;
		Folder = ReadFString( head, ref p );
		PackageFlags = Bin.U32( head, p ); p += 4;
		int nameCount = Bin.I32( head, p ); _nameOffset = Bin.I32( head, p + 4 ); p += 8;
		int exportCount = Bin.I32( head, p ); _exportOffset = Bin.I32( head, p + 4 ); p += 8;
		int importCount = Bin.I32( head, p ); _importOffset = Bin.I32( head, p + 4 ); p += 8;
		_dependsOffset = Bin.I32( head, p ); p += 4;
		if ( Version >= 623 ) p += 12;  // ImportExportGuidsOffset, ImportGuidsCount, ExportGuidsCount
		if ( Version >= 584 ) p += 4;   // ThumbnailTableOffset
		p += 16;                        // Guid
		int generations = Bin.I32( head, p ); p += 4;
		if ( generations < 0 || generations > 64 ) throw new InvalidDataException( $"{Name}: {generations} generations - summary layout mismatch" );
		p += generations * 12;
		EngineVersion = Bin.U32( head, p ); p += 4;
		CookerVersion = Bin.U32( head, p ); p += 4;
		CompressionFlags = Bin.U32( head, p ); p += 4;
		int chunkCount = Bin.I32( head, p ); p += 4;
		if ( chunkCount < 0 || chunkCount > 100000 ) throw new InvalidDataException( $"{Name}: {chunkCount} compressed chunks - summary layout mismatch" );
		if ( chunkCount * 16 + p > head.Length ) head = ReadRaw( 0, (int)Math.Min( _stream.Length, chunkCount * 16 + p + 64 ) );
		var chunks = new UCompressedChunk[chunkCount];
		for ( int i = 0; i < chunkCount; i++ )
		{
			chunks[i] = new UCompressedChunk( Bin.U32( head, p ), Bin.I32( head, p + 4 ), Bin.U32( head, p + 8 ), Bin.I32( head, p + 12 ) );
			p += 16;
		}
		Chunks = chunks.OrderBy( c => c.UncompressedOffset ).ToArray();
		UncompressedLength = Chunks.Length > 0 ? Chunks[^1].UncompressedOffset + Chunks[^1].UncompressedSize : _stream.Length;

		if ( nameCount < 0 || nameCount > 5_000_000 || exportCount < 0 || exportCount > 5_000_000 || importCount < 0 || importCount > 5_000_000 )
			throw new InvalidDataException( $"{Name}: implausible table sizes (names {nameCount}, exports {exportCount}, imports {importCount})" );

		ParseNames( nameCount );
		ParseImports( importCount );
		ParseExports( exportCount );
	}

	static string ReadFString( ReadOnlySpan<byte> d, ref int p )
	{
		int len = Bin.I32( d, p ); p += 4;
		if ( len == 0 ) return "";
		if ( len > 0 )
		{
			if ( len > 100000 || p + len > d.Length ) throw new FormatException( $"string of {len} bytes at {p - 4}" );
			var s = Encoding.Latin1.GetString( d.Slice( p, len - 1 ) );
			p += len;
			return s;
		}
		int chars = -len;
		if ( chars > 100000 || p + chars * 2 > d.Length ) throw new FormatException( $"wide string of {chars} chars at {p - 4}" );
		var w = Encoding.Unicode.GetString( d.Slice( p, (chars - 1) * 2 ) );
		p += chars * 2;
		return w;
	}

	void ParseNames( int count )
	{
		Names = new string[count];
		if ( count == 0 ) return;
		// Names are variable length; read a generous window and grow if needed.
		int window = Math.Min( (int)Math.Min( UncompressedLength - _nameOffset, int.MaxValue ), Math.Max( 64 * 1024, count * 48 ) );
		var d = Read( _nameOffset, window );
		int p = 0;
		for ( int i = 0; i < count; i++ )
		{
			if ( p + 12 > d.Length )
			{
				window = Math.Min( (int)Math.Min( UncompressedLength - _nameOffset, int.MaxValue ), window * 2 + 65536 );
				d = Read( _nameOffset, window );
			}
			Names[i] = ReadFString( d, ref p );
			p += 8; // name flags
		}
	}

	void ParseImports( int count )
	{
		Imports = new UImport[count];
		if ( count == 0 ) return;
		var d = Read( _importOffset, count * 28 );
		for ( int i = 0; i < count; i++ )
		{
			int p = i * 28;
			Imports[i] = new UImport
			{
				ClassPackage = NameAt( d, p ),
				ClassName = NameAt( d, p + 8 ),
				OuterIndex = Bin.I32( d, p + 16 ),
				ObjectName = NameAt( d, p + 20 ),
			};
		}
	}

	string NameAt( ReadOnlySpan<byte> d, int p )
	{
		int index = Bin.I32( d, p ); int number = Bin.I32( d, p + 4 );
		if ( index < 0 || index >= Names.Length ) throw new InvalidDataException( $"{Name}: name index {index} out of range (table has {Names.Length})" );
		return number > 0 ? $"{Names[index]}_{number - 1}" : Names[index];
	}

	bool ValidName( ReadOnlySpan<byte> d, int p ) => p + 8 <= d.Length && (uint)Bin.I32( d, p ) < (uint)Names.Length && Bin.I32( d, p + 4 ) >= 0 && Bin.I32( d, p + 4 ) < 1_000_000;
	bool ValidPackageIndex( int i ) => i >= -Imports.Length && i <= Exports.Length;

	void ParseExports( int count )
	{
		Exports = new UExport[count];
		if ( count == 0 ) return;
		// Read the whole remainder up to a sane cap: the depends offset is not trusted for the window (some DLC packages
		// carry a stale one), the window just grows when a parse runs off its end.
		long available = UncompressedLength - _exportOffset;
		int size = (int)Math.Min( available, Math.Min( (long)count * 120 + 4096, 64L * 1024 * 1024 ) );
		var d = Read( _exportOffset, size );

		// Stock layout plus an unknown per-entry licensee extension; pick the extension that makes every entry valid
		// (and, when the summary gives a plausible depends offset, ends the table exactly there).
		int[] extras = { 0, 4, 8, 12, 16, 20, 24, 28, 32 };
		string lastError = null;
		(int Extra, UExport[] List)? firstValid = null;
		bool dependsPlausible = _dependsOffset > _exportOffset && _dependsOffset <= UncompressedLength && _dependsOffset - _exportOffset >= (long)count * 68;
		for ( int attempt = 0; attempt < extras.Length; attempt++ )
		{
			int extra = extras[attempt];
			try
			{
				int p = 0;
				var list = new UExport[count];
				for ( int i = 0; i < count; i++ )
				{
					if ( p + 68 + extra > d.Length && (long)d.Length < available )
					{
						size = (int)Math.Min( available, (long)d.Length * 2 + 65536 );
						d = Read( _exportOffset, size );
					}
					var e = new UExport { Index = i };
					if ( p + 68 + extra > d.Length ) throw new InvalidDataException( $"export {i}: table runs past the end of the file" );
					e.ClassIndex = Bin.I32( d, p ); e.SuperIndex = Bin.I32( d, p + 4 ); e.OuterIndex = Bin.I32( d, p + 8 ); p += 12;
					if ( !ValidName( d, p ) )
					{
						int from = Math.Max( 0, p - 12 - 80 ), len = Math.Min( 80 + 100, d.Length - from );
						throw new InvalidDataException( $"export {i}: bad name index {Bin.I32( d, p )}/{Bin.I32( d, p + 4 )} at table offset {p - 12} (exports at {_exportOffset}, {count} entries, depends at {_dependsOffset}, {Names.Length} names, file {UncompressedLength}; bytes from entry-80: {Convert.ToHexString( d, from, len )})" );
					}
					e.ObjectName = NameAt( d, p ); p += 8;
					e.ArchetypeIndex = Bin.I32( d, p ); p += 4;
					e.ObjectFlags = Bin.U64( d, p ); p += 8;
					e.SerialSize = Bin.I32( d, p ); e.SerialOffset = Bin.U32( d, p + 4 ); p += 8;
					e.ExportFlags = Bin.U32( d, p ); p += 4;
					int netObjects = Bin.I32( d, p ); p += 4;
					if ( netObjects < 0 || netObjects > 1_000_000 ) throw new InvalidDataException( $"export {i}: {netObjects} net objects" );
					p += netObjects * 4;
					p += 16; // package guid
					p += 4;  // package flags
					p += extra;
					if ( e.SerialSize < 0 || e.SerialOffset + e.SerialSize > UncompressedLength ) throw new InvalidDataException( $"export {i}: data {e.SerialOffset}+{e.SerialSize} beyond the file ({UncompressedLength})" );
					if ( !ValidPackageIndex( e.ClassIndex ) || !ValidPackageIndex( e.OuterIndex ) || !ValidPackageIndex( e.SuperIndex ) || (count - i) > 0 && Math.Abs( e.ClassIndex ) > Imports.Length + count ) throw new InvalidDataException( $"export {i}: bad class/outer index" );
					list[i] = e;
				}
				firstValid ??= (extra, list);
				if ( dependsPlausible && _exportOffset + p != _dependsOffset ) throw new InvalidDataException( $"table ends at {_exportOffset + p}, depends table starts at {_dependsOffset}" );
				Exports = list;
				ExportExtraBytes = extra;
				foreach ( var e in Exports ) e.ClassName = ObjectName( e.ClassIndex ) ?? "Class";
				return;
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or FormatException )
			{
				lastError ??= ex.Message;
			}
		}
		if ( firstValid is not null )
		{
			// Every entry parsed but the table did not end at the depends offset: the offset is the suspect, not the entries.
			Exports = firstValid.Value.List;
			ExportExtraBytes = firstValid.Value.Extra;
			foreach ( var e in Exports ) e.ClassName = ObjectName( e.ClassIndex ) ?? "Class";
			return;
		}
		throw new InvalidDataException( $"{Name}: export table does not match the UE3 layout with any padding tried ({lastError})" );
	}

	// ---- object graph ---------------------------------------------------------------------------------------

	public UExport Export( int packageIndex ) => packageIndex > 0 && packageIndex <= Exports.Length ? Exports[packageIndex - 1] : null;
	public UImport Import( int packageIndex ) => packageIndex < 0 && -packageIndex <= Imports.Length ? Imports[-packageIndex - 1] : null;

	public string ObjectName( int packageIndex )
	{
		if ( packageIndex > 0 ) return Export( packageIndex )?.ObjectName;
		if ( packageIndex < 0 ) return Import( packageIndex )?.ObjectName;
		return null;
	}

	public string ClassOf( int packageIndex )
	{
		if ( packageIndex > 0 ) return Export( packageIndex )?.ClassName;
		if ( packageIndex < 0 ) return Import( packageIndex )?.ClassName;
		return null;
	}

	public int OuterOf( int packageIndex )
	{
		if ( packageIndex > 0 ) return Export( packageIndex )?.OuterIndex ?? 0;
		if ( packageIndex < 0 ) return Import( packageIndex )?.OuterIndex ?? 0;
		return 0;
	}

	/// <summary>Dotted path from the outermost object, e.g. "Pub_Geo.Meshes.SM_Barrel".</summary>
	public string FullName( int packageIndex )
	{
		var parts = new List<string>();
		int guard = 0;
		for ( int i = packageIndex; i != 0 && guard++ < 32; i = OuterOf( i ) ) parts.Add( ObjectName( i ) ?? "?" );
		parts.Reverse();
		return string.Join( ".", parts );
	}

	/// <summary>The root package an import comes from (the outermost outer's name), or null for exports.</summary>
	public string ImportPackage( int packageIndex )
	{
		if ( packageIndex >= 0 ) return null;
		int i = packageIndex, guard = 0;
		while ( guard++ < 32 )
		{
			int outer = OuterOf( i );
			if ( outer == 0 ) break;
			i = outer;
		}
		return ObjectName( i );
	}

	public byte[] ExportData( UExport e ) => Read( e.SerialOffset, e.SerialSize );

	public IEnumerable<UExport> ExportsOfClass( string className ) => Exports.Where( e => string.Equals( e.ClassName, className, StringComparison.OrdinalIgnoreCase ) );

	public override string ToString() => $"{Name} v{Version}/{LicenseeVersion}: {Names.Length} names, {Imports.Length} imports, {Exports.Length} exports, {Chunks.Length} chunks (flags {CompressionFlags})";
}
