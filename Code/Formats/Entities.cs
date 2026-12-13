using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Control.Formats;

/// <summary>
/// Mesh placements that are not <c>content::StaticObject</c>s: <c>content::GenericEntity</c> (world Matrix4x3 +
/// component GlobalID list, in <c>cid_genericentity.bin</c>) owning <c>content::MeshComponent</c>s (r::ResourceID of
/// the mesh, in <c>cid_genericcomponent.bin</c>). Both parts are object pools keyed by GlobalID; the wire form of a
/// GlobalID and where the pool stores it are not documented, so this class tries the plausible layouts (a header
/// table of ids in record order, or an id inline before/after each record; 8 or 16 bytes) and keeps the one under
/// which the entities' component references actually resolve. Every decision is written to <see cref="Report"/>.
/// </summary>
public sealed class EntityPlacementExtractor
{
	public sealed class Placement
	{
		public float[] Transform;      // entity Matrix4x3, same layout as StaticObject.Transform
		public ulong MeshRid;
		public string Blueprint;
		public int ComponentCount;
	}

	public sealed class Light
	{
		public float[] Transform;
		public string Kind;            // point / spot / area
		public string Blueprint = "";
		public byte[] Colour8 = { 255, 255, 255, 255 }; // the four colour bytes as stored
		public float[] Colour = { 1, 1, 1 };
		public float Intensity = 1;
		public float RadiusMetres;     // metres as stored (0 = not given: derive from the intensity)
		public float ConeOuter = 40, ConeInner = 30;
		public bool Decoded;           // colour + intensity read from the record
		public byte[] Fixed = Array.Empty<byte>();  // after the base-class block, up to the first nested block
		public byte[] Tail = Array.Empty<byte>();   // after that nested block, up to the record trailer
	}

	/// <summary>0 = decide from the data (warm lights outnumber cold ones), 1 = bytes are R,G,B,A, 2 = B,G,R,A.</summary>
	public int ColourOrder;

	public readonly List<Placement> Placements = new();
	public readonly List<Light> Lights = new();
	public readonly List<string> Report = new();
	public int LightComponents;

	public int Entities, EntitiesWithComponents, ComponentRefs, ComponentRefsResolved, MeshComponents, MeshComponentsWithRid, TransformComponents;

	sealed class Pool
	{
		public List<ObjectBlock> Roots;
		public byte[] HeaderHex;
		/// <summary>Candidate id maps (where the record's GlobalID might be stored) → root index.</summary>
		public Dictionary<string, Dictionary<ulong, int>> By8 = new();
		public Dictionary<string, Dictionary<(ulong, ulong), int>> By16 = new();
	}

	static bool IsType( ObjectBlock b, string name ) => TypeIds.Is( b.TypeCrc, name );

	static void Add8( Pool pool, string where, ReadOnlySpan<byte> data, int at, int root )
	{
		if ( at < 0 || at + 8 > data.Length ) return;
		if ( !pool.By8.TryGetValue( where, out var m ) ) pool.By8[where] = m = new();
		m.TryAdd( BinaryPrimitives.ReadUInt64LittleEndian( data[at..] ), root );
	}
	static void Add16( Pool pool, string where, ReadOnlySpan<byte> data, int at, int root )
	{
		if ( at < 0 || at + 16 > data.Length ) return;
		if ( !pool.By16.TryGetValue( where, out var m ) ) pool.By16[where] = m = new();
		m.TryAdd( (BinaryPrimitives.ReadUInt64LittleEndian( data[at..] ), BinaryPrimitives.ReadUInt64LittleEndian( data[(at + 8)..] )), root );
	}

