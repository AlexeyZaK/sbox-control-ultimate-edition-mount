using System.Buffers.Binary;
using System.Text;

namespace Control.Formats;

/// <summary>
/// CRC-32 as used by <c>r::makeStringCRC32(name, 0)</c> for class type ids. The polynomial is not provable from the
/// executable (the routine lives in rl_rmdwin10_f.dll), so <see cref="TypeIds"/> keeps a table per plausible variant
/// and the probe tool reports which one matches real data.
/// </summary>
public static class Crc32
{
	public enum Variant { Standard, NoFinalXor, InitZero, Castagnoli }

	static readonly uint[] StdTable = Build( 0xEDB88320u );
	static readonly uint[] CTable = Build( 0x82F63B78u );

	static uint[] Build( uint poly )
	{
		var t = new uint[256];
		for ( uint i = 0; i < 256; i++ )
		{
			uint c = i;
			for ( int k = 0; k < 8; k++ ) c = (c & 1) != 0 ? poly ^ (c >> 1) : c >> 1;
			t[i] = c;
		}
		return t;
	}

	public static uint Compute( ReadOnlySpan<byte> data, Variant v = Variant.Standard )
	{
		var table = v == Variant.Castagnoli ? CTable : StdTable;
		uint c = v == Variant.InitZero ? 0u : 0xFFFFFFFFu;
		foreach ( var b in data ) c = table[(c ^ b) & 0xFF] ^ (c >> 8);
		return v == Variant.NoFinalXor || v == Variant.InitZero ? c : ~c;
	}

	public static uint Compute( string text, Variant v = Variant.Standard ) => Compute( Encoding.ASCII.GetBytes( text ), v );
}

/// <summary>Type names the level loader cares about, with their CRC-32 ids under every candidate variant.</summary>
public static class TypeIds
{
	public static readonly string[] Names =
	{
		"content::StaticObject", "content::EntityBatch", "content::GenericEntity", "content::GenericComponent",
		"content::MeshComponent", "content::TransformComponent", "content::PointLightComponent", "content::SpotLightComponent",
		"content::StreamingUnit", "content::CellInfo", "content::HighDetailCellInfo", "content::LowDetailCellInfo",
		"content::PersistentLevelBlock", "content::PVSBound", "content::Decal", "content::CollapsedLODMesh",
		"content::LV3", "content::Episode", "content::GlobalVersion", "content::UmbraTileBlock", "content::LightProbeBlock",
		"content::Material", "content::CellResource", "content::SolidBSP", "content::TaskContent", "content::EntityArchetype",
		"r::ResourceID", "r::StringHash64", "r::GlobalID", "r::BoundBox", "r::ContentEntityBase", "r::ClassTypeInfo",
	};

	/// <summary>
	/// Type ids seen in the shipped files (sbox.log of 2026-12-13, tasks.bin/cid_staticobject.bin: 15622 records of
	/// 0x8326629B each holding two 0x1BFC72D5 children, matching the StaticObject schema's two r::ResourceID members).
	/// The exe's string CRC is not one of our CRC-32 variants, so these are registered directly.
	/// </summary>
	public static readonly Dictionary<uint, string> Observed = new()
	{
		[0x8326629B] = "content::StaticObject",
		[0x1BFC72D5] = "r::ResourceID",
	};

	static readonly Dictionary<Crc32.Variant, Dictionary<uint, string>> _tables = new();
	static readonly Dictionary<string, HashSet<uint>> _idsByName = new( StringComparer.Ordinal );

	static TypeIds()
	{
		foreach ( Crc32.Variant v in Enum.GetValues( typeof( Crc32.Variant ) ) )
		{
			var t = new Dictionary<uint, string>();
			foreach ( var n in Names.Concat( ExeTypeNames.All ) )
			{
				// The shipped files use CRC-32 of the lowercased name (verified: content::StaticObject = 0x8326629B).
				t.TryAdd( Crc32.Compute( n.ToLowerInvariant(), v ), n );
				t.TryAdd( Crc32.Compute( n, v ), n );
			}
			_tables[v] = t;
		}
	}

