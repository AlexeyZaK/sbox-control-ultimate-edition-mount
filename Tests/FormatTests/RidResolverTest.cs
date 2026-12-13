using System.Text;
using Control.Formats;

static class RidResolverTest
{
	public static bool Run()
	{
		bool ok = true;
		void Check( bool c, string what ) { Console.WriteLine( (c ? "  ok   " : "  FAIL ") + what ); ok &= c; }
		Console.WriteLine( "rid resolver (hash check values + probe)" );
		var d = Encoding.ASCII.GetBytes( "123456789" );
		Check( Hashes.Crc64( d, Hashes.Crc64EcmaReflected, ulong.MaxValue, ulong.MaxValue ) == 0x995DC9BBDF1939FA, "crc64/xz check" );
		Check( Hashes.Crc64Normal( d, 0x42F0E1EBA9EA3693, 0, 0 ) == 0x6C40DF5F0B497347, "crc64/ecma-182 check" );
		Check( Hashes.Crc64( d, Hashes.Crc64IsoReflected, ulong.MaxValue, ulong.MaxValue ) == 0xB90956C775A41001, "crc64/go-iso check" );
		Check( Hashes.XxHash64( Array.Empty<byte>(), 0 ) == 0xEF46DB3751D8E999 && Hashes.XxHash64( Encoding.ASCII.GetBytes( "a" ), 0 ) == 0xD24EC4F1A98C6E5B, "xxh64 check" );
		Check( Hashes.XxHash64( Encoding.ASCII.GetBytes( "Nobody inspects the spammish repetition" ), 0 ) == 0xFBCEA83C8A378BF1, "xxh64 long check" );
		Check( Hashes.Fnv1a64( Encoding.ASCII.GetBytes( "a" ) ) == 0xAF63DC4C8601EC8C, "fnv1a64 check" );
		Check( Crc32.Compute( Encoding.ASCII.GetBytes( "content::staticobject" ) ) == 0x8326629B, "type id = crc32(lowercase name)" );

		var paths = new[] { "data/objects/props/chair_a.binfbx", "data/objects/props/desk_b.binfbx", "data_pc/textures/t.tex" };
		var ids = new HashSet<ulong>
		{
			Hashes.Crc64( Encoding.ASCII.GetBytes( "objects\\props\\chair_a.fbx" ), Hashes.Crc64EcmaReflected, ulong.MaxValue, ulong.MaxValue ),
			Hashes.XxHash64( Encoding.Unicode.GetBytes( "data/objects/props/desk_b.binfbx" ), 0 ),
			Hashes.Murmur64A( Encoding.ASCII.GetBytes( "data_pc\\textures\\t.tex" ), 0 ),
		};
		var r = new RidResolver();
		r.Probe( ids, paths, p => p.EndsWith( ".binfbx" ) );
		Console.WriteLine( "       " + r.Report() );
		Check( r.Resolved.Count == 3 && r.HitsByVariant.ContainsKey( "crc64-ecma nodata\\.fbx" ) && r.HitsByVariant.ContainsKey( "xxh64 asis/.binfbx utf16" ) && r.HitsByVariant.ContainsKey( "murmur64a asis\\" ), $"probe resolved {r.Resolved.Count}/3" );

		// Table sniff: [u64 id][u32 len][chars] records.
		var ms = new MemoryStream(); var w = new BinaryWriter( ms );
		ulong id = 0x235D7FFBFEDEBF74;
		w.Write( 0 ); w.Write( id ); var str = Encoding.ASCII.GetBytes( "objects/props/chair_a.fbx" ); w.Write( str.Length ); w.Write( str ); w.Write( 0L );
		var table = new Dictionary<ulong, string>(); var layouts = new Dictionary<string, int>(); var samples = new List<string>();
		int found = RidTableSniffer.Sniff( ms.ToArray(), new HashSet<ulong> { id }, table, layouts, samples );
		Check( found == 1 && table[id] == "objects/props/chair_a.fbx" && layouts.ContainsKey( "u64 before lp" ), $"table sniff {found} ({string.Join( ",", layouts.Keys )})" );
		return ok;
	}
}
