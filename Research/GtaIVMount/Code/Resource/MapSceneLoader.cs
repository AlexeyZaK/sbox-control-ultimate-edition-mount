using System.Diagnostics;
using Gta4.Formats;
using Gta4.Streaming;

namespace Gta4.Resource;

/// <summary>
/// Placement files → a scene. Phase 1 (<see cref="LoadAsync"/>, background): parse the .wpl files, resolve model
/// hashes to drawables and pick draw distances from the IDE definitions. Phase 2 (<see cref="BuildScene"/>, main
/// thread): one GameObject per streaming cell with a placeholder per placement (transform + model mount path as the
/// name, no renderer), a start area materialised up front, and a streamer that fills in the rest as you move.
/// </summary>
public sealed class MapSceneLoader( List<GameFile> files, string title ) : SceneLoader<Gta4Mount>
{
	public override string Title => title;

	sealed class Placement
	{
		public string File;
		public string ModelPath;
		public string ModelName;
		public Vector3 Position;   // s&box units
		public Rotation Rotation;
		public float DrawDistance; // s&box units
		public int LodDepth;
		public float LodNear;      // s&box units; a LOD stand-in is hidden closer than this (its detail objects' draw distance)
		public bool Interior;
		public (int X, int Y) Cell;
	}

	readonly List<Placement> _placements = new();
	int _instances, _unresolved, _interiorCount, _lodSkipped, _timedSkipped, _truncatedNoted;
	Vector3 _extentMin, _extentMax;
	readonly Dictionary<string, int> _unresolvedSamples = new();

	protected override Task<object> LoadAsync()
	{
		try { Parse(); }
		catch ( Exception e ) { Gta4Mount.Log.Warning( $"{title}: parsing failed: {e}" ); }
		return base.LoadAsync();
	}

	void Parse()
	{
		var watch = Stopwatch.StartNew();
		float grid = Math.Max( 256, Settings.GridUnits );
		int filesRead = 0, filesFailed = 0;

		foreach ( var f in files )
		{
			WplFile wpl;
			try { wpl = WplFile.Parse( Host.ReadFile( f ) ); filesRead++; }
			catch ( Exception e ) { filesFailed++; if ( filesFailed <= 5 ) Gta4Mount.Log.Warning( $"{f.Path}: {e.Message}" ); continue; }
			if ( wpl.Truncated is not null && _truncatedNoted++ < 3 ) Gta4Mount.Log.Info( $"{f.Path}: {wpl.Instances.Count} instances read; later sections skipped ({wpl.Truncated})" );

			// Children's draw distances tell a LOD stand-in when to appear.
			var childDraw = new float[wpl.Instances.Count];
			for ( int i = 0; i < wpl.Instances.Count; i++ )
			{
				var inst = wpl.Instances[i];
				if ( inst.LodParent < 0 || inst.LodParent >= childDraw.Length ) continue;
				var name = Host.NameOf( inst.ModelHash );
				var def = name is not null ? Host.Definition( name ) : null;
				childDraw[inst.LodParent] = MathF.Max( childDraw[inst.LodParent], def?.DrawDistance ?? 100f );
			}

			for ( int i = 0; i < wpl.Instances.Count; i++ )
			{
				var inst = wpl.Instances[i];
				_instances++;
				if ( inst.LodDepth > Settings.LodDepth ) { _lodSkipped++; continue; }

				var modelPath = Host.ModelPathFor( inst.ModelHash );
				var name = Host.NameOf( inst.ModelHash ) ?? $"0x{inst.ModelHash:X8}";
				if ( modelPath is null )
				{
					_unresolved++;
					if ( _unresolvedSamples.Count < 12 ) _unresolvedSamples.TryAdd( name, 1 );
					continue;
				}
				var def = Host.Definition( name );
				if ( def is { Timed: true } && Settings.Timed == 0 ) { _timedSkipped++; continue; }

				float draw = MathF.Max( def?.DrawDistance ?? 100f, Settings.MinDraw ) * Settings.DrawScale;
				if ( inst.LodDepth > 0 ) draw = MathF.Max( draw, childDraw[i] * 2.5f ); // LODs are seen from much further than their parts
				draw = MathF.Min( draw * WdrModelLoader.Scale, Settings.StreamDistance );

				var p = new Placement
				{
					File = f.Stem,
					ModelPath = modelPath,
					ModelName = name,
					Position = inst.Position * WdrModelLoader.Scale,
					Rotation = Convert( inst.Qx, inst.Qy, inst.Qz, inst.Qw ),
					DrawDistance = draw,
					LodDepth = inst.LodDepth,
					LodNear = inst.LodDepth > 0 ? MathF.Max( childDraw[i], Settings.MinDraw ) * Settings.DrawScale * WdrModelLoader.Scale * 0.95f : 0f,
				};
				p.Cell = ((int)MathF.Floor( p.Position.x / grid ), (int)MathF.Floor( p.Position.y / grid ));
				_placements.Add( p );
			}

			if ( Settings.Interiors != 0 )
			{
				foreach ( var mlo in wpl.Interiors )
				{
					_interiorCount++;
					var modelPath = Host.ModelPathFor( JenkinsHash.OfLower( mlo.Model ) );
					if ( modelPath is null ) { _unresolved++; continue; }
					var p = new Placement
					{
						File = f.Stem,
						ModelPath = modelPath,
						ModelName = mlo.Model,
						Position = mlo.Position * WdrModelLoader.Scale,
						Rotation = Convert( mlo.Qx, mlo.Qy, mlo.Qz, mlo.Qw ),
						DrawDistance = MathF.Min( 150f * WdrModelLoader.Scale, Settings.StreamDistance ),
						Interior = true,
					};
					p.Cell = ((int)MathF.Floor( p.Position.x / grid ), (int)MathF.Floor( p.Position.y / grid ));
					_placements.Add( p );
				}
			}
		}

		Gta4Mount.Log.Info( $"{title}: {filesRead} placement files ({filesFailed} failed): {_instances} instances, {_interiorCount} interiors → {_placements.Count} placements kept ({_lodSkipped} deeper LODs skipped, {_timedSkipped} timed skipped, {_unresolved} without a drawable) in {watch.Elapsed.TotalSeconds:0.0}s" );
		if ( _unresolvedSamples.Count > 0 ) Gta4Mount.Log.Info( $"{title}: unresolved samples: {string.Join( ", ", _unresolvedSamples.Keys )}" );
		if ( _placements.Count > 0 )
		{
			_extentMin = _placements.Aggregate( new Vector3( float.MaxValue ), ( a, p ) => Vector3.Min( a, p.Position ) );
			_extentMax = _placements.Aggregate( new Vector3( float.MinValue ), ( a, p ) => Vector3.Max( a, p.Position ) );
			Gta4Mount.Log.Info( $"{title}: extent {_extentMin / WdrModelLoader.Scale:0} .. {_extentMax / WdrModelLoader.Scale:0} m" );
		}
	}

