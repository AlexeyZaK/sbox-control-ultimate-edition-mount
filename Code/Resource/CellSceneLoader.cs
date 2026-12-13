using System.Diagnostics;
using System.Text.RegularExpressions;
using Control.Formats;

namespace Control.Resource;

/// <summary>One streaming cell file of a level: <c>HD012_032.bin</c>, <c>LD012_032.bin</c> or <c>EP012_032.bin</c>.</summary>
public sealed record LevelCell( RmdpEntry Entry, string Kind, int X, int Z )
{
	public string Name => $"{Kind}{X:000}_{Z:000}";
}

/// <summary>A level directory with its cell files, found by <see cref="LevelIndex.Build"/>.</summary>
public sealed class LevelInfo
{
	public string Directory = "";          // e.g. "data/worlds/gameworld/episodes/hub" (without trailing slash)
	public string Name = "";               // e.g. "hub"
	public List<LevelCell> Cells { get; } = new();
	public List<RmdpEntry> OtherBins { get; } = new();   // global.bin, persistent.bin, ... in the same directory
	public override string ToString() => $"{Name}: {Cells.Count( c => c.Kind == "HD" )} HD / {Cells.Count( c => c.Kind == "LD" )} LD / {Cells.Count( c => c.Kind == "EP" )} EP cells, {OtherBins.Count} other .bin";
}

/// <summary>
/// Finds Control's level directories in the package file list. Control ships
/// <c>data/worlds/gameworld/episodes/{episode}/EPxxx_yyy.bin</c> (one RMDL container per streaming cell); the regex
/// keys on the cell file name (HD/LD/EP + two numbers, as the executable formats them) and accepts any directory.
/// </summary>
public static class LevelIndex
{
	static readonly Regex CellFile = new( @"^(?<dir>.*?)/?(?<name>[^/]+)/(?<kind>hd|ld|ep)(?<x>\d{1,4})_(?<z>\d{1,4})\.bin$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled );

	public static List<LevelInfo> Build( IEnumerable<RmdpEntry> entries )
	{
		var byDir = new Dictionary<string, LevelInfo>( StringComparer.OrdinalIgnoreCase );
		var bins = new List<RmdpEntry>();

		foreach ( var e in entries )
		{
			if ( !string.Equals( e.Extension, ".bin", StringComparison.OrdinalIgnoreCase ) ) continue;
			var m = CellFile.Match( e.Path );
			if ( !m.Success ) { bins.Add( e ); continue; }

			var dir = (m.Groups["dir"].Value.Length > 0 ? m.Groups["dir"].Value + "/" : "") + m.Groups["name"].Value;
			if ( !byDir.TryGetValue( dir, out var info ) )
				byDir[dir] = info = new LevelInfo { Directory = dir, Name = m.Groups["name"].Value };
			info.Cells.Add( new LevelCell( e, m.Groups["kind"].Value.ToUpperInvariant(), int.Parse( m.Groups["x"].Value ), int.Parse( m.Groups["z"].Value ) ) );
		}

		foreach ( var b in bins )
		{
			var slash = b.Path.LastIndexOf( '/' );
			var dir = slash < 0 ? "" : b.Path[..slash];
			if ( byDir.TryGetValue( dir, out var info ) ) info.OtherBins.Add( b );
		}

		return byDir.Values.OrderBy( l => l.Directory, StringComparer.OrdinalIgnoreCase ).ToList();
	}
}

/// <summary>
/// Limits for building a level, so the first runs stay responsive. A Control episode has ~1500 cells and tens of
/// thousands of placements referencing thousands of distinct meshes; every distinct mesh costs a binfbx + texture
/// decode on the main thread. Overridable with <c>mounts/Control/control.json</c> next to the dll:
/// <c>{ "MaxPlacements": 3000, "MaxUniqueModels": 150, "CellRadius": 0, "BuildSeconds": 30, "Streaming": 1, "MaxPlaceholders": 60000 }</c>
/// (CellRadius 0 = grow automatically around the densest cell until MaxPlacements is reached; -1 = whole level).
/// With Streaming on, the eager budget only covers the start area; everything else is laid out as placeholders for
/// <see cref="ControlCellStreamer"/> (or the game-side ControlStreamer) to materialise around the camera.
/// </summary>
public static class LevelSettings
{
	public static int MaxPlacements = 4000;
	public static int MaxUniqueModels = 60;
	public static int CellRadius = 0;
	public static int BuildSeconds = 30;
	public static int Streaming = 1;
	public static int MaxPlaceholders = 120000;
	public static int ParseCells = 0;        // 1 = also scan every EPxxx_yyy.bin cell (they hold Umbra/nav data, not placements)
	public static int AllParts = 0;          // 1 = scan every part of every file, not only cid_staticobject.bin
	public static int GridUnits = 1024;      // streaming cell size in s&box units (1024 ≈ 26 m)
	public static int HashProbe = 1;         // brute-force hash probe when the package ids don't resolve the level's mesh ids
	public static int Entities = 1;          // also place GenericEntity MeshComponents (cid_genericentity/cid_genericcomponent)
	public static int Lights = 1;            // place the level's point/spot lights (heuristic decode of the light components)
	public static int MaxLights = 6000;
	public static int LightsPerCell = 40;
	public static float LightScale = 0.6f;   // s&box brightness = LightScale × intensity^LightGamma, at most LightCap
	public static float LightGamma = 0.5f;
	public static float LightCap = 10f;
	public static float RangeThreshold = 0.05f; // a light reaches where intensity / d² (d in metres) drops to this
	public static float MaxRange = 25f;      // metres; cap on any light's radius
	public static float MinIntensity = 0.02f;// lights dimmer than this are not placed
	public static float Ambient = 0.03f;     // ambient floor (the Oldest House is dark: its own lights do the work)
	public static float Sun = 0f;            // directional light intensity (0 = none; interiors have no sun)
	public static int Sky = 0;               // 0 = flat white background like the game's void, 1 = day skybox
	public static int SkyLight = 0;          // 1 = the skybox also lights the scene (makes interiors look fullbright)
	public static int SpotAxis = 1;          // which local axis a spot shines down: 1 = +Z (as Alan Wake), -1 = -Z, 2 = -Y, 3 = +X, -3 = -X
	public static int LightColourOrder = 0;  // 0 = auto, 1 = R,G,B,A, 2 = B,G,R,A
	public static int StreamDistance = 10000;// s&box units from the camera within which cells are materialised (10000 ≈ 250 m)
	public static int StreamDetail = 600;    // props at least this big (bounding radius × scale, units) are shown out to StreamDistance; smaller ones proportionally nearer

