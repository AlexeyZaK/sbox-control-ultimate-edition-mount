using System.Buffers.Binary;
using System.Text;

namespace Control.Formats;

/// <summary>
/// FNV-1a hashes as used by Northlight. Confirmed from Control_DX12.exe: FNV-1a 32 is inlined everywhere, and
/// <c>r::ResourceID</c> wraps <c>r::StringHash64</c> (FNV-1a 64) — see Research/exe_findings.md. Bone names are
/// hashed lower-cased; whether paths are lower-cased first is still unverified, so callers try both.
/// </summary>
public static class Fnv
{
	public static uint Hash32( ReadOnlySpan<char> text, bool lower = true )
	{
		uint h = 0x811C9DC5;
		foreach ( var ch in text )
		{
			uint c = ch;
			if ( lower && c >= 'A' && c <= 'Z' ) c |= 0x20;
			h = (h ^ c) * 0x01000193;
		}
		return h;
	}

	public static ulong Hash64( ReadOnlySpan<char> text, bool lower = true )
	{
		ulong h = 0xCBF29CE484222325;
		foreach ( var ch in text )
		{
			ulong c = ch;
			if ( lower && c >= 'A' && c <= 'Z' ) c |= 0x20;
			h = (h ^ c) * 0x100000001B3;
		}
		return h;
	}

	/// <summary>The spellings a resource path might have been hashed under.</summary>
	public static IEnumerable<string> PathVariants( string path )
	{
		var fwd = path.Replace( '\\', '/' ).TrimStart( '/' );
		var seen = new HashSet<string>( StringComparer.Ordinal );
		var back = fwd.Replace( '/', '\\' );
		// The exe's own hardcoded resource paths are spelled "data\objects\...", so try that first.
		foreach ( var p in new[] { "data\\" + back, back, fwd, "data/" + fwd, "runtimedata/" + fwd, "runtimedata\\" + back } )
		{
			var noExt = System.IO.Path.ChangeExtension( p, null );
			foreach ( var v in new[] { p, noExt } )
				if ( seen.Add( v ) ) yield return v;
		}
		var file = System.IO.Path.GetFileName( fwd );
		if ( seen.Add( file ) ) yield return file;
		var stem = System.IO.Path.GetFileNameWithoutExtension( fwd );
		if ( seen.Add( stem ) ) yield return stem;
	}
}

/// <summary>
/// A <c>0xD34DB33F</c> serialised record: magic, version, total length (including the 12 byte header).
/// Records nest; <see cref="Scan"/> finds every record in a buffer, <see cref="Tree"/> arranges them by containment.
/// </summary>
public sealed class TaggedBlob
{
	public const uint Magic = 0xD34DB33F;

	public int Offset { get; init; }
	public uint Version { get; init; }
	public int Length { get; init; }
	public int PayloadOffset => Offset + 12;
	public int PayloadLength => Length - 12;
	public int Depth { get; internal set; }
	public List<TaggedBlob> Children { get; } = new();

	public ReadOnlySpan<byte> Payload( ReadOnlySpan<byte> data ) => data.Slice( PayloadOffset, PayloadLength );

	/// <summary>Every well-formed record in <paramref name="data"/>, in file order (byte-aligned scan).</summary>
	public static List<TaggedBlob> Scan( ReadOnlySpan<byte> data )
	{
		var result = new List<TaggedBlob>();
		for ( int i = 0; i + 12 <= data.Length; i++ )
		{
			if ( data[i] != 0x3F || data[i + 1] != 0xB3 || data[i + 2] != 0x4D || data[i + 3] != 0xD3 ) continue;
			uint version = BinaryPrimitives.ReadUInt32LittleEndian( data[(i + 4)..] );
			int length = BinaryPrimitives.ReadInt32LittleEndian( data[(i + 8)..] );
			if ( length < 12 || i + length > data.Length ) continue;
			result.Add( new TaggedBlob { Offset = i, Version = version, Length = length } );
		}
		return result;
	}