	/// <summary>Add more names (e.g. the full list dumped from the executable) to every variant table.</summary>
	public static void AddNames( IEnumerable<string> names )
	{
		foreach ( var n in names )
			foreach ( var (v, t) in _tables ) t.TryAdd( Crc32.Compute( n, v ), n );
	}

	public static bool TryGetName( uint crc, out string name, out Crc32.Variant variant )
	{
		if ( Observed.TryGetValue( crc, out name ) ) { variant = default; return true; }
		foreach ( var (v, t) in _tables )
			if ( t.TryGetValue( crc, out name ) ) { variant = v; return true; }
		name = null; variant = default; return false;
	}

	public static bool Is( uint crc, string typeName )
	{
		HashSet<uint> ids;
		lock ( _idsByName )
		{
			if ( !_idsByName.TryGetValue( typeName, out ids ) )
			{
				ids = new HashSet<uint>();
				foreach ( Crc32.Variant v in Enum.GetValues( typeof( Crc32.Variant ) ) ) { ids.Add( Crc32.Compute( typeName, v ) ); ids.Add( Crc32.Compute( typeName.ToLowerInvariant(), v ) ); }
				foreach ( var (id, n) in Observed ) if ( n == typeName ) ids.Add( id );
				_idsByName[typeName] = ids;
			}
		}
		return ids.Contains( crc );
	}
}

/// <summary>
/// One serialised object context as written by <c>r::ObjectStreamProcessorBase::pushContext/popContext</c> (reconstructed
/// from Control_DX12.exe, functions 0x1400660d0 / 0x140066010 / 0x1400663a0 / 0x140066b10 / 0x1401cdf70):
/// <code>
///   u32 magic        0xD34DB33F (current) or 0xDEADBEEF (legacy)
///   i32 headerVersion  only after D34DB33F; writer emits 2 (1 adds an extra u32 after classVersion)
///   u32 totalLength    whole block, counted from the magic to the end of the trailer
///   u32 typeCrc        r::makeStringCRC32(className)
///   i32 classVersion   checked against the class' (min,max)
///   ... payload: fields in declaration order; nested objects (even r::ResourceID members) are blocks themselves ...
///   u32 magic        trailer, same value as the leading magic
/// </code>
/// Arrays are an <c>i32 count</c> followed by that many blocks. A second "compact" stream mode (processor flag +0x370)
/// writes only the classVersion per context; the game only uses it for save games.
/// </summary>
public sealed class ObjectBlock
{
	public const uint Magic = 0xD34DB33F;
	public const uint LegacyMagic = 0xDEADBEEF;

	public int Offset;
	public int TotalLength;
	public bool Legacy;
	public int HeaderVersion;     // -1 for legacy
	public uint TypeCrc;
	public int ClassVersion;
	public int PayloadOffset;
	public int PayloadLength;
	public List<ObjectBlock> Children { get; } = new();

	public int End => Offset + TotalLength;
	public int HeaderSize => (Legacy ? 8 : 12) + 8 + (HeaderVersion == 1 ? 4 : 0);
	public string TypeName => TypeIds.TryGetName( TypeCrc, out var n, out _ ) ? n : $"0x{TypeCrc:X8}";

	public ReadOnlySpan<byte> Payload( ReadOnlySpan<byte> data ) => data.Slice( PayloadOffset, PayloadLength );

	public override string ToString() => $"{TypeName} v{ClassVersion} @{Offset} len {TotalLength} (payload {PayloadLength}, {Children.Count} children)";

