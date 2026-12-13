using System.IO.Compression;

namespace Gta4.Formats;

/// <summary>
/// A RAGE resource file (version 5, as GTA IV PC uses): 12-byte header - magic "RSC\x05", the object version, a flags
/// word that encodes the sizes of the two memory segments - followed by one zlib stream holding the system ("CPU")
/// segment and then the graphics ("GPU") segment. Pointers inside the object are serialised as
/// <c>0x5XXXXXXX</c> (system) or <c>0x6XXXXXXX</c> (graphics) offsets.
/// </summary>
public sealed class RscFile
{
	public const uint Magic = 0x05435352; // "RSC" 0x05

	public uint Version { get; private set; }
	public uint Flags { get; private set; }
	public byte[] System { get; private set; } = Array.Empty<byte>();
	public byte[] Graphics { get; private set; } = Array.Empty<byte>();

	public static bool LooksLike( ReadOnlySpan<byte> bytes ) => bytes.Length >= 12 && Bin.U32( bytes, 0 ) == Magic;

	public static int SystemSize( uint flags ) => (int)((flags & 0x7FF) << (int)(((flags >> 11) & 0xF) + 8));
	public static int GraphicsSize( uint flags ) => (int)(((flags >> 15) & 0x7FF) << (int)(((flags >> 26) & 0xF) + 8));

	/// <summary>Inflate the whole resource, or only its system segment when <paramref name="systemOnly"/> (enough to read names and headers).</summary>
	public static RscFile Parse( byte[] bytes, bool systemOnly = false )
	{
		if ( !LooksLike( bytes ) ) throw new InvalidDataException( $"not a RAGE resource (magic 0x{(bytes.Length >= 4 ? Bin.U32( bytes, 0 ) : 0):X8})" );
		var rsc = new RscFile { Version = Bin.U32( bytes, 4 ), Flags = Bin.U32( bytes, 8 ) };
		int sys = SystemSize( rsc.Flags ), gpu = GraphicsSize( rsc.Flags );
		if ( sys < 0 || sys > 256 << 20 || gpu < 0 || gpu > 1024 << 20 ) throw new InvalidDataException( $"implausible segment sizes {sys}/{gpu}" );

		using var input = new MemoryStream( bytes, 12, bytes.Length - 12, false );
		using var inflate = new ZLibStream( input, CompressionMode.Decompress );

		rsc.System = ReadUpTo( inflate, sys );
		if ( !systemOnly && gpu > 0 ) rsc.Graphics = ReadUpTo( inflate, gpu );
		return rsc;
	}

	static byte[] ReadUpTo( Stream s, int count )
	{
		var buffer = new byte[count];
		int total = 0;
		try
		{
			while ( total < count )
			{
				int n = s.Read( buffer, total, count - total );
				if ( n <= 0 ) break;
				total += n;
			}
		}
		catch ( InvalidDataException ) when ( total > 0 ) { } // truncated input (system-only reads): keep what inflated
		// Segments are padded to their page size; a stream that ends early is still usable.
		return buffer;
	}

	/// <summary>Resolve a serialised pointer to (segment, offset). Zero is a null pointer.</summary>
	public static bool TryPointer( uint p, out bool graphics, out int offset )
	{
		graphics = false; offset = 0;
		if ( p == 0 ) return false;
		uint seg = p >> 28;
		if ( seg != 5 && seg != 6 ) return false;
		graphics = seg == 6;
		offset = (int)(p & 0x0FFFFFFF);
		return true;
	}

	/// <summary>System-segment offset of a pointer field read at <paramref name="at"/>; -1 for null, throws for a graphics pointer.</summary>
	public int Sys( int at )
	{
		uint p = Bin.U32( System, at );
		if ( !TryPointer( p, out var gpu, out var offset ) ) return -1;
		if ( gpu ) throw new FormatException( $"pointer at 0x{at:X} points into the graphics segment (0x{p:X8})" );
		if ( offset >= System.Length ) throw new FormatException( $"pointer at 0x{at:X} beyond the system segment (0x{p:X8})" );
		return offset;
	}

	/// <summary>Graphics-segment offset of a pointer field read at <paramref name="at"/>; -1 for null.</summary>
	public int Gpu( int at )
	{
		uint p = Bin.U32( System, at );
		if ( !TryPointer( p, out var gpu, out var offset ) ) return -1;
		if ( !gpu ) throw new FormatException( $"pointer at 0x{at:X} points into the system segment (0x{p:X8})" );
		return offset;
	}

	/// <summary>A pointer collection: pointer to an array of pointers + count. Returns the system offsets of the elements.</summary>
	public int[] PointerCollection( int at )
	{
		int array = Sys( at );
		int count = Bin.U16( System, at + 4 );
		if ( array < 0 || count == 0 ) return Array.Empty<int>();
		var result = new int[count];
		for ( int i = 0; i < count; i++ ) result[i] = Sys( array + i * 4 );
		return result;
	}

	/// <summary>A simple collection: pointer to inline data + count. Returns (offset, count).</summary>
	public (int Offset, int Count) SimpleCollection( int at )
	{
		int data = Sys( at );
		int count = Bin.U16( System, at + 4 );
		return (data, data < 0 ? 0 : count);
	}

	public string String( int pointerAt )
	{
		int o = Sys( pointerAt );
		return o < 0 ? null : Bin.CString( System, o );
	}
}
