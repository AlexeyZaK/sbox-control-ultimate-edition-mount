using System.Text;
using Control.Formats;

/// <summary>
/// Builds a part the way r::ObjectStreamProcessorBase would (header mode: D34DB33F / 2 / length / typeCrc / version …
/// trailer) with content::StaticObject v19 records, and checks the schema reader recovers every field.
/// </summary>
static class ObjectStreamTest
{
	public sealed class Truth { public string Mesh; public string Collision; public float[] Matrix; public uint Flags; public string MaterialSet; public float Lod; public uint Umbra; }

	static readonly string[] Meshes = { "objects/props/chair_a.binfbx", "objects/props/desk_b.binfbx", "objects/architecture/wall_01.binfbx" };

	// A block: header, payload, trailer, length patched afterwards (exactly what pushContext/popContext do).
	static void Block( BinaryWriter w, string type, int version, Action<BinaryWriter> payload, bool legacy = false )
	{
		long start = w.BaseStream.Position;
		w.Write( legacy ? 0xDEADBEEFu : 0xD34DB33Fu );
		if ( !legacy ) w.Write( 2 );
		w.Write( 0 ); // length placeholder
		w.Write( Crc32.Compute( type ) );
		w.Write( version );
		payload( w );
		w.Write( legacy ? 0xDEADBEEFu : 0xD34DB33Fu );
		long end = w.BaseStream.Position;
		w.BaseStream.Position = start + (legacy ? 4 : 8);
		w.Write( (int)(end - start) );
		w.BaseStream.Position = end;
	}

	static void ResourceId( BinaryWriter w, ulong rid ) => Block( w, "r::ResourceID", 1, b => b.Write( rid ) );

	static void RawBlock( BinaryWriter w, uint typeCrc, int version, Action<BinaryWriter> payload )
	{
		long start = w.BaseStream.Position;
		w.Write( 0xD34DB33Fu ); w.Write( 2 ); w.Write( 0 ); w.Write( typeCrc ); w.Write( version );
		payload( w );
		w.Write( 0xD34DB33Fu );
		long end = w.BaseStream.Position;
		w.BaseStream.Position = start + 8; w.Write( (int)(end - start) ); w.BaseStream.Position = end;
	}

	/// <summary>A cid_staticobject.bin as the shipped game writes it: part header, GlobalID table, then records with the
	/// observed type ids (0x8326629B / 0x1BFC72D5) and <paramref name="prefix"/> unknown bytes before the matrix.</summary>
	public static byte[] BuildShippedPart( out List<Truth> truth, int count, int prefix, int filler = 0 )
	{
		var list = new List<Truth>();
		var rnd = new Random( 5 );
		var ms = new MemoryStream(); var w = new BinaryWriter( ms );
		w.Write( 19 ); w.Write( 0x90 ); w.Write( count ); w.Write( 0 );
		for ( int i = 0; i < count; i++ ) w.Write( 0x8180CE595E010B34UL + (ulong)i );
		for ( int i = 0; i < count; i++ )
		{
			var t = new Truth
			{
				Mesh = Meshes[i % Meshes.Length], Collision = "objects/props/collision_" + (i % 3) + ".binfbx",
				Matrix = new[] { 1f, 0, 0, 0, 1f, 0, 0, 0, 1f, (float)(rnd.NextDouble() * 200 - 100), (float)(rnd.NextDouble() * 10), (float)(rnd.NextDouble() * 200 - 100) },
				Flags = (uint)i, MaterialSet = "", Lod = 1f, Umbra = (uint)i,
			};
			list.Add( t );
			RawBlock( w, 0x8326629B, 19, b =>
			{
				for ( int k = 0; k < prefix; k++ ) b.Write( (byte)(0x80 + k) );
				foreach ( var f in t.Matrix ) b.Write( f );
				RawBlock( b, 0x1BFC72D5, 1, c => c.Write( Fnv.Hash64( "data\\" + t.Collision.Replace( '/', '\\' ) ) ) );
				RawBlock( b, 0x1BFC72D5, 1, c => c.Write( Fnv.Hash64( "data\\" + t.Mesh.Replace( '/', '\\' ) ) ) );
				b.Write( t.Flags ); b.Write( (byte)0 ); b.Write( 2u ); b.Write( 0f ); b.Write( t.Umbra );
				b.Write( 0xA0A0A0A0A0A0A0A0UL ); b.Write( (byte)0 ); b.Write( 0 ); b.Write( t.Lod );
			} );
			if ( filler > 0 ) w.Write( new byte[filler] );
		}
		truth = list;
		return ms.ToArray();
	}