	Pool ReadPool( ReadOnlySpan<byte> data, string name )
	{
		var pool = new Pool { Roots = ObjectStream.Tree( data ), HeaderHex = data[..Math.Min( 64, data.Length )].ToArray() };
		if ( pool.Roots.Count == 0 ) { Report.Add( $"{name}: no records" ); return pool; }

		int first = pool.Roots[0].Offset;
		var gaps = new Dictionary<int, int>();
		for ( int i = 1; i < pool.Roots.Count; i++ ) { int g = pool.Roots[i].Offset - pool.Roots[i - 1].End; gaps[g] = gaps.GetValueOrDefault( g ) + 1; }
		int tail = data.Length - pool.Roots[^1].End;
		var typeHist = pool.Roots.GroupBy( r => r.TypeName ).OrderByDescending( g => g.Count() ).Take( 6 ).Select( g => $"{g.Key}×{g.Count()}" );
		Report.Add( $"{name}: {pool.Roots.Count} top-level records ({string.Join( " ", typeHist )}), first at {first}, gaps {string.Join( " ", gaps.OrderByDescending( kv => kv.Value ).Take( 5 ).Select( kv => $"{kv.Key}×{kv.Value}" ) )}, tail {tail} bytes; head {Convert.ToHexString( pool.HeaderHex )}" );

		int count = data.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian( data ) : 0;
		// A: header table (u32 count; count × 8/16-byte entries) in record order.
		foreach ( int size in new[] { 8, 16 } )
		{
			if ( count <= 0 || 4 + (long)size * count != first ) continue;
			for ( int i = 0; i < count && i < pool.Roots.Count; i++ )
			{
				if ( size == 8 ) Add8( pool, "header table", data, 4 + 8 * i, i ); else Add16( pool, "header table", data, 4 + 16 * i, i );
			}
		}
		for ( int i = 0; i < pool.Roots.Count; i++ )
		{
			var r = pool.Roots[i];
			// B: inline before the record.
			Add8( pool, "before record", data, r.Offset - 8, i );
			Add16( pool, "before record", data, r.Offset - 16, i );
			// C: at the start of the payload (several offsets), and inside the first nested (base-class) block.
			foreach ( int d in new[] { 0, 4, 8, 12 } )
			{
				if ( r.PayloadLength >= d + 8 ) Add8( pool, $"payload+{d}", data, r.PayloadOffset + d, i );
				if ( r.PayloadLength >= d + 16 ) Add16( pool, $"payload+{d}", data, r.PayloadOffset + d, i );
			}
			if ( r.Children.Count > 0 )
			{
				var b = r.Children[0];
				foreach ( int d in new[] { 0, 4, 8, 12 } )
				{
					if ( b.PayloadLength >= d + 8 ) Add8( pool, $"base+{d}", data, b.PayloadOffset + d, i );
					if ( b.PayloadLength >= d + 16 ) Add16( pool, $"base+{d}", data, b.PayloadOffset + d, i );
				}
				foreach ( int d in new[] { 0, 4 } )
				{
					if ( b.End + d + 8 <= r.End ) Add8( pool, $"after base+{d}", data, b.End + d, i );
					if ( b.End + d + 16 <= r.End ) Add16( pool, $"after base+{d}", data, b.End + d, i );
				}
			}
		}
		return pool;
	}

	static float F( byte[] b, int at ) => at + 4 <= b.Length ? BinaryPrimitives.ReadSingleLittleEndian( b.AsSpan( at ) ) : float.NaN;
	static bool In( float f, float lo, float hi ) => float.IsFinite( f ) && f > lo && f < hi;

