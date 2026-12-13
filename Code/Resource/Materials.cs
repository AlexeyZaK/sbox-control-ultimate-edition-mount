using Control.Formats;

namespace Control.Resource;

/// <summary>
/// Turns a binfbx material (a bag of named uniforms from Remedy's standardmaterial) into an s&amp;box material.
/// Materials are cached on the mount so every chair in the Oldest House shares one instance.
/// </summary>
internal static class ControlMaterials
{
	const string ShaderPath = "shaders/control.shader";

	// Uniform names seen in Control's binfbx materials (from the io_binfbx importer).
	static readonly string[] ColorMaps = { "g_sColorMap", "g_sDiffuseMap", "g_sAlbedoMap", "g_sBaseColorMap" };
	static readonly string[] NormalMaps = { "g_sNormalMap" };
	static readonly string[] SmoothnessMaps = { "g_sSmoothnessMap", "g_sRoughnessMap" };
	static readonly string[] AlphaMaps = { "g_sAlphaTestSampler", "g_sAlphaMap", "g_sOpacityMap" };

	/// <summary>1x1 "flat" normal in two channel encoding (x = y = 0.5).</summary>
	static readonly Texture FlatNormal = Texture.Create( 1, 1 ).WithData( new byte[] { 128, 128, 255, 255 } ).Finish();

	static Material _fallback;

	public static Material Fallback
	{
		get
		{
			if ( _fallback is not null ) return _fallback;
			_fallback = Material.Create( "control/fallback", ShaderPath );
			_fallback.Set( "g_tColor", Texture.White );
			_fallback.Set( "g_tNormal", FlatNormal );
			_fallback.Set( "g_bTwoChannelNormal", true );
			_fallback.Set( "g_bHasSmoothnessMap", false );
			_fallback.Set( "g_flRoughness", 0.7f );
			_fallback.Set( "g_vColorTint", new Vector3( 0.6f, 0.6f, 0.65f ) );
			return _fallback;
		}
	}

	public static Material Get( ControlMount host, BinFbxMaterial source )
	{
		if ( source is null ) return Fallback;

		var color = FirstTexture( source, ColorMaps );
		var normal = FirstTexture( source, NormalMaps );
		var smoothness = FirstTexture( source, SmoothnessMaps );
		var alpha = FirstTexture( source, AlphaMaps );
		bool alphaTest = source.IsAlphaTested || alpha is not null || (source.Bool( "g_bAlphaTest" ) ?? false);

		var key = $"{source.Name}|{color}|{normal}|{smoothness}|{(alphaTest ? "at" : "op")}|{source.Family}";

		lock ( host.MaterialCache )
		{
			if ( host.MaterialCache.TryGetValue( key, out var cached ) ) return cached;
		}

		var material = Build( host, source, color, normal, smoothness, alphaTest );

		lock ( host.MaterialCache )
		{
			host.MaterialCache[key] = material;
		}
		return material;
	}

	static Material Build( ControlMount host, BinFbxMaterial source, string color, string normal, string smoothness, bool alphaTest )
	{
		var name = $"control/{Sanitize( source.Name )}_{(uint)HashKey( color, normal, smoothness ):x8}";
		var material = Material.Create( name, ShaderPath );

		var colorTexture = color is not null ? host.LoadTexture( color ) : null;
		material.Set( "g_tColor", colorTexture ?? Texture.White );

		var normalTexture = normal is not null ? host.LoadTexture( normal ) : null;
		material.Set( "g_tNormal", normalTexture ?? FlatNormal );
		// Control ships normal maps as BC5 (two channel). If the engine reports a format with a blue channel
		// we assume a conventional three channel map instead.
		bool twoChannel = normalTexture is null || IsTwoChannel( normalTexture );
		material.Set( "g_bTwoChannelNormal", twoChannel );

		var smoothTexture = smoothness is not null ? host.LoadTexture( smoothness ) : null;
		if ( smoothTexture is not null )
		{
			material.Set( "g_tSmoothness", smoothTexture );
			material.Set( "g_bHasSmoothnessMap", true );
		}
		else
		{
			material.Set( "g_tSmoothness", Texture.White );
			material.Set( "g_bHasSmoothnessMap", false );
			var constant = source.Float( "g_fSmoothness" ) ?? source.Float( "g_fGlossiness" );
			material.Set( "g_flRoughness", constant.HasValue ? Math.Clamp( 1f - constant.Value, 0f, 1f ) : 0.7f );
		}

		var metal = source.Float( "g_fMetalness" ) ?? source.Float( "g_fMetallic" ) ?? 0f;
		material.Set( "g_flMetalness", Math.Clamp( metal, 0f, 1f ) );

		var tint = source.Color( "g_vColorTint" ) ?? source.Color( "g_vDiffuseColor" ) ?? source.Color( "g_vAlbedoTint" );
		material.Set( "g_vColorTint", tint is { Length: >= 3 } ? new Vector3( tint[0], tint[1], tint[2] ) : Vector3.One );

		if ( alphaTest )
		{
			material.SetFeature( "F_ALPHA_TEST", 1 );
			material.Set( "g_flAlphaTestReference", source.Float( "g_fAlphaTestRef" ) ?? 0.5f );
			material.Set( "g_flAntiAliasedEdgeStrength", 1.0f );
		}

		if ( source.Bool( "g_bTwoSided" ) ?? source.Bool( "g_bDoubleSided" ) ?? false )
			material.SetFeature( "F_RENDER_BACKFACES", 1 );

		return material;
	}

	static bool IsTwoChannel( Texture texture )
	{
		try
		{
			var format = texture.ImageFormat;
			return format is ImageFormat.ATI2N or ImageFormat.ATI1N;
		}
		catch
		{
			return true;
		}
	}

	static string FirstTexture( BinFbxMaterial material, string[] names )
	{
		foreach ( var name in names )
		{
			var path = material.Texture( name );
			if ( !string.IsNullOrWhiteSpace( path ) ) return path;
		}
		return null;
	}

	static string Sanitize( string value )
	{
		if ( string.IsNullOrEmpty( value ) ) return "material";
		var chars = value.ToLowerInvariant().Select( c => char.IsLetterOrDigit( c ) ? c : '_' ).ToArray();
		return new string( chars );
	}

	static int HashKey( params string[] parts )
	{
		var hash = new HashCode();
		foreach ( var p in parts ) hash.Add( p ?? "", StringComparer.OrdinalIgnoreCase );
		return hash.ToHashCode();
	}
}
