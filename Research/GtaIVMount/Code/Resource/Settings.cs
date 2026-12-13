namespace Gta4.Resource;

/// <summary>
/// Tunables, overridable with <c>mounts/GTAIV/gta4.json</c> next to the dll (numbers only), e.g.
/// <c>{ "StreamDistance": 60000, "DrawScale": 1.0, "LodDepth": 1, "QuatInvert": 1 }</c>.
/// </summary>
public static class Settings
{
	public static int Streaming = 1;           // 1 = placeholders + streamer; 0 = spawn everything up front (small files only)
	public static int MaxPlacements = 3000;    // eager start area budget
	public static int MaxUniqueModels = 80;    // eager start area budget
	public static int MaxPlaceholders = 250000;
	public static int BuildSeconds = 25;
	public static int GridUnits = 2048;        // streaming cell size in s&box units (2048 ≈ 52 m)
	public static int StreamDistance = 60000;  // furthest anything is drawn (60000 ≈ 1.5 km); objects use their own draw distance below this
	public static float DrawScale = 1.0f;      // multiplies the IDE draw distances
	public static float MinDraw = 30f;         // metres; floor for tiny draw distances
	public static int LodDepth = 1;            // 0 = detail only, 1 = + first LOD level, 2 = + second ...
	public static float LodNear = 0.9f;        // a LOD stand-in is hidden closer than (its children's draw distance × this)
	public static int QuatInvert = 1;          // 1 = placement quaternions are stored inverted (negate x,y,z); 0 = as is
	public static int FlipWinding = 0;         // 1 = reverse triangle winding
	public static int Collision = 1;           // 1 = collision meshes from LOD 0 (needed to walk on anything)
	public static int VertexColor = 0;         // 1 = multiply albedo by vertex colour (baked lighting in many map models)
	public static float Sun = 1.6f;            // directional light intensity (Liberty City afternoon)
	public static float Ambient = 0.12f;
	public static int Sky = 1;                 // 1 = day skybox
	public static int Water = 1;               // 1 = flat sea plane at SeaLevel
	public static float SeaLevel = 0f;         // metres
	public static int Interiors = 1;           // place MLO interior instances too
	public static int Timed = 1;               // place time-of-day objects (night lights etc.)
	public static float StartX = float.NaN;    // optional start position in game metres (default: densest area)
	public static float StartY = float.NaN;
	public static int PerFileScenes = 0;       // 1 = also register every single .wpl as its own scene (hundreds of them)
	public static int TextureSearch = 1;       // 1 = when a texture is not in the model's dictionaries, search every dictionary once (slow first time)
	public static int DumpFiles = 0;           // 1 = write the full file list to mounts/GTAIV/gta4_files.txt

	static bool _loaded;

	public static void Load()
	{
		if ( _loaded ) return;
		_loaded = true;
#if PRECOMPILED
		try
		{
			var path = "mounts/GTAIV/gta4.json";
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
					case "streaming": Streaming = v; break;
					case "maxplacements": MaxPlacements = v; break;
					case "maxuniquemodels": MaxUniqueModels = v; break;
					case "maxplaceholders": MaxPlaceholders = v; break;
					case "buildseconds": BuildSeconds = v; break;
					case "gridunits": GridUnits = v; break;
					case "streamdistance": StreamDistance = v; break;
					case "drawscale": DrawScale = (float)d; break;
					case "mindraw": MinDraw = (float)d; break;
					case "loddepth": LodDepth = v; break;
					case "lodnear": LodNear = (float)d; break;
					case "quatinvert": QuatInvert = v; break;
					case "flipwinding": FlipWinding = v; break;
					case "collision": Collision = v; break;
					case "vertexcolor": case "vertexcolour": VertexColor = v; break;
					case "sun": Sun = (float)d; break;
					case "ambient": Ambient = (float)d; break;
					case "sky": Sky = v; break;
					case "water": Water = v; break;
					case "sealevel": SeaLevel = (float)d; break;
					case "interiors": Interiors = v; break;
					case "timed": Timed = v; break;
					case "startx": StartX = (float)d; break;
					case "starty": StartY = (float)d; break;
					case "perfilescenes": PerFileScenes = v; break;
					case "texturesearch": TextureSearch = v; break;
					case "dumpfiles": DumpFiles = v; break;
				}
			}
			Gta4Mount.Log.Info( $"gta4.json: Streaming={Streaming} MaxPlacements={MaxPlacements} MaxUniqueModels={MaxUniqueModels} MaxPlaceholders={MaxPlaceholders} BuildSeconds={BuildSeconds} GridUnits={GridUnits} StreamDistance={StreamDistance} DrawScale={DrawScale} MinDraw={MinDraw} LodDepth={LodDepth} LodNear={LodNear} QuatInvert={QuatInvert} FlipWinding={FlipWinding} Collision={Collision} VertexColor={VertexColor} Sun={Sun} Ambient={Ambient} Sky={Sky} Interiors={Interiors} Timed={Timed} Start=({StartX},{StartY})" );
		}
		catch ( Exception e ) { Gta4Mount.Log.Warning( $"gta4.json: {e.Message}" ); }
#endif
	}
}
