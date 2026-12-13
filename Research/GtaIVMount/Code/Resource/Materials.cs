using Gta4.Formats;

namespace Gta4.Resource;

/// <summary>
/// Turns a RAGE shader instance (preset name + texture parameters) into an s&amp;box material. Materials are cached
/// on the mount per (preset, textures), so the thousands of lamp posts share one instance.
/// </summary>
internal static class Gta4Materials
{
	const string ShaderPath = "shaders/gta4.shader";

	static readonly Texture FlatNormal = Texture.Create( 1, 1 ).WithData( new byte[] { 128, 128, 255, 255 } ).Finish();

	static Material _fallback;
	public static Material Fallback
	{
		get
		{
			if ( _fallback is not null ) return _fallback;
			_fallback = Material.Create( "gta4/fallback", ShaderPath );
			_fallback.Set( "g_tColor", Texture.White );
			_fallback.Set( "g_tNormal", FlatNormal );
			_fallback.Set( "g_tSpecular", Texture.White );
			_fallback.Set( "g_bHasNormalMap", false );
			_fallback.Set( "g_bHasSpecularMap", false );
			_fallback.Set( "g_bVertexColor", false );
			_fallback.Set( "g_flRoughness", 0.8f );
			_fallback.Set( "g_vColorTint", new Vector3( 0.55f, 0.55f, 0.6f ) );
			return _fallback;
		}
	}

	static Model _sea;
	/// <summary>A flat, slightly translucent blue quad (two sided) of the given size, centred on the origin at z = 0.</summary>
	public static Model SeaPlane( Gta4Mount host, float sizeX, float sizeY )
	{
		if ( _sea is not null ) return _sea;
		var material = Material.Create( "gta4/sea", ShaderPath );
		material.Set( "g_tColor", Texture.White );
		material.Set( "g_tNormal", FlatNormal );
		material.Set( "g_tSpecular", Texture.White );
		material.Set( "g_bHasNormalMap", false );
		material.Set( "g_bHasSpecularMap", false );
		material.Set( "g_bVertexColor", false );
		material.Set( "g_flRoughness", 0.08f );
		material.Set( "g_vColorTint", new Vector3( 0.10f, 0.22f, 0.30f ) );
		material.SetFeature( "F_RENDER_BACKFACES", 1 );

		float hx = sizeX * 0.5f, hy = sizeY * 0.5f;
		var n = Vector3.Up; var t = new Vector4( 1, 0, 0, 1 );
		var v = new Gta4Vertex[]
		{
			new( new Vector3( -hx, -hy, 0 ), n, t, new Vector2( 0, 0 ), new Vector2( 0, 0 ), Color32.White ),
			new( new Vector3( hx, -hy, 0 ), n, t, new Vector2( 1, 0 ), new Vector2( 1, 0 ), Color32.White ),
			new( new Vector3( hx, hy, 0 ), n, t, new Vector2( 1, 1 ), new Vector2( 1, 1 ), Color32.White ),
			new( new Vector3( -hx, hy, 0 ), n, t, new Vector2( 0, 1 ), new Vector2( 0, 1 ), Color32.White ),
		};
		var idx = new int[] { 0, 1, 2, 0, 2, 3 };
		var mesh = new Mesh( "gta4/sea", material ) { Bounds = new BBox( new Vector3( -hx, -hy, -1 ), new Vector3( hx, hy, 1 ) ) };
		mesh.CreateVertexBuffer( v.Length, v );
		mesh.CreateIndexBuffer( idx.Length, idx );
		_sea = Model.Builder.WithName( "gta4/sea" ).AddMesh( mesh ).Create();
		return _sea;
	}

	/// <summary>Presets whose geometry should not be drawn at all (shadow proxies, collision-only, water surfaces handled elsewhere).</summary>
	static bool Hidden( string preset ) =>
		preset.Contains( "shadow", StringComparison.OrdinalIgnoreCase ) && preset.Contains( "only", StringComparison.OrdinalIgnoreCase );

	public static bool ShouldSkip( WdrShader shader ) => shader is not null && Hidden( shader.Preset ?? "" );