	/// <summary>Try to read a block header at <paramref name="offset"/>; validates the trailer magic.</summary>
	public static bool TryRead( ReadOnlySpan<byte> data, int offset, out ObjectBlock block )
	{
		block = null;
		if ( offset < 0 || offset + 16 > data.Length ) return false;
		uint magic = BinaryPrimitives.ReadUInt32LittleEndian( data[offset..] );
		bool legacy = magic == LegacyMagic;
		if ( !legacy && magic != Magic ) return false;

		int p = offset + 4;
		int headerVersion = -1;
		if ( !legacy )
		{
			headerVersion = BinaryPrimitives.ReadInt32LittleEndian( data[p..] ); p += 4;
			if ( headerVersion < 0 || headerVersion > 2 ) return false;
		}
		if ( p + 12 > data.Length ) return false;
		int total = BinaryPrimitives.ReadInt32LittleEndian( data[p..] ); p += 4;
		uint typeCrc = BinaryPrimitives.ReadUInt32LittleEndian( data[p..] ); p += 4;
		int classVersion = BinaryPrimitives.ReadInt32LittleEndian( data[p..] ); p += 4;
		if ( headerVersion == 1 ) p += 4;

		int headerSize = p - offset;
		if ( total < headerSize + 4 || (long)offset + total > data.Length ) return false;
		if ( classVersion < 0 || classVersion > 10000 ) return false;
		if ( BinaryPrimitives.ReadUInt32LittleEndian( data[(offset + total - 4)..] ) != magic ) return false;

		block = new ObjectBlock
		{
			Offset = offset, TotalLength = total, Legacy = legacy, HeaderVersion = headerVersion, TypeCrc = typeCrc,
			ClassVersion = classVersion, PayloadOffset = p, PayloadLength = total - headerSize - 4,
		};
		return true;
	}
}

/// <summary>Finds and nests <see cref="ObjectBlock"/>s in a buffer.</summary>
public static class ObjectStream
{
	/// <summary>Every valid block (any alignment), sorted by offset. Nested blocks are included.</summary>
	public static List<ObjectBlock> ScanAll( ReadOnlySpan<byte> data )
	{
		var list = new List<ObjectBlock>();
		ReadOnlySpan<byte> m1 = stackalloc byte[] { 0x3F, 0xB3, 0x4D, 0xD3 };
		ReadOnlySpan<byte> m2 = stackalloc byte[] { 0xEF, 0xBE, 0xAD, 0xDE };
		// Each magic is searched independently and its next hit cached, so the scan is linear in the buffer size.
		int nextA = NextIndex( data, m1, 0 ), nextB = NextIndex( data, m2, 0 );
		while ( true )
		{
			int next;
			if ( nextA < 0 && nextB < 0 ) break;
			if ( nextB < 0 || (nextA >= 0 && nextA <= nextB) ) { next = nextA; nextA = NextIndex( data, m1, next + 1 ); }
			else { next = nextB; nextB = NextIndex( data, m2, next + 1 ); }
			if ( next + 16 > data.Length ) continue;
			if ( ObjectBlock.TryRead( data, next, out var b ) ) list.Add( b );
		}
		return list;
	}

	static int NextIndex( ReadOnlySpan<byte> data, ReadOnlySpan<byte> magic, int from )
	{
		if ( from >= data.Length ) return -1;
		int i = data[from..].IndexOf( magic );
		return i < 0 ? -1 : from + i;
	}

	/// <summary>Top-level blocks with their children attached (containment nesting).</summary>
	public static List<ObjectBlock> Tree( ReadOnlySpan<byte> data ) => Nest( ScanAll( data ) );

	public static List<ObjectBlock> Nest( List<ObjectBlock> flat )
	{
		var roots = new List<ObjectBlock>();
		var stack = new Stack<ObjectBlock>();
		foreach ( var b in flat )
		{
			while ( stack.Count > 0 && b.Offset >= stack.Peek().End ) stack.Pop();
			if ( stack.Count > 0 && b.End <= stack.Peek().End ) stack.Peek().Children.Add( b );
			else roots.Add( b );
			stack.Push( b );
		}
		return roots;
	}

	public static IEnumerable<ObjectBlock> Flatten( IEnumerable<ObjectBlock> blocks )
	{
		foreach ( var b in blocks )
		{
			yield return b;
			foreach ( var c in Flatten( b.Children ) ) yield return c;
		}
	}

