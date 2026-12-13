using System.Buffers.Binary;
using System.Text;

namespace Dishonored.Formats;

/// <summary>Little-endian readers over a byte span, bounds-checked so a bad pointer throws a FormatException instead of corrupting state.</summary>
internal static class Bin
{
	public static uint U32( ReadOnlySpan<byte> d, int o )
	{
		if ( o < 0 || o + 4 > d.Length ) throw new FormatException( $"read u32 at {o} beyond {d.Length}" );
		return BinaryPrimitives.ReadUInt32LittleEndian( d[o..] );
	}

	public static int I32( ReadOnlySpan<byte> d, int o ) => unchecked((int)U32( d, o ));

	public static ushort U16( ReadOnlySpan<byte> d, int o )
	{
		if ( o < 0 || o + 2 > d.Length ) throw new FormatException( $"read u16 at {o} beyond {d.Length}" );
		return BinaryPrimitives.ReadUInt16LittleEndian( d[o..] );
	}

	public static ulong U64( ReadOnlySpan<byte> d, int o )
	{
		if ( o < 0 || o + 8 > d.Length ) throw new FormatException( $"read u64 at {o} beyond {d.Length}" );
		return BinaryPrimitives.ReadUInt64LittleEndian( d[o..] );
	}

	public static float F32( ReadOnlySpan<byte> d, int o )
	{
		if ( o < 0 || o + 4 > d.Length ) throw new FormatException( $"read f32 at {o} beyond {d.Length}" );
		return BinaryPrimitives.ReadSingleLittleEndian( d[o..] );
	}

	public static float Half( ReadOnlySpan<byte> d, int o ) => (float)BitConverter.UInt16BitsToHalf( U16( d, o ) );

	/// <summary>NUL-terminated ASCII string, at most <paramref name="max"/> bytes.</summary>
	public static string CString( ReadOnlySpan<byte> d, int o, int max = 256 )
	{
		if ( o < 0 || o >= d.Length ) throw new FormatException( $"read string at {o} beyond {d.Length}" );
		int end = o;
		int limit = Math.Min( d.Length, o + max );
		while ( end < limit && d[end] != 0 ) end++;
		return Encoding.ASCII.GetString( d[o..end] );
	}

	/// <summary>Fixed-size field that may or may not be NUL terminated.</summary>
	public static string Fixed( ReadOnlySpan<byte> d, int o, int size )
	{
		if ( o < 0 || o + size > d.Length ) throw new FormatException( $"read fixed string at {o} beyond {d.Length}" );
		var s = d.Slice( o, size );
		int n = s.IndexOf( (byte)0 );
		return Encoding.ASCII.GetString( n < 0 ? s : s[..n] );
	}
}

/// <summary>
/// Bob Jenkins' one-at-a-time hash over the lower-cased name: how GTA IV refers to models, textures and shader
/// parameters by number (placement records carry the model name's hash, not the name).
/// </summary>
internal static class JenkinsHash
{
	public static uint OfLower( string s )
	{
		uint h = 0;
		foreach ( var ch in s )
		{
			var c = ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch;
			h += (byte)c;
			h += h << 10;
			h ^= h >> 6;
		}
		h += h << 3;
		h ^= h >> 11;
		h += h << 15;
		return h;
	}

	/// <summary>Same hash with the case kept, for names that are hashed verbatim.</summary>
	public static uint Exact( string s )
	{
		uint h = 0;
		foreach ( var ch in s )
		{
			h += (byte)ch;
			h += h << 10;
			h ^= h >> 6;
		}
		h += h << 3;
		h ^= h >> 11;
		h += h << 15;
		return h;
	}
}
