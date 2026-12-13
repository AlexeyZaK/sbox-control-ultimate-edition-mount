using System.Diagnostics;
using Dishonored.Formats;
using Dishonored.Streaming;

namespace Dishonored.Resource;

/// <summary>
/// Level packages → a scene. Phase 1 (<see cref="LoadAsync"/>, background): read each package's static-mesh
/// components and resolve their meshes to registered models. Phase 2 (<see cref="BuildScene"/>, main thread): one
/// GameObject per streaming cell with a placeholder per placement (transform + model mount path as the name), a start
/// area materialised up front, and a streamer that fills in the rest as you move.
/// </summary>
public sealed class LevelSceneLoader( List<DishonoredMount.PackageFile> files, string title ) : SceneLoader<DishonoredMount>
{
	public override string Title => title;

	sealed class Placement
	{
		public string File;
		public string ModelPath;
		public Vector3 Position;
		public Rotation Rotation;
		public Vector3 Scale;
		public float DrawDistance;
		public (int X, int Y) Cell;
	}

	readonly List<Placement> _placements = new();
	readonly List<Vector3> _playerStarts = new();
	int _components, _unresolved;
	readonly Dictionary<string, int> _unresolvedSamples = new();
	Vector3 _extentMin, _extentMax;

	protected override Task<object> LoadAsync()
	{
		try { Parse(); }
		catch ( Exception e ) { DishonoredMount.Log.Warning( $"{title}: parsing failed: {e}" ); }
		return base.LoadAsync();
	}

	void Parse()
	{
		var watch = Stopwatch.StartNew();
		float grid = Math.Max( 256, Settings.GridUnits );
		float scale = Settings.UnitScale;
		int filesRead = 0, filesFailed = 0;
		var sources = new Dictionary<string, int>();
		var actorClasses = new Dictionary<string, int>();
		var layouts = new Dictionary<string, int>();

		foreach ( var f in files )
		{
			UnrealPackage pkg;
			try { pkg = Host.OpenPackage( f ); }
			catch ( Exception e ) { filesFailed++; DishonoredMount.Log.Warning( $"{f.Path}: {e.Message}" ); continue; }
			if ( pkg is null ) { filesFailed++; continue; }

			var stats = new Level.Stats();
			List<MeshPlacement> placements;
			try { placements = Level.Placements( pkg, stats ); }
			catch ( Exception e ) { filesFailed++; DishonoredMount.Log.Warning( $"{f.Path}: {e.Message}" ); continue; }
			filesRead++;
			_components += stats.Components;
			foreach ( var (k, v) in stats.ActorClasses ) actorClasses[k] = actorClasses.GetValueOrDefault( k ) + v;
			foreach ( var (k, v) in stats.Layouts ) layouts[k] = layouts.GetValueOrDefault( k ) + v;
			if ( stats.Errors.Count > 0 ) DishonoredMount.Log.Info( $"{f.Stem}: {stats}; e.g. {string.Join( "; ", stats.Errors.Take( 3 ) )}" );
			if ( Settings.LogExports != 0 )
			{
				var histogram = pkg.Exports.GroupBy( e => e.ClassName ).OrderByDescending( g => g.Count() ).Take( 24 ).Select( g => $"{g.Key}×{g.Count()}" );
				DishonoredMount.Log.Info( $"{f.Stem}: {pkg.Exports.Length} exports: {string.Join( " ", histogram )}" );
			}

			foreach ( var start in Level.PlayerStarts( pkg ) ) _playerStarts.Add( new Vector3( start.X, -start.Y, start.Z ) * scale );

			foreach ( var mp in placements )
			{
				var modelPath = Host.MeshPathFor( pkg, mp.Mesh, out var reason );
				if ( modelPath is null )
				{
					_unresolved++;
					if ( _unresolvedSamples.Count < 12 && reason is not null ) _unresolvedSamples.TryAdd( reason, 1 );
					continue;
				}
				if ( !Convert( mp.Matrix, scale, out var position, out var rotation, out var scale3 ) ) continue;
				sources[mp.Source] = sources.GetValueOrDefault( mp.Source ) + 1;
				float draw = mp.CullDistance > 0 ? mp.CullDistance * scale : Settings.DefaultDraw;
				draw = Math.Clamp( Math.Max( draw, Settings.MinDraw ), Settings.MinDraw, Settings.StreamDistance );
				var p = new Placement { File = f.Stem, ModelPath = modelPath, Position = position, Rotation = rotation, Scale = scale3, DrawDistance = draw };
				p.Cell = ((int)MathF.Floor( p.Position.x / grid ), (int)MathF.Floor( p.Position.y / grid ));
				_placements.Add( p );
			}
		}

		DishonoredMount.Log.Info( $"{title}: {filesRead} packages ({filesFailed} failed): {_components} static mesh components → {_placements.Count} placements ({_unresolved} without a registered mesh) in {watch.Elapsed.TotalSeconds:0.0}s; transforms: {string.Join( ", ", sources.Select( kv => $"{kv.Key}×{kv.Value}" ) )}; {_playerStarts.Count} player starts" );
		if ( layouts.Count > 0 ) DishonoredMount.Log.Info( $"{title}: object layouts: {string.Join( ", ", layouts.OrderByDescending( kv => kv.Value ).Select( kv => $"{kv.Key}×{kv.Value}" ) )}" );
		if ( actorClasses.Count > 0 ) DishonoredMount.Log.Info( $"{title}: actor classes: {string.Join( ", ", actorClasses.OrderByDescending( kv => kv.Value ).Take( 12 ).Select( kv => $"{kv.Key}×{kv.Value}" ) )}" );
		if ( _unresolvedSamples.Count > 0 ) DishonoredMount.Log.Info( $"{title}: unresolved samples: {string.Join( " | ", _unresolvedSamples.Keys )}" );
		if ( _placements.Count > 0 )
		{
			_extentMin = _placements.Aggregate( new Vector3( float.MaxValue ), ( a, p ) => Vector3.Min( a, p.Position ) );
			_extentMax = _placements.Aggregate( new Vector3( float.MinValue ), ( a, p ) => Vector3.Max( a, p.Position ) );
			DishonoredMount.Log.Info( $"{title}: extent {_extentMin / scale:0} .. {_extentMax / scale:0} uu" );
		}
	}