	static bool _loaded;

	public static void Load()
	{
		if ( _loaded ) return;
		_loaded = true;
#if PRECOMPILED
		try
		{
			var path = "mounts/Control/control.json";
			if ( !System.IO.File.Exists( path ) ) path = System.IO.Path.Combine( AppContext.BaseDirectory, path );
			if ( !System.IO.File.Exists( path ) ) return;
			using var doc = System.Text.Json.JsonDocument.Parse( System.IO.File.ReadAllText( path ) );
			foreach ( var prop in doc.RootElement.EnumerateObject() )
			{
				if ( prop.Value.ValueKind != System.Text.Json.JsonValueKind.Number ) continue;
				double d = prop.Value.GetDouble();
				int v = (int)Math.Round( d );
				switch ( prop.Name.ToLowerInvariant() )
				{
					case "lightscale": LightScale = (float)d; break;
					case "ambient": Ambient = (float)d; break;
					case "sun": Sun = (float)d; break;
					case "lightgamma": LightGamma = (float)d; break;
					case "lightcap": LightCap = (float)d; break;
					case "rangethreshold": RangeThreshold = (float)d; break;
					case "maxrange": MaxRange = (float)d; break;
					case "minintensity": MinIntensity = (float)d; break;
					case "sky": Sky = v; break;
					case "skylight": SkyLight = v; break;
					case "spotaxis": SpotAxis = v; break;
					case "lightcolourorder": case "lightcolororder": LightColourOrder = v; break;
					case "streamdistance": StreamDistance = v; break;
					case "streamdetail": StreamDetail = v; break;
					case "maxplacements": MaxPlacements = v; break;
					case "maxuniquemodels": MaxUniqueModels = v; break;
					case "cellradius": CellRadius = v; break;
					case "buildseconds": BuildSeconds = v; break;
					case "streaming": Streaming = v; break;
					case "maxplaceholders": MaxPlaceholders = v; break;
					case "parsecells": ParseCells = v; break;
					case "allparts": AllParts = v; break;
					case "gridunits": GridUnits = v; break;
					case "hashprobe": HashProbe = v; break;
					case "entities": Entities = v; break;
					case "lights": Lights = v; break;
					case "maxlights": MaxLights = v; break;
					case "lightspercell": LightsPerCell = v; break;
				}
			}
			ControlMount.Log.Info( $"control.json: MaxPlacements={MaxPlacements} MaxUniqueModels={MaxUniqueModels} CellRadius={CellRadius} BuildSeconds={BuildSeconds} Streaming={Streaming} MaxPlaceholders={MaxPlaceholders} Entities={Entities} Lights={Lights} MaxLights={MaxLights} LightScale={LightScale} LightGamma={LightGamma} LightCap={LightCap} RangeThreshold={RangeThreshold} MaxRange={MaxRange} MinIntensity={MinIntensity} Ambient={Ambient} Sun={Sun} Sky={Sky} SkyLight={SkyLight} SpotAxis={SpotAxis} LightColourOrder={LightColourOrder} StreamDistance={StreamDistance} StreamDetail={StreamDetail}" );
		}
		catch ( Exception e ) { ControlMount.Log.Warning( $"control.json: {e.Message}" ); }
#endif
	}
}

/// <summary>
/// Builds a scene from a level's cell files. Phase 1 (<see cref="LoadAsync"/>, background thread): read every cell,
/// split the RMDL container into parts, decode the <c>content::StaticObject</c> records and resolve their mesh
/// hashes. Phase 2 (<see cref="BuildScene"/>, main thread): pick the densest region of the level and spawn
/// placements within the <see cref="LevelSettings"/> budgets, with a wall-clock cut-off so the game never freezes
/// for more than a known time.
/// </summary>
public sealed class CellSceneLoader( LevelInfo level ) : SceneLoader<ControlMount>
{
	public override string Title => level.Name;

	sealed record Parsed( string Cell, int X, int Z, string MeshPath, FoundTransform Transform );
	sealed record ParsedLight( string Cell, int X, int Z, EntityPlacementExtractor.Light Light, FoundTransform Transform );
	List<ParsedLight> _lights = new();

	List<Parsed> _placements = new();
	readonly List<string> _report = new();
	int _filesRead, _filesFailed, _decoded, _unresolved;

