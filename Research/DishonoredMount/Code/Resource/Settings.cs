namespace Dishonored.Resource;

/// <summary>
/// Tunables, overridable with <c>mounts/Dishonored/dishonored.json</c> next to the dll (numbers only), e.g.
/// <c>{ "UnitScale": 0.75, "StreamDistance": 40000, "FlipWinding": 1 }</c>.
/// </summary>
public static class Settings
{
	public static float UnitScale = 0.75f;      // s&box inches per Unreal unit (UE3 pawns are ~96 uu, s&box's ~72 in)
	public static int Streaming = 1;            // 1 = placeholders + streamer; 0 = spawn everything up front
	public static int MaxPlacements = 2500;     // eager start-area budget
	public static int MaxUniqueModels = 120;    // eager start-area budget
	public static int MaxPlaceholders = 200000;
	public static int BuildSeconds = 25;
	public static int GridUnits = 1536;         // streaming cell size in s&box units (≈ 39 m)
	public static int StreamDistance = 30000;   // furthest anything is drawn (≈ 760 m)
	public static float DefaultDraw = 12000f;   // draw distance for meshes without a cull distance (units)
	public static float MinDraw = 1500f;        // floor for cull distances (units)
	public static int FlipWinding = 0;          // 0 = decide per mesh from the normals, 1 = force reversed, -1 = force as stored
	public static int Collision = 1;            // 1 = collision meshes from LOD 0
	public static int VertexColor = 0;          // 1 = multiply albedo by vertex colour
	public static int Translucent = 1;          // 0 = skip translucent sections, 1 = render them alpha-tested
	public static float Sun = 1.4f;
	public static float Ambient = 0.15f;
	public static int Sky = 1;
	public static int Lods = 3;                 // how many mesh LODs to import (1..4)
	public static int PerFileScenes = 0;        // 1 = also register every level package as its own scene
	public static int AllPackagesAsMaps = 0;    // 1 = treat every package (not only L_*) as a candidate level
	public static float StartX = float.NaN;     // optional start position in Unreal units
	public static float StartY = float.NaN;
	public static int DumpFiles = 0;            // 1 = write the package list to mounts/Dishonored/dishonored_files.txt
	public static int LogExports = 0;           // 1 = log the export class histogram of each level package

	static bool _loaded;

	public static void Load()
	{
		if ( _loaded ) return;
		_loaded = true;
#if PRECOMPILED
		try
		{
			var path = "mounts/Dishonored/dishonored.json";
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
					case "unitscale": UnitScale = (float)d; break;
					case "streaming": Streaming = v; break;
					case "maxplacements": MaxPlacements = v; break;
					case "maxuniquemodels": MaxUniqueModels = v; break;
					case "maxplaceholders": MaxPlaceholders = v; break;
					case "buildseconds": BuildSeconds = v; break;
					case "gridunits": GridUnits = v; break;
					case "streamdistance": StreamDistance = v; break;
					case "defaultdraw": DefaultDraw = (float)d; break;
					case "mindraw": MinDraw = (float)d; break;
					case "flipwinding": FlipWinding = v; break;
					case "collision": Collision = v; break;
					case "vertexcolor": VertexColor = v; break;
					case "translucent": Translucent = v; break;
					case "sun": Sun = (float)d; break;
					case "ambient": Ambient = (float)d; break;
					case "sky": Sky = v; break;
					case "lods": Lods = Math.Clamp( v, 1, 4 ); break;
					case "perfilescenes": PerFileScenes = v; break;
					case "allpackagesasmaps": AllPackagesAsMaps = v; break;
					case "startx": StartX = (float)d; break;
					case "starty": StartY = (float)d; break;
					case "dumpfiles": DumpFiles = v; break;
					case "logexports": LogExports = v; break;
				}
			}
			DishonoredMount.Log.Info( $"dishonored.json: UnitScale={UnitScale} Streaming={Streaming} MaxPlacements={MaxPlacements} MaxUniqueModels={MaxUniqueModels} MaxPlaceholders={MaxPlaceholders} BuildSeconds={BuildSeconds} GridUnits={GridUnits} StreamDistance={StreamDistance} DefaultDraw={DefaultDraw} MinDraw={MinDraw} FlipWinding={FlipWinding} Collision={Collision} VertexColor={VertexColor} Translucent={Translucent} Sun={Sun} Ambient={Ambient} Sky={Sky} Lods={Lods} PerFileScenes={PerFileScenes} AllPackagesAsMaps={AllPackagesAsMaps} Start=({StartX},{StartY})" );
		}
		catch ( Exception e ) { DishonoredMount.Log.Warning( $"dishonored.json: {e.Message}" ); }
#endif
	}
}