	public static Material Get( Gta4Mount host, string modelName, WdrFile drawable, WdrShader shader )
	{
		if ( shader is null ) return Fallback;
		var preset = (shader.Preset ?? shader.Name ?? "gta_default").ToLowerInvariant();
		var diffuse = shader.Diffuse;
		var bump = shader.Bump;
		var spec = shader.Spec;
		bool alphaTest = IsAlphaTested( preset );
		bool twoSided = IsTwoSided( preset );

		var key = $"{modelName}|{preset}|{diffuse}|{bump}|{spec}";
		lock ( host.MaterialCache ) if ( host.MaterialCache.TryGetValue( key, out var cached ) ) return cached;

		Material material;
		try { material = Build( host, modelName, drawable, preset, diffuse, bump, spec, alphaTest, twoSided ); }
		catch ( Exception e ) { Gta4Mount.Log.Warning( $"{modelName}: material {preset} ({diffuse}): {e.Message}" ); material = Fallback; }

		lock ( host.MaterialCache ) host.MaterialCache[key] = material;
		return material;
	}

	static Material Build( Gta4Mount host, string modelName, WdrFile drawable, string preset, string diffuse, string bump, string spec, bool alphaTest, bool twoSided )
	{
		var name = $"gta4/{Sanitize( System.IO.Path.GetFileNameWithoutExtension( preset ) )}_{Sanitize( WtdFile.Key( diffuse ?? "none" ) )}_{(uint)HashCode.Combine( modelName, diffuse, bump, spec ):x8}";
		var material = Material.Create( name, ShaderPath );

		var color = host.LoadTexture( modelName, drawable, diffuse );
		if ( color is null && diffuse is not null ) Gta4Mount.Log.Trace( $"{modelName}: texture {diffuse} not found" );
		material.Set( "g_tColor", color ?? Texture.White );
		material.Set( "g_vColorTint", color is null ? new Vector3( 0.6f, 0.6f, 0.62f ) : Vector3.One );

		var normal = bump is not null ? host.LoadTexture( modelName, drawable, bump ) : null;
		material.Set( "g_tNormal", normal ?? FlatNormal );
		material.Set( "g_bHasNormalMap", normal is not null );

		var specular = spec is not null ? host.LoadTexture( modelName, drawable, spec ) : null;
		material.Set( "g_tSpecular", specular ?? Texture.White );
		material.Set( "g_bHasSpecularMap", specular is not null );
		material.Set( "g_flSpecularScale", 0.6f );
		material.Set( "g_flRoughness", RoughnessFor( preset ) );
		material.Set( "g_bVertexColor", Settings.VertexColor != 0 );

		if ( alphaTest )
		{
			material.SetFeature( "F_ALPHA_TEST", 1 );
			material.Set( "g_flAlphaTestReference", 0.5f );
			material.Set( "g_flAntiAliasedEdgeStrength", 1.0f );
		}
		if ( twoSided ) material.SetFeature( "F_RENDER_BACKFACES", 1 );
		return material;
	}

	/// <summary>Presets that cut out by alpha: decals, foliage, fences/railings, glass-ish "alpha" variants, hair.</summary>
	static bool IsAlphaTested( string preset ) =>
		preset.Contains( "alpha" ) || preset.Contains( "decal" ) || preset.Contains( "cutout" ) || preset.Contains( "trees" ) ||
		preset.Contains( "foliage" ) || preset.Contains( "hair" ) || preset.Contains( "glass" ) || preset.Contains( "leaves" ) || preset.Contains( "grass" );

	static bool IsTwoSided( string preset ) =>
		preset.Contains( "trees" ) || preset.Contains( "foliage" ) || preset.Contains( "leaves" ) || preset.Contains( "grass" ) || preset.Contains( "decal" );

	static float RoughnessFor( string preset )
	{
		if ( preset.Contains( "glass" ) || preset.Contains( "mirror" ) ) return 0.15f;
		if ( preset.Contains( "spec" ) || preset.Contains( "reflect" ) || preset.Contains( "metal" ) ) return 0.5f;
		if ( preset.Contains( "wet" ) || preset.Contains( "water" ) ) return 0.3f;
		return 0.85f;
	}

	static string Sanitize( string value )
	{
		if ( string.IsNullOrEmpty( value ) ) return "material";
		return new string( value.ToLowerInvariant().Select( c => char.IsLetterOrDigit( c ) ? c : '_' ).ToArray() );
	}
}