	static void StaticObjectBlock( BinaryWriter w, Truth t, int version, int gidSize )
	{
		Block( w, StaticObject.TypeName, version, b =>
		{
			foreach ( var f in t.Matrix ) b.Write( f );
			ResourceId( b, Fnv.Hash64( "data\\" + t.Collision.Replace( '/', '\\' ) ) );
			ResourceId( b, Fnv.Hash64( "data\\" + t.Mesh.Replace( '/', '\\' ) ) );
			if ( version >= 4 ) b.Write( t.Flags );
			if ( version >= 11 ) b.Write( (byte)1 );
			if ( version >= 12 ) { b.Write( 3u ); b.Write( 0.25f ); }
			if ( version >= 13 ) b.Write( t.Umbra );
			if ( version >= 14 ) { for ( int i = 0; i < gidSize; i++ ) b.Write( (byte)(0xA0 + i) ); b.Write( (byte)0 ); }
			if ( version >= 15 ) { b.Write( t.MaterialSet.Length ); b.Write( Encoding.ASCII.GetBytes( t.MaterialSet ) ); }
			if ( version >= 17 ) b.Write( t.Lod );
		} );
	}

	public static byte[] BuildPart( out List<Truth> truth, int version = 19, int gidSize = 8, int count = 25 )
	{
		var list = new List<Truth>();
		var rnd = new Random( 11 );
		var ms = new MemoryStream(); var w = new BinaryWriter( ms );

		// Outer container (an EntityBatch-like object) holding: some unrelated nested object, then count StaticObjects.
		Block( w, "content::EntityBatch", 7, b =>
		{
			Block( b, "content::CellInfo", 1, c => { c.Write( 3 ); c.Write( 4 ); c.Write( 0 ); c.Write( 0 ); } );
			b.Write( count );
			for ( int i = 0; i < count; i++ )
			{
				float yaw = (float)(rnd.NextDouble() * Math.PI * 2);
				float c = MathF.Cos( yaw ), s = MathF.Sin( yaw );
				float sc = i % 5 == 0 ? 2f : 1f;
				var t = new Truth
				{
					Mesh = Meshes[i % Meshes.Length], Collision = "objects/props/collision_" + (i % 3) + ".binfbx",
					Matrix = new[] { c * sc, 0, -s * sc, 0, sc, 0, s * sc, 0, c * sc, (float)(rnd.NextDouble() * 200 - 100), (float)(rnd.NextDouble() * 10), (float)(rnd.NextDouble() * 200 - 100) },
					Flags = (uint)(i * 3), MaterialSet = i % 2 == 0 ? "" : "wet", Lod = 1f + i * 0.1f, Umbra = (uint)(1000 + i),
				};
				list.Add( t );
				StaticObjectBlock( b, t, version, gidSize );
			}
		} );
		// Trailing legacy-magic block to make sure DEADBEEF headers are recognised too.
		Block( w, "content::PVSBound", 2, b => { b.Write( 1.0f ); b.Write( 2.0f ); }, legacy: true );
		truth = list;
		return ms.ToArray();
	}