	protected override Task<object> LoadAsync()
	{
		try { Parse(); }
		catch ( Exception e ) { ControlMount.Log.Warning( $"{level.Name}: parsing failed: {e}" ); }
		return base.LoadAsync();
	}

	void Parse()
	{
		LevelSettings.Load();
		var watch = Stopwatch.StartNew();

		var meshPaths = Host.PathsWithExtension( ".binfbx" ).ToList();
		var extractor = new StaticObjectExtractor( meshPaths );

		// Placements live in the level-wide files (tasks.bin → cid_staticobject.bin). The EPxxx_yyy.bin cells hold
		// Umbra tiles, navmesh and AI grids; they are only read on request (ParseCells) or sampled for their part names.
		var items = level.OtherBins.Select( b => (Name: b.FileName, Entry: b) ).ToList();
		if ( LevelSettings.ParseCells != 0 )
			items.AddRange( level.Cells.OrderBy( c => c.X ).ThenBy( c => c.Z ).Select( c => (Name: c.Name, Entry: c.Entry) ) );

		var partStats = new Dictionary<string, (int Files, long Bytes, int Records, int Statics)>( StringComparer.OrdinalIgnoreCase );
		var kinds = new Dictionary<string, int>();
		var placements = new List<Parsed>();
		var pending = new List<StaticPlacement>();
		var sniffParts = new List<(string Name, ReadOnlyMemory<byte> Data)>();
		float grid = Math.Max( 256, LevelSettings.GridUnits );
		ReadOnlyMemory<byte> entityPart = default, componentPart = default;

		foreach ( var (name, entry) in items )
		{
			List<CellBlob> blobs;
			string kind;
			try
			{
				var bytes = Host.ReadEntry( entry );
				blobs = ReadBlobs( bytes, out kind );
				if ( blobs is null )
				{
					if ( _filesFailed < 5 ) ControlMount.Log.Warning( $"{entry.Path}: unknown container (first bytes {System.Convert.ToHexString( bytes.AsSpan( 0, Math.Min( 16, bytes.Length ) ) )})" );
					_filesFailed++;
					continue;
				}
			}
			catch ( Exception e )
			{
				if ( _filesFailed < 5 ) ControlMount.Log.Warning( $"{entry.Path}: {e.Message}" );
				_filesFailed++;
				continue;
			}

			_filesRead++;
			kinds[kind] = kinds.GetValueOrDefault( kind ) + 1;
			bool isCell = level.Cells.Any( c => c.Entry == entry );
			if ( !isCell )
				ControlMount.Log.Info( $"{entry.Path}: {kind}, {blobs.Count} parts: {string.Join( ", ", blobs.Select( b => $"{b.Name} ({b.Data.Length})" ) )}" );

			foreach ( var blob in blobs )
			{
				if ( blob.Data.Length < 16 ) continue;
				bool wanted = LevelSettings.AllParts != 0 || blob.Name.Contains( "staticobject", StringComparison.OrdinalIgnoreCase );
				if ( !wanted ) continue;
				var data = blob.Data.Span;

				List<StaticPlacement> statics;
				StaticObjectExtractor.Stats stats;
				var partWatch = Stopwatch.StartNew();
				try { statics = extractor.Extract( data, out stats ); }
				catch ( Exception e ) { ControlMount.Log.Warning( $"{entry.Path}/{blob.Name}: block scan failed: {e.Message}" ); statics = new(); stats = default; }

				var st = partStats.GetValueOrDefault( blob.Name );
				partStats[blob.Name] = (st.Files + 1, st.Bytes + blob.Data.Length, st.Records + stats.Blocks, st.Statics + statics.Count);

				if ( !isCell )
					ControlMount.Log.Info( $"  {blob.Name}: {stats.Blocks} records, {stats.StaticObjects} StaticObjects ({stats.ByCrc} by type id, {stats.ByStructure} by shape, {stats.ParseFailures} unparsable) in {partWatch.Elapsed.TotalSeconds:0.0}s; head {System.Convert.ToHexString( data[..Math.Min( 32, data.Length )] )}" );

				foreach ( var sp in statics ) { _decoded++; pending.Add( sp ); }
			}

			foreach ( var blob in blobs )
			{
				if ( blob.Name.Equals( "cid_genericentity.bin", StringComparison.OrdinalIgnoreCase ) ) entityPart = blob.Data;
				if ( blob.Name.Equals( "cid_genericcomponent.bin", StringComparison.OrdinalIgnoreCase ) ) componentPart = blob.Data;
			}

			// Strings next to ids in any part (dp_task.bin & co) may be an explicit id → path table.
			foreach ( var blob in blobs )
			{
				if ( blob.Data.Length < 32 || blob.Name.Contains( "umbra", StringComparison.OrdinalIgnoreCase ) ) continue;
				sniffParts.Add( (entry.Path + "/" + blob.Name, blob.Data) );
			}

			if ( isCell && _filesRead % 300 == 0 )
				ControlMount.Log.Info( $"{level.Name}: {_filesRead}/{items.Count} files parsed, {placements.Count} placements so far ({watch.Elapsed.TotalSeconds:0}s)" );
		}

		// Entities with MeshComponents (doors, furniture, anything placed as an entity rather than a StaticObject).
		int entityPlacements = 0;
		if ( LevelSettings.Entities != 0 && entityPart.Length > 16 && componentPart.Length > 16 )
		{
			var entityWatch = Stopwatch.StartNew();
			var ex = new EntityPlacementExtractor { ColourOrder = LevelSettings.LightColourOrder };
			try { ex.Run( entityPart.Span, componentPart.Span ); }
			catch ( Exception e ) { ControlMount.Log.Warning( $"{level.Name}: entity extraction failed: {e}" ); }
			foreach ( var line in ex.Report ) ControlMount.Log.Info( $"{level.Name}: entities: {line}" );
			foreach ( var pl in ex.Placements )
			{
				var so = new StaticObject { RenderMesh = pl.MeshRid, MaterialSet = pl.Blueprint };
				Array.Copy( pl.Transform, so.Transform, 12 );
				pending.Add( new StaticPlacement { Object = so } );
				entityPlacements++;
			}
			if ( LevelSettings.Lights != 0 )
			{
				foreach ( var l in ex.Lights )
				{
					var so = new StaticObject(); Array.Copy( l.Transform, so.Transform, 12 );
					var t = StaticObjectExtractor.ToTransform( so );
					var pos = RmdlSceneLoader.Convert( t ).position;
					int gx = (int)MathF.Floor( pos.x / grid ), gz = (int)MathF.Floor( pos.y / grid );
					_lights.Add( new ParsedLight( $"cell_{gx}_{gz}", gx, gz, l, t ) );
				}
			}
			ControlMount.Log.Info( $"{level.Name}: {entityPlacements} entity mesh placements and {_lights.Count} lights in {entityWatch.Elapsed.TotalSeconds:0.0}s (plus {pending.Count - entityPlacements} StaticObjects)" );
		}

		// Resolve mesh ids. First the FNV-1a-64 path guess (already applied by the extractor), then a brute-force probe of
		// spellings × algorithms over the package list, then any explicit id → path tables found in the level files.
		var ids = new HashSet<ulong>();
		foreach ( var sp in pending ) { if ( sp.Object.RenderMesh != 0 ) ids.Add( sp.Object.RenderMesh ); if ( sp.Object.StreamedCollisionPackage != 0 ) ids.Add( sp.Object.StreamedCollisionPackage ); }
		var table = new Dictionary<ulong, string>();

		// 1. The package directory: every file entry carries its 64-bit id.
		int byPackageId = 0;
		foreach ( var id in ids )
		{
			var e = Host.EntryById( id );
			if ( e is null ) continue;
			table[id] = e.Path;
			byPackageId++;
		}
		ControlMount.Log.Info( $"{level.Name}: {byPackageId} of {ids.Count} ids found in the package directory ({Host.IdCount} ids known); e.g. {string.Join( " | ", table.Take( 4 ).Select( kv => $"0x{kv.Key:X16}={kv.Value}" ) )}" );

		// 2. The .packmeta resource databases: names + records holding the 64-bit ids.
		if ( pending.Count > 0 && byPackageId < ids.Count / 2 )
		{
			var pmWatch = Stopwatch.StartNew();
			int pmResolved = 0;
			bool IsMeshName( string n ) => n.EndsWith( ".binfbx", StringComparison.OrdinalIgnoreCase ) || n.EndsWith( ".binpx", StringComparison.OrdinalIgnoreCase ) || n.EndsWith( ".binapx", StringComparison.OrdinalIgnoreCase );
			var renderIds = new HashSet<ulong>( pending.Select( sp => sp.Object.RenderMesh ).Where( id => id != 0 ) );
			var collisionIds = new HashSet<ulong>( pending.Select( sp => sp.Object.StreamedCollisionPackage ).Where( id => id != 0 ) );
			foreach ( var pm in Host.PackMeta() )
			{
				if ( pm.Count < 100 ) continue; // language packs with nothing in them
				try
				{
					pmResolved += pm.Resolve( renderIds, collisionIds, table, out var report );
					ControlMount.Log.Info( $"{level.Name}: packmeta {report}" );
				}
				catch ( Exception e ) { ControlMount.Log.Warning( $"{level.Name}: packmeta {pm.Source}: {e}" ); }
			}
			var distinctMeshes = table.Values.Where( IsMeshName ).Distinct( StringComparer.OrdinalIgnoreCase ).Count();
			ControlMount.Log.Info( $"{level.Name}: packmeta table: {distinctMeshes} distinct mesh/physics paths for {table.Count} ids" );
			ControlMount.Log.Info( $"{level.Name}: packmeta resolved {pmResolved} of {ids.Count} ids in {pmWatch.Elapsed.TotalSeconds:0.0}s; e.g. {string.Join( " | ", table.Take( 4 ).Select( kv => $"0x{kv.Key:X16}={kv.Value}" ) )}" );
		}

		// 2b. Hunt the ids in file heads, packmeta and global tables.
		if ( pending.Count > 0 && table.Count < ids.Count / 2 && LevelSettings.HashProbe != 0 )
		{
			var hunt = new IdHunt( Host, ids );
			try { hunt.Run( TimeSpan.FromSeconds( 90 ) ); } catch ( Exception e ) { ControlMount.Log.Warning( $"{level.Name}: id hunt failed: {e.Message}" ); }
			foreach ( var line in hunt.Report ) ControlMount.Log.Info( $"{level.Name}: id hunt: {line}" );
			foreach ( var kv in hunt.Table ) table.TryAdd( kv.Key, kv.Value );
			if ( hunt.Table.Count > 0 ) ControlMount.Log.Info( $"{level.Name}: id hunt table e.g. {string.Join( " | ", hunt.Table.Take( 5 ).Select( kv => $"0x{kv.Key:X16}={kv.Value}" ) )}" );
		}

		// 3. Only if that failed too: brute-force spellings × algorithms, then id→string tables inside the level files.
		if ( pending.Count > 0 && table.Count < ids.Count / 2 && LevelSettings.HashProbe != 0 )
		{
			var probeWatch = Stopwatch.StartNew();
			var resolver = new RidResolver();
			try { resolver.Probe( ids, Host.AllPaths, p => p.EndsWith( ".binfbx", StringComparison.OrdinalIgnoreCase ) ); }
			catch ( Exception e ) { ControlMount.Log.Warning( $"{level.Name}: hash probe failed: {e.Message}" ); }
			ControlMount.Log.Info( $"{level.Name}: hash probe over {ids.Count} ids in {probeWatch.Elapsed.TotalSeconds:0.0}s: {resolver.Report()}" );
			foreach ( var kv in resolver.Resolved ) table.TryAdd( kv.Key, kv.Value );

			var layouts = new Dictionary<string, int>();
			var strings = new List<string>();
			int tableHits = 0;
			foreach ( var (name, data) in sniffParts )
			{
				try { tableHits += RidTableSniffer.Sniff( data.Span, ids, table, layouts, strings ); }
				catch ( Exception e ) { ControlMount.Log.Warning( $"{name}: table sniff failed: {e.Message}" ); }
			}
			ControlMount.Log.Info( $"{level.Name}: id→string table sniff: {tableHits} ids matched ({string.Join( ", ", layouts.Select( kv => $"{kv.Key}×{kv.Value}" ) )})" );
		}

		string ToMeshPath( string resolved )
		{
			if ( resolved is null ) return null;
			if ( Host.TryGetEntry( resolved, out var e ) && e.Extension == ".binfbx" ) return e.Path;
			var stem = System.IO.Path.GetFileNameWithoutExtension( resolved );
			var hit = Host.PathsWithFileName( stem + ".binfbx" ).FirstOrDefault();
			return hit;
		}

		var meshExts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var collisionExts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var sp in pending )
		{
			if ( table.TryGetValue( sp.Object.RenderMesh, out var mp ) ) { var x = System.IO.Path.GetExtension( mp ); meshExts[x] = meshExts.GetValueOrDefault( x ) + 1; }
			if ( table.TryGetValue( sp.Object.StreamedCollisionPackage, out var cp ) ) { var x = System.IO.Path.GetExtension( cp ); collisionExts[x] = collisionExts.GetValueOrDefault( x ) + 1; }
		}
		ControlMount.Log.Info( $"{level.Name}: render mesh ids resolve to {string.Join( " ", meshExts.Select( kv => $"{kv.Key}×{kv.Value}" ) )}; collision ids to {string.Join( " ", collisionExts.Select( kv => $"{kv.Key}×{kv.Value}" ) )}" );

