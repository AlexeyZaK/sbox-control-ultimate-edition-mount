namespace Dishonored.Formats;

public sealed class StaticMeshSection
{
	public int Material;          // package index of the UMaterialInterface (0 = none)
	public int FirstIndex, NumTriangles, MinVertexIndex, MaxVertexIndex, MaterialIndex;
	public bool EnableCollision, CastShadow;
}

public sealed class StaticMeshLod
{
	public List<StaticMeshSection> Sections = new();
	public int VertexCount;
	public float[] Positions;      // xyz
	public float[] Normals;        // xyz (TangentZ)
	public float[] Tangents;       // xyzw (TangentX, w = binormal sign)
	public float[][] TexCoords = Array.Empty<float[]>();  // per channel, uv
	public byte[] Colors;          // BGRA
	public int[] Indices;
	public int DataOffset;         // where this LOD's position buffer was found (diagnostics)
	public string Layout = "";
}

/// <summary>
/// UStaticMesh render data. Instead of trusting a per-build field list for the collision tree, element records and
/// buffer wrappers, this locates each LOD by the unmistakable shape of its vertex buffers
/// (<c>stride, count, stride, count, data</c>) and parses the element array backwards from there, validating every
/// field against the buffer sizes. That makes it robust to the licensee tweaks Arkane made in this branch.
/// </summary>
public sealed class StaticMesh
{
	public string Name = "";
	public float[] BoundsOrigin = new float[3], BoundsExtent = new float[3];
	public float BoundsRadius;
	public List<StaticMeshLod> Lods = new();
	public int BodySetup;

	public static StaticMesh Parse( UnrealObject o, int maxLods = 4 )
	{
		var m = new StaticMesh { Name = o.Export.ObjectName };
		var d = o.Data;
		int p = o.NativeOffset;
		if ( p + 28 <= d.Length )
		{
			for ( int i = 0; i < 3; i++ ) { m.BoundsOrigin[i] = Bin.F32( d, p + i * 4 ); m.BoundsExtent[i] = Bin.F32( d, p + 12 + i * 4 ); }
			m.BoundsRadius = Bin.F32( d, p + 24 );
			if ( p + 32 <= d.Length ) m.BodySetup = Bin.I32( d, p + 28 );
		}

		int refs = o.Package.Imports.Length + o.Package.Exports.Length;
		int cursor = o.NativeOffset;
		int lastEnd = o.NativeOffset;
		while ( m.Lods.Count < maxLods )
		{
			int pos = FindPositionBuffer( d, cursor, out int n );
			if ( pos < 0 ) break;
			try
			{
				var lod = ParseLod( d, pos, n, lastEnd, refs, out int end );
				m.Lods.Add( lod );
				cursor = end; lastEnd = end;
			}
			catch ( Exception e ) when ( e is InvalidDataException or FormatException )
			{
				if ( m.Lods.Count == 0 ) throw new InvalidDataException( $"{m.Name}: LOD 0 at {pos}: {e.Message}" );
				break;
			}
		}
		if ( m.Lods.Count == 0 ) throw new InvalidDataException( $"{m.Name}: no vertex buffers found in {d.Length - o.NativeOffset} bytes of native data" );
		return m;
	}

	/// <summary>FPositionVertexBuffer: u32 Stride (12), u32 NumVertices, then bulk array header (elem 12, count) and data.</summary>
	static int FindPositionBuffer( byte[] d, int from, out int count )
	{
		count = 0;
		for ( int p = from; p + 16 <= d.Length; p += 1 )
		{
			if ( d[p] != 12 || d[p + 1] != 0 || d[p + 2] != 0 || d[p + 3] != 0 ) continue;
			if ( d[p + 8] != 12 || d[p + 9] != 0 || d[p + 10] != 0 || d[p + 11] != 0 ) continue;
			int n = Bin.I32( d, p + 4 );
			if ( n < 3 || n > 20_000_000 || Bin.I32( d, p + 12 ) != n ) continue;
			if ( (long)p + 16 + 12L * n > d.Length ) continue;
			count = n;
			return p;
		}
		return -1;
	}