	/// <summary>
	/// Light component layout (Research pool, 1777 points / 1690 spots). After the Component base block, both kinds
	/// start with the colour as four bytes (B,G,R,A by the warm-majority test; white is FF FF FF FF) and the intensity
	/// float (points: median 1, spots: median 15, up to 5000; 30% of spots are 0 = off until scripted). Then
	/// point: <c>f32 (0/0.5/1), f32 1, f32 0.1, f32 radius m (25/75/436), u8, u8, u32, f32, u8, f32, u8[4]</c> (43 B);
	/// spot: <c>f32 (1/0.1), f32 cone full angle° (20/70/110), f32 0.1, f32 cutoff (0.001), f32 falloff exponent (2),
	/// f32 (0.5/0.25), f32, f32, u32</c> (44 B), a nested block and a 130-byte tail whose float at +20 is the range in
	/// metres (10/15, 0 = automatic). Everything is kept raw (<see cref="Light.Fixed"/>, <see cref="Light.Tail"/>) and
	/// summarised per field in the report.
	/// </summary>
	Light DecodeLight( ReadOnlySpan<byte> data, ObjectBlock r, string kind )
	{
		var light = new Light { Kind = kind };
		int from = r.Children.Count > 0 ? r.Children[0].End : r.PayloadOffset;
		int end = r.End - 4;
		int childStart = end, childEnd = end;
		if ( r.Children.Count > 1 && r.Children[1].Offset >= from && r.Children[1].End <= end ) { childStart = r.Children[1].Offset; childEnd = r.Children[1].End; }
		if ( from > childStart ) return light;
		light.Fixed = data[from..childStart].ToArray();
		light.Tail = data[childEnd..end].ToArray();
		var f = light.Fixed;
		if ( f.Length < 8 ) return light;
		light.Colour8 = f[..4];
		float intensity = F( f, 4 );
		if ( !In( intensity, -0.0001f, 1e5f ) ) return light;
		light.Intensity = intensity;
		if ( kind == "point" ) { float rad = F( f, 20 ); if ( In( rad, 0.05f, 1000f ) ) light.RadiusMetres = rad; }
		if ( kind == "spot" )
		{
			float cone = F( f, 12 );
			if ( In( cone, 0.5f, 179f ) ) { light.ConeOuter = cone / 2f; light.ConeInner = light.ConeOuter * 0.7f; }
			float range = F( light.Tail, 20 );
			if ( In( range, 0.3f, 500f ) ) light.RadiusMetres = range;
		}
		light.Decoded = true;
		return light;
	}

	/// <summary>Applies the colour byte order (auto: whichever order makes most coloured lights warm) to every light.</summary>
	void ResolveColours()
	{
		int warmRgba = 0, warmBgra = 0, grey = 0;
		foreach ( var l in Lights )
		{
			if ( !l.Decoded ) continue;
			int d = l.Colour8[0] - l.Colour8[2];
			if ( Math.Abs( d ) < 8 ) grey++; else if ( d > 0 ) warmRgba++; else warmBgra++;
		}
		bool bgra = ColourOrder == 2 || (ColourOrder == 0 && warmBgra > warmRgba);
		foreach ( var l in Lights )
		{
			var c = l.Colour8;
			l.Colour = bgra ? new[] { c[2] / 255f, c[1] / 255f, c[0] / 255f } : new[] { c[0] / 255f, c[1] / 255f, c[2] / 255f };
		}
		Report.Add( $"light colour bytes: byte0>byte2 in {warmRgba} lights, byte2>byte0 in {warmBgra}, grey {grey} → reading them as {(bgra ? "B,G,R,A" : "R,G,B,A")}{(ColourOrder == 0 ? " (auto)" : "")}" );
	}

	static string Fmt( float f ) => float.IsFinite( f ) && MathF.Abs( f ) < 1e6f && (f == 0f || MathF.Abs( f ) > 1e-5f) ? f.ToString( "0.####" ) : "·";