		var unresolvedExamples = new List<string>();
		foreach ( var sp in pending )
		{
			var mesh = sp.MeshPath;
			if ( mesh is null && table.TryGetValue( sp.Object.RenderMesh, out var r1 ) ) mesh = ToMeshPath( r1 );
			if ( mesh is null && table.TryGetValue( sp.Object.StreamedCollisionPackage, out var r2 ) ) mesh = ToMeshPath( r2 );
			if ( mesh is null )
			{
				_unresolved++;
				if ( unresolvedExamples.Count < 6 && table.TryGetValue( sp.Object.RenderMesh, out var raw ) ) unresolvedExamples.Add( $"0x{sp.Object.RenderMesh:X16}→{raw}" );
				continue;
			}
			var t = StaticObjectExtractor.ToTransform( sp.Object );
			var pos = RmdlSceneLoader.Convert( t ).position;
			int gx = (int)MathF.Floor( pos.x / grid ), gz = (int)MathF.Floor( pos.y / grid );
			placements.Add( new Parsed( $"cell_{gx}_{gz}", gx, gz, mesh, t ) );
		}
		if ( unresolvedExamples.Count > 0 ) ControlMount.Log.Info( $"{level.Name}: ids with a string but no .binfbx e.g. {string.Join( " | ", unresolvedExamples )}" );