	static StaticMeshLod ParseLod( byte[] d, int pos, int n, int searchFloor, int refs, out int end )
	{
		var lod = new StaticMeshLod { VertexCount = n, DataOffset = pos };
		int p = pos + 16;
		lod.Positions = new float[n * 3];
		for ( int i = 0; i < n * 3; i++ ) lod.Positions[i] = Bin.F32( d, p + i * 4 );
		p += 12 * n;

		// FStaticMeshVertexBuffer: NumTexCoords, Stride, NumVertices, bUseFullPrecisionUVs, [bUsePackedPosition], bulk(elem = Stride, count = n)
		int numUv = Bin.I32( d, p ), stride = Bin.I32( d, p + 4 ), nv = Bin.I32( d, p + 8 ), fullUv = Bin.I32( d, p + 12 );
		if ( numUv < 1 || numUv > 8 || nv != n || (fullUv != 0 && fullUv != 1) || stride < 8 || stride > 128 )
			throw new InvalidDataException( $"vertex buffer header not recognised at {p} (uv {numUv}, stride {stride}, n {nv}, full {fullUv})" );
		int q;
		string layout;
		if ( Bin.I32( d, p + 16 ) == stride && Bin.I32( d, p + 20 ) == n ) { q = p + 24; layout = "vb-std"; }
		else if ( Bin.I32( d, p + 20 ) == stride && Bin.I32( d, p + 24 ) == n ) { q = p + 28; layout = "vb-packedflag"; }
		else if ( Bin.I32( d, p + 24 ) == stride && Bin.I32( d, p + 28 ) == n ) { q = p + 32; layout = "vb-2flags"; }
		else throw new InvalidDataException( $"vertex buffer bulk header not found after {p}" );
		if ( (long)q + (long)stride * n > d.Length ) throw new InvalidDataException( "vertex buffer runs past the end" );

		int uvBytes = fullUv == 1 ? 8 : 4;
		int expected = 8 + numUv * uvBytes;
		lod.Normals = new float[n * 3];
		lod.Tangents = new float[n * 4];
		lod.TexCoords = new float[numUv][];
		for ( int c = 0; c < numUv; c++ ) lod.TexCoords[c] = new float[n * 2];
		int uvStart = stride - numUv * uvBytes;   // UVs are at the tail of the vertex; whatever precedes them starts with the two packed normals
		if ( uvStart < 8 ) uvStart = 8;
		for ( int v = 0; v < n; v++ )
		{
			int b = q + v * stride;
			// FPackedNormal TangentX then TangentZ: bytes x,y,z,w mapped (b / 127.5 - 1)
			lod.Tangents[v * 4] = Unpack( d[b] ); lod.Tangents[v * 4 + 1] = Unpack( d[b + 1] ); lod.Tangents[v * 4 + 2] = Unpack( d[b + 2] );
			lod.Normals[v * 3] = Unpack( d[b + 4] ); lod.Normals[v * 3 + 1] = Unpack( d[b + 5] ); lod.Normals[v * 3 + 2] = Unpack( d[b + 6] );
			lod.Tangents[v * 4 + 3] = d[b + 7] < 128 ? -1f : 1f;
			for ( int c = 0; c < numUv; c++ )
			{
				int u = b + uvStart + c * uvBytes;
				if ( fullUv == 1 ) { lod.TexCoords[c][v * 2] = Bin.F32( d, u ); lod.TexCoords[c][v * 2 + 1] = Bin.F32( d, u + 4 ); }
				else { lod.TexCoords[c][v * 2] = Bin.Half( d, u ); lod.TexCoords[c][v * 2 + 1] = Bin.Half( d, u + 2 ); }
			}
		}
		if ( stride != expected ) layout += $"+{stride - expected}";
		p = q + stride * n;

		// FColorVertexBuffer: Stride, NumVertices, [bulk(4, n) data]
		int cStride = Bin.I32( d, p ), cCount = Bin.I32( d, p + 4 );
		p += 8;
		if ( cStride == 4 && cCount == n && Bin.I32( d, p ) == 4 && Bin.I32( d, p + 4 ) == n )
		{
			p += 8;
			lod.Colors = new byte[n * 4];
			Buffer.BlockCopy( d, p, lod.Colors, 0, n * 4 );
			p += n * 4;
			layout += " color";
		}
		else if ( !(cStride == 0 && cCount == 0) ) throw new InvalidDataException( $"colour buffer header not recognised at {p - 8} ({cStride}, {cCount})" );

		// NumVertices, then FRawStaticIndexBuffer bulk(2 or 4, count)
		if ( Bin.I32( d, p ) != n ) throw new InvalidDataException( $"NumVertices mismatch at {p}: {Bin.I32( d, p )} vs {n}" );
		p += 4;
		int indexSize = Bin.I32( d, p ), indexCount = Bin.I32( d, p + 4 );
		if ( (indexSize != 2 && indexSize != 4) || indexCount < 3 || indexCount > 100_000_000 || (long)p + 8 + (long)indexSize * indexCount > d.Length )
			throw new InvalidDataException( $"index buffer header not recognised at {p} ({indexSize}, {indexCount})" );
		p += 8;
		lod.Indices = new int[indexCount];
		for ( int i = 0; i < indexCount; i++ ) lod.Indices[i] = indexSize == 2 ? Bin.U16( d, p + i * 2 ) : Bin.I32( d, p + i * 4 );
		p += indexSize * indexCount;
		end = p;
		lod.Layout = layout;

		// Elements (sections) precede the position buffer. Walk back looking for a count followed by a chain of
		// element records that ends exactly at the position buffer.
		lod.Sections = FindSections( d, pos, searchFloor, n, indexCount, refs ) ?? new List<StaticMeshSection>();
		if ( lod.Sections.Count == 0 )
			lod.Sections.Add( new StaticMeshSection { FirstIndex = 0, NumTriangles = indexCount / 3, MinVertexIndex = 0, MaxVertexIndex = n - 1 } );
		return lod;
	}

