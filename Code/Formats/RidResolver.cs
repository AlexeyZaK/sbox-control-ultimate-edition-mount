using System.Buffers.Binary;
using System.Text;

namespace Control.Formats;

/// <summary>
/// Works out how <c>r::ResourceID</c> values map to package paths. Given the set of ids referenced by a level and the
/// package file list, every path is hashed under a matrix of spellings (separator, prefix, extension, case, encoding)
/// × hash algorithms (FNV-1a/1 64, CRC-64 variants, xxHash64, MurmurHash64A, CRC-32 pairs); any spelling/algorithm
/// whose hashes hit the id set is a candidate, and the hits themselves become the resolution table. Membership is
/// tested against the id set, so no big dictionary of candidate hashes is needed: ~20 M hashes, a few seconds.
/// </summary>
public sealed class RidResolver
{
	public readonly Dictionary<ulong, string> Resolved = new();
	public readonly Dictionary<string, int> HitsByVariant = new( StringComparer.Ordinal );

	static readonly string[] MeshExtensions = { ".binfbx", "", ".fbx", ".binmsh", ".msh", ".mesh", ".rmdl" };

	public delegate ulong Hash64( ReadOnlySpan<byte> data );

	public static readonly (string Name, Hash64 Fn)[] Algorithms =
	{
		("fnv1a64", Hashes.Fnv1a64),
		("fnv1_64", Hashes.Fnv1_64),
		("crc64-ecma", d => Hashes.Crc64( d, Hashes.Crc64EcmaReflected, ulong.MaxValue, ulong.MaxValue )),
		("crc64-ecma-0", d => Hashes.Crc64( d, Hashes.Crc64EcmaReflected, 0, 0 )),
		("crc64-xz-noxor", d => Hashes.Crc64( d, Hashes.Crc64EcmaReflected, ulong.MaxValue, 0 )),
		("crc64-iso", d => Hashes.Crc64( d, Hashes.Crc64IsoReflected, 0, 0 )),
		("crc64-iso-ff", d => Hashes.Crc64( d, Hashes.Crc64IsoReflected, ulong.MaxValue, ulong.MaxValue )),
		("crc64-jones", d => Hashes.Crc64( d, Hashes.Crc64JonesReflected, 0, 0 )),
		("crc64-jones-ff", d => Hashes.Crc64( d, Hashes.Crc64JonesReflected, ulong.MaxValue, ulong.MaxValue )),
		("crc64-ecma-normal", d => Hashes.Crc64Normal( d, 0x42F0E1EBA9EA3693, 0, 0 )),
		("crc64-ecma-normal-ff", d => Hashes.Crc64Normal( d, 0x42F0E1EBA9EA3693, ulong.MaxValue, ulong.MaxValue )),
		("xxh64", d => Hashes.XxHash64( d, 0 )),
		("murmur64a", d => Hashes.Murmur64A( d, 0 )),
		("crc32|crc32", d => ((ulong)Crc32.Compute( d ) << 32) | Crc32.Compute( d )),
		("fnv1a32|crc32", d => ((ulong)Hashes.Fnv1a32( d ) << 32) | Crc32.Compute( d )),
		("crc32|fnv1a32", d => ((ulong)Crc32.Compute( d ) << 32) | Hashes.Fnv1a32( d )),
		("crc32-ext32", d => (ulong)Crc32.Compute( d )),
		("fnv1a32-ext32", d => (ulong)Hashes.Fnv1a32( d )),
	};

	/// <summary>Spellings of one package path; <paramref name="full"/> adds extension/case/UTF-16 variants (meshes).</summary>
	public static IEnumerable<(string Tag, byte[] Bytes)> Spellings( string path, bool full )
	{
		var fwd = path.Replace( '\\', '/' ).TrimStart( '/' ).ToLowerInvariant();
		string noData = fwd.StartsWith( "data/" ) ? fwd[5..] : fwd.StartsWith( "data_pc/" ) ? fwd[8..] : fwd;
		var prefixes = new (string Tag, string Value)[] { ("asis", fwd), ("nodata", noData), ("runtimedata", "runtimedata/" + noData), ("sourcedata", "sourcedata/" + noData), ("sourcedata+data", "sourcedata/" + fwd) };
		var exts = full ? MeshExtensions : new[] { System.IO.Path.GetExtension( fwd ) };
		foreach ( var (ptag, p) in prefixes )
		{
			foreach ( var ext in exts )
			{
				var withExt = ext == System.IO.Path.GetExtension( p ) ? p : System.IO.Path.ChangeExtension( p, ext.Length == 0 ? null : ext );
				if ( withExt.EndsWith( "." ) ) withExt = withExt[..^1];
				foreach ( var sep in new[] { '/', '\\' } )
				{
					var s = sep == '/' ? withExt : withExt.Replace( '/', '\\' );
					var etag = full ? $"{ptag}{sep}{(ext.Length == 0 ? "noext" : ext)}" : $"{ptag}{sep}";
					yield return ($"{etag}", Encoding.ASCII.GetBytes( s ));
					if ( !full ) continue;
					yield return ($"{etag} nul", Encoding.ASCII.GetBytes( s + "\0" ));
					// Northlight's own case folding (Kwizatz/control-modding: FNV-1a over `c | 0x20`), which is NOT ToLower for '\\' and '_'.
					yield return ($"{etag} or20", Fold( s, 0x20 ));
					yield return ($"{etag} or20 nul", Fold( s + "\0", 0x20 ));
					yield return ($"{etag} or40", Fold( s, 0x40 ));
					yield return ($"{etag} or60", Fold( s, 0x60 ));
					yield return ($"{etag} upper", Encoding.ASCII.GetBytes( s.ToUpperInvariant() ));
					yield return ($"{etag} utf16", Encoding.Unicode.GetBytes( s ));
				}
			}
		}
		if ( full )
		{
			var file = System.IO.Path.GetFileName( fwd );
			yield return ("filename", Encoding.ASCII.GetBytes( file ));
			yield return ("stem", Encoding.ASCII.GetBytes( System.IO.Path.GetFileNameWithoutExtension( fwd ) ));
		}
	}

