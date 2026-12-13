using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Control.Formats;

/// <summary>
/// The <c>.packmeta</c> next to each package: the resource database for the files in that package. Observed layout
/// (ep100-000-generic.packmeta, 6,099,233 bytes):
///
/// <code>
/// u32 count          (0x2790 = 10128)
/// u32 one
/// u32 count again
/// u32 namesBytes     (0x0E06A5)
/// char names[namesBytes]   NUL separated paths with backslashes, e.g. data\objects\...\foo.binfbx
/// ...records...      contain the 64-bit r::ResourceIDs the level files reference
/// </code>
///
/// The record layout is not documented anywhere, so this class is deliberately structure-agnostic: it finds the
/// names, then locates every id from a wanted set inside the record region and tries a handful of ways to pair an id
/// with a name index, keeping the pairing that produces the most mesh paths for mesh ids. It also produces a
/// diagnostic description so the real layout can be read off a log.
/// </summary>
public sealed class PackMetaFile
{
	public string Source { get; private set; }
	public int Count { get; private set; }
	public int NamesBytes { get; private set; }
	public int RecordsStart { get; private set; }
	public byte[] Data { get; private set; }
	public List<string> Names { get; } = new();
	/// <summary>Byte offset of each name inside the file (for "offset into the name block" layouts).</summary>
	public List<int> NameOffsets { get; } = new();
	public string ParseNote { get; private set; } = "";

	public ReadOnlySpan<byte> Records => Data.AsSpan( RecordsStart );

	public static PackMetaFile Parse( string source, byte[] bytes )
	{
		var pm = new PackMetaFile { Source = source, Data = bytes };
		if ( bytes.Length < 16 ) { pm.ParseNote = "too short"; return pm; }

		pm.Count = BinaryPrimitives.ReadInt32LittleEndian( bytes );
		int one = BinaryPrimitives.ReadInt32LittleEndian( bytes.AsSpan( 4 ) );
		int count2 = BinaryPrimitives.ReadInt32LittleEndian( bytes.AsSpan( 8 ) );
		pm.NamesBytes = BinaryPrimitives.ReadInt32LittleEndian( bytes.AsSpan( 12 ) );

		int pos = 16;
		int limit = pm.NamesBytes > 0 && 16 + (long)pm.NamesBytes <= bytes.Length ? 16 + pm.NamesBytes : bytes.Length;

		// NUL-separated names; stop at count or when the next byte is not printable.
		while ( pos < limit && pm.Names.Count < pm.Count )
		{
			int start = pos;
			while ( pos < limit && bytes[pos] != 0 ) pos++;
			if ( pos == start ) break;
			bool printable = true;
			for ( int i = start; i < pos; i++ ) if ( bytes[i] < 0x20 || bytes[i] >= 0x7F ) { printable = false; break; }
			if ( !printable ) { pos = start; break; }
			pm.Names.Add( Encoding.ASCII.GetString( bytes, start, pos - start ) );
			pm.NameOffsets.Add( start - 16 );
			pos++; // NUL
		}

		// If the names were length-prefixed instead, fall back to the generic scanner.
		if ( pm.Names.Count < Math.Max( 1, pm.Count / 2 ) )
		{
			pm.Names.Clear(); pm.NameOffsets.Clear();
			foreach ( var s in StringScanner.Scan( bytes.AsSpan( 16, Math.Max( 0, limit - 16 ) ), 4 ) )
			{
				pm.Names.Add( s.Value );
				pm.NameOffsets.Add( s.Offset + (s.LengthPrefixed ? 4 : 0) );
			}
			pos = limit;
			pm.ParseNote = "names via scanner";
		}

		pm.RecordsStart = pm.NamesBytes > 0 && 16 + (long)pm.NamesBytes <= bytes.Length ? 16 + pm.NamesBytes : pos;
		pm.ParseNote += $" header count={pm.Count} one={one} count2={count2} namesBytes={pm.NamesBytes} names parsed={pm.Names.Count} consumed={pos - 16} records={bytes.Length - pm.RecordsStart} bytes ({(pm.Count > 0 ? (double)(bytes.Length - pm.RecordsStart) / pm.Count : 0):0.00}/entry)";
		return pm;
	}