		// What the cells contain, from a small sample, so we know whether anything else is hiding in them.
		if ( LevelSettings.ParseCells == 0 )
		{
			var cellParts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
			foreach ( var cell in level.Cells.OrderByDescending( c => c.Entry.Length ).Take( 12 ) )
			{
				try
				{
					var blobs = ReadBlobs( Host.ReadEntry( cell.Entry ), out _ );
					if ( blobs is null ) continue;
					foreach ( var bl in blobs ) if ( bl.Data.Length > 16 ) cellParts[bl.Name] = cellParts.GetValueOrDefault( bl.Name ) + 1;
				}
				catch ( Exception ) { }
			}
			ControlMount.Log.Info( $"{level.Name}: parts in the 12 largest cells: {string.Join( ", ", cellParts.OrderByDescending( kv => kv.Value ).Select( kv => $"{kv.Key}×{kv.Value}" ) )}" );
		}

		_placements = placements;
		var distinct = placements.Select( p => p.MeshPath ).Distinct( StringComparer.OrdinalIgnoreCase ).Count();
		ControlMount.Log.Info( $"{level.Directory}: {_filesRead} files parsed in {watch.Elapsed.TotalSeconds:0.0}s ({_filesFailed} failed; {string.Join( ", ", kinds.Select( kv => $"{kv.Key}×{kv.Value}" ) )}), {_decoded} StaticObjects decoded, {placements.Count} with a known mesh, {_unresolved} unresolved, {distinct} distinct meshes, matrix prefix {StaticObject.ObservedPrefix} bytes" );
		if ( placements.Count > 0 )
		{
			var sample = placements.Take( 5 ).Select( p => $"{System.IO.Path.GetFileName( p.MeshPath )} @ ({string.Join( ",", p.Transform.Position.Select( f => f.ToString( "0.#" ) ) )}) scale ({string.Join( ",", p.Transform.Scale.Select( f => f.ToString( "0.##" ) ) )})" );
			ControlMount.Log.Info( $"  e.g. {string.Join( " | ", sample )}" );
			var xs = placements.Select( p => p.Transform.Position[0] ).ToList(); var ys = placements.Select( p => p.Transform.Position[1] ).ToList(); var zs = placements.Select( p => p.Transform.Position[2] ).ToList();
			ControlMount.Log.Info( $"  extent (Control units): x {xs.Min():0}..{xs.Max():0}, y {ys.Min():0}..{ys.Max():0}, z {zs.Min():0}..{zs.Max():0}" );
		}
		if ( _unresolved > 0 && extractor.UnresolvedRids.Count > 0 )
			ControlMount.Log.Info( $"  unresolved mesh ids e.g. {string.Join( " ", extractor.UnresolvedRids.Select( r => "0x" + r.ToString( "X16" ) ) )}" );
		if ( placements.Count == 0 )
		{
			foreach ( var line in extractor.Samples ) ControlMount.Log.Info( $"  sample record: {line}" );
			ControlMount.Log.Warning( $"{level.Name}: no placements decoded — send sbox.log" );
		}
	}