	/// <summary>Bytes of <paramref name="s"/> with <paramref name="mask"/> OR'd into every character (engine case folding).</summary>
	public static byte[] Fold( string s, byte mask )
	{
		var b = Encoding.ASCII.GetBytes( s );
		for ( int i = 0; i < b.Length; i++ ) if ( b[i] != 0 ) b[i] |= mask;
		return b;
	}

	/// <summary>Hash <paramref name="paths"/> every way and keep the hits. Mesh-like paths get the full spelling matrix.</summary>
	public void Probe( HashSet<ulong> ids, IEnumerable<string> paths, Func<string, bool> isMesh )
	{
		foreach ( var path in paths )
		{
			bool full = isMesh( path );
			foreach ( var (tag, bytes) in Spellings( path, full ) )
			{
				foreach ( var (name, fn) in Algorithms )
				{
					ulong h;
					try { h = fn( bytes ); } catch ( Exception ) { continue; }
					if ( h == 0 || !ids.Contains( h ) ) continue;
					var key = $"{name} {tag}";
					HitsByVariant[key] = HitsByVariant.GetValueOrDefault( key ) + 1;
					Resolved.TryAdd( h, path );
				}
			}
		}
	}

	public string Report( int top = 8 ) => HitsByVariant.Count == 0 ? "no hash variant hits" : string.Join( ", ", HitsByVariant.OrderByDescending( kv => kv.Value ).Take( top ).Select( kv => $"{kv.Key}×{kv.Value}" ) );
}

/// <summary>
/// Looks for an explicit id → path table in a blob (e.g. <c>dp_task.bin</c>): every length-prefixed or NUL-terminated
/// ASCII string with a file extension is checked for a u64 from the id set right before or after it.
/// </summary>
public static class RidTableSniffer
{
	public static int Sniff( ReadOnlySpan<byte> data, HashSet<ulong> ids, Dictionary<ulong, string> resolved, Dictionary<string, int> hitsByLayout, List<string> samples )
	{
		int found = 0;
		foreach ( var s in StringScanner.Scan( data, 6 ) )
		{
			if ( s.Value.IndexOf( '.' ) < 0 || s.Value.Length > 260 ) continue;
			if ( samples.Count < 12 ) samples.Add( s.Value );
			int start = s.LengthPrefixed ? s.Offset + 4 : s.Offset, end = start + s.Value.Length;
			foreach ( var (layout, at) in new[] { ("u64 before lp", start - 12), ("u64 before", start - 8), ("u64 before lp+4", start - 16), ("u64 after", end), ("u64 after nul", end + 1), ("u64 after +4", end + 4) } )
			{
				if ( at < 0 || at + 8 > data.Length ) continue;
				ulong v = BinaryPrimitives.ReadUInt64LittleEndian( data[at..] );
				if ( v == 0 || !ids.Contains( v ) ) continue;
				hitsByLayout[layout] = hitsByLayout.GetValueOrDefault( layout ) + 1;
				if ( resolved.TryAdd( v, s.Value ) ) found++;
			}
		}
		return found;
	}
}

public static class Hashes
{
	public static ulong Fnv1a64( ReadOnlySpan<byte> d ) { ulong h = 0xCBF29CE484222325; foreach ( var b in d ) h = (h ^ b) * 0x100000001B3; return h; }
	public static ulong Fnv1_64( ReadOnlySpan<byte> d ) { ulong h = 0xCBF29CE484222325; foreach ( var b in d ) h = (h * 0x100000001B3) ^ b; return h; }
	public static uint Fnv1a32( ReadOnlySpan<byte> d ) { uint h = 0x811C9DC5; foreach ( var b in d ) h = (h ^ b) * 0x01000193; return h; }