	/// <summary>UE3 row-vector matrix → s&amp;box position / rotation / scale, mirroring Y (left- to right-handed).</summary>
	internal static bool Convert( float[] m, float unitScale, out Vector3 position, out Rotation rotation, out Vector3 scale )
	{
		position = default; rotation = Rotation.Identity; scale = Vector3.One;
		if ( m is null || m.Length < 16 ) return false;
		// M' = S·M·S with S = diag(1,-1,1): negate the Y column, then negate the Y row.
		var x = new Vector3( m[0], -m[1], m[2] );
		var y = new Vector3( -m[4], m[5], -m[6] );
		var z = new Vector3( m[8], -m[9], m[10] );
		position = new Vector3( m[12], -m[13], m[14] ) * unitScale;
		float sx = x.Length, sy = y.Length, sz = z.Length;
		if ( sx < 1e-6f || sy < 1e-6f || sz < 1e-6f || float.IsNaN( sx + sy + sz ) ) return false;
		x /= sx; y /= sy; z /= sz;
		// A mirrored placement (negative determinant): fold the mirror into the scale's X.
		if ( Vector3.Dot( Vector3.Cross( x, y ), z ) < 0 ) { x = -x; sx = -sx; }
		rotation = Rotation.LookAt( x, z );
		scale = new Vector3( sx, sy, sz );
		return !float.IsNaN( position.x ) && !float.IsNaN( position.y ) && !float.IsNaN( position.z );
	}

