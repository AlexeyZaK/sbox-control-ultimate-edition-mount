using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Control.Formats;

/// <summary>
/// Remedy world-cell container, the format Alan Wake uses for <c>HD012_032.bin</c> / <c>LD012_032.bin</c> /
/// <c>global.bin</c> (K3rhos/alan_wake, <c>AwCellFile</c>) and that Control's executable still names
/// (<c>%sHD%03d_%03d.bin</c>, <c>%sLD%03d_%03d.bin</c>, <c>%sEP%03d_%03d.bin</c>, <c>cid_*.bin</c>):
///
/// <code>
///   u32 count
///   count × { u32 nameLength; char name[nameLength]; u32 size }
///   one compressed stream holding every blob back to back (zlib in Alan Wake)
/// </code>
///
/// Control is newer, so the payload compression is sniffed: zlib (0x78 header) → raw deflate; LZ4 block (what its
/// Pack2 archives use); or stored uncompressed when the remaining bytes match the blob total exactly.
/// </summary>
public sealed class CellContainer
{
	public readonly record struct Blob( string Name, int Offset, int Size );

	public List<Blob> Blobs { get; } = new();
	public byte[] Data { get; private set; } = Array.Empty<byte>();
	public string Compression { get; private set; } = "";

	public ReadOnlySpan<byte> Get( Blob b ) => Data.AsSpan( b.Offset, b.Size );

	public bool TryGet( string name, out ReadOnlySpan<byte> bytes )
	{
		foreach ( var b in Blobs )
			if ( string.Equals( b.Name, name, StringComparison.OrdinalIgnoreCase ) ) { bytes = Get( b ); return true; }
		bytes = default;
		return false;
	}

	/// <summary>Cheap structural check so we don't try to parse random .bin files as containers.</summary>
	public static bool LooksLike( ReadOnlySpan<byte> data )
	{
		if ( data.Length < 12 ) return false;
		int count = BinaryPrimitives.ReadInt32LittleEndian( data );
		if ( count <= 0 || count > 4096 ) return false;
		int pos = 4;
		for ( int i = 0; i < Math.Min( count, 3 ); i++ )
		{
			if ( pos + 4 > data.Length ) return false;
			int len = BinaryPrimitives.ReadInt32LittleEndian( data[pos..] ); pos += 4;
			if ( len <= 0 || len > 260 || pos + len + 4 > data.Length ) return false;
			for ( int k = 0; k < len; k++ ) { byte c = data[pos + k]; if ( c < 0x20 || c > 0x7E ) return false; }
			pos += len;
			int size = BinaryPrimitives.ReadInt32LittleEndian( data[pos..] ); pos += 4;
			if ( size < 0 ) return false;
		}
		return true;
	}

	public static CellContainer Parse( ReadOnlySpan<byte> data )
	{
		var c = new CellContainer();
		int pos = 0;
		int count = BinaryPrimitives.ReadInt32LittleEndian( data ); pos += 4;
		if ( count < 0 || count > 1 << 20 ) throw new FormatException( $"cell container: implausible blob count {count}" );

		var names = new List<(string Name, int Size)>( count );
		long total = 0;
		for ( int i = 0; i < count; i++ )
		{
			int len = BinaryPrimitives.ReadInt32LittleEndian( data[pos..] ); pos += 4;
			if ( len < 0 || len > 4096 || pos + len + 4 > data.Length ) throw new FormatException( $"cell container: bad name length {len} at {pos}" );
			var name = Encoding.Latin1.GetString( data.Slice( pos, len ) ); pos += len;
			int size = BinaryPrimitives.ReadInt32LittleEndian( data[pos..] ); pos += 4;
			if ( size < 0 ) throw new FormatException( $"cell container: negative size for {name}" );
			names.Add( (name, size) );
			total += size;
		}
		if ( total > int.MaxValue ) throw new FormatException( "cell container: payload over 2 GB" );

		var payload = data[pos..];
		c.Data = Decompress( payload, (int)total, out var how );
		c.Compression = how;

		int offset = 0;
		foreach ( var (name, size) in names )
		{
			c.Blobs.Add( new Blob( name, offset, size ) );
			offset += size;
		}
		return c;
	}

	static byte[] Decompress( ReadOnlySpan<byte> payload, int total, out string how )
	{
		if ( total == 0 ) { how = "empty"; return Array.Empty<byte>(); }

		if ( payload.Length == total ) { how = "stored"; return payload.ToArray(); }

		// zlib: CMF 0x78, FLG such that (CMF*256+FLG) % 31 == 0. Skip the 2 byte header and inflate the raw deflate stream.
		if ( payload.Length > 6 && payload[0] == 0x78 && ((payload[0] << 8) | payload[1]) % 31 == 0 )
		{
			var output = new byte[total];
			using var input = new MemoryStream( payload[2..].ToArray(), false );
			using var inflate = new DeflateStream( input, CompressionMode.Decompress );
			int read = 0;
			while ( read < total )
			{
				int n = inflate.Read( output, read, total - read );
				if ( n <= 0 ) break;
				read += n;
			}
			if ( read != total ) throw new FormatException( $"cell container: zlib stream gave {read} of {total} bytes" );
			how = "zlib";
			return output;
		}

		// LZ4 frame (magic 0x184D2204): skip the frame descriptor and decode the single block case.
		if ( payload.Length > 11 && BinaryPrimitives.ReadUInt32LittleEndian( payload ) == 0x184D2204 )
		{
			var output = new byte[total];
			int p = 4;
			byte flg = payload[p]; p += 2;                       // FLG, BD
			bool contentSize = (flg & 0x08) != 0;
			if ( contentSize ) p += 8;
			if ( (flg & 0x01) != 0 ) p += 4;                      // dictionary id
			p += 1;                                               // header checksum
			int written = 0;
			while ( p + 4 <= payload.Length )
			{
				uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian( payload[p..] ); p += 4;
				if ( blockSize == 0 ) break;
				bool uncompressed = (blockSize & 0x80000000) != 0;
				int size = (int)(blockSize & 0x7FFFFFFF);
				if ( p + size > payload.Length ) throw new FormatException( "cell container: truncated LZ4 frame" );
				if ( uncompressed ) { payload.Slice( p, size ).CopyTo( output.AsSpan( written ) ); written += size; }
				else written += Lz4.DecompressBlock( payload.Slice( p, size ), output.AsSpan( written ) );
				p += size;
				if ( (flg & 0x10) != 0 ) p += 4;                  // block checksum
			}
			if ( written != total ) throw new FormatException( $"cell container: LZ4 frame gave {written} of {total} bytes" );
			how = "lz4-frame";
			return output;
		}

		// Raw LZ4 block, as in Pack2 chunks.
		try
		{
			var output = new byte[total];
			int n = Lz4.DecompressBlock( payload, output );
			if ( n == total ) { how = "lz4-block"; return output; }
		}
		catch ( Exception ) { }

		if ( payload.Length > 4 && BinaryPrimitives.ReadUInt32LittleEndian( payload ) == 0xFD2FB528 )
			throw new NotSupportedException( "cell container: payload is zstd compressed (no decoder yet)" );

		throw new FormatException( $"cell container: unrecognised payload compression (first bytes {Convert.ToHexString( payload[..Math.Min( 8, payload.Length )] )}, {payload.Length} bytes for {total} expected)" );
	}
}