	public const ulong Crc64EcmaReflected = 0xC96C5795D7870F42, Crc64IsoReflected = 0xD800000000000000, Crc64JonesReflected = 0x95AC9329AC4BC9B5;
	static readonly Dictionary<ulong, ulong[]> _tables = new();

	static ulong[] Table( ulong poly )
	{
		lock ( _tables )
		{
			if ( _tables.TryGetValue( poly, out var t ) ) return t;
			t = new ulong[256];
			for ( int i = 0; i < 256; i++ )
			{
				ulong c = (ulong)i;
				for ( int k = 0; k < 8; k++ ) c = (c & 1) != 0 ? (c >> 1) ^ poly : c >> 1;
				t[i] = c;
			}
			_tables[poly] = t;
			return t;
		}
	}

	public static ulong Crc64( ReadOnlySpan<byte> d, ulong reflectedPoly, ulong init, ulong xorOut )
	{
		var t = Table( reflectedPoly );
		ulong c = init;
		foreach ( var b in d ) c = t[(byte)(c ^ b)] ^ (c >> 8);
		return c ^ xorOut;
	}

	public static ulong Crc64Normal( ReadOnlySpan<byte> d, ulong poly, ulong init, ulong xorOut )
	{
		ulong c = init;
		foreach ( var b in d )
		{
			c ^= (ulong)b << 56;
			for ( int k = 0; k < 8; k++ ) c = (c & 0x8000000000000000) != 0 ? (c << 1) ^ poly : c << 1;
		}
		return c ^ xorOut;
	}

	public static ulong XxHash64( ReadOnlySpan<byte> d, ulong seed )
	{
		const ulong P1 = 11400714785074694791, P2 = 14029467366897019727, P3 = 1609587929392839161, P4 = 9650029242287828579, P5 = 2870177450012600261;
		static ulong Rotl( ulong x, int r ) => (x << r) | (x >> (64 - r));
		static ulong Round( ulong acc, ulong input ) => Rotl( acc + input * P2, 31 ) * P1;
		static ulong Merge( ulong acc, ulong val ) => (acc ^ Round( 0, val )) * P1 + P4;
		int len = d.Length, i = 0;
		ulong h;
		if ( len >= 32 )
		{
			ulong v1 = seed + P1 + P2, v2 = seed + P2, v3 = seed, v4 = seed - P1;
			while ( i <= len - 32 )
			{
				v1 = Round( v1, BinaryPrimitives.ReadUInt64LittleEndian( d[i..] ) ); i += 8;
				v2 = Round( v2, BinaryPrimitives.ReadUInt64LittleEndian( d[i..] ) ); i += 8;
				v3 = Round( v3, BinaryPrimitives.ReadUInt64LittleEndian( d[i..] ) ); i += 8;
				v4 = Round( v4, BinaryPrimitives.ReadUInt64LittleEndian( d[i..] ) ); i += 8;
			}
			h = Rotl( v1, 1 ) + Rotl( v2, 7 ) + Rotl( v3, 12 ) + Rotl( v4, 18 );
			h = Merge( h, v1 ); h = Merge( h, v2 ); h = Merge( h, v3 ); h = Merge( h, v4 );
		}
		else h = seed + P5;
		h += (ulong)len;
		while ( i <= len - 8 ) { h ^= Round( 0, BinaryPrimitives.ReadUInt64LittleEndian( d[i..] ) ); h = Rotl( h, 27 ) * P1 + P4; i += 8; }
		if ( i <= len - 4 ) { h ^= BinaryPrimitives.ReadUInt32LittleEndian( d[i..] ) * P1; h = Rotl( h, 23 ) * P2 + P3; i += 4; }
		while ( i < len ) { h ^= d[i] * P5; h = Rotl( h, 11 ) * P1; i++; }
		h ^= h >> 33; h *= P2; h ^= h >> 29; h *= P3; h ^= h >> 32;
		return h;
	}

	public static ulong Murmur64A( ReadOnlySpan<byte> d, ulong seed )
	{
		const ulong m = 0xC6A4A7935BD1E995; const int r = 47;
		int len = d.Length;
		ulong h = seed ^ ((ulong)len * m);
		int i = 0;
		while ( i <= len - 8 )
		{
			ulong k = BinaryPrimitives.ReadUInt64LittleEndian( d[i..] ); i += 8;
			k *= m; k ^= k >> r; k *= m;
			h ^= k; h *= m;
		}
		int rem = len - i;
		if ( rem > 0 )
		{
			for ( int j = rem - 1; j >= 0; j-- ) h ^= (ulong)d[i + j] << (8 * j);
			h *= m;
		}
		h ^= h >> r; h *= m; h ^= h >> r;
		return h;
	}
}