	static float Unpack( byte b ) => b / 127.5f - 1f;

	const int ElementFixed = 36; // Material, EnableCollision, OldEnableCollision, bEnableShadowCasting, FirstIndex, NumTriangles, MinVertexIndex, MaxVertexIndex, MaterialIndex

	static bool ElementAt( byte[] d, int p, int n, int indexCount, int refs, int count, out StaticMeshSection s )
	{
		s = null;
		if ( p < 0 || p + ElementFixed > d.Length ) return false;
		int material = Bin.I32( d, p );
		uint col = Bin.U32( d, p + 4 ), oldCol = Bin.U32( d, p + 8 ), shadow = Bin.U32( d, p + 12 );
		int first = Bin.I32( d, p + 16 ), tris = Bin.I32( d, p + 20 ), minV = Bin.I32( d, p + 24 ), maxV = Bin.I32( d, p + 28 ), matIndex = Bin.I32( d, p + 32 );
		if ( Math.Abs( material ) > refs ) return false;
		if ( col > 1 || oldCol > 1 || shadow > 1 ) return false;
		if ( first < 0 || tris < 0 || (long)first + 3L * tris > indexCount ) return false;
		if ( minV < 0 || maxV < minV || maxV >= n ) return false;
		if ( matIndex < 0 || matIndex >= Math.Max( count, 1 ) + 8 ) return false;
		s = new StaticMeshSection { Material = material, EnableCollision = col != 0, CastShadow = shadow != 0, FirstIndex = first, NumTriangles = tris, MinVertexIndex = minV, MaxVertexIndex = maxV, MaterialIndex = matIndex };
		return true;
	}

	static List<StaticMeshSection> FindSections( byte[] d, int bufferPos, int floor, int n, int indexCount, int refs )
	{
		int lowest = Math.Max( floor, bufferPos - 64 * 1024 );
		for ( int e = bufferPos - 4 - ElementFixed; e >= lowest; e -= 1 )
		{
			int count = Bin.I32( d, e );
			if ( count < 1 || count > 256 ) continue;
			if ( e + 4 + (long)count * ElementFixed > bufferPos ) continue;
			var chain = WalkChain( d, e + 4, count, bufferPos, n, indexCount, refs );
			if ( chain is not null ) return chain;
		}
		return null;
	}

	/// <summary>Elements are the fixed 36 bytes plus a per-build tail (fragment ranges, platform flags...); the tail is found by looking for the next valid record.</summary>
	static List<StaticMeshSection> WalkChain( byte[] d, int p, int count, int endAt, int n, int indexCount, int refs )
	{
		var list = new List<StaticMeshSection>();
		int tail = -1;
		for ( int i = 0; i < count; i++ )
		{
			if ( !ElementAt( d, p, n, indexCount, refs, count, out var s ) ) return null;
			list.Add( s );
			int next = p + ElementFixed;
			if ( i == count - 1 )
			{
				// The last record may carry a tail; it just has to end at the buffers.
				if ( next > endAt ) return null;
				if ( tail >= 0 && next + tail != endAt )
				{
					// A variable tail (fragment arrays differ per element) is still acceptable when it is small.
					if ( endAt - next > 256 ) return null;
				}
				break;
			}
			if ( tail >= 0 )
			{
				if ( !ElementAt( d, next + tail, n, indexCount, refs, count, out _ ) )
				{
					// Variable tails: search again from the fixed size.
					tail = -1;
				}
			}
			if ( tail < 0 )
			{
				int found = -1;
				for ( int t = 0; t <= 256 && next + t + ElementFixed <= endAt; t += 1 )
				{
					if ( ElementAt( d, next + t, n, indexCount, refs, count, out _ ) ) { found = t; break; }
				}
				if ( found < 0 ) return null;
				tail = found;
			}
			p = next + tail;
		}
		// Plausibility: triangles should cover the index buffer reasonably and not overlap wildly.
		long covered = list.Sum( s => (long)s.NumTriangles * 3 );
		if ( covered == 0 || covered > indexCount * 2L ) return null;
		return list;
	}
}