	static int IndexOfMagic( ReadOnlySpan<byte> data, int from )
	{
		ReadOnlySpan<byte> m1 = stackalloc byte[] { 0x3F, 0xB3, 0x4D, 0xD3 };
		ReadOnlySpan<byte> m2 = stackalloc byte[] { 0xEF, 0xBE, 0xAD, 0xDE };
		var s = data[from..];
		int a = s.IndexOf( m1 ), b = s.IndexOf( m2 );
		if ( a < 0 ) return b < 0 ? -1 : from + b;
		if ( b < 0 ) return from + a;
		return from + Math.Min( a, b );
	}
}

/// <summary>Sequential reader over a block payload with helpers for the Northlight primitive encodings.</summary>
public ref struct PayloadReader
{
	readonly ReadOnlySpan<byte> _data;
	public int Position;
	public readonly int End;

	public PayloadReader( ReadOnlySpan<byte> data, ObjectBlock block )
	{
		_data = data; Position = block.PayloadOffset; End = block.PayloadOffset + block.PayloadLength;
	}

	public int Remaining => End - Position;
	public bool AtEnd => Position == End;

	void Need( int n ) { if ( Position + n > End ) throw new FormatException( $"payload overrun at {Position} (+{n} > {End})" ); }

	public uint U32() { Need( 4 ); var v = BinaryPrimitives.ReadUInt32LittleEndian( _data[Position..] ); Position += 4; return v; }
	public int I32() => (int)U32();
	public ulong U64() { Need( 8 ); var v = BinaryPrimitives.ReadUInt64LittleEndian( _data[Position..] ); Position += 8; return v; }
	public float F32() { Need( 4 ); var v = BinaryPrimitives.ReadSingleLittleEndian( _data[Position..] ); Position += 4; return v; }
	public bool Bool() { Need( 1 ); return _data[Position++] != 0; }
	public void Skip( int n ) { Need( n ); Position += n; }
	public byte[] Bytes( int n ) { Need( n ); var b = _data.Slice( Position, n ).ToArray(); Position += n; return b; }

	/// <summary><c>r::String</c>: u32 length + bytes (not NUL-terminated).</summary>
	public string Str( int max = 4096 )
	{
		int len = I32();
		if ( len < 0 || len > max ) throw new FormatException( $"implausible string length {len} at {Position - 4}" );
		Need( len );
		var s = Encoding.UTF8.GetString( _data.Slice( Position, len ) );
		Position += len;
		return s;
	}

	/// <summary>A nested block starts here? (Members like r::ResourceID are wrapped in their own context.)</summary>
	public bool PeekBlock( out ObjectBlock block )
	{
		if ( ObjectBlock.TryRead( _data, Position, out block ) && block.End <= End ) return true;
		block = null; return false;
	}

	/// <summary>Enter a nested block: returns a reader over its payload and advances this reader past it.</summary>
	public PayloadReader Enter( out ObjectBlock block )
	{
		if ( !PeekBlock( out block ) ) throw new FormatException( $"expected nested block at {Position}" );
		var r = new PayloadReader( _data, block );
		Position = block.End;
		return r;
	}

	/// <summary><c>r::ResourceID</c> member: nested block whose payload is one u64 (FNV-1a-64 of the resource path).</summary>
	public ulong ResourceId()
	{
		if ( PeekBlock( out _ ) )
		{
			var r = Enter( out var b );
			if ( b.PayloadLength < 8 ) throw new FormatException( $"ResourceID block too short ({b.PayloadLength}) at {b.Offset}" );
			return r.U64();
		}
		return U64(); // compact stream mode
	}
}

/// <summary>
/// <c>content::StaticObject</c> — one placed static mesh. Field order and version gates come from the executable's
/// BufferedMemoryStream reader at 0x140b65620 (FileStream twin 0x140339720, JSON writer 0x140b673d0 for the names).
/// Class version range accepted by this build: 10..19 (0x13 is current).
/// </summary>
public sealed class StaticObject
{
	public const string TypeName = "content::StaticObject";
	public const int MinVersion = 10, MaxVersion = 19;