	/// <summary>Placement quaternion → engine rotation. GTA IV stores the inverse (negated vector part) by default.</summary>
	static Rotation Convert( float x, float y, float z, float w )
	{
		if ( Settings.QuatInvert != 0 ) { x = -x; y = -y; z = -z; }
		var r = new Rotation( x, y, z, w );
		float len = MathF.Sqrt( x * x + y * y + z * z + w * w );
		if ( len < 1e-5f || float.IsNaN( len ) ) return Rotation.Identity;
		return r.Normal;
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
				go.Tags.Add( "gta4_cell" );
			}
			return go;
		}

		foreach ( var p in _placements )
		{
			if ( placeholders >= Settings.MaxPlaceholders && !selectedSet.Contains( p ) ) continue;
			var go = Placeholder( CellObject( p.Cell ), p );
			placeholders++;
			if ( !selectedSet.Contains( p ) ) continue;
			if ( timedOut || (watch.Elapsed > budget && (timedOut = true)) ) continue;
			if ( !modelCache.ContainsKey( p.ModelPath ) && modelCache.Count >= Settings.MaxUniqueModels ) { skippedModels++; continue; }
			if ( Materialise( go, modelCache, p.ModelPath ) ) { spawned++; positions.Add( go.WorldPosition ); }
			else failed++;
		}

		// Start position: centre of what we materialised (or the chosen cell), a little above the lower buildings' bases.
		Vector3 start;
		if ( positions.Count > 0 ) start = positions.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / positions.Count;
		else start = new Vector3( (centreCell.X + 0.5f) * grid, (centreCell.Y + 0.5f) * grid, 0 );
		float floor = positions.Count > 0 ? positions.OrderBy( p => p.z ).ElementAt( positions.Count / 10 ).z : start.z;
		if ( !float.IsNaN( Settings.StartX ) && !float.IsNaN( Settings.StartY ) )
		{
			start = new Vector3( Settings.StartX, Settings.StartY, 0 ) * WdrModelLoader.Scale;
			floor = _placements.Where( p => (p.Position - start).WithZ( 0 ).LengthSquared < 100f * 100f * WdrModelLoader.Scale * WdrModelLoader.Scale ).Select( p => p.Position.z ).DefaultIfEmpty( 0f ).Min();
		}
		if ( Settings.Water != 0 && _placements.Count > 0 ) AddSea( root );

		var spawn = new GameObject( true, "spawn" ) { Parent = root };
		spawn.WorldPosition = new Vector3( start.x, start.y, floor + 60f );
		spawn.AddComponent<SpawnPoint>();
		spawn.Tags.Add( "spawn" );

		if ( streaming )
		{
			try
			{
				var host = new GameObject( true, "gta4_streamer" ) { Parent = root };
				var streamer = host.AddComponent<Gta4Streamer>();
				streamer.Distance = Settings.StreamDistance;
				streamer.LodNear = Math.Clamp( Settings.LodNear, 0f, 1f );
				Gta4Mount.Log.Info( "in-mount streamer attached (if it never reports, add GameCode/Gta4Streamer.cs to your game project)" );
			}
			catch ( Exception e ) { Gta4Mount.Log.Warning( $"in-mount streamer failed ({e.Message}); use GameCode/Gta4Streamer.cs in your game project" ); }
		}

		Gta4Mount.Log.Info( $"{title}: start area cell {centreCell}: {spawned} of {selected.Count} placements materialised in {watch.Elapsed.TotalSeconds:0.0}s — {modelCache.Count( kv => kv.Value is not null )} models loaded, {modelCache.Count( kv => kv.Value is null )} failed, {failed} placements failed, {skippedModels} skipped by MaxUniqueModels{(timedOut ? ", stopped by BuildSeconds" : "")}; {placeholders} placeholders in {cellObjects.Count} cells ({_placements.Count} placements total); spawn at {spawn.WorldPosition / WdrModelLoader.Scale:0} m" );
	}

	GameObject Placeholder( GameObject cell, Placement p )
	{
		var go = new GameObject( true, Host.MountedPath( p.ModelPath ) + ".vmdl" ) { Parent = cell, IsStatic = true };
		go.WorldPosition = p.Position;
		go.WorldRotation = p.Rotation;
		go.Tags.Add( "gta4_prop" );
		if ( p.LodDepth > 0 ) { go.Tags.Add( "gta4_lod" ); go.Tags.Add( $"ln{(int)p.LodNear}" ); }
		// Draw distance travels in the name of a child-less tag so the streamer (which may live in another assembly) can read it.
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

	/// <summary>The densest 3×3 neighbourhood of cells (or the configured start), grown until the placement budget is met.</summary>
	List<Placement> SelectStart( out (int X, int Y) centre )
	{
		centre = (0, 0);
		if ( _placements.Count == 0 ) return _placements;
		float grid = Math.Max( 256, Settings.GridUnits );
		var detail = _placements.Where( p => p.LodDepth == 0 ).ToList();
		if ( detail.Count == 0 ) detail = _placements;
		var perCell = detail.GroupBy( p => p.Cell ).ToDictionary( g => g.Key, g => g.Count() );

		if ( !float.IsNaN( Settings.StartX ) && !float.IsNaN( Settings.StartY ) )
			centre = ((int)MathF.Floor( Settings.StartX * WdrModelLoader.Scale / grid ), (int)MathF.Floor( Settings.StartY * WdrModelLoader.Scale / grid ));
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
		return detail.Where( p => Math.Abs( p.Cell.X - c0.X ) <= r0 && Math.Abs( p.Cell.Y - c0.Y ) <= r0 ).Take( Settings.MaxPlacements ).ToList();
	}

	/// <summary>
	/// Liberty City's water is at sea level 0 everywhere that matters (the rivers are tidal). Until water.dat is read,
	/// one flat plane over the map's extent stands in for it.
	/// </summary>
	void AddSea( GameObject root )
	{
		try
		{
			float z = Settings.SeaLevel * WdrModelLoader.Scale;
			float margin = 500f * WdrModelLoader.Scale;
			var min = new Vector3( _extentMin.x - margin, _extentMin.y - margin, z );
			var max = new Vector3( _extentMax.x + margin, _extentMax.y + margin, z );
			var go = new GameObject( true, "sea" ) { Parent = root, IsStatic = true };
			go.WorldPosition = new Vector3( (min.x + max.x) * 0.5f, (min.y + max.y) * 0.5f, z );
			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = Gta4Materials.SeaPlane( Host, max.x - min.x, max.y - min.y );
			renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
		}
		catch ( Exception e ) { Gta4Mount.Log.Warning( $"sea plane: {e.Message}" ); }
	}

	static void AddLighting( GameObject root )
	{
		if ( Settings.Sun > 0f )
		{
			var sun = new GameObject( true, "sun" ) { Parent = root };
			sun.WorldRotation = Rotation.From( 50f, 140f, 0f );
			var light = sun.AddComponent<DirectionalLight>();
			light.LightColor = new Color( 1.0f, 0.95f, 0.85f ) * Settings.Sun;
			light.SkyColor = new Color( 0.5f, 0.6f, 0.75f ) * 0.6f * Settings.Sun;
			light.Shadows = true;
		}
		if ( Settings.Sky != 0 )
		{
			var sky = new GameObject( true, "sky" ) { Parent = root };
			var box = sky.AddComponent<SkyBox2D>();
			try { box.SkyMaterial = Material.Load( "materials/skybox/skybox_day_01.vmat" ); } catch ( Exception ) { }
			box.SkyIndirectLighting = true;
			box.Tint = new Color( 0.8f, 0.85f, 0.95f );
		}
		if ( Settings.Ambient > 0f )
		{
			var amb = new GameObject( true, "ambient" ) { Parent = root };
			var light = amb.AddComponent<AmbientLight>();
			light.Color = new Color( 0.75f, 0.8f, 0.9f ) * Settings.Ambient;
		}
	}
}