	/// <summary>Nest records by containment. Returns the roots.</summary>
	public static List<TaggedBlob> Tree( List<TaggedBlob> flat )
	{
		var roots = new List<TaggedBlob>();
		var stack = new Stack<TaggedBlob>();
		foreach ( var blob in flat )
		{
			while ( stack.Count > 0 && blob.Offset >= stack.Peek().Offset + stack.Peek().Length ) stack.Pop();
			if ( stack.Count == 0 ) { blob.Depth = 0; roots.Add( blob ); }
			else { blob.Depth = stack.Peek().Depth + 1; stack.Peek().Children.Add( blob ); }
			stack.Push( blob );
		}
		return roots;
	}
}

/// <summary>A string found inside a serialised part.</summary>
public readonly record struct FoundString( int Offset, string Value, bool LengthPrefixed );

public static class StringScanner
{
	static bool IsText( byte b ) => b >= 0x20 && b < 0x7F;

	/// <summary>
	/// Find uint32 length-prefixed strings and plain runs of printable ASCII. Only strings at least
	/// <paramref name="minLength"/> long are returned; prefixed strings take precedence over bare runs.
	/// </summary>
	public static List<FoundString> Scan( ReadOnlySpan<byte> data, int minLength = 4, int maxLength = 1024 )
	{
		var result = new List<FoundString>();
		var covered = new bool[data.Length];

		for ( int i = 0; i + 4 <= data.Length; i++ )
		{
			int len = BinaryPrimitives.ReadInt32LittleEndian( data[i..] );
			if ( len < minLength || len > maxLength || i + 4 + len > data.Length ) continue;
			bool ok = true;
			for ( int k = 0; k < len; k++ ) if ( !IsText( data[i + 4 + k] ) ) { ok = false; break; }
			if ( !ok ) continue;
			// Reject if the run continues as text: then it's probably a bare string whose first 4 bytes happened to parse.
			if ( i + 4 + len < data.Length && IsText( data[i + 4 + len] ) && data[i + 4 + len] != 0 ) continue;
			result.Add( new FoundString( i, Encoding.ASCII.GetString( data.Slice( i + 4, len ) ), true ) );
			for ( int k = 0; k < len + 4; k++ ) covered[i + k] = true;
			i += 3 + len;
		}

		int runStart = -1;
		for ( int i = 0; i <= data.Length; i++ )
		{
			bool text = i < data.Length && IsText( data[i] ) && !covered[i];
			if ( text ) { if ( runStart < 0 ) runStart = i; continue; }
			if ( runStart >= 0 )
			{
				int len = i - runStart;
				if ( len >= minLength && len <= maxLength ) result.Add( new FoundString( runStart, Encoding.ASCII.GetString( data.Slice( runStart, len ) ), false ) );
				runStart = -1;
			}
		}

		result.Sort( ( a, b ) => a.Offset.CompareTo( b.Offset ) );
		return result;
	}

	public static bool LooksLikeResourcePath( string s )
	{
		if ( s.Length < 6 ) return false;
		int dot = s.LastIndexOf( '.' );
		if ( dot < 1 || dot > s.Length - 2 ) return false;
		return (s.Contains( '/' ) || s.Contains( '\\' )) && !s.Contains( ' ' );
	}
}

/// <summary>A decoded affine transform in Control space (Y-up, metres), plus how it was found.</summary>
public sealed class FoundTransform
{
	public int Offset;
	public string Layout;        // "4x4", "4x3", "3x4", "qps"
	public float[] Rotation = new float[9];   // row-major 3x3, orthonormal (scale removed)
	public float[] Position = new float[3];
	public float[] Scale = { 1, 1, 1 };

	public override string ToString() => $"{Layout}@{Offset}: pos=({Position[0]:0.###},{Position[1]:0.###},{Position[2]:0.###}) scale=({Scale[0]:0.##},{Scale[1]:0.##},{Scale[2]:0.##})";
}