	/// <summary>Every offset in the record region holding one of <paramref name="ids"/> as little-endian u64.</summary>
	public List<(int Offset, ulong Id)> FindIds( HashSet<ulong> ids )
	{
		var hits = new List<(int, ulong)>();
		var span = Data.AsSpan();
		for ( int i = RecordsStart; i + 8 <= span.Length; i++ )
		{
			ulong v = BinaryPrimitives.ReadUInt64LittleEndian( span[i..] );
			if ( v == 0 || v == ulong.MaxValue || !ids.Contains( v ) ) continue;
			hits.Add( (i, v) );
		}
		return hits;
	}

	public delegate bool NameFilter( string name );

	public const uint Magic = 0xD34DB33F;
	public const uint ResourceIdType = 0x1BFC72D5;   // CRC-32 of "r::resourceid"
	public const uint FileRefType = 0x35AE54C1;      // payload { u32 kind; u32 fileIndex } — the record's own index in the name table
	public const uint ResourceHeaderType = 0xE974FDFF; // one per resource, 128 bytes, payload starts with { u32 nameOffset; u32 ... }

	/// <summary>Result of decoding the record region: id → name-table index.</summary>
	public Dictionary<ulong, int> IdToIndex { get; } = new();
	public string DecodeNote { get; private set; } = "";

	sealed class Obj { public int Pos; public uint Type; public int Len; public ulong U64; public int I32a; public int I32b; }

