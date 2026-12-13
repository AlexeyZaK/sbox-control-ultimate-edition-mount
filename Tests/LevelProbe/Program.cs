// LevelProbe — offline inspector for Control's level data, runs against your own install. No s&box needed.
//
//   LevelProbe <ControlDir>                         list packages and every .rmdl in them
//   LevelProbe <ControlDir> <rmdl-substring>        probe one level (parts, blobs, strings, placements)
//   LevelProbe --file <x.rmdl> [--meshes list.txt]  probe a loose .rmdl (mesh list: one binfbx path per line)
//   LevelProbe --exe <Control_DX12.exe> [<ControlDir> <rmdl-substring>]
//                                                   dump identifier-like strings from the exe with their FNV hashes;
//                                                   with a level, report which of those hashes occur in the level
//   options: --out report.json   --dump <dir> (write parts to disk)   --window N (transform search window, default 192)
//            --blocks            print the object-stream block tree per part (D34DB33F contexts, type ids, versions)
//            --names <file>      type-name list (e.g. Research/exe_type_names.txt) used to label block type ids and to
//                                report which CRC-32 variant r::makeStringCRC32 is (the one with the most matches)
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Control.Formats;

static class Program
{
	static int Main( string[] args )
	{
		if ( args.Length == 0 ) { Usage(); return 1; }

		string outPath = Opt( ref args, "--out" );
		string dumpDir = Opt( ref args, "--dump" );
		string exePath = Opt( ref args, "--exe" );
		string filePath = Opt( ref args, "--file" );
		string meshList = Opt( ref args, "--meshes" );
		string namesPath = Opt( ref args, "--names" );
		ShowBlocks = Flag( ref args, "--blocks" );
		if ( namesPath is null && File.Exists( Path.Combine( AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Research", "exe_type_names.txt" ) ) )
			namesPath = Path.Combine( AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Research", "exe_type_names.txt" );
		if ( namesPath is not null ) { var names = File.ReadAllLines( namesPath ).Select( l => l.Trim() ).Where( l => l.Length > 0 ).ToList(); TypeIds.AddNames( names ); Console.WriteLine( $"{names.Count} type names loaded from {namesPath}" ); }
		if ( Opt( ref args, "--window" ) is { } w && int.TryParse( w, out var win ) ) Window = win;

		try
		{
			Index index = null;
			if ( args.Length >= 1 && Directory.Exists( args[0] ) )
			{
				index = Index.Build( args[0] );
				Console.WriteLine( $"{index.Packages.Count} packages, {index.Files.Count} files, {index.Meshes.Count} .binfbx, {index.Levels.Count} .rmdl" );
			}

			if ( exePath is not null )
			{
				var exe = ExeStrings( exePath );
				byte[] level = null; string levelName = null;
				if ( index is not null && args.Length >= 2 ) (levelName, level) = index.ReadLevel( args[1] );
				else if ( filePath is not null ) (levelName, level) = (filePath, File.ReadAllBytes( filePath ));
				ExeReport( exe, level, levelName, outPath );
				return 0;
			}

			if ( filePath is not null )
			{
				var meshes = meshList is not null ? File.ReadAllLines( meshList ).Where( l => l.Trim().Length > 0 ).ToList() : index?.Meshes ?? new List<string>();
				Probe( Path.GetFileName( filePath ), File.ReadAllBytes( filePath ), meshes, outPath, dumpDir );
				return 0;
			}

			if ( index is null ) { Usage(); return 1; }

			if ( args.Length == 1 )
			{
				foreach ( var p in index.Packages ) Console.WriteLine( $"  {p.Name,-32} {p.Entries.Count,7} files  {(p.IsPlatformSpecific ? "(pc)" : "")}" );
				Console.WriteLine();
				foreach ( var l in index.Levels ) Console.WriteLine( $"  {l.Length,12:N0}  {l.Path}" );
				return 0;
			}

			var (name, bytes) = index.ReadLevel( args[1] );
			Probe( name, bytes, index.Meshes, outPath, dumpDir );
			return 0;
		}
		catch ( Exception e )
		{
			Console.Error.WriteLine( e );
			return 2;
		}
	}

	static int Window = 192;

	static void Usage() => Console.WriteLine( File.ReadAllText( Path.Combine( AppContext.BaseDirectory, "..", "..", "..", "Program.cs" ) ).Split( "using System", 2 )[0] );

	static bool ShowBlocks;

	static bool Flag( ref string[] args, string name )
	{
		var list = args.ToList();
		bool present = list.Remove( name );
		args = list.ToArray();
		return present;
	}

	static string Opt( ref string[] args, string name )
	{
		var list = args.ToList();
		int i = list.IndexOf( name );
		if ( i < 0 || i + 1 >= list.Count ) return null;
		var value = list[i + 1];
		list.RemoveRange( i, 2 );
		args = list.ToArray();
		return value;
	}

	// ------------------------------------------------------------------ package index

	sealed class Index
	{
		public List<RmdpPackage> Packages = new();
		public Dictionary<string, RmdpEntry> Files = new( StringComparer.OrdinalIgnoreCase );
		public List<string> Meshes = new();
		public List<RmdpEntry> Levels = new();

		public static Index Build( string root )
		{
			var index = new Index();
			foreach ( var bin in Directory.EnumerateFiles( root, "*.bin", SearchOption.AllDirectories ) )
			{
				var rmdp = Path.ChangeExtension( bin, ".rmdp" );
				if ( !File.Exists( rmdp ) ) continue;
				try { index.Packages.Add( RmdpPackage.Parse( bin, rmdp, File.ReadAllBytes( bin ) ) ); }
				catch ( Exception e ) { Console.Error.WriteLine( $"skip {bin}: {e.Message}" ); }
			}
			foreach ( var p in index.Packages.OrderBy( p => p.IsPlatformSpecific ? 1 : 0 ) )
				foreach ( var e in p.Entries ) index.Files[e.Path] = e;
			index.Meshes = index.Files.Values.Where( e => e.Extension == ".binfbx" ).Select( e => e.Path ).ToList();
			index.Levels = index.Files.Values.Where( e => e.Extension == ".rmdl" ).OrderBy( e => e.Path ).ToList();
			return index;
		}

		public (string name, byte[] data) ReadLevel( string needle )
		{
			var matches = Levels.Where( l => l.Path.Contains( needle, StringComparison.OrdinalIgnoreCase ) ).ToList();
			if ( matches.Count == 0 ) throw new FileNotFoundException( $"no .rmdl matching '{needle}'" );
			if ( matches.Count > 1 ) Console.WriteLine( $"{matches.Count} levels match, using {matches[0].Path}" );
			var entry = matches[0];
			using var stream = File.OpenRead( entry.Package.DataPath );
			return (entry.Path, RmdpPackage.ReadEntry( stream, entry ));
		}
	}

	// ------------------------------------------------------------------ level probe

	static void Probe( string name, byte[] bytes, List<string> meshes, string outPath, string dumpDir )
	{
		Console.WriteLine( $"\n== {name} ({bytes.Length:N0} bytes)" );
		var rmdl = RmdlFile.Parse( bytes );
		Console.WriteLine( $"{rmdl.Parts.Count} parts:" );
		foreach ( var p in rmdl.Parts ) Console.WriteLine( $"  {p.Length,12:N0}  {p.Name}" );

		if ( dumpDir is not null )
		{
			Directory.CreateDirectory( dumpDir );
			foreach ( var p in rmdl.Parts ) File.WriteAllBytes( Path.Combine( dumpDir, p.Name.Replace( '/', '_' ).Replace( '\\', '_' ) ), rmdl.GetPartBytes( p ) );
			Console.WriteLine( $"parts written to {dumpDir}" );
		}

		var scanner = new PlacementScanner( meshes ) { Window = Window };
		Console.WriteLine( $"{meshes.Count} known meshes, {scanner.KnownHashCount} hash variants" );

		var report = new Dictionary<string, object> { ["level"] = name, ["size"] = bytes.Length, ["parts"] = new List<object>() };

		foreach ( var part in rmdl.Parts )
		{
			var data = rmdl.GetPart( part );
			Console.WriteLine( $"\n-- {part.Name} ({part.Length:N0} bytes)" );
			if ( part.Length < 16 ) continue;

			var blobs = TaggedBlob.Scan( data );
			var roots = TaggedBlob.Tree( blobs );
			var versions = blobs.GroupBy( b => b.Version ).OrderByDescending( g => g.Count() ).Take( 8 ).Select( g => $"v{g.Key}×{g.Count()}" );
			Console.WriteLine( $"   D34DB33F blobs: {blobs.Count} ({roots.Count} roots, max depth {(blobs.Count > 0 ? blobs.Max( b => b.Depth ) : 0)}) {string.Join( " ", versions )}" );
			foreach ( var root in roots.Take( 6 ) ) Console.WriteLine( $"     @{root.Offset,-10} len {root.Length,-10} v{root.Version} children {root.Children.Count}" );

			// Object-stream view (schema from the exe): typed blocks, StaticObjects, CRC variant calibration.
			var all = ObjectStream.ScanAll( data );
			var tree = ObjectStream.Nest( all );
			if ( all.Count > 0 )
			{
				var variantHits = new Dictionary<Crc32.Variant, int>();
				var typeCounts = new Dictionary<string, int>();
				foreach ( var b in all )
				{
					string label = TypeIds.TryGetName( b.TypeCrc, out var n, out var v ) ? n : $"0x{b.TypeCrc:X8}";
					if ( n is not null ) variantHits[v] = variantHits.GetValueOrDefault( v ) + 1;
					typeCounts[label] = typeCounts.GetValueOrDefault( label ) + 1;
				}
				Console.WriteLine( $"   object blocks: {all.Count} ({tree.Count} roots); type ids named: {all.Count( b => TypeIds.TryGetName( b.TypeCrc, out _, out _ ) )}"
					+ (variantHits.Count > 0 ? $"; CRC variant hits: {string.Join( ", ", variantHits.OrderByDescending( kv => kv.Value ).Select( kv => kv.Key + "=" + kv.Value ) )}" : "") );
				foreach ( var kv in typeCounts.OrderByDescending( kv => kv.Value ).Take( 12 ) ) Console.WriteLine( $"     {kv.Value,6} × {kv.Key}" );

				var extractor = new StaticObjectExtractor( meshes );
				var statics = extractor.Extract( data, out var st );
				if ( st.StaticObjects > 0 )
				{
					Console.WriteLine( $"   content::StaticObject: {st.StaticObjects} ({st.ByCrc} by type id, {st.ByStructure} by shape, {st.ParseFailures} unparsable), {statics.Count( x => x.MeshPath is not null )} meshes resolved, {statics.Count( x => x.CollisionPath is not null )} collision packages resolved" );
					var versions2 = statics.GroupBy( x => x.Object.Block.ClassVersion ).Select( g => $"v{g.Key}×{g.Count()}" );
					Console.WriteLine( $"     class versions: {string.Join( " ", versions2 )}; trailing bytes: {string.Join( " ", statics.GroupBy( x => x.Object.TrailingBytes ).Select( g => g.Key + "×" + g.Count() ) )}; GlobalID size guesses: {string.Join( " ", statics.Where( x => x.Object.HierarchyLodParent is not null ).GroupBy( x => x.Object.HierarchyLodParent.Length ).Select( g => g.Key + "×" + g.Count() ) )}" );
					// Translation-row plausibility: rows 0..2 should be ~unit axes, row 3 the position.
					int lastRowLooksLikePosition = statics.Count( x => { var r0 = x.Object.Row( 0 ); var r3 = x.Object.Row( 3 ); return Math.Abs( MathF.Sqrt( r0[0] * r0[0] + r0[1] * r0[1] + r0[2] * r0[2] ) - 1 ) < 0.05f || MathF.Abs( r3[0] ) + MathF.Abs( r3[1] ) + MathF.Abs( r3[2] ) > 3; } );
					Console.WriteLine( $"     matrix layout: {lastRowLooksLikePosition}/{statics.Count} look like [3 axis rows][translation] (if this is low, flip StaticObjectExtractor.TranslationLast)" );
					foreach ( var x in statics.Take( 5 ) ) Console.WriteLine( "       " + x + (x.Object.MaterialSet.Length > 0 ? $" matset '{x.Object.MaterialSet}'" : "") );
					((List<object>)report["parts"]).Add( new { part = part.Name, staticObjects = st.StaticObjects, resolved = statics.Count( x => x.MeshPath is not null ), unresolvedHashes = statics.Where( x => x.MeshPath is null ).Select( x => x.Object.RenderMesh.ToString( "X16" ) ).Distinct().Take( 50 ).ToList() } );
				}

				if ( ShowBlocks )
				{
					void Dump( ObjectBlock b, int depth )
					{
						if ( depth > 6 ) return;
						Console.WriteLine( $"     {new string( ' ', depth * 2 )}@{b.Offset} {b.TypeName} v{b.ClassVersion} len {b.TotalLength} payload {b.PayloadLength}{(b.Legacy ? " legacy" : "")}{(b.HeaderVersion == 1 ? " hdr1" : "")}" );
						int shown = 0;
						foreach ( var c in b.Children ) { if ( shown++ >= 40 ) { Console.WriteLine( $"     {new string( ' ', depth * 2 + 2 )}… {b.Children.Count - 40} more" ); break; } Dump( c, depth + 1 ); }
					}
					foreach ( var root in tree.Take( 200 ) ) Dump( root, 0 );
				}
			}

			var strings = StringScanner.Scan( data, 6 );
			var paths = strings.Where( s => StringScanner.LooksLikeResourcePath( s.Value ) ).ToList();
			var byExt = paths.GroupBy( s => Path.GetExtension( s.Value ).ToLowerInvariant() ).OrderByDescending( g => g.Count() ).Take( 10 );
			Console.WriteLine( $"   strings: {strings.Count} total, {paths.Count} path-like: {string.Join( " ", byExt.Select( g => $"{g.Key}×{g.Count()}" ) )}" );
			foreach ( var s in paths.Take( 8 ) ) Console.WriteLine( $"     @{s.Offset,-10} {(s.LengthPrefixed ? "lp" : "  ")} {s.Value}" );
			var identifiers = strings.Where( s => !StringScanner.LooksLikeResourcePath( s.Value ) && s.Value.All( c => char.IsLetterOrDigit( c ) || c == '_' || c == ':' ) ).GroupBy( s => s.Value ).OrderByDescending( g => g.Count() ).Take( 12 );
			Console.WriteLine( $"   frequent identifiers: {string.Join( ", ", identifiers.Select( g => $"{g.Key}×{g.Count()}" ) )}" );

			var placements = scanner.Scan( data );
			var withT = placements.Where( p => p.Transform is not null ).ToList();
			var layouts = withT.GroupBy( p => p.Transform.Layout ).Select( g => $"{g.Key}×{g.Count()}" );
			Console.WriteLine( $"   placements: {placements.Count} refs ({placements.Count( p => p.Evidence == "string" )} path, {placements.Count( p => p.Evidence == "hash32" )} h32, {placements.Count( p => p.Evidence == "hash64" )} h64), {withT.Count} with transform [{string.Join( " ", layouts )}]" );
			foreach ( var p in placements.Take( 10 ) ) Console.WriteLine( $"     {p}" );

			// Free-standing transforms, useful when no reference is recognised: if a part is full of them it is the placement table.
			var free = TransformScanner.Scan( data, 0, Math.Min( data.Length, 4 << 20 ) );
			Console.WriteLine( $"   free transforms in first 4 MB: {free.Count} [{string.Join( " ", free.GroupBy( t => t.Layout ).Select( g => $"{g.Key}×{g.Count()}" ) )}]" );
			if ( free.Count >= 3 )
			{
				var gaps = free.Zip( free.Skip( 1 ), ( a, b ) => b.Offset - a.Offset ).GroupBy( g => g ).OrderByDescending( g => g.Count() ).Take( 4 );
				Console.WriteLine( $"   most common stride between transforms: {string.Join( " ", gaps.Select( g => $"{g.Key}B×{g.Count()}" ) )}  (a dominant stride = fixed-size instance records)" );
			}

			((List<object>)report["parts"]).Add( new
			{
				part.Name, part.Length,
				blobs = blobs.Count, blobRoots = roots.Count,
				paths = paths.Select( s => new { s.Offset, s.Value } ).Take( 2000 ),
				placements = placements.Select( p => new { p.MeshPath, p.Evidence, p.ReferenceOffset, transform = p.Transform?.ToString() } ).Take( 5000 ),
				freeTransforms = free.Count,
			} );
		}

		if ( outPath is not null )
		{
			File.WriteAllText( outPath, JsonSerializer.Serialize( report, new JsonSerializerOptions { WriteIndented = true } ) );
			Console.WriteLine( $"\nreport written to {outPath}" );
		}
	}

	// ------------------------------------------------------------------ exe strings as a hash oracle

	static List<string> ExeStrings( string exePath )
	{
		var bytes = File.ReadAllBytes( exePath );
		var found = new HashSet<string>( StringComparer.Ordinal );
		int start = -1;
		for ( int i = 0; i <= bytes.Length; i++ )
		{
			bool ok = i < bytes.Length && bytes[i] >= 0x20 && bytes[i] < 0x7F;
			if ( ok ) { if ( start < 0 ) start = i; continue; }
			if ( start >= 0 )
			{
				int len = i - start;
				if ( len >= 4 && len <= 200 )
				{
					var s = Encoding.ASCII.GetString( bytes, start, len );
					if ( IsIdentifierish( s ) ) found.Add( s );
				}
				start = -1;
			}
		}
		Console.WriteLine( $"{exePath}: {found.Count} identifier-like strings" );
		return found.ToList();
	}

	static bool IsIdentifierish( string s )
	{
		if ( !(char.IsLetter( s[0] ) || s[0] == '_' || s[0] == 'm' ) ) return false;
		int letters = 0;
		foreach ( var c in s )
		{
			if ( char.IsLetterOrDigit( c ) || c == '_' || c == ':' || c == '.' || c == '/' || c == '\\' ) { if ( char.IsLetter( c ) ) letters++; continue; }
			return false;
		}
		return letters >= 3;
	}

	static void ExeReport( List<string> strings, byte[] level, string levelName, string outPath )
	{
		var table = new Dictionary<uint, List<string>>();
		foreach ( var s in strings )
		{
			foreach ( var (h, tag) in new[] { (Fnv.Hash32( s, true ), "fnv32-lower"), (Fnv.Hash32( s, false ), "fnv32") } )
			{
				if ( !table.TryGetValue( h, out var list ) ) table[h] = list = new List<string>();
				if ( !list.Contains( s + " [" + tag + "]" ) ) list.Add( s + " [" + tag + "]" );
			}
		}

		if ( level is null )
		{
			Console.WriteLine( "no level given; writing hash table only" );
			if ( outPath is not null ) File.WriteAllLines( outPath, table.OrderBy( kv => kv.Key ).Select( kv => $"{kv.Key:X8}\t{string.Join( " | ", kv.Value )}" ) );
			return;
		}

		var rmdl = RmdlFile.Parse( level );
		Console.WriteLine( $"\n== exe hashes found in {levelName}" );
		var lines = new List<string>();
		foreach ( var part in rmdl.Parts )
		{
			var data = rmdl.GetPart( part );
			var counts = new Dictionary<uint, int>();
			for ( int o = 0; o + 4 <= data.Length; o += 4 )
			{
				uint v = BinaryPrimitives.ReadUInt32LittleEndian( data[o..] );
				if ( table.ContainsKey( v ) ) counts[v] = counts.GetValueOrDefault( v ) + 1;
			}
			// Drop hashes that collide with tiny integers / common float bit patterns.
			var hits = counts.Where( kv => kv.Key > 0x10000 && kv.Key != 0x3F800000 && kv.Key != 0xBF800000 ).OrderByDescending( kv => kv.Value ).ToList();
			Console.WriteLine( $"-- {part.Name}: {hits.Count} distinct exe-string hashes, {hits.Sum( h => h.Value )} occurrences" );
			foreach ( var kv in hits.Take( 25 ) ) Console.WriteLine( $"     {kv.Key:X8} ×{kv.Value,-6} {string.Join( " | ", table[kv.Key].Take( 3 ) )}" );
			lines.AddRange( hits.Select( kv => $"{part.Name}\t{kv.Key:X8}\t{kv.Value}\t{string.Join( " | ", table[kv.Key] )}" ) );
		}
		if ( outPath is not null ) { File.WriteAllLines( outPath, lines ); Console.WriteLine( $"written to {outPath}" ); }
	}
}