	public static bool Run()
	{
		bool ok = true;
		void Check( bool c, string what ) { Console.WriteLine( (c ? "  ok   " : "  FAIL ") + what ); ok &= c; }
		Console.WriteLine( "object stream (D34DB33F contexts) + content::StaticObject schema" );

		Check( Crc32.Compute( "123456789" ) == 0xCBF43926u, "crc32 check value" );

		var part = BuildPart( out var truth );
		var tree = ObjectStream.Tree( part );
		Check( tree.Count == 2 && tree[0].TypeName == "content::EntityBatch" && tree[0].Children.Count == 26, $"tree roots {tree.Count}, batch children {tree.FirstOrDefault()?.Children.Count}" );
		Check( tree.Count == 2 && tree[1].Legacy && tree[1].TypeName == "content::PVSBound" && tree[1].PayloadLength == 8, $"legacy block {tree.LastOrDefault()}" );
		var firstSo = tree[0].Children[1];
		Check( firstSo.ClassVersion == 19 && firstSo.Children.Count == 2 && firstSo.Children[0].TypeName == "r::ResourceID", $"static object block {firstSo}" );

		var known = Meshes.Concat( new[] { "objects/props/unused.binfbx", "objects/props/collision_0.binfbx", "objects/props/collision_1.binfbx", "objects/props/collision_2.binfbx" } );
		var extractor = new StaticObjectExtractor( known );
		var placements = extractor.Extract( part, out var stats );
		Check( stats.StaticObjects == 25 && stats.ByCrc == 25 && stats.ParseFailures == 0, $"stats {stats}" );

		int good = 0;
		for ( int i = 0; i < Math.Min( placements.Count, truth.Count ); i++ )
		{
			var p = placements[i]; var t = truth[i]; var so = p.Object;
			bool match = p.MeshPath == t.Mesh && p.CollisionPath == t.Collision && so.Flags == t.Flags && so.MaterialSet == t.MaterialSet
				&& Math.Abs( so.LodScaleOverride - t.Lod ) < 1e-6 && so.UmbraId == t.Umbra && so.IsReflectionObject && so.TransparentRenderClass == 3
				&& so.HierarchyLodParent is { Length: 8 } && so.TrailingBytes == 0 && so.Transform.SequenceEqual( t.Matrix );
			if ( match ) good++;
			else if ( good == i ) Console.WriteLine( $"       first mismatch #{i}: {p} flags {so.Flags} mat '{so.MaterialSet}' lod {so.LodScaleOverride} trailing {so.TrailingBytes}" );
		}
		Check( good == 25, $"fields round-trip {good}/25" );

		var tr = StaticObjectExtractor.ToTransform( placements[0].Object );
		Check( Math.Abs( tr.Position[0] - truth[0].Matrix[9] ) < 1e-6 && Math.Abs( tr.Scale[0] - 2f ) < 1e-5 && Math.Abs( tr.Rotation[0] * tr.Rotation[0] + tr.Rotation[2] * tr.Rotation[2] - 1 ) < 1e-5, $"transform {tr}" );

		// 16-byte GlobalID variant must also parse cleanly (the reader tries both sizes).
		var part16 = BuildPart( out _, gidSize: 16, count: 3 );
		var p16 = extractor.Extract( part16, out var s16 );
		Check( s16.StaticObjects == 3 && p16.All( p => p.Object.TrailingBytes == 0 && p.Object.HierarchyLodParent.Length == 16 && p.MeshPath is not null ), $"gid16 {s16}" );

		// Old class version (no gated fields) and an unknown-CRC variant detected by shape.
		var partOld = BuildPart( out _, version: 10, count: 2 );
		var pOld = extractor.Extract( partOld, out var sOld );
		Check( sOld.StaticObjects == 2 && pOld.All( p => p.Object.TrailingBytes == 0 ), $"v10 {sOld}" );

		var mutated = (byte[])part.Clone();
		foreach ( var b in ObjectStream.ScanAll( mutated ).Where( StaticObject.IsStaticObjectBlock ).ToList() )
			BitConverter.GetBytes( 0x12345678u ).CopyTo( mutated, b.Offset + 12 ); // corrupt type crc
		var pm = extractor.Extract( mutated, out var sm );
		Check( sm.StaticObjects == 25 && sm.ByStructure == 25 && sm.ByCrc == 0, $"shape detection {sm}" );

		Check( ObjectStream.ScanAll( new byte[500] ).Count == 0, "no false blocks in zeros" );

		// Shipped layout: observed type ids, GlobalID table, 8 unknown bytes before the matrix.
		foreach ( int prefix in new[] { 0, 8, 16 } )
		{
			var shipped = BuildShippedPart( out var st, 40, prefix );
			var ps = extractor.Extract( shipped, out var ss );
			bool all = ps.Count == 40 && ps.All( p => p.MeshPath is not null && p.Object.TrailingBytes == 0 ) && ps.Select( ( p, i ) => p.Object.Transform.SequenceEqual( st[i].Matrix ) && p.MeshPath == st[i].Mesh ).All( x => x );
			Check( all && ss.ByCrc == 40 && ss.ParseFailures == 0, $"shipped layout prefix {prefix}: {ss}, resolved {ps.Count( p => p.MeshPath is not null )}" );
		}

		// Scan must be linear: 36 MB with 150k records in well under a few seconds.
		var big = BuildShippedPart( out _, 150000, 8, filler: 100 );
		var sw = System.Diagnostics.Stopwatch.StartNew();
		var bigPlacements = extractor.Extract( big, out var bigStats );
		sw.Stop();
		Check( bigStats.StaticObjects == 150000 && bigPlacements.Count == 150000 && sw.Elapsed.TotalSeconds < 5, $"{big.Length / 1048576} MB, {bigStats.Blocks} records in {sw.Elapsed.TotalSeconds:0.00}s" );
		return ok;
	}
}
