using System.Text;
using Control.Formats;

static class EntitiesTest
{
	static int fails;
	static void Check( bool ok, string what ) { Console.WriteLine( (ok ? "  ok   " : "  FAIL ") + what ); if ( !ok ) fails++; }

	static void Block( BinaryWriter w, string type, int version, Action<BinaryWriter> payload )
	{
		var ms = new MemoryStream(); var pw = new BinaryWriter( ms ); payload( pw );
		var body = ms.ToArray();
		w.Write( ObjectBlock.Magic ); w.Write( 2 ); w.Write( 12 + 8 + body.Length + 4 ); w.Write( Crc32.Compute( type.ToLowerInvariant() ) ); w.Write( version ); w.Write( body ); w.Write( ObjectBlock.Magic );
	}
	static void Str( BinaryWriter w, string s ) { var b = Encoding.ASCII.GetBytes( s ); w.Write( b.Length ); w.Write( b ); }

	public static bool Run()
	{
		Console.WriteLine( "entities" );
		foreach ( int gidSize in new[] { 8, 16 } )
		foreach ( bool headerTable in new[] { true, false } )
		{
			// component pool: 3 components (mesh, transform, mesh) with gids 0x1001.., 0x1002.., 0x1003..
			var comps = new List<(ulong Gid, byte[] Bytes)>();
			void Comp( ulong gid, string type, Action<BinaryWriter> payload ) { var ms = new MemoryStream(); var w = new BinaryWriter( ms ); Block( w, type, 1, payload ); comps.Add( (gid, ms.ToArray()) ); }
			Comp( 0x1001, "content::MeshComponent", w => { Block( w, "content::GenericComponent", 1, b => b.Write( 0 ) ); w.Write( 0 ); Block( w, "r::ResourceID", 1, b => b.Write( 0x235D7FFBFEDEBF74UL ) ); w.Write( (byte)0 ); } );
			Comp( 0x1002, "content::TransformComponent", w => { Block( w, "content::GenericComponent", 1, b => b.Write( 0 ) ); for ( int i = 0; i < 12; i++ ) w.Write( 0f ); } );
			Comp( 0x1004, "content::SpotLightComponent", w =>
			{
				Block( w, "content::GenericComponent", 1, b => b.Write( 0 ) );
				w.Write( new byte[] { 255, 200, 150, 255 } ); w.Write( 5f ); w.Write( 1f ); w.Write( 70f ); w.Write( 0.1f ); w.Write( 0.001f ); w.Write( 2f ); w.Write( 0.142f ); w.Write( -0.5f ); w.Write( 0 ); w.Write( 0 );
				Block( w, "content::Something", 1, b => b.Write( 0 ) );
				w.Write( 4 ); w.Write( 0 ); w.Write( 0.004f ); w.Write( 2f ); w.Write( 1 ); w.Write( 10f ); w.Write( 0 ); w.Write( 0.65f ); w.Write( 0 ); w.Write( 0.5f ); w.Write( 0 );
			} );
			Comp( 0x1005, "content::PointLightComponent", w =>
			{
				Block( w, "content::GenericComponent", 1, b => b.Write( 0 ) );
				w.Write( new byte[] { 255, 220, 180, 255 } ); w.Write( 0.8f ); w.Write( 0f ); w.Write( 1f ); w.Write( 0.1f ); w.Write( 25f ); w.Write( (byte)0 ); w.Write( (byte)0 ); w.Write( 0 ); w.Write( 1f ); w.Write( (byte)1 ); w.Write( 2f ); w.Write( 0 );
				Block( w, "content::Something", 1, b => b.Write( 0 ) );
				w.Write( 0L );
			} );
			Comp( 0x1003, "content::MeshComponent", w => { Block( w, "content::GenericComponent", 1, b => b.Write( 0 ) ); w.Write( 0 ); Block( w, "r::ResourceID", 1, b => b.Write( 0xE7E96E4203ABE5A1UL ) ); w.Write( (byte)0 ); } );
			var cp = new MemoryStream(); var cw = new BinaryWriter( cp );
			void Gid( BinaryWriter w, ulong g ) { w.Write( g ); if ( gidSize == 16 ) w.Write( 1UL ); }
			if ( headerTable ) { cw.Write( comps.Count ); foreach ( var c in comps ) Gid( cw, c.Gid ); foreach ( var c in comps ) cw.Write( c.Bytes ); }
			else { cw.Write( comps.Count ); cw.Write( 0 ); foreach ( var c in comps ) { Gid( cw, c.Gid ); cw.Write( c.Bytes ); } }

			// entity pool: 2 entities; entity A owns mesh 0x1001 + transform; entity B owns mesh 0x1003
			var ep = new MemoryStream(); var ew = new BinaryWriter( ep );
			ew.Write( 2 );
			void Entity( float x, string bp, ulong[] gids ) => Block( ew, "content::GenericEntity", 4, w =>
			{
				Block( w, "r::ContentEntityBase", 1, b => b.Write( 0 ) );
				float[] m = { 1, 0, 0, 0, 1, 0, 0, 0, 1, x, 2, 3 }; foreach ( var f in m ) w.Write( f );
				Str( w, bp ); w.Write( gids.Length ); foreach ( var g in gids ) Gid( w, g ); w.Write( 100f ); w.Write( 0u );
			} );
			Entity( 10, "bp/a", new ulong[] { 0x1001, 0x1002 } );
			Entity( 20, "bp/b", new ulong[] { 0x1003 } );
			Entity( 30, "bp/spot", new ulong[] { 0x1004 } );
			Entity( 40, "bp/point", new ulong[] { 0x1005 } );

			var ex = new EntityPlacementExtractor();
			ex.Run( ep.ToArray(), cp.ToArray() );
			foreach ( var l in ex.Report ) Console.WriteLine( "    " + l[..Math.Min( 160, l.Length )] );
			Check( ex.Placements.Count == 2, $"gid {gidSize} header {headerTable}: 2 placements ({ex.Placements.Count})" );
			Check( ex.Placements.Any( p => p.MeshRid == 0xE7E96E4203ABE5A1UL && p.Transform[9] == 20 && p.Blueprint == "bp/b" ), "entity B → its mesh at x=20" );
			var spot = ex.Lights.FirstOrDefault( l => l.Kind == "spot" ); var point = ex.Lights.FirstOrDefault( l => l.Kind == "point" );
			Check( spot is { Decoded: true } && spot.Blueprint == "bp/spot" && spot.Transform[9] == 30, "spot light linked to its entity" );
			Check( spot is not null && Math.Abs( spot.Colour[0] - 1f ) < 0.01f && Math.Abs( spot.Colour[2] - 150f / 255f ) < 0.01f && spot.Intensity == 5f, $"spot colour/intensity ({(spot is null ? "-" : string.Join( ",", spot.Colour ))} {spot?.Intensity})" );
			Check( spot is not null && Math.Abs( spot.ConeOuter - 35f ) < 0.01f && Math.Abs( spot.ConeInner - 24.5f ) < 0.01f && spot.RadiusMetres == 10f, $"spot cone 70° → 35/24.5, range 10 m from the tail ({spot?.ConeOuter:0.##}/{spot?.ConeInner:0.##} {spot?.RadiusMetres})" );
			Check( point is { Decoded: true } && point.RadiusMetres == 25f && point.Intensity == 0.8f && Math.Abs( point.Colour[1] - 220f / 255f ) < 0.01f, $"point radius/intensity/colour ({point?.RadiusMetres} {point?.Intensity})" );
		}
		return fails == 0;
	}
}
