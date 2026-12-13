using System.Text;
using Control.Formats;

static class LevelTest
{
	static void WStr( BinaryWriter w, string s ) { w.Write( s.Length ); w.Write( Encoding.ASCII.GetBytes( s ) ); }

	public static byte[] BuildSyntheticRmdl( out List<(string mesh, float[] pos)> truth, byte[] extraPart = null )
	{
		truth = new();
		var meshes = new[] { "objects/props/chair_a.binfbx", "objects/props/desk_b.binfbx", "objects/architecture/wall_01.binfbx" };
		var rnd = new Random( 7 );

		// part 1: "objects.bin" = D34DB33F blob containing fixed 80-byte records: hash32, flags, 4x4 row-vector matrix (yaw rotations), pad
		var p1 = new MemoryStream(); var w = new BinaryWriter( p1 );
		var body = new MemoryStream(); var bw = new BinaryWriter( body );
		for ( int i = 0; i < 20; i++ )
		{
			var mesh = meshes[i % meshes.Length];
			float yaw = (float)(rnd.NextDouble() * Math.PI * 2);
			float[] pos = { (float)(rnd.NextDouble() * 200 - 100), (float)(rnd.NextDouble() * 10), (float)(rnd.NextDouble() * 200 - 100) };
			truth.Add( (mesh, pos) );
			bw.Write( Fnv.Hash32( mesh ) ); bw.Write( 0x1234 );
			float c = MathF.Cos( yaw ), s = MathF.Sin( yaw );
			float[] m = { c, 0, -s, 0, 0, 1, 0, 0, s, 0, c, 0, pos[0], pos[1], pos[2], 1 };
			foreach ( var f in m ) bw.Write( f );
			bw.Write( 0L ); // pad to 80
		}
		w.Write( 0xD34DB33Fu ); w.Write( 3u ); w.Write( (int)(12 + body.Length) ); w.Write( body.ToArray() );

		// part 2: "strings.bin" = literal path + quaternion/pos/scale
		var p2 = new MemoryStream(); var w2 = new BinaryWriter( p2 );
		w2.Write( 0xDEADu );
		WStr( w2, "data\\objects\\props\\desk_b.binfbx" );
		w2.Write( 7 );
		float[] q = { 0, 0.7071068f, 0, 0.7071068f }; foreach ( var f in q ) w2.Write( f );
		float[] pp = { 12.5f, 0f, -3f }; foreach ( var f in pp ) w2.Write( f );
		float[] sc = { 1f, 1f, 1f }; foreach ( var f in sc ) w2.Write( f );
		truth.Add( ("objects/props/desk_b.binfbx", pp) );

		// part 3: junk
		var p3 = new byte[777]; rnd.NextBytes( p3 );

		var partList = new List<(string, byte[])> { ("objects.bin", p1.ToArray()), ("strings.bin", p2.ToArray()), ("junk.bin", p3) };
		if ( extraPart is not null ) partList.Add( ("entitybatch.bin", extraPart) );
		var parts = partList.ToArray();
		var file = new MemoryStream(); var fw = new BinaryWriter( file );
		var dir = new MemoryStream(); var dw = new BinaryWriter( dir );
		dw.Write( parts.Length );
		foreach ( var (n, d) in parts ) { dw.Write( d.Length ); WStr( dw, n ); }
		fw.Write( Encoding.ASCII.GetBytes( "RMDL" ) ); fw.Write( (int)dir.Length );
		foreach ( var (_, d) in parts ) fw.Write( d );
		fw.Write( dir.ToArray() );
		return file.ToArray();
	}

	public static bool Run()
	{
		bool ok = true;
		void Check( bool c, string what ) { Console.WriteLine( (c ? "  ok   " : "  FAIL ") + what ); ok &= c; }
		Console.WriteLine( "rmdl + placement scanner" );

		var bytes = BuildSyntheticRmdl( out var truth );
		var rmdl = RmdlFile.Parse( bytes );
		Check( rmdl.Parts.Count == 3 && rmdl.Parts[0].Name == "objects.bin" && rmdl.Parts[2].Length == 777, $"parts {string.Join( ",", rmdl.Parts.Select( p => p.Name + ":" + p.Length ) )}" );

		var blobs = TaggedBlob.Scan( rmdl.GetPart( rmdl.Parts[0] ) );
		Check( blobs.Count == 1 && blobs[0].Version == 3 && blobs[0].PayloadLength == 20 * 80, $"blob {blobs.Count} payload {blobs.FirstOrDefault()?.PayloadLength}" );

		var scanner = new PlacementScanner( new[] { "objects/props/chair_a.binfbx", "objects/props/desk_b.binfbx", "objects/architecture/wall_01.binfbx", "objects/props/unused.binfbx" } );
		var p1 = scanner.Scan( rmdl.GetPart( rmdl.Parts[0] ) );
		Check( p1.Count == 20, $"part1 refs {p1.Count}" );
		int good = 0;
		for ( int i = 0; i < Math.Min( 20, p1.Count ); i++ )
		{
			var t = p1[i].Transform;
			if ( t is null ) continue;
			var (mesh, pos) = truth[i];
			if ( p1[i].MeshPath == mesh && t.Layout == "4x4" && Math.Abs( t.Position[0] - pos[0] ) < 1e-4 && Math.Abs( t.Position[2] - pos[2] ) < 1e-4 && Math.Abs( t.Scale[0] - 1 ) < 1e-3 ) good++;
		}
		Check( good == 20, $"part1 transforms matched {good}/20" );
		foreach ( var p in p1.Take( 3 ) ) Console.WriteLine( "       " + p + " truth " + string.Join( ",", truth[p1.IndexOf( p )].pos ) );

		var p2 = scanner.Scan( rmdl.GetPart( rmdl.Parts[1] ) );
		Check( p2.Count == 1 && p2[0].Evidence == "string" && p2[0].MeshPath == "objects/props/desk_b.binfbx", $"part2 {string.Join( ";", p2 )}" );
		Check( p2.Count == 1 && p2[0].Transform is { Layout: "qps" } t2 && Math.Abs( t2.Position[0] - 12.5f ) < 1e-4 && Math.Abs( t2.Rotation[2] - 1f ) < 1e-3, $"part2 transform {p2.FirstOrDefault()?.Transform}" );

		var p3 = scanner.Scan( rmdl.GetPart( rmdl.Parts[2] ) );
		Check( p3.Count == 0, $"junk part refs {p3.Count}" );
		return ok;
	}
}