	protected override void BuildScene()
	{
		var watch = Stopwatch.StartNew();
		var root = new GameObject( true, Title ) { IsStatic = true };
		RmdlSceneLoader.AddDefaultLighting( root, LevelSettings.Sun, LevelSettings.Ambient, LevelSettings.Sky, LevelSettings.SkyLight != 0 );

		var selected = SelectRegion( _placements, out var centre, out int radius, out int cellsInRegion );
		var selectedSet = new HashSet<Parsed>( selected );

		var modelCache = new Dictionary<string, Model>( StringComparer.OrdinalIgnoreCase );
		var cellObjects = new Dictionary<string, GameObject>( StringComparer.OrdinalIgnoreCase );
		var positions = new List<Vector3>();
		int spawned = 0, skippedModels = 0, failed = 0, placeholders = 0;
		bool timedOut = false;
		var budget = TimeSpan.FromSeconds( Math.Max( 5, LevelSettings.BuildSeconds ) );
		bool streaming = LevelSettings.Streaming != 0;

		GameObject CellObject( string cell )
		{
			if ( !cellObjects.TryGetValue( cell, out var go ) )
			{
				cellObjects[cell] = go = new GameObject( true, cell ) { Parent = root, IsStatic = true };
				go.Tags.Add( "control_cell" );
			}
			return go;
		}

		// 1. Eager start area: most used meshes first, so the model budget goes to what fills the level.
		var byUse = selected.GroupBy( p => p.MeshPath, StringComparer.OrdinalIgnoreCase ).OrderByDescending( g => g.Count() ).ToList();
		var materialised = new HashSet<Parsed>();
		foreach ( var group in byUse )
		{
			if ( watch.Elapsed > budget ) { timedOut = true; break; }
			if ( spawned >= LevelSettings.MaxPlacements ) break;
			if ( modelCache.Count >= LevelSettings.MaxUniqueModels && !modelCache.ContainsKey( group.Key ) ) { skippedModels += group.Count(); continue; }

			foreach ( var p in group )
			{
				if ( spawned >= LevelSettings.MaxPlacements ) break;
				var go = Placeholder( CellObject( p.Cell ), p );
				placeholders++;
				if ( Materialise( go, modelCache, p.MeshPath ) ) { spawned++; positions.Add( go.WorldPosition ); }
				else failed++;
				materialised.Add( p );
				if ( modelCache.TryGetValue( p.MeshPath, out var m ) && m is null ) { failed += group.Count() - 1; break; }
			}
		}

		// 2. Placeholders for everything else, nearest cells to the start area first, for the streamer.
		if ( streaming )
		{
			var centreCell = _placements.Where( p => p.X != int.MinValue && selectedSet.Contains( p ) ).Select( p => (p.X, p.Z) ).FirstOrDefault();
			foreach ( var p in _placements.Where( p => !materialised.Contains( p ) ).OrderBy( p => p.X == int.MinValue ? 0 : Math.Max( Math.Abs( p.X - centreCell.X ), Math.Abs( p.Z - centreCell.Z ) ) ) )
			{
				if ( placeholders >= LevelSettings.MaxPlaceholders ) break;
				Placeholder( CellObject( p.Cell ), p );
				placeholders++;
			}
		}

		// The level's own lights, nearest the start area first, as children of their cells (so they stream with them).
		int lightsPlaced = 0;
		if ( _lights.Count > 0 )
		{
			var centreCell = _placements.Where( p => p.X != int.MinValue && selectedSet.Contains( p ) ).Select( p => (p.X, p.Z) ).FirstOrDefault();
			var perCell = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
			foreach ( var l in _lights.OrderBy( l => Math.Max( Math.Abs( l.X - centreCell.X ), Math.Abs( l.Z - centreCell.Z ) ) ) )
			{
				if ( lightsPlaced >= LevelSettings.MaxLights ) break;
				if ( perCell.GetValueOrDefault( l.Cell ) >= LevelSettings.LightsPerCell ) continue;
				perCell[l.Cell] = perCell.GetValueOrDefault( l.Cell ) + 1;
				try { PlaceLight( CellObject( l.Cell ), l ); lightsPlaced++; }
				catch ( Exception e ) { if ( lightsPlaced == 0 ) ControlMount.Log.Warning( $"light: {e.Message}" ); }
			}
		}

		// Cell objects sit at the centre of their props so the streamer can measure distance to them; props keep their world transform.
		foreach ( var cellObject in cellObjects.Values )
		{
			var kids = cellObject.Children;
			if ( kids.Count == 0 ) continue;
			var c = kids.Aggregate( Vector3.Zero, ( acc, k ) => acc + k.WorldPosition ) / kids.Count;
			var keep = kids.Select( k => k.WorldTransform ).ToList();
			cellObject.WorldPosition = c;
			for ( int i = 0; i < kids.Count; i++ ) kids[i].WorldTransform = keep[i];
		}

		// Centre the start area on the origin (heights kept) and put a spawn point there.
		var mean = positions.Count > 0 ? positions.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / positions.Count : Vector3.Zero;
		root.WorldPosition = new Vector3( -mean.x, -mean.y, 0 );
		float floor = positions.Count > 0 ? positions.OrderBy( p => p.z ).ElementAt( positions.Count / 10 ).z : 0;
		var spawn = new GameObject( true, "spawn" ) { Parent = root };
		spawn.WorldPosition = new Vector3( 0, 0, floor + 48 );
		spawn.AddComponent<SpawnPoint>();
		spawn.Tags.Add( "spawn" );

		if ( streaming )
		{
			try
			{
				var host = new GameObject( true, "control_streamer" ) { Parent = root };
				var streamer = host.AddComponent<ControlCellStreamer>();
				streamer.Distance = LevelSettings.StreamDistance;
				streamer.DetailRadius = LevelSettings.StreamDetail;
				ControlMount.Log.Info( streamer is not null ? "[Control] in-mount streamer attached (if it never reports, add GameCode/ControlStreamer.cs to your game project)" : "[Control] in-mount streamer could not be created; use GameCode/ControlStreamer.cs in your game project" );
			}
			catch ( Exception e ) { ControlMount.Log.Warning( $"[Control] in-mount streamer failed ({e.Message}); use GameCode/ControlStreamer.cs in your game project" ); }
		}

		ControlMount.Log.Info( $"{level.Name}: start area around cell {centre} (radius {radius}, {cellsInRegion} cells): {spawned} of {selected.Count} placements materialised in {watch.Elapsed.TotalSeconds:0.0}s — {modelCache.Count( kv => kv.Value is not null )} models loaded, {modelCache.Count( kv => kv.Value is null )} failed to load, {failed} placements failed, {skippedModels} skipped by MaxUniqueModels{(timedOut ? ", stopped by BuildSeconds" : "")}; {placeholders} placeholders in {cellObjects.Count} cells for streaming ({_placements.Count} placements in the level); {lightsPlaced} of {_lights.Count} lights placed" );
		if ( spawned < selected.Count && !streaming )
			ControlMount.Log.Info( $"{level.Name}: raise the limits in mounts/Control/control.json to see more (MaxPlacements={LevelSettings.MaxPlacements}, MaxUniqueModels={LevelSettings.MaxUniqueModels}, BuildSeconds={LevelSettings.BuildSeconds}, CellRadius={LevelSettings.CellRadius})" );
	}