/// <summary>
/// Heuristic detector for transforms embedded in otherwise opaque serialised data. Tries, at every 4 byte aligned
/// offset in a window, to read a 4x4 / 4x3 / 3x4 matrix or a quaternion+position+scale triple and keeps the
/// candidates whose rotation part is orthonormal and whose numbers are sane for a level.
/// </summary>
public static class TransformScanner
{
	public static float MaxAbsPosition = 20000f;   // metres
	public static float MinScale = 0.001f, MaxScale = 1000f;
	public static float Tolerance = 0.02f;

	/// <summary>Candidate quality: full matrices beat quaternion triples, which beat bare quaternion+position pairs.</summary>
	public static int Score( FoundTransform t ) => t.Layout switch { "4x4" => 5, "4x3" => 4, "3x4" => 4, "qps" => 3, "pqs" => 3, _ => 1 };
	public static int ByteSize( FoundTransform t ) => t.Layout switch { "4x4" => 64, "4x3" => 48, "3x4" => 48, "qps" => 40, "pqs" => 40, _ => 28 };

	/// <summary>Every candidate at every aligned offset in [start, end). Candidates overlap; see <see cref="Resolve"/>.</summary>
	public static List<FoundTransform> ScanAll( ReadOnlySpan<byte> data, int start, int end )
	{
		var result = new List<FoundTransform>();
		start = Math.Max( 0, start & ~3 );
		end = Math.Min( data.Length, end );
		Span<float> f = stackalloc float[16];

		for ( int o = start; o + 28 <= end; o += 4 )
		{
			int available = Math.Min( 16, (end - o) / 4 );
			for ( int k = 0; k < available; k++ ) f[k] = BitConverter.Int32BitsToSingle( BinaryPrimitives.ReadInt32LittleEndian( data[(o + k * 4)..] ) );

			FoundTransform t = null;
			if ( available >= 16 ) t = TryMatrix( f, o, 4, 4 );
			if ( t is null && available >= 12 ) t = TryMatrix( f, o, 4, 3 ) ?? TryMatrix( f, o, 3, 4 );
			if ( t is null && available >= 10 ) t = TryQuatPosScale( f, o );
			if ( t is null && available >= 7 ) t = TryQuatPos( f, o );
			if ( t is not null ) result.Add( t );
		}
		return result;
	}

	/// <summary>Collapse overlapping candidates, keeping the best scored one in each cluster.</summary>
	public static List<FoundTransform> Resolve( List<FoundTransform> candidates )
	{
		var result = new List<FoundTransform>();
		int i = 0;
		while ( i < candidates.Count )
		{
			var best = candidates[i];
			int spanEnd = best.Offset + ByteSize( best );
			int j = i + 1;
			while ( j < candidates.Count && candidates[j].Offset < spanEnd )
			{
				if ( Score( candidates[j] ) > Score( best ) ) { best = candidates[j]; spanEnd = best.Offset + ByteSize( best ); }
				j++;
			}
			result.Add( best );
			// Skip everything that overlaps the chosen one.
			while ( i < candidates.Count && candidates[i].Offset < spanEnd ) i++;
		}
		return result;
	}

	public static List<FoundTransform> Scan( ReadOnlySpan<byte> data, int start, int end ) => Resolve( ScanAll( data, start, end ) );

	static bool Finite( ReadOnlySpan<float> f, int n ) { for ( int i = 0; i < n; i++ ) if ( !float.IsFinite( f[i] ) || Math.Abs( f[i] ) > 1e6f ) return false; return true; }