	protected override void BuildScene()
	{
		var watch = Stopwatch.StartNew();
		var root = new GameObject( true, Title ) { IsStatic = true };
		AddLighting( root );

		var selected = SelectStart( out var centreCell );
		var selectedSet = new HashSet<Placement>( selected );
		var modelCache = new Dictionary<string, Model>( StringComparer.OrdinalIgnoreCase );
		var cellObjects = new Dictionary<(int, int), GameObject>();
		var positions = new List<Vector3>();
		int spawned = 0, failed = 0, placeholders = 0, skippedModels = 0;
		bool timedOut = false;
		bool streaming = Settings.Streaming != 0;
		var budget = TimeSpan.FromSeconds( Math.Max( 5, Settings.BuildSeconds ) );
		float grid = Math.Max( 256, Settings.GridUnits );

		GameObject CellObject( (int X, int Y) cell )
		{
			if ( !cellObjects.TryGetValue( cell, out var go ) )
			{
				cellObjects[cell] = go = new GameObject( true, $"cell_{cell.X}_{cell.Y}" ) { Parent = root, IsStatic = true };
				go.WorldPosition = new Vector3( (cell.X + 0.5f) * grid, (cell.Y + 0.5f) * grid, 0 );
				go.Tags.Add( "dis_cell" );
			}
			return go;
		}

		foreach ( var p in _placements )
		{
			if ( placeholders >= Settings.MaxPlaceholders && !selectedSet.Contains( p ) ) continue;
			var go = Placeholder( CellObject( p.Cell ), p );
			placeholders++;
			bool eager = !streaming || selectedSet.Contains( p );
			if ( !eager ) continue;
			if ( timedOut || (watch.Elapsed > budget && (timedOut = true)) ) continue;
			if ( !modelCache.ContainsKey( p.ModelPath ) && modelCache.Count >= Settings.MaxUniqueModels && streaming ) { skippedModels++; continue; }
			if ( Materialise( go, modelCache, p.ModelPath ) ) { spawned++; positions.Add( go.WorldPosition ); }
			else failed++;
		}

		Vector3 start;
		float floor;
		if ( !float.IsNaN( Settings.StartX ) && !float.IsNaN( Settings.StartY ) )
		{
			start = new Vector3( Settings.StartX, -Settings.StartY, 0 ) * Settings.UnitScale;
			floor = _placements.Where( p => (p.Position - start).WithZ( 0 ).LengthSquared < 2000f * 2000f ).Select( p => p.Position.z ).DefaultIfEmpty( 0f ).Min();
		}
		else if ( _playerStarts.Count > 0 )
		{
			start = _playerStarts[0];
			floor = start.z;
		}
		else if ( positions.Count > 0 )
		{
			start = positions.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / positions.Count;
			floor = positions.OrderBy( p => p.z ).ElementAt( positions.Count / 10 ).z;
		}
		else
		{
			start = new Vector3( (centreCell.X + 0.5f) * grid, (centreCell.Y + 0.5f) * grid, 0 );
			floor = 0;
		}

		var spawn = new GameObject( true, "spawn" ) { Parent = root };
		spawn.WorldPosition = new Vector3( start.x, start.y, floor + 40f );
		spawn.AddComponent<SpawnPoint>();
		spawn.Tags.Add( "spawn" );

		if ( streaming )
		{
			try
			{
				var host = new GameObject( true, "dis_streamer" ) { Parent = root };
				var streamer = host.AddComponent<DishonoredStreamer>();
				streamer.Distance = Settings.StreamDistance;
				streamer.LodNear = 0f;
				DishonoredMount.Log.Info( "in-mount streamer attached (if it never reports, add GameCode/DishonoredStreamer.cs to your game project)" );
			}
			catch ( Exception e ) { DishonoredMount.Log.Warning( $"in-mount streamer failed ({e.Message}); use GameCode/DishonoredStreamer.cs in your game project" ); }
		}

		DishonoredMount.Log.Info( $"{title}: start cell {centreCell}: {spawned} of {selected.Count} placements materialised in {watch.Elapsed.TotalSeconds:0.0}s — {modelCache.Count( kv => kv.Value is not null )} models loaded, {modelCache.Count( kv => kv.Value is null )} failed, {failed} placements failed, {skippedModels} skipped by MaxUniqueModels{(timedOut ? ", stopped by BuildSeconds" : "")}; {placeholders} placeholders in {cellObjects.Count} cells ({_placements.Count} placements total); spawn at {spawn.WorldPosition / Settings.UnitScale:0} uu" );
	}