	/// <summary>One of the level's lights (entity transform; colour/intensity from the record). No shadows: there are thousands.</summary>
	void PlaceLight( GameObject cell, ParsedLight l )
	{
		if ( l.Light.Intensity < LevelSettings.MinIntensity ) return;
		var (position, rotation, _) = RmdlSceneLoader.Convert( l.Transform );
		var go = new GameObject( true, $"light_{l.Light.Kind}" ) { Parent = cell };
		go.WorldPosition = position;
		go.Tags.Add( "control_light" );
		var colour = new Color( l.Light.Colour[0], l.Light.Colour[1], l.Light.Colour[2] );
		// Control intensities run from 0.05 to 5000 (spot median 15, point median 1): compress them into s&box brightness,
		// and let a light reach as far as its inverse-square falloff stays above RangeThreshold (never beyond its own range).
		float intensity = Math.Clamp( LevelSettings.LightScale * MathF.Pow( l.Light.Intensity, LevelSettings.LightGamma ), 0.02f, LevelSettings.LightCap );
		float metres = MathF.Sqrt( l.Light.Intensity / MathF.Max( LevelSettings.RangeThreshold, 1e-4f ) );
		if ( l.Light.RadiusMetres > 0f ) metres = MathF.Min( metres, l.Light.RadiusMetres );
		float radius = Math.Clamp( metres, 0.75f, LevelSettings.MaxRange ) * BinFbxModelLoader.Scale;
		if ( l.Light.Kind == "spot" )
		{
			// The entity's local axes in s&box space; which one the spot shines down is SpotAxis (Alan Wake used local +Z).
			var axes = RmdlSceneLoader.LocalAxes( l.Transform );
			var forward = LevelSettings.SpotAxis switch { -1 => -axes.z, 2 => -axes.y, -2 => axes.y, 3 => axes.x, -3 => -axes.x, _ => axes.z };
			var up = MathF.Abs( Vector3.Dot( forward.Normal, axes.y.Normal ) ) > 0.95f ? axes.z : axes.y;
			go.WorldRotation = Rotation.LookAt( forward, up );
			var spot = go.AddComponent<SpotLight>();
			spot.LightColor = colour * intensity;
			spot.Radius = radius;
			spot.ConeOuter = Math.Clamp( l.Light.ConeOuter, 5f, 89f );
			spot.ConeInner = Math.Clamp( l.Light.ConeInner, 1f, spot.ConeOuter );
			spot.Shadows = false;
		}
		else
		{
			var point = go.AddComponent<PointLight>();
			point.LightColor = colour * intensity;
			point.Radius = radius;
			point.Shadows = false;
		}
		_ = rotation;
	}