	/// <summary>All 0xD34DB33F-framed objects in [from, to), found by a 4-byte-stepped scan (robust to unknown nesting).</summary>
	List<Obj> Objects( int from, int to )
	{
		var list = new List<Obj>();
		var span = Data.AsSpan();
		for ( int q = Math.Max( 0, from ); q + 28 <= to; q += 4 )
		{
			if ( BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( q ) ) != Magic ) continue;
			int hv = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( q + 4 ) );
			int len = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( q + 8 ) );
			if ( hv < 0 || hv > 16 || len < 24 || q + len > to ) continue;
			var o = new Obj { Pos = q, Type = BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( q + 12 ) ), Len = len };
			if ( len >= 28 ) o.U64 = BinaryPrimitives.ReadUInt64LittleEndian( span.Slice( q + 20 ) );
			if ( len >= 28 ) { o.I32a = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( q + 20 ) ); o.I32b = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( q + 24 ) ); }
			list.Add( o );
		}
		return list;
	}

	/// <summary>
	/// Decode the record region. Known so far (read off hex dumps):
	/// <code>
	/// u32 nameOffset[count]     offset of each name in the name block (monotonic)
	/// u32 n (== count); u64 sortedIds[n]
	/// ...                       either u32 recordOffset[n] + records, or records straight away; records are runs of
	///                           0xD34DB33F objects: r::ResourceID (u64) and 0x35AE54C1 { kind, fileIndex }
	/// </code>
	/// Several pairings of id ↔ name index are built and the one that sends <paramref name="renderIds"/> to meshes
	/// (.binfbx) and <paramref name="collisionIds"/> to physics files (.binpx/.binapx) wins.
	/// </summary>
	public bool Decode( HashSet<ulong> renderIds, HashSet<ulong> collisionIds )
	{
		IdToIndex.Clear();
		var sb = new StringBuilder();
		var span = Data.AsSpan();
		if ( Count <= 0 || Data.Length - RecordsStart < 4 * Count + 4 ) { DecodeNote = "region too small"; return false; }

		int p = RecordsStart + 4 * Count;
		int n = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( p ) );
		if ( n != Count || p + 4 + 8L * n > Data.Length ) { DecodeNote = $"no sorted id array (n={n})"; return false; }
		var sorted = new ulong[n];
		for ( int i = 0; i < n; i++ ) sorted[i] = BinaryPrimitives.ReadUInt64LittleEndian( span.Slice( p + 4 + 8 * i ) );
		int a = p + 4 + 8 * n; // end of the sorted ids
		sb.Append( $"after sorted ids (rec+{a - RecordsStart}): {Convert.ToHexString( span.Slice( a, Math.Min( 96, Data.Length - a ) ) )}" );

		var candidates = new List<(string Name, Dictionary<ulong, int> Map)>();

		// H0: u32 array parallel to the sorted ids holding name indices.
		if ( a + 4L * n <= Data.Length )
		{
			var map = new Dictionary<ulong, int>();
			bool ok = true;
			for ( int i = 0; i < n && ok; i++ )
			{
				int v = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( a + 4 * i ) );
				if ( v < 0 || v >= Count ) ok = false; else map.TryAdd( sorted[i], v );
			}
			if ( ok ) candidates.Add( ("u32 index[] after sorted ids", map) );
		}

		// H0b: u32 array parallel to the sorted ids holding name *offsets* (what the real files have).
		if ( a + 4L * n <= Data.Length )
		{
			var map = new Dictionary<ulong, int>();
			int miss = 0;
			for ( int i = 0; i < n; i++ )
			{
				int v = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( a + 4 * i ) );
				int idx = v >= 0 && v < NamesBytes ? NameOffsets.BinarySearch( v ) : -1;
				if ( idx < 0 ) miss++; else map.TryAdd( sorted[i], idx );
			}
			if ( miss < n / 10 ) candidates.Add( ($"u32 nameOffset[] after sorted ids ({miss} misses)", map) );
			else sb.Append( $"; u32[] after sorted ids is not name offsets ({miss}/{n} misses)" );
		}

		// Optional record offset table after the sorted ids (with or without a leading count).
		int[] recOff = null; int recBase = -1;
		foreach ( int lead in new[] { 0, 4 } )
		{
			int tableAt = a + lead;
			if ( tableAt + 4L * n > Data.Length ) continue;
			var offs = new int[n]; bool mono = true;
			for ( int i = 0; i < n; i++ ) { offs[i] = BinaryPrimitives.ReadInt32LittleEndian( span.Slice( tableAt + 4 * i ) ); if ( offs[i] < 0 || (i > 0 && offs[i] < offs[i - 1]) ) { mono = false; break; } }
			if ( !mono ) continue;
			int b0 = tableAt + 4 * n;
			for ( int lead2 = 0; lead2 <= 8 && recBase < 0; lead2 += 4 )
				for ( int k = 0; k <= 16 && recBase < 0; k += 4 )
				{
					bool ok = true;
					for ( int i = 0; i < Math.Min( 8, n ) && ok; i++ ) { long at = (long)b0 + lead2 + offs[i] + k; ok = at + 4 <= Data.Length && BinaryPrimitives.ReadUInt32LittleEndian( span.Slice( (int)at ) ) == Magic; }
					if ( ok ) { recBase = b0 + lead2; recOff = offs; }
				}
			if ( recBase >= 0 ) { sb.Append( $"; record offsets after sorted ids (lead {lead}), data at rec+{recBase - RecordsStart}" ); break; }
		}

		// Walk the objects once.
		int walkFrom = recBase >= 0 ? recBase : a;
		var objs = Objects( walkFrom, Data.Length );
		int rids = objs.Count( o => o.Type == ResourceIdType ), refs = objs.Count( o => o.Type == FileRefType );
		var typeHist = objs.GroupBy( o => o.Type ).OrderByDescending( g => g.Count() ).Take( 8 ).Select( g => $"{g.Key:X8}×{g.Count()}" );
		sb.Append( $"; objects from rec+{walkFrom - RecordsStart}: {objs.Count} ({string.Join( " ", typeHist )}), first at rec+{(objs.Count > 0 ? objs[0].Pos - RecordsStart : -1)}, sequence {string.Join( " ", objs.Take( 10 ).Select( o => $"{o.Type:X8}/{o.Len}" ) )}" );

		if ( recBase >= 0 )
		{
			// H1: record j ↔ sortedIds[j]; name from the file ref inside. H2: record i ↔ name i; id from the rid inside.
			var h1 = new Dictionary<ulong, int>(); var h2 = new Dictionary<ulong, int>();
			int oi = 0;
			for ( int j = 0; j < n; j++ )
			{
				long rs = (long)recBase + recOff[j], re = j + 1 < n ? (long)recBase + recOff[j + 1] : Data.Length;
				while ( oi < objs.Count && objs[oi].Pos < rs ) oi++;
				ulong firstRid = 0; int firstRef = -1;
				for ( int t = oi; t < objs.Count && objs[t].Pos < re; t++ )
				{
					if ( objs[t].Type == ResourceIdType && firstRid == 0 ) firstRid = objs[t].U64;
					if ( objs[t].Type == FileRefType && firstRef < 0 ) firstRef = objs[t].I32b;
				}
				if ( firstRef >= 0 && firstRef < Count ) h1.TryAdd( sorted[j], firstRef );
				if ( firstRid != 0 ) h2.TryAdd( firstRid, j );
			}
			candidates.Add( ("record j ↔ sorted id j, name = file ref", h1) );
			candidates.Add( ("record i ↔ name i, id = first rid", h2) );
		}

		// H3: sequential runs without offsets: each file ref pairs with the nearest preceding rid run's first id.
		{
			var h3 = new Dictionary<ulong, int>(); var h4 = new Dictionary<ulong, int>();
			ulong runFirst = 0; bool inRun = false; int recordIndex = 0;
			foreach ( var o in objs )
			{
				if ( o.Type == ResourceIdType ) { if ( !inRun ) { runFirst = o.U64; inRun = true; } }
				else if ( o.Type == FileRefType )
				{
					if ( inRun && o.I32b >= 0 && o.I32b < Count ) h3.TryAdd( runFirst, o.I32b );
					if ( inRun && recordIndex < Count ) { h4.TryAdd( runFirst, recordIndex ); recordIndex++; }
					inRun = false;
				}
			}
			candidates.Add( ("sequential: rid run → following file ref", h3) );
			candidates.Add( ("sequential: k-th rid run → name k", h4) );
		}

		// H5: 0xE974FDFF resource headers: payload starts with the name offset; an id somewhere inside the payload.
		{
			var h5 = new Dictionary<ulong, int>();
			var wanted = new HashSet<ulong>( renderIds ); wanted.UnionWith( collisionIds );
			int headers = 0; string firstHex = null; var idOffsets = new Dictionary<int, int>();
			foreach ( var o in objs )
			{
				if ( o.Type != ResourceHeaderType ) continue;
				headers++;
				firstHex ??= Convert.ToHexString( span.Slice( o.Pos, Math.Min( o.Len, Data.Length - o.Pos ) ) );
				int idx = o.I32a >= 0 && o.I32a < NamesBytes ? NameOffsets.BinarySearch( o.I32a ) : -1;
				if ( idx < 0 ) continue;
				for ( int q = o.Pos + 20; q + 8 <= o.Pos + o.Len; q += 4 )
				{
					ulong v = BinaryPrimitives.ReadUInt64LittleEndian( span.Slice( q ) );
					if ( v == 0 || !wanted.Contains( v ) ) continue;
					h5.TryAdd( v, idx );
					idOffsets[q - o.Pos] = idOffsets.GetValueOrDefault( q - o.Pos ) + 1;
				}
			}
			sb.Append( $"; resource headers {headers}, first: {firstHex}; wanted ids inside headers at {string.Join( " ", idOffsets.OrderByDescending( kv => kv.Value ).Take( 4 ).Select( kv => $"+{kv.Key}×{kv.Value}" ) )}" );
			if ( h5.Count > 0 ) candidates.Add( ("E974FDFF header: nameOffset + id in payload", h5) );
		}

		// Score: render ids must land on meshes, collision ids on physics files.
		(string Name, int Good, int Bad, int Size) best = (null, 0, int.MaxValue, 0);
		Dictionary<ulong, int> bestMap = null;
		foreach ( var (name, map) in candidates )
		{
			int good = 0, bad = 0;
			foreach ( var id in renderIds ) if ( map.TryGetValue( id, out var ix ) ) { if ( Names[ix].EndsWith( ".binfbx", StringComparison.OrdinalIgnoreCase ) ) good++; else bad++; }
			foreach ( var id in collisionIds ) if ( map.TryGetValue( id, out var ix ) ) { if ( Names[ix].EndsWith( "px", StringComparison.OrdinalIgnoreCase ) ) good++; else bad++; }
			int distinct = map.Values.Distinct().Count();
			sb.Append( $"; [{name}] {map.Count} ids ({distinct} distinct names): good {good} bad {bad}" );
			if ( good > best.Good && bad <= good / 5 && distinct > 1 ) { best = (name, good, bad, map.Count); bestMap = map; }
		}

		if ( bestMap is not null )
		{
			foreach ( var kv in bestMap ) IdToIndex.TryAdd( kv.Key, kv.Value );
			sb.Append( $" → using [{best.Name}]" );
		}
		sb.Append( $"; tail objects {string.Join( " ", objs.TakeLast( 6 ).Select( o => $"{o.Type:X8}/{o.Len}:{o.I32a},{o.I32b}" ) )}" );
		DecodeNote = sb.ToString();
		return IdToIndex.Count > 0;
	}

	/// <summary>Resolve wanted ids through the decoded table. Returns how many were added.</summary>
	public int Resolve( HashSet<ulong> renderIds, HashSet<ulong> collisionIds, Dictionary<ulong, string> table, out string report )
	{
		if ( IdToIndex.Count == 0 && !Decode( renderIds, collisionIds ) ) { report = $"{System.IO.Path.GetFileName( Source )}: no decode ({DecodeNote})"; return 0; }
		int added = 0, found = 0;
		var exts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var id in renderIds.Concat( collisionIds ) )
		{
			if ( !IdToIndex.TryGetValue( id, out var idx ) || idx < 0 || idx >= Names.Count ) continue;
			found++;
			var ext = System.IO.Path.GetExtension( Names[idx] );
			exts[ext] = exts.GetValueOrDefault( ext ) + 1;
			if ( table.TryAdd( id, Names[idx] ) ) added++;
		}
		report = $"{System.IO.Path.GetFileName( Source )}: {IdToIndex.Count} ids in table; {found} of the level's ids found ({string.Join( " ", exts.Select( kv => $"{kv.Key}×{kv.Value}" ) )}); {DecodeNote}";
		return added;
	}

	/// <summary>Hex dumps around the first hits, for reading the real layout off a log.</summary>
	public string Describe( List<(int Offset, ulong Id)> hits )
	{
		var sb = new StringBuilder();
		sb.Append( $"{System.IO.Path.GetFileName( Source )}:{ParseNote}; names e.g. {string.Join( " | ", Names.Take( 3 ) )}" );
		sb.Append( $"; records head {Hex( RecordsStart, 96 )}" );
		sb.Append( $"; tail {Hex( Data.Length - 48, 48 )}" );
		foreach ( var (off, id) in hits.Take( 3 ) )
			sb.Append( $"; hit 0x{id:X16} @{off} (rec+{off - RecordsStart}): {Hex( off - 40, 40 )} [{Hex( off, 8 )}] {Hex( off + 8, 40 )}" );
		if ( hits.Count > 1 )
		{
			var deltas = hits.Zip( hits.Skip( 1 ), ( a, b ) => b.Offset - a.Offset ).Take( 12 );
			sb.Append( $"; deltas {string.Join( " ", deltas )}" );
		}
		return sb.ToString();
	}

	string Hex( int start, int len )
	{
		start = Math.Max( 0, start );
		len = Math.Min( len, Data.Length - start );
		return len <= 0 ? "" : Convert.ToHexString( Data.AsSpan( start, len ) );
	}
}