	/// <summary>Row-major rows×cols. 4x4: rows 0-2 rotation(+scale), row 3 translation + 1 (row vectors) OR column 3 translation.</summary>
	static FoundTransform TryMatrix( ReadOnlySpan<float> f, int offset, int rows, int cols )
	{
		int n = rows * cols;
		if ( !Finite( f, n ) ) return null;

		Span<float> r = stackalloc float[9];
		Span<float> p = stackalloc float[3];

		if ( rows == 4 && cols == 4 )
		{
			// Row-vector convention: translation in last row, last column = (0,0,0,1).
			bool rowVec = Near( f[3], 0 ) && Near( f[7], 0 ) && Near( f[11], 0 ) && Near( f[15], 1 );
			// Column-vector convention: translation in last column, last row = (0,0,0,1).
			bool colVec = Near( f[12], 0 ) && Near( f[13], 0 ) && Near( f[14], 0 ) && Near( f[15], 1 );
			if ( !rowVec && !colVec ) return null;
			for ( int i = 0; i < 3; i++ ) for ( int j = 0; j < 3; j++ ) r[i * 3 + j] = f[i * 4 + j];
			if ( rowVec ) { p[0] = f[12]; p[1] = f[13]; p[2] = f[14]; }
			else { p[0] = f[3]; p[1] = f[7]; p[2] = f[11]; }
			return Validate( r, p, offset, "4x4" );
		}
		if ( rows == 4 && cols == 3 )
		{
			for ( int i = 0; i < 9; i++ ) r[i] = f[i];
			p[0] = f[9]; p[1] = f[10]; p[2] = f[11];
			return Validate( r, p, offset, "4x3" );
		}
		// 3x4: translation in column 3
		for ( int i = 0; i < 3; i++ ) for ( int j = 0; j < 3; j++ ) r[i * 3 + j] = f[i * 4 + j];
		p[0] = f[3]; p[1] = f[7]; p[2] = f[11];
		return Validate( r, p, offset, "3x4" );
	}

