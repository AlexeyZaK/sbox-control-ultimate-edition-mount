using Dishonored.Formats;

namespace Dishonored.Resource;

/// <summary>UMaterial / UMaterialInstanceConstant → s&amp;box material, cached on the mount per resolved object.</summary>
internal static class DishonoredMaterials
{
	const string ShaderPath = "shaders/dishonored.shader";

	static readonly Texture FlatNormal = Texture.Create( 1, 1 ).WithData( new byte[] { 128, 128, 255, 255 } ).Finish();

	static Material _fallback;
	public static Material Fallback
	{
		get
		{
			if ( _fallback is not null ) return _fallback;
			_fallback = Material.Create( "dishonored/fallback", ShaderPath );
			_fallback.Set( "g_tColor", Texture.White );
			_fallback.Set( "g_tNormal", FlatNormal );
			_fallback.Set( "g_tSpecular", Texture.White );
			_fallback.Set( "g_bHasNormalMap", false );
			_fallback.Set( "g_bNormalInAlpha", false );
			_fallback.Set( "g_bHasSpecularMap", false );
			_fallback.Set( "g_bVertexColor", false );
			_fallback.Set( "g_flRoughness", 0.8f );
			_fallback.Set( "g_vColorTint", new Vector3( 0.55f, 0.55f, 0.6f ) );
			return _fallback;
		}
	}

	/// <summary>Material for a package object index (0 → fallback). Returns null when the section should not be drawn.</summary>
	public static Material Get( DishonoredMount host, UnrealPackage pkg, int objectIndex, string debugName )
	{
		if ( objectIndex == 0 ) return Fallback;
		var (owner, export) = MaterialInfo.Locate( pkg, objectIndex, host.ResolvePackage );
		var key = export is not null ? $"{owner.Name}|{export.Index}" : $"{pkg.Name}|import|{pkg.FullName( objectIndex )}";
		lock ( host.MaterialCache ) if ( host.MaterialCache.TryGetValue( key, out var cached ) ) return cached;

		Material material;
		try
		{
			var info = MaterialInfo.Resolve( pkg, objectIndex, host.ResolvePackage, host.IsNormalMap );
			if ( info.Translucent && Settings.Translucent == 0 ) material = null;
			else material = Build( host, info, key );
			host.NoteMaterial( info, material is not null );
		}
		catch ( Exception e )
		{
			DishonoredMount.Log.Warning( $"{debugName}: material {pkg.FullName( objectIndex )}: {e.Message}" );
			material = Fallback;
		}
		lock ( host.MaterialCache ) host.MaterialCache[key] = material;
		return material;
	}

	static Material Build( DishonoredMount host, MaterialInfo info, string key )
	{
		var name = $"dishonored/{Sanitize( info.Name )}_{(uint)key.GetHashCode():x8}";
		var material = Material.Create( name, ShaderPath );

		Texture color = null; Texture2D colorInfo = null;
		if ( info.Diffuse is not null ) color = host.LoadTexture( info.Diffuse.Package, info.Diffuse.ObjectIndex, out colorInfo );
		material.Set( "g_tColor", color ?? Texture.White );
		material.Set( "g_vColorTint", color is null ? new Vector3( 0.6f, 0.6f, 0.62f ) : Vector3.One );

		Texture normal = null; Texture2D normalInfo = null;
		if ( info.Normal is not null ) normal = host.LoadTexture( info.Normal.Package, info.Normal.ObjectIndex, out normalInfo );
		material.Set( "g_tNormal", normal ?? FlatNormal );
		material.Set( "g_bHasNormalMap", normal is not null );
		// DXT5 normal maps keep X in alpha (TC_NormalmapAlpha); DXT1 / BC5 ones use red + green.
		material.Set( "g_bNormalInAlpha", normal is not null && normalInfo is not null && normalInfo.Format == "PF_DXT5" && normalInfo.Compression.Contains( "Alpha", StringComparison.OrdinalIgnoreCase ) );

		Texture spec = null;
		if ( info.Specular is not null ) spec = host.LoadTexture( info.Specular.Package, info.Specular.ObjectIndex, out _ );
		material.Set( "g_tSpecular", spec ?? Texture.White );
		material.Set( "g_bHasSpecularMap", spec is not null );
		material.Set( "g_flSpecularScale", 0.6f );
		material.Set( "g_flRoughness", 0.8f );
		material.Set( "g_bVertexColor", Settings.VertexColor != 0 );

		Texture opacity = null;
		if ( (info.Masked || info.Translucent) && info.Opacity is not null ) opacity = host.LoadTexture( info.Opacity.Package, info.Opacity.ObjectIndex, out _ );
		material.Set( "g_tOpacity", opacity ?? Texture.White );
		material.Set( "g_bHasOpacityMap", opacity is not null );
		material.Set( "g_flAlphaTestReference", info.Masked ? info.OpacityMaskClip : 0.5f );

		if ( info.Masked || info.Translucent ) material.SetFeature( "F_ALPHA_TEST", 1 );
		if ( info.TwoSided ) material.SetFeature( "F_RENDER_BACKFACES", 1 );
		return material;
	}

	static string Sanitize( string s )
	{
		var chars = s.ToLowerInvariant().Select( c => char.IsLetterOrDigit( c ) ? c : '_' ).ToArray();
		var r = new string( chars );
		return r.Length > 48 ? r[..48] : r;
	}
}
