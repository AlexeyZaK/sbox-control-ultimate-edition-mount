using System.Text;
using Control.Formats;

static class PackMetaTest
{
	static int fails;
	static void Check( bool ok, string what ) { Console.WriteLine( (ok ? "  ok   " : "  FAIL ") + what ); if ( !ok ) fails++; }

	/// <summary>Synthetic .packmeta in the layout read off the logs: header, NUL names, offsets, sorted ids, records of D34DB33F objects.</summary>
	public static byte[] Build( string[] names, ulong[] ids, bool withPerm )
	{
		var namesBlock = new MemoryStream();
		foreach ( var n in names ) { namesBlock.Write( Encoding.ASCII.GetBytes( n ) ); namesBlock.WriteByte( 0 ); }

		var records = new List<byte[]>();
		for ( int i = 0; i < names.Length; i++ )
		{
			var r = new MemoryStream(); var w = new BinaryWriter( r );
			// an unrelated object first (variable size), then the own id, a dependency id, then the file refs
			w.Write( PackMetaFile.Magic ); w.Write( 2 ); w.Write( 28 + 4 * (i % 3) ); w.Write( 0x11111111u ); w.Write( 1 ); for ( int k = 0; k < 2 + i % 3; k++ ) w.Write( k ); w.Write( PackMetaFile.Magic );
			w.Write( PackMetaFile.Magic ); w.Write( 2 ); w.Write( 32 ); w.Write( PackMetaFile.ResourceIdType ); w.Write( 1 ); w.Write( ids[i] ); w.Write( PackMetaFile.Magic );
			w.Write( PackMetaFile.Magic ); w.Write( 2 ); w.Write( 32 ); w.Write( PackMetaFile.ResourceIdType ); w.Write( 1 ); w.Write( ids[(i + 1) % ids.Length] ); w.Write( PackMetaFile.Magic );
			w.Write( PackMetaFile.Magic ); w.Write( 2 ); w.Write( 32 ); w.Write( PackMetaFile.FileRefType ); w.Write( 1 ); w.Write( 0x13 ); w.Write( i ); w.Write( PackMetaFile.Magic );
			records.Add( r.ToArray() );
		}

		var ms = new MemoryStream(); var bw = new BinaryWriter( ms );
		bw.Write( names.Length ); bw.Write( 1 ); bw.Write( names.Length ); bw.Write( (int)namesBlock.Length );
		bw.Write( namesBlock.ToArray() );
		int noff = 0;
		foreach ( var nm in names ) { bw.Write( noff ); noff += nm.Length + 1; }
		var order = Enumerable.Range( 0, ids.Length ).OrderBy( i => ids[i] ).ToArray();
		bw.Write( ids.Length );
		foreach ( var i in order ) bw.Write( ids[i] );
		if ( withPerm )
		{
			// records in sorted-id order with an offset table
			int off = 0;
			foreach ( var i in order ) { bw.Write( off ); off += records[i].Length; }
			foreach ( var i in order ) bw.Write( records[i] );
		}
		else foreach ( var r in records ) bw.Write( r );
		bw.Write( PackMetaFile.Magic );
		return ms.ToArray();
	}

	public static bool Run()
	{
		Console.WriteLine( "packmeta" );
		var names = new[] { @"data\objects\a\one.binfbx", @"data\objects\a\two.binfbx", @"data_pc\objects\a\one.binpx", @"data\particles\p.particle", @"data\objects\b\three.binfbx" };
		var ids = new ulong[] { 0x235D7FFBFEDEBF74, 0x0000000000001A48, 0xE7E96E4203ABE5A1, 0x147414ADA437FCDD, 0xC79D607F261C66B3 };
		foreach ( var withPerm in new[] { false, true } )
		{
			var pm = PackMetaFile.Parse( $"synthetic-{withPerm}.packmeta", Build( names, ids, withPerm ) );
			Check( pm.Names.Count == 5 && pm.Names[4] == names[4], $"names parsed ({pm.ParseNote})" );
			var table = new Dictionary<ulong, string>();
			int added = pm.Resolve( new HashSet<ulong> { ids[0], ids[1], ids[4] }, new HashSet<ulong> { ids[2] }, table, out var report );
			Console.WriteLine( "    " + report );
			Check( added == 4, $"all 4 wanted ids resolved ({added})" );
			Check( pm.IdToIndex.TryGetValue( 0x147414ADA437FCDD, out var i3 ) && i3 == 3, "id 3 → particle (own id, not the dependency)" );
			Check( table.TryGetValue( 0xC79D607F261C66B3, out var n4 ) && n4 == names[4], "id 4 → three.binfbx" );
			Check( table.TryGetValue( 0xE7E96E4203ABE5A1, out var n2 ) && n2 == names[2], "collision id → binpx" );
		}
		return fails == 0;
	}
}