	static FoundTransform TryQuatPosScale( ReadOnlySpan<float> f, int offset )
	{
		if ( !Finite( f, 10 ) ) return null;
		// quat(4) pos(3) scale(3) or pos(3) quat(4) scale(3)
		if ( IsUnitQuat( f[0], f[1], f[2], f[3] ) && SaneScale( f[7], f[8], f[9] ) && SanePos( f[4], f[5], f[6] ) )
			return FromQuat( f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], offset, "qps" );
		if ( IsUnitQuat( f[3], f[4], f[5], f[6] ) && SaneScale( f[7], f[8], f[9] ) && SanePos( f[0], f[1], f[2] ) )
			return FromQuat( f[3], f[4], f[5], f[6], f[0], f[1], f[2], f[7], f[8], f[9], offset, "pqs" );
		return null;
	}

	static FoundTransform TryQuatPos( ReadOnlySpan<float> f, int offset )
	{
		if ( !Finite( f, 7 ) ) return null;
		if ( IsUnitQuat( f[0], f[1], f[2], f[3] ) && SanePos( f[4], f[5], f[6] ) && !AllZero( f[4], f[5], f[6] ) )
			return FromQuat( f[0], f[1], f[2], f[3], f[4], f[5], f[6], 1, 1, 1, offset, "qp" );
		if ( IsUnitQuat( f[3], f[4], f[5], f[6] ) && SanePos( f[0], f[1], f[2] ) && !AllZero( f[0], f[1], f[2] ) )
			return FromQuat( f[3], f[4], f[5], f[6], f[0], f[1], f[2], 1, 1, 1, offset, "pq" );
		return null;
	}

	static bool AllZero( float a, float b, float c ) => a == 0 && b == 0 && c == 0;
	static bool Near( float a, float b ) => Math.Abs( a - b ) <= Tolerance;
	static bool SanePos( float x, float y, float z ) => Math.Abs( x ) <= MaxAbsPosition && Math.Abs( y ) <= MaxAbsPosition && Math.Abs( z ) <= MaxAbsPosition;
	static bool SaneScale( float x, float y, float z ) => x >= MinScale && x <= MaxScale && y >= MinScale && y <= MaxScale && z >= MinScale && z <= MaxScale;
	static bool IsUnitQuat( float x, float y, float z, float w ) => Math.Abs( x * x + y * y + z * z + w * w - 1f ) <= Tolerance && !(x == 0 && y == 0 && z == 0 && w == 0);

	static FoundTransform FromQuat( float qx, float qy, float qz, float qw, float px, float py, float pz, float sx, float sy, float sz, int offset, string layout )
	{
		var t = new FoundTransform { Offset = offset, Layout = layout, Position = { [0] = px, [1] = py, [2] = pz }, Scale = { [0] = sx, [1] = sy, [2] = sz } };
		var r = t.Rotation;
		r[0] = 1 - 2 * (qy * qy + qz * qz); r[1] = 2 * (qx * qy - qz * qw); r[2] = 2 * (qx * qz + qy * qw);
		r[3] = 2 * (qx * qy + qz * qw); r[4] = 1 - 2 * (qx * qx + qz * qz); r[5] = 2 * (qy * qz - qx * qw);
		r[6] = 2 * (qx * qz - qy * qw); r[7] = 2 * (qy * qz + qx * qw); r[8] = 1 - 2 * (qx * qx + qy * qy);
		return t;
	}

	/// <summary>Accept if rows are mutually orthogonal with equal-ish positive length (uniform or per-axis scale).</summary>
	static FoundTransform Validate( ReadOnlySpan<float> r, ReadOnlySpan<float> p, int offset, string layout )
	{
		if ( !SanePos( p[0], p[1], p[2] ) ) return null;

		Span<float> len = stackalloc float[3];
		for ( int i = 0; i < 3; i++ )
		{
			len[i] = MathF.Sqrt( r[i * 3] * r[i * 3] + r[i * 3 + 1] * r[i * 3 + 1] + r[i * 3 + 2] * r[i * 3 + 2] );
			if ( !(len[i] >= MinScale && len[i] <= MaxScale) ) return null;
		}
		for ( int i = 0; i < 3; i++ )
		{
			int j = (i + 1) % 3;
			float dot = (r[i * 3] * r[j * 3] + r[i * 3 + 1] * r[j * 3 + 1] + r[i * 3 + 2] * r[j * 3 + 2]) / (len[i] * len[j]);
			if ( Math.Abs( dot ) > Tolerance * 2 ) return null;
		}
		// Identity-ish matrices made of 0/1 are common false positives in flag-heavy data; require some "float-ness"
		// unless the translation is non-zero.
		bool nonTrivial = !AllZero( p[0], p[1], p[2] );
		int exact = 0;
		for ( int i = 0; i < 9; i++ ) if ( r[i] == 0f || Math.Abs( r[i] ) == 1f ) exact++;
		if ( !nonTrivial && exact == 9 ) return null;

		var t = new FoundTransform { Offset = offset, Layout = layout };
		for ( int i = 0; i < 3; i++ )
		{
			t.Scale[i] = len[i];
			for ( int j = 0; j < 3; j++ ) t.Rotation[i * 3 + j] = r[i * 3 + j] / len[i];
		}
		p.CopyTo( t.Position );
		return t;
	}
}

/// <summary>One probable mesh placement recovered from a level part.</summary>
public sealed class Placement
{
	public string MeshPath;
	public FoundTransform Transform;
	public string Evidence;   // "string", "hash32", "hash64"
	public int ReferenceOffset;
	public override string ToString() => $"{MeshPath} via {Evidence}@{ReferenceOffset} {Transform}";
}

/// <summary>
/// Finds mesh references in a serialised level part — literal paths, or FNV-1a 32/64 hashes of known paths — and
/// pairs each with the nearest plausible transform. This is a stop-gap until the real schema is known; expect
/// both misses and the occasional wrong pairing, and tune <see cref="Window"/> against real data.
/// </summary>
public sealed class PlacementScanner
{
	public int Window { get; set; } = 192;      // bytes to search on either side of a reference
	public bool PreferAfter { get; set; } = true;

	readonly Dictionary<uint, string> _hash32 = new();
	readonly Dictionary<ulong, string> _hash64 = new();
	readonly Dictionary<string, string> _byName = new( StringComparer.OrdinalIgnoreCase );