	public ObjectBlock Block;
	public float[] Transform = new float[12];      // Matrix4x3: 12 floats as stored (see Rows/Translation)
	public ulong StreamedCollisionPackage;         // m_ridStreamedCollisionPackage
	public ulong RenderMesh;                       // m_ridRenderMesh
	public uint Flags;                             // m_uFlags.uFlags (v>=4)
	public bool IsReflectionObject;                // v>=11
	public uint TransparentRenderClass = 2;        // v>=12
	public float TransparentRenderOffset;          // v>=12
	public uint UmbraId = 0xFFFFFFFF;              // v>=13
	public byte[] HierarchyLodParent;              // m_pHierarchyLODParent GlobalID (v>=14), raw bytes
	public bool IsHierarchyLodMesh;                // v>=14
	public string MaterialSet = "";                // v>=15 (runtime keeps only the StringHash64)
	public float LodScaleOverride = 1f;            // v>=17
	public int TrailingBytes;                      // payload bytes we did not understand (0 when the schema fits)

	/// <summary>Rows 0..2 of the stored matrix (3x3 part) and row 3 (translation), as 4 rows of 3.</summary>
	public float[] Row( int i ) => new[] { Transform[i * 3], Transform[i * 3 + 1], Transform[i * 3 + 2] };
	public float[] Translation => Row( 3 );

	public static bool IsStaticObjectBlock( ObjectBlock b ) => TypeIds.Is( b.TypeCrc, TypeName );

	/// <summary>
	/// Structural test independent of the CRC variant: 48 bytes of matrix followed by two 32-byte ResourceID blocks.
	/// </summary>
	public static bool LooksStructurallyLikeStaticObject( ReadOnlySpan<byte> data, ObjectBlock b )
	{
		if ( b.ClassVersion < MinVersion || b.ClassVersion > MaxVersion ) return false;
		if ( b.PayloadLength < 48 + 32 + 32 + 4 ) return false;
		if ( !ObjectBlock.TryRead( data, b.PayloadOffset + 48, out var r1 ) || r1.PayloadLength != 8 ) return false;
		if ( !ObjectBlock.TryRead( data, r1.End, out var r2 ) || r2.PayloadLength != 8 || r2.TypeCrc != r1.TypeCrc ) return false;
		return true;
	}

	/// <summary>Bytes before the matrix in the records parsed so far (first value seen), for the log.</summary>
	public static int ObservedPrefix = -1;

	public static bool TryParse( ReadOnlySpan<byte> data, ObjectBlock block, out StaticObject so, out string error )
	{
		so = null; error = null;

		// Locate the two r::ResourceID children; the 48-byte Matrix4x3 sits right before the first one and anything
		// before that (base class fields, GlobalID) is skipped. Falls back to "matrix at payload start".
		int matrixAt = block.PayloadOffset, afterRids = -1;
		ulong rid1 = 0, rid2 = 0;
		var payload = data.Slice( block.PayloadOffset, block.PayloadLength );
		int rel = FindNested( payload, 0 );
		while ( rel >= 0 )
		{
			if ( ObjectBlock.TryRead( data, block.PayloadOffset + rel, out var r1 ) && r1.PayloadLength == 8 && r1.Offset - 48 >= block.PayloadOffset
				&& ObjectBlock.TryRead( data, r1.End, out var r2 ) && r2.PayloadLength == 8 && r2.TypeCrc == r1.TypeCrc )
			{
				matrixAt = r1.Offset - 48;
				rid1 = BinaryPrimitives.ReadUInt64LittleEndian( data[r1.PayloadOffset..] );
				rid2 = BinaryPrimitives.ReadUInt64LittleEndian( data[r2.PayloadOffset..] );
				afterRids = r2.End;
				break;
			}
			rel = FindNested( payload, rel + 1 );
		}
		if ( afterRids < 0 ) { error = "no ResourceID pair found"; return false; }
		if ( ObservedPrefix < 0 ) ObservedPrefix = matrixAt - block.PayloadOffset;

		// GlobalID's wire size is not visible in the exe; try 8 then 16 and keep whichever consumes the payload exactly.
		StaticObject best = null;
		foreach ( int gidSize in new[] { 8, 16, 0 } )
		{
			try
			{
				var cand = Parse( data, block, matrixAt, rid1, rid2, afterRids, gidSize );
				if ( cand.TrailingBytes == 0 ) { so = cand; return true; }
				if ( best is null || cand.TrailingBytes < best.TrailingBytes ) best = cand;
			}
			catch ( FormatException e ) { error ??= e.Message; }
		}
		if ( best is not null ) { so = best; return true; }
		return false;
	}