	GameObject Placeholder( GameObject cell, Placement p )
	{
		var go = new GameObject( true, Host.MountedPath( p.ModelPath ) + ".vmdl" ) { Parent = cell, IsStatic = true };
		go.WorldPosition = p.Position;
		go.WorldRotation = p.Rotation;
		if ( p.Scale != Vector3.One ) go.WorldScale = p.Scale;
		go.Tags.Add( "dis_prop" );
		go.Tags.Add( $"dd{(int)p.DrawDistance}" );
		return go;
	}

	bool Materialise( GameObject go, Dictionary<string, Model> modelCache, string modelPath )
	{
		if ( !modelCache.TryGetValue( modelPath, out var model ) )
		{
			try { model = Model.Load( go.Name ); } catch ( Exception ) { model = null; }
			if ( model is null || model.IsError ) model = null;
			modelCache[modelPath] = model;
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

	/// <summary>The cells around the first player start (or the densest 3×3 neighbourhood), grown until the placement budget is met.</summary>
	List<Placement> SelectStart( out (int X, int Y) centre )
	{
		centre = (0, 0);
		if ( _placements.Count == 0 ) return _placements;
		if ( Settings.Streaming == 0 ) return _placements;
		float grid = Math.Max( 256, Settings.GridUnits );
		var perCell = _placements.GroupBy( p => p.Cell ).ToDictionary( g => g.Key, g => g.Count() );

		if ( !float.IsNaN( Settings.StartX ) && !float.IsNaN( Settings.StartY ) )
			centre = ((int)MathF.Floor( Settings.StartX * Settings.UnitScale / grid ), (int)MathF.Floor( -Settings.StartY * Settings.UnitScale / grid ));
		else if ( _playerStarts.Count > 0 )
			centre = ((int)MathF.Floor( _playerStarts[0].x / grid ), (int)MathF.Floor( _playerStarts[0].y / grid ));
		else
		{
			int bestScore = -1;
			foreach ( var c in perCell.Keys )
			{
				int score = 0;
				for ( int dx = -1; dx <= 1; dx++ ) for ( int dy = -1; dy <= 1; dy++ ) score += perCell.GetValueOrDefault( (c.X + dx, c.Y + dy) );
				if ( score > bestScore ) { bestScore = score; centre = c; }
			}
		}

		int r = 1;
		while ( r < 64 )
		{
			var cc = centre; var rr = r;
			int count = perCell.Where( kv => Math.Abs( kv.Key.X - cc.X ) <= rr && Math.Abs( kv.Key.Y - cc.Y ) <= rr ).Sum( kv => kv.Value );
			if ( count >= Settings.MaxPlacements ) break;
			r++;
		}
		var c0 = centre; var r0 = r;
		return _placements.Where( p => Math.Abs( p.Cell.X - c0.X ) <= r0 && Math.Abs( p.Cell.Y - c0.Y ) <= r0 ).Take( Settings.MaxPlacements ).ToList();
	}

	static void AddLighting( GameObject root )
	{
		if ( Settings.Sun > 0f )
		{
			var sun = new GameObject( true, "sun" ) { Parent = root };
			sun.WorldRotation = Rotation.From( 55f, 120f, 0f );
			var light = sun.AddComponent<DirectionalLight>();
			light.LightColor = new Color( 0.95f, 0.93f, 0.88f ) * Settings.Sun;
			light.SkyColor = new Color( 0.45f, 0.55f, 0.7f ) * 0.6f * Settings.Sun;
			light.Shadows = true;
		}
		if ( Settings.Sky != 0 )
		{
			var sky = new GameObject( true, "sky" ) { Parent = root };
			var box = sky.AddComponent<SkyBox2D>();
			try { box.SkyMaterial = Material.Load( "materials/skybox/skybox_day_01.vmat" ); } catch ( Exception ) { }
			box.SkyIndirectLighting = true;
			box.Tint = new Color( 0.75f, 0.8f, 0.9f );
		}
		if ( Settings.Ambient > 0f )
		{
			var amb = new GameObject( true, "ambient" ) { Parent = root };
			var light = amb.AddComponent<AmbientLight>();
			light.Color = new Color( 0.7f, 0.75f, 0.85f ) * Settings.Ambient;
		}
	}
}
