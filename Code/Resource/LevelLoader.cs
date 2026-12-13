using Control.Formats;

namespace Control.Resource;

/// <summary>
/// Builds a scene from an <c>.rmdl</c> level container. Each part is walked as a Northlight object stream
/// (<see cref="ObjectStream"/>); every <c>content::StaticObject</c> block is decoded with the schema recovered from the
/// game executable and spawned as a <see cref="ModelRenderer"/>. Parts without decodable blocks fall back to the
/// heuristic <see cref="PlacementScanner"/>. A hit report is logged so the result can be checked against real data.
/// </summary>
public sealed class RmdlSceneLoader( RmdpEntry entry ) : SceneLoader<ControlMount>
{
	public override string Title => System.IO.Path.GetFileNameWithoutExtension( entry.Path );

	/// <summary>Parts whose names suggest they hold placement data get scanned first; everything else after.</summary>
	static readonly string[] PreferredPartHints = { "staticobject", "entities", "entity", "object", "static", "mesh", "instance", "placement", "cellinfo", "prop", "world", "scene" };

	protected override void BuildScene()
	{
		var bytes = Host.ReadEntry( entry );
		var rmdl = RmdlFile.Parse( bytes );

		var root = new GameObject( true, Title ) { IsStatic = true };

		var meshPaths = Host.PathsWithExtension( ".binfbx" ).ToList();
		var extractor = new StaticObjectExtractor( meshPaths );
		var heuristic = new PlacementScanner( meshPaths );
		var modelCache = new Dictionary<string, Model>( StringComparer.OrdinalIgnoreCase );

		int spawned = 0, unresolved = 0, noTransform = 0, schemaObjects = 0;
		var report = new List<string>();

		foreach ( var part in rmdl.Parts.OrderBy( p => PreferredPartHints.Any( h => p.Name.Contains( h, StringComparison.OrdinalIgnoreCase ) ) ? 0 : 1 ) )
		{
			if ( part.Length < 16 ) continue;
			var data = rmdl.GetPart( part );
			var partObject = new GameObject( true, part.Name ) { Parent = root, IsStatic = true };
			int partSpawned = 0;

			// 1. Schema path: content::StaticObject blocks decoded from the exe's serialiser.
			List<StaticPlacement> statics;
			StaticObjectExtractor.Stats stats;
			try { statics = extractor.Extract( data, out stats ); }
			catch ( Exception e ) { ControlMount.Log.Warning( $"{entry.Path}/{part.Name}: block scan failed: {e.Message}" ); statics = new(); stats = default; }

			foreach ( var sp in statics )
			{
				schemaObjects++;
				if ( sp.MeshPath is null ) { unresolved++; continue; }
				if ( Spawn( partObject, modelCache, sp.MeshPath, StaticObjectExtractor.ToTransform( sp.Object ) ) ) { spawned++; partSpawned++; }
				else unresolved++;
			}

			// 2. Heuristic fallback for parts that carry no decodable StaticObject blocks.
			int heuristicRefs = 0;
			if ( statics.Count == 0 )
			{
				List<Placement> placements;
				try { placements = heuristic.Scan( data ); }
				catch ( Exception e ) { ControlMount.Log.Warning( $"{entry.Path}/{part.Name}: scan failed: {e.Message}" ); placements = new(); }
				heuristicRefs = placements.Count;
				foreach ( var placement in placements )
				{
					if ( placement.Transform is null ) { noTransform++; continue; }
					if ( Spawn( partObject, modelCache, placement.MeshPath, placement.Transform ) ) { spawned++; partSpawned++; }
					else unresolved++;
				}
			}

			if ( stats.Blocks > 0 || heuristicRefs > 0 || statics.Count > 0 )
				report.Add( $"{part.Name}: {stats.Blocks} blocks, {stats.StaticObjects} StaticObjects ({stats.ByCrc} by type id, {stats.ByStructure} by shape, {stats.ParseFailures} unparsable), {heuristicRefs} heuristic refs, {partSpawned} spawned" );
			if ( partSpawned == 0 ) partObject.Destroy();
		}

		AddDefaultLighting( root );

		ControlMount.Log.Info( $"{entry.Path}: {rmdl.Parts.Count} parts, {schemaObjects} StaticObjects decoded, {spawned} placements spawned, {unresolved} meshes unresolved/failed, {noTransform} heuristic refs without a transform" );
		foreach ( var line in report ) ControlMount.Log.Info( "  " + line );
		if ( spawned == 0 )
			ControlMount.Log.Warning( $"{entry.Path}: nothing recognisable — run Tests/LevelProbe --blocks on this file to inspect the parts" );
	}