	static int FindNested( ReadOnlySpan<byte> payload, int from )
	{
		if ( from >= payload.Length ) return -1;
		ReadOnlySpan<byte> m = stackalloc byte[] { 0x3F, 0xB3, 0x4D, 0xD3 };
		int i = payload[from..].IndexOf( m );
		return i < 0 ? -1 : from + i;
	}

	static StaticObject Parse( ReadOnlySpan<byte> data, ObjectBlock block, int matrixAt, ulong rid1, ulong rid2, int afterRids, int gidSize )
	{
		int v = block.ClassVersion;
		var so = new StaticObject { Block = block, StreamedCollisionPackage = rid1, RenderMesh = rid2 };
		for ( int i = 0; i < 12; i++ ) so.Transform[i] = BinaryPrimitives.ReadSingleLittleEndian( data[(matrixAt + i * 4)..] );

		var r = new PayloadReader( data, block ) { Position = afterRids };
		if ( v >= 4 ) so.Flags = r.U32();
		if ( v >= 11 ) so.IsReflectionObject = r.Bool();
		if ( v >= 12 ) { so.TransparentRenderClass = r.U32(); so.TransparentRenderOffset = r.F32(); }
		if ( v >= 13 ) so.UmbraId = r.U32();
		if ( v >= 14 )
		{
			if ( gidSize > 0 ) so.HierarchyLodParent = r.Bytes( gidSize );
			so.IsHierarchyLodMesh = r.Bool();
		}
		if ( v >= 15 ) so.MaterialSet = r.Str( 256 );
		if ( v >= 17 ) so.LodScaleOverride = r.F32();
		so.TrailingBytes = r.Remaining;
		return so;
	}
}

/// <summary>
/// <c>content::GenericEntity</c> (reader 0x140be0ac0): base-class block (<c>r::ContentEntityBase</c>), Matrix4x3,
/// then (v>=2) the blueprint path string. Only the transform and blueprint are extracted; the component list is
/// GlobalID references into the pool and needs the pool map to resolve.
/// </summary>
public sealed class GenericEntity
{
	public const string TypeName = "content::GenericEntity";
	public ObjectBlock Block;
	public float[] Transform = new float[12];
	public string Blueprint = "";

	public static bool TryParse( ReadOnlySpan<byte> data, ObjectBlock block, out GenericEntity ge )
	{
		ge = null;
		try
		{
			var r = new PayloadReader( data, block );
			if ( r.PeekBlock( out _ ) ) r.Enter( out _ ); // ContentEntityBase
			var e = new GenericEntity { Block = block };
			for ( int i = 0; i < 12; i++ ) e.Transform[i] = r.F32();
			if ( block.ClassVersion >= 2 && r.Remaining >= 4 ) e.Blueprint = r.Str( 1024 );
			ge = e; return true;
		}
		catch ( FormatException ) { return false; }
	}
}

/// <summary>A resolved static-mesh placement: what the scene loader spawns.</summary>
public sealed class StaticPlacement
{
	public StaticObject Object;
	public string MeshPath;          // resolved from m_ridRenderMesh, or null when the hash is unknown
	public string CollisionPath;     // resolved from m_ridStreamedCollisionPackage, or null
	public override string ToString() => $"{MeshPath ?? ("0x" + Object.RenderMesh.ToString( "X16" ))} @ ({string.Join( ",", Object.Translation.Select( f => f.ToString( "0.##" ) ) )}) v{Object.Block?.ClassVersion}";
}