	/// <summary>Per 4-byte offset of the fixed block and tail of each light kind: how many distinct values and the commonest ones.</summary>
	void LightFieldStatistics()
	{
		foreach ( var kind in Lights.Select( l => l.Kind ).Distinct() )
		{
			var group = Lights.Where( l => l.Kind == kind && l.Decoded ).ToList();
			if ( group.Count == 0 ) continue;
			var sizes = group.GroupBy( l => (l.Fixed.Length, l.Tail.Length) ).OrderByDescending( g => g.Count() ).Select( g => $"{g.Key.Item1}+{g.Key.Item2}×{g.Count()}" );
			Report.Add( $"{kind} lights: {group.Count}; fixed+tail sizes {string.Join( " ", sizes.Take( 4 ) )}; colour bytes 0..3 means {string.Join( ",", Enumerable.Range( 0, 4 ).Select( i => group.Average( l => l.Colour8[i] ).ToString( "0" ) ) )}; intensity median {Median( group.Select( l => l.Intensity ) ):0.###} max {group.Max( l => l.Intensity ):0.###}; radius median {Median( group.Where( l => l.RadiusMetres > 0 ).Select( l => l.RadiusMetres ) ):0.##}" );
			foreach ( var (name, pick) in new (string, Func<Light, byte[]>)[] { ("fixed", l => l.Fixed), ("tail", l => l.Tail) } )
			{
				int len = group.Select( l => pick( l ).Length ).GroupBy( x => x ).OrderByDescending( g => g.Count() ).First().Key;
				var cols = new List<string>();
				for ( int off = 0; off + 4 <= Math.Min( len, 96 ); off += 4 )
				{
					var words = group.Select( pick ).Where( b => b.Length == len ).Select( b => BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( off ) ) ).ToList();
					var top = words.GroupBy( w => w ).OrderByDescending( g => g.Count() ).Take( 3 ).Select( g => $"{Word( g.Key )}×{g.Count()}" );
					cols.Add( $"+{off}: {words.Distinct().Count()} values [{string.Join( " ", top )}]" );
				}
				Report.Add( $"{kind} {name} ({len} B) {string.Join( "; ", cols )}" );
			}
		}
	}

	static string Word( uint w )
	{
		float f = BitConverter.Int32BitsToSingle( (int)w );
		if ( w == 0 ) return "0";
		if ( w < 0x10000 ) return $"u{w}";
		if ( float.IsFinite( f ) && MathF.Abs( f ) > 1e-4f && MathF.Abs( f ) < 1e6f ) return f.ToString( "0.####" );
		return w.ToString( "X8" );
	}

	static float Median( IEnumerable<float> xs ) { var a = xs.OrderBy( x => x ).ToArray(); return a.Length == 0 ? 0 : a[a.Length / 2]; }

	/// <summary>The mesh r::ResourceID of a MeshComponent record: its nested ResourceID block (payload u64).</summary>
	static ulong MeshRidOf( ReadOnlySpan<byte> data, ObjectBlock component )
	{
		foreach ( var c in ObjectStream.Flatten( component.Children ) )
			if ( c.PayloadLength == 8 && IsType( c, "r::ResourceID" ) ) return BinaryPrimitives.ReadUInt64LittleEndian( data[c.PayloadOffset..] );
		foreach ( var c in ObjectStream.Flatten( component.Children ) )
			if ( c.PayloadLength == 8 ) return BinaryPrimitives.ReadUInt64LittleEndian( data[c.PayloadOffset..] );
		return 0;
	}

	public void Run( ReadOnlySpan<byte> entityPart, ReadOnlySpan<byte> componentPart )
	{
		var components = ReadPool( componentPart, "cid_genericcomponent.bin" );
		var entities = ReadPool( entityPart, "cid_genericentity.bin" );

		// Component records: mesh rids and a sample of each kind for the log.
		var meshRidByRoot = new Dictionary<int, ulong>();
		var lightByRoot = new Dictionary<int, Light>();
		var seenKinds = new HashSet<string>();
		for ( int i = 0; i < components.Roots.Count; i++ )
		{
			var r = components.Roots[i];
			if ( IsType( r, "content::MeshComponent" ) )
			{
				MeshComponents++;
				var rid = MeshRidOf( componentPart, r );
				if ( rid != 0 ) { MeshComponentsWithRid++; meshRidByRoot[i] = rid; }
			}
			else if ( IsType( r, "content::TransformComponent" ) ) TransformComponents++;
			else if ( IsType( r, "content::PointLightComponent" ) || IsType( r, "content::SpotLightComponent" ) || IsType( r, "content::AreaLightComponent" ) )
			{
				LightComponents++;
				var kind = IsType( r, "content::PointLightComponent" ) ? "point" : IsType( r, "content::SpotLightComponent" ) ? "spot" : "area";
				var light = DecodeLight( componentPart, r, kind );
				lightByRoot[i] = light;
			}
			if ( seenKinds.Add( r.TypeName ) && seenKinds.Count <= 4 )
				Report.Add( $"component sample {r}: {Convert.ToHexString( componentPart.Slice( Math.Max( 0, r.Offset - 16 ), Math.Min( r.TotalLength + 16, 200 ) ) )}" );
		}
		Report.Add( $"components: {MeshComponents} MeshComponents ({MeshComponentsWithRid} with a mesh id), {TransformComponents} TransformComponents; {components.By8.Count} candidate id positions" );

		// Entities: transform, blueprint, component id list. Try 8- and 16-byte ids and keep whichever resolves.
		var parsed = new List<(ObjectBlock Block, float[] Transform, string Blueprint, int ListAt, int ListEnd)>();
		int sampleCount = 0;
		foreach ( var e in entities.Roots )
		{
			if ( !IsType( e, "content::GenericEntity" ) ) continue;
			Entities++;
			try
			{
				var r = new PayloadReader( entityPart, e );
				if ( r.PeekBlock( out _ ) ) r.Enter( out _ ); // r::ContentEntityBase
				var t = new float[12];
				for ( int i = 0; i < 12; i++ ) t[i] = r.F32();
				string bp = e.ClassVersion >= 2 ? r.Str( 1024 ) : "";
				parsed.Add( (e, t, bp, r.Position, r.End) );
				if ( sampleCount++ < 2 )
					Report.Add( $"entity sample {e} blueprint '{bp}' translation ({t[9]:0.#},{t[10]:0.#},{t[11]:0.#}); record head {Convert.ToHexString( entityPart.Slice( e.Offset, Math.Min( 96, e.TotalLength ) ) )}; after blueprint: {Convert.ToHexString( entityPart.Slice( r.Position, Math.Min( 96, r.End - r.Position ) ) )}" );
			}
			catch ( FormatException ) { }
		}

		// Which id position in the component pool and which id size do the entities' lists point at?
		int best = -1; string bestWhere = null; int bestResolved = 0, bestRefs = 0;
		Dictionary<ulong, int> best8 = null; Dictionary<(ulong, ulong), int> best16 = null;
		var scores = new List<string>();
		foreach ( int size in new[] { 8, 16 } )
		{
			var keys = size == 8 ? components.By8.Keys.ToList() : components.By16.Keys.ToList();
			foreach ( var where in keys )
			{
				int refs = 0, resolved = 0, lists = 0;
				foreach ( var (block, _, _, at, end) in parsed )
				{
					if ( end - at < 4 ) continue;
					int count = BinaryPrimitives.ReadInt32LittleEndian( entityPart[at..] );
					if ( count < 0 || count > 256 || at + 4 + (long)count * size > end ) continue;
					lists++;
					for ( int i = 0; i < count; i++ )
					{
						int p = at + 4 + i * size;
						refs++;
						bool hit = size == 8
							? components.By8[where].ContainsKey( BinaryPrimitives.ReadUInt64LittleEndian( entityPart[p..] ) )
							: components.By16[where].ContainsKey( (BinaryPrimitives.ReadUInt64LittleEndian( entityPart[p..] ), BinaryPrimitives.ReadUInt64LittleEndian( entityPart[(p + 8)..] )) );
						if ( hit ) resolved++;
					}
				}
				if ( resolved > 0 ) scores.Add( $"{size}-byte ids @ {where}: {resolved}/{refs}" );
				if ( resolved > bestResolved )
				{
					best = size; bestWhere = where; bestResolved = resolved; bestRefs = refs;
					best8 = size == 8 ? components.By8[where] : null; best16 = size == 16 ? components.By16[where] : null;
				}
			}
		}
		Report.Add( $"component list pairings with hits: {(scores.Count == 0 ? "none" : string.Join( "; ", scores.OrderByDescending( x => x ).Take( 6 ) ))}" );

		if ( best < 0 || bestResolved < Math.Max( 1, bestRefs / 4 ) )
		{
			Report.Add( "entity → component linking failed; no entity placements" );
			return;
		}

		foreach ( var (block, t, bp, at, end) in parsed )
		{
			if ( end - at < 4 ) continue;
			int count = BinaryPrimitives.ReadInt32LittleEndian( entityPart[at..] );
			if ( count < 0 || count > 256 || at + 4 + (long)count * best > end ) continue;
			EntitiesWithComponents++;
			for ( int i = 0; i < count; i++ )
			{
				int p = at + 4 + i * best;
				ComponentRefs++;
				bool found = best == 8
					? best8.TryGetValue( BinaryPrimitives.ReadUInt64LittleEndian( entityPart[p..] ), out int root )
					: best16.TryGetValue( (BinaryPrimitives.ReadUInt64LittleEndian( entityPart[p..] ), BinaryPrimitives.ReadUInt64LittleEndian( entityPart[(p + 8)..] )), out root );
				if ( !found ) continue;
				ComponentRefsResolved++;
				if ( meshRidByRoot.TryGetValue( root, out var rid ) )
					Placements.Add( new Placement { Transform = t, MeshRid = rid, Blueprint = bp, ComponentCount = count } );
				if ( lightByRoot.TryGetValue( root, out var light ) && light.Transform is null ) { light.Transform = t; light.Blueprint = bp; Lights.Add( light ); }
			}
		}
		ResolveColours();
		LightFieldStatistics();
		foreach ( var kind in Lights.Select( l => l.Kind ).Distinct() )
		{
			int shown = 0;
			foreach ( var l in Lights.Where( l => l.Kind == kind ) )
			{
				if ( shown > 0 && shown % 3 != 0 && l.Blueprint == Lights.First( x => x.Kind == kind ).Blueprint ) continue; // vary the blueprints shown
				if ( shown++ >= 8 ) break;
				Report.Add( $"{kind} light '{l.Blueprint}' at ({l.Transform[9]:0.#},{l.Transform[10]:0.#},{l.Transform[11]:0.#}): colour {Convert.ToHexString( l.Colour8 )} intensity {l.Intensity:0.###} radius {l.RadiusMetres:0.##} cone {l.ConeOuter:0}/{l.ConeInner:0}; fixed {Convert.ToHexString( l.Fixed )} = [{string.Join( " ", Enumerable.Range( 0, l.Fixed.Length / 4 ).Select( k => Fmt( F( l.Fixed, k * 4 ) ) ) )}]; tail [{string.Join( " ", Enumerable.Range( 0, Math.Min( 24, l.Tail.Length / 4 ) ).Select( k => Word( BinaryPrimitives.ReadUInt32LittleEndian( l.Tail.AsSpan( k * 4 ) ) ) ) )}]" );
			}
		}
		string bestName = $"{best}-byte ids @ {bestWhere}";
		Report.Add( $"entities: {Entities} ({EntitiesWithComponents} with component lists, {bestName} ids), {ComponentRefsResolved}/{ComponentRefs} refs resolved, {Placements.Count} mesh placements, {Lights.Count} lights ({LightComponents} light components: {string.Join( " ", Lights.GroupBy( l => l.Kind ).Select( g => $"{g.Key}×{g.Count()}" ) )}, {Lights.Count( l => l.Decoded )} decoded)" );
	}
}