	bool Spawn( GameObject parent, Dictionary<string, Model> modelCache, string meshPath, FoundTransform transform ) => Spawn( Host, parent, modelCache, meshPath, transform );

	internal static bool Spawn( ControlMount host, GameObject parent, Dictionary<string, Model> modelCache, string meshPath, FoundTransform transform )
	{
		if ( !modelCache.TryGetValue( meshPath, out var model ) )
		{
			model = Model.Load( host.MountedPath( meshPath ) + ".vmdl" );
			if ( model is null || model.IsError ) model = null;
			modelCache[meshPath] = model;
		}
		if ( model is null ) return false;

		var go = new GameObject( true, System.IO.Path.GetFileNameWithoutExtension( meshPath ) ) { Parent = parent, IsStatic = true };
		var (position, rotation, scale) = Convert( transform );
		go.WorldPosition = position;
		go.WorldRotation = rotation;
		if ( scale != Vector3.One ) go.WorldScale = scale;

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

	/// <summary>Control (Y-up, metres) → s&amp;box, same axis map as the model loader so props line up with their meshes.</summary>
	internal static (Vector3 position, Rotation rotation, Vector3 scale) Convert( FoundTransform t )
	{
		var position = BinFbxModelLoader.ToSbox( t.Position, 0 ) * BinFbxModelLoader.Scale;

		// Rows of the Control rotation are the object's local axes in Control space; remap them like any other vector.
		var ax = BinFbxModelLoader.ToSbox( t.Rotation, 0 );
		var ay = BinFbxModelLoader.ToSbox( t.Rotation, 1 );
		var az = BinFbxModelLoader.ToSbox( t.Rotation, 2 );
		// s&box X is Control -X, s&box Z is Control Y: the object's forward is -row0, its up is row1.
		var rotation = Rotation.LookAt( -ax, ay );
		_ = az;

		var scale = new Vector3( t.Scale[0], t.Scale[2], t.Scale[1] );
		return (position, rotation, scale);
	}

	/// <summary>The object's local X, Y (Control up) and Z axes as s&amp;box-space directions.</summary>
	internal static (Vector3 x, Vector3 y, Vector3 z) LocalAxes( FoundTransform t )
		=> (BinFbxModelLoader.ToSbox( t.Rotation, 0 ), BinFbxModelLoader.ToSbox( t.Rotation, 1 ), BinFbxModelLoader.ToSbox( t.Rotation, 2 ));

	internal static void AddDefaultLighting( GameObject root, float sunIntensity = 0f, float ambient = 0.03f, int sky = 0, bool skyLight = false )
	{
		// The Oldest House is lit by its own lights; outside its windows is a flat white void. So by default: no sun, no
		// sky lighting, a very low ambient floor so unlit corners are not pitch black, and a white background
		// (ControlCellStreamer keeps the camera's clear colour white; there is no skybox object to light anything).
		if ( sunIntensity > 0f )
		{
			var sun = new GameObject( true, "sun" ) { Parent = root };
			sun.WorldRotation = Rotation.From( 55f, 30f, 0f );
			var light = sun.AddComponent<DirectionalLight>();
			light.LightColor = new Color( 0.98f, 0.95f, 0.9f ) * sunIntensity;
			light.SkyColor = new Color( 0.45f, 0.5f, 0.58f ) * 0.5f * sunIntensity;
			light.Shadows = true;
		}

		if ( sky == 1 )
		{
			var skyObject = new GameObject( true, "sky" ) { Parent = root };
			var skybox = skyObject.AddComponent<SkyBox2D>();
			try { skybox.SkyMaterial = Material.Load( "materials/skybox/skybox_day_01.vmat" ); } catch ( Exception ) { }
			skybox.SkyIndirectLighting = skyLight;
			skybox.Tint = new Color( 0.6f, 0.62f, 0.66f );
		}

		if ( ambient > 0f )
		{
			var ambientObject = new GameObject( true, "ambient" ) { Parent = root };
			var amb = ambientObject.AddComponent<AmbientLight>();
			amb.Color = new Color( 0.95f, 0.95f, 1f ) * ambient;
		}
	}
}