/// <summary>
/// Extracts <see cref="StaticObject"/>s from a level part and resolves their r::ResourceID hashes (StringHash64 =
/// FNV-1a-64 of the resource path) against the package file list.
/// </summary>
public sealed class StaticObjectExtractor
{
	readonly Dictionary<ulong, string> _byHash = new();

	public StaticObjectExtractor( IEnumerable<string> knownPaths )
	{
		foreach ( var path in knownPaths )
			foreach ( var v in Fnv.PathVariants( path ) )
				_byHash.TryAdd( Fnv.Hash64( v ), path );
	}

	public int KnownHashCount => _byHash.Count;

	public string Resolve( ulong rid ) => rid != 0 && _byHash.TryGetValue( rid, out var p ) ? p : null;

	public readonly record struct Stats( int Blocks, int StaticObjects, int ByCrc, int ByStructure, int ParseFailures );

	/// <summary>Hex of the first few StaticObject records, for the log when nothing resolves.</summary>
	public List<string> Samples { get; } = new();
	public List<ulong> UnresolvedRids { get; } = new();

	public List<StaticPlacement> Extract( ReadOnlySpan<byte> data, out Stats stats )
	{
		var result = new List<StaticPlacement>();
		int blocks = 0, byCrc = 0, byStructure = 0, failures = 0;
		foreach ( var b in ObjectStream.ScanAll( data ) )
		{
			blocks++;
			bool crc = StaticObject.IsStaticObjectBlock( b );
			if ( !crc && !StaticObject.LooksStructurallyLikeStaticObject( data, b ) ) continue;
			if ( Samples.Count < 3 )
				Samples.Add( $"{b.TypeName} v{b.ClassVersion} len {b.TotalLength}: {Convert.ToHexString( data.Slice( b.Offset, Math.Min( b.TotalLength, 224 ) ) )}" );
			if ( !StaticObject.TryParse( data, b, out var so, out _ ) ) { failures++; continue; }
			if ( crc ) byCrc++; else byStructure++;

			var mesh = Resolve( so.RenderMesh );
			var collision = Resolve( so.StreamedCollisionPackage );
			if ( mesh is null && collision is not null && collision.EndsWith( ".binfbx", StringComparison.OrdinalIgnoreCase ) ) { (mesh, collision) = (collision, null); (so.RenderMesh, so.StreamedCollisionPackage) = (so.StreamedCollisionPackage, so.RenderMesh); }
			if ( mesh is null && UnresolvedRids.Count < 8 ) UnresolvedRids.Add( so.RenderMesh );
			result.Add( new StaticPlacement { Object = so, MeshPath = mesh, CollisionPath = collision } );
		}
		stats = new Stats( blocks, result.Count, byCrc, byStructure, failures );
		return result;
	}

	/// <summary>
	/// Interpret the stored Matrix4x3 as a <see cref="FoundTransform"/>. Northlight's Matrix4x3 is stored as four rows of
	/// three (three axis rows then the translation) — row 3 being the position is verified by the probe's plausibility
	/// report; if real data shows the translation in the first three floats, flip <see cref="TranslationLast"/>.
	/// </summary>
	public static bool TranslationLast = true;

	public static FoundTransform ToTransform( StaticObject so )
	{
		var m = so.Transform;
		var t = new FoundTransform { Offset = so.Block?.PayloadOffset ?? 0, Layout = "4x3" };
		int rot0 = TranslationLast ? 0 : 3, pos0 = TranslationLast ? 9 : 0;
		for ( int i = 0; i < 3; i++ ) t.Position[i] = m[pos0 + i];
		for ( int r = 0; r < 3; r++ )
		{
			float x = m[rot0 + r * 3], y = m[rot0 + r * 3 + 1], z = m[rot0 + r * 3 + 2];
			float len = MathF.Sqrt( x * x + y * y + z * z );
			t.Scale[r] = len;
			if ( len > 1e-6f ) { x /= len; y /= len; z /= len; }
			t.Rotation[r * 3] = x; t.Rotation[r * 3 + 1] = y; t.Rotation[r * 3 + 2] = z;
		}
		return t;
	}
}