	public PlacementScanner( IEnumerable<string> knownMeshPaths )
	{
		foreach ( var path in knownMeshPaths )
		{
			foreach ( var v in Fnv.PathVariants( path ) )
			{
				_hash32.TryAdd( Fnv.Hash32( v ), path );
				_hash64.TryAdd( Fnv.Hash64( v ), path );
			}
			_byName.TryAdd( System.IO.Path.GetFileName( path ), path );
			_byName.TryAdd( System.IO.Path.GetFileNameWithoutExtension( path ), path );
		}
	}

	public int KnownHashCount => _hash32.Count;

	public List<Placement> Scan( ReadOnlySpan<byte> data, string meshExtension = ".binfbx" )
	{
		var placements = new List<Placement>();
		var used = new HashSet<int>();

		// 1. literal paths
		foreach ( var s in StringScanner.Scan( data, 8 ) )
		{
			if ( !s.Value.EndsWith( meshExtension, StringComparison.OrdinalIgnoreCase ) ) continue;
			var resolved = Resolve( s.Value );
			if ( resolved is null ) continue;
			Add( placements, used, data, resolved, s.Offset, s.Offset + 4 + s.Value.Length, "string" );
		}

		// 2. hashes (aligned)
		for ( int o = 0; o + 4 <= data.Length; o += 4 )
		{
			if ( used.Contains( o ) ) continue;
			if ( o + 8 <= data.Length && _hash64.TryGetValue( BinaryPrimitives.ReadUInt64LittleEndian( data[o..] ), out var p64 ) )
			{
				Add( placements, used, data, p64, o, o + 8, "hash64" );
				continue;
			}
			if ( _hash32.TryGetValue( BinaryPrimitives.ReadUInt32LittleEndian( data[o..] ), out var p32 ) )
				Add( placements, used, data, p32, o, o + 4, "hash32" );
		}

		placements.Sort( ( a, b ) => a.ReferenceOffset.CompareTo( b.ReferenceOffset ) );
		return placements;
	}

	string Resolve( string reference )
	{
		var norm = reference.Replace( '\\', '/' ).TrimStart( '/' );
		foreach ( var v in new[] { norm, norm.StartsWith( "data/" ) ? norm[5..] : null, norm.StartsWith( "runtimedata/" ) ? norm[12..] : null } )
		{
			if ( v is null ) continue;
			if ( _hash32.TryGetValue( Fnv.Hash32( v ), out var exact ) ) return exact;
		}
		return _byName.TryGetValue( System.IO.Path.GetFileName( norm ), out var byName ) ? byName : null;
	}

	void Add( List<Placement> list, HashSet<int> used, ReadOnlySpan<byte> data, string mesh, int refStart, int refEnd, string evidence )
	{
		for ( int o = refStart & ~3; o < refEnd; o += 4 ) used.Add( o );

		// Best scored candidate in the window; ties go to the one closest after the reference (or before, if configured).
		FoundTransform best = null;
		foreach ( var t in TransformScanner.ScanAll( data, refStart - Window, refEnd + Window ) )
		{
			if ( t.Offset < refEnd && t.Offset + TransformScanner.ByteSize( t ) > refStart ) continue; // overlaps the reference itself
			if ( best is null ) { best = t; continue; }
			int cmp = TransformScanner.Score( t ).CompareTo( TransformScanner.Score( best ) );
			if ( cmp > 0 || (cmp == 0 && Distance( t ) < Distance( best )) ) best = t;
		}

		list.Add( new Placement { MeshPath = mesh, Transform = best, Evidence = evidence, ReferenceOffset = refStart } );

		int Distance( FoundTransform t )
		{
			bool after = t.Offset >= refEnd;
			int d = after ? t.Offset - refEnd : refStart - (t.Offset + TransformScanner.ByteSize( t ));
			return d + (after == PreferAfter ? 0 : Window); // penalise the non-preferred side
		}
	}
}