	/// <summary>A placement without a renderer: transform + the mesh's mount path as the name, tagged for the streamer.</summary>
	GameObject Placeholder( GameObject cell, Parsed p )
	{
		var go = new GameObject( true, Host.MountedPath( p.MeshPath ) + ".vmdl" ) { Parent = cell, IsStatic = true };
		var (position, rotation, scale) = RmdlSceneLoader.Convert( p.Transform );
		go.WorldPosition = position;
		go.WorldRotation = rotation;
		if ( scale != Vector3.One ) go.WorldScale = scale;
		go.Tags.Add( "control_prop" );
		return go;
	}

	bool Materialise( GameObject go, Dictionary<string, Model> modelCache, string meshPath )
	{
		if ( !modelCache.TryGetValue( meshPath, out var model ) )
		{
			try { model = Model.Load( go.Name ); } catch ( Exception ) { model = null; }
			if ( model is null || model.IsError ) model = null;
			modelCache[meshPath] = model;
		}
		if ( model is null ) return false;

		var renderer = go.AddComponent<ModelRenderer>();
		renderer.Model = model;
		if ( model.Physics is not null && model.Physics.Parts.Count > 0 )
		{
			var collider = go.AddComponent<ModelCollider>();
			collider.Model = model;
			collider.Static = true;
		}
		return true;
	}

	/// <summary>
	/// The cells around the densest one, grown until the placement budget is reached (or the configured radius);
	/// level-wide files (no cell coordinate) are always included.
	/// </summary>
	static List<Parsed> SelectRegion( List<Parsed> all, out string centre, out int radius, out int cellCount )
	{
		centre = "-"; radius = -1; cellCount = 0;
		if ( all.Count == 0 ) return all;
		if ( LevelSettings.CellRadius < 0 ) { cellCount = all.Select( p => (p.X, p.Z) ).Distinct().Count(); return all; }

		var perCell = all.Where( p => p.X != int.MinValue ).GroupBy( p => (p.X, p.Z) ).ToDictionary( g => g.Key, g => g.Count() );
		if ( perCell.Count == 0 ) return all;

		// Densest 3x3 neighbourhood as the centre.
		var best = perCell.Keys.First(); int bestScore = -1;
		foreach ( var c in perCell.Keys )
		{
			int score = 0;
			for ( int dx = -1; dx <= 1; dx++ ) for ( int dz = -1; dz <= 1; dz++ ) score += perCell.GetValueOrDefault( (c.X + dx, c.Z + dz) );
			if ( score > bestScore ) { bestScore = score; best = c; }
		}
		centre = $"{best.X:000}_{best.Z:000}";

		int r = LevelSettings.CellRadius > 0 ? LevelSettings.CellRadius : 1;
		while ( true )
		{
			int count = perCell.Where( kv => Math.Abs( kv.Key.X - best.X ) <= r && Math.Abs( kv.Key.Z - best.Z ) <= r ).Sum( kv => kv.Value );
			if ( LevelSettings.CellRadius > 0 || count >= LevelSettings.MaxPlacements || r > 64 ) break;
			r++;
		}
		radius = r;
		var rr = r;
		var selected = all.Where( p => p.X == int.MinValue || (Math.Abs( p.X - best.X ) <= rr && Math.Abs( p.Z - best.Z ) <= rr) ).ToList();
		cellCount = selected.Where( p => p.X != int.MinValue ).Select( p => (p.X, p.Z) ).Distinct().Count();
		return selected;
	}

	public readonly record struct CellBlob( string Name, ReadOnlyMemory<byte> Data );

	/// <summary>
	/// The parts of one level file. Control ships its cells as RMDL containers (magic "RMDL", directory at the end —
	/// the format control-unpack extracts as .rmdl); the Alan Wake style zlib container is kept as a fallback.
	/// Returns null when the bytes are neither.
	/// </summary>
	public static List<CellBlob> ReadBlobs( byte[] bytes, out string kind )
	{
		if ( RmdlFile.LooksLike( bytes ) )
		{
			var rmdl = RmdlFile.Parse( bytes );
			kind = "rmdl";
			return rmdl.Parts.Select( p => new CellBlob( p.Name, bytes.AsMemory( p.Offset, p.Length ) ) ).ToList();
		}
		if ( CellContainer.LooksLike( bytes ) )
		{
			var c = CellContainer.Parse( bytes );
			kind = "cellcontainer/" + c.Compression;
			return c.Blobs.Select( b => new CellBlob( b.Name, c.Data.AsMemory( b.Offset, b.Size ) ) ).ToList();
		}
		kind = "";
		return null;
	}
}
