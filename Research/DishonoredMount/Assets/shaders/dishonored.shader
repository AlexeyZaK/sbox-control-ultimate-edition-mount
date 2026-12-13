// HEADER: Description = "Dishonored (UE3) material";
//
// Approximates a cooked UE3 material: sRGB diffuse, optional tangent normal map (UE3 stores DXT5 normals with X in
// alpha and Y in green - see the swizzle below), optional specular map (its red channel drives smoothness),
// optional vertex colour multiply, alpha test for foliage / fences / decals.

#include "sbox/pass.slangh"

#include "sbox/common_features.slangh"
Feature( F_ALPHA_TEST, 0..1, "Translucent" );

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );
Mode( ToolsShadingComplexity, "tools_shading_complexity.shader" );

#define S_UV2 1
#include "sbox/shared.slangh"

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#if ( PROGRAM == VFX_PROGRAM_VS )
#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = ProcessVertex( v );
	return FinalizeVertex( i );
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
StaticCombo( S_ALPHA_TEST, F_ALPHA_TEST, Sys( ALL ) );
StaticCombo( S_RENDER_BACKFACES, F_RENDER_BACKFACES, Sys( ALL ) );

CreateInputTexture2D( TextureColor, Srgb, 8, "", "_color", "Material", Default3( 1, 1, 1 ) );
CreateInputTexture2D( TextureTranslucency, Linear, 8, "", "_trans", "Material", Default( 1 ) );
CreateInputTexture2D( TextureNormal, Linear, 8, "NormalizeNormals", "_normal", "Material", Default3( 0.5, 0.5, 1 ) );
CreateInputTexture2D( TextureSpecular, Linear, 8, "", "_spec", "Material", Default( 0.2 ) );
Texture2D g_tColor < Channel( RGB, AlphaWeighted( TextureColor, TextureTranslucency ), Srgb ); Channel( A, Box( TextureTranslucency ), Linear ); OutputFormat( BC7 ); SrgbRead( true ); >;
Texture2D g_tNormal < Channel( RGBA, Box( TextureNormal ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
Texture2D g_tSpecular < Channel( R, Box( TextureSpecular ), Linear ); OutputFormat( BC4 ); SrgbRead( false ); >;
CreateInputTexture2D( TextureOpacity, Linear, 8, "", "_opacity", "Material", Default( 1 ) );
Texture2D g_tOpacity < Channel( R, Box( TextureOpacity ), Linear ); OutputFormat( BC4 ); SrgbRead( false ); >;
TextureAttribute( RepresentativeTexture, g_tColor );
TextureAttribute( LightSim_DiffuseAlbedoTexture, g_tColor );
BoolAttribute( SupportsMappingDimensions, true );
BoolAttribute( renderbackfaces, F_RENDER_BACKFACES != 0 );
BoolAttribute( DoNotCastShadows, F_DO_NOT_CAST_SHADOWS != 0 );

// Set from C#.
bool g_bHasNormalMap < Default( 0 ); >;
bool g_bNormalInAlpha < Default( 0 ); >;
bool g_bHasSpecularMap < Default( 0 ); >;
bool g_bHasOpacityMap < Default( 0 ); >;
float g_flAlphaTestReference < Default( 0.333 ); Range( 0, 1 ); >;
bool g_bVertexColor < Default( 0 ); >;
float g_flRoughness < Default( 0.8 ); Range( 0, 1 ); >;
float g_flSpecularScale < Default( 0.5 ); Range( 0, 2 ); >;
float3 g_vColorTint < Default3( 1, 1, 1 ); >;

#define MATERIAL_ALPHA_TEXTURE g_tColor
#include "sbox/pixel.slangh"

SamplerState TextureFiltering < Filter( F_TEXTURE_FILTERING == 0 ? ANISOTROPIC : ( F_TEXTURE_FILTERING == 1 ? BILINEAR : ( F_TEXTURE_FILTERING == 2 ? TRILINEAR : ( F_TEXTURE_FILTERING == 3 ? POINT : NEAREST ) ) ) ); MaxAniso( 8 ); >;

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	Material m = Material::Init( i );

	float2 uv = i.vTextureCoords.xy;
	float4 col = g_tColor.Sample( TextureFiltering, uv );
	float3 albedo = col.rgb * g_vColorTint;
	if ( g_bVertexColor )
	{
		albedo *= i.vVertexColor.rgb;
	}
	m.Albedo = albedo;
	m.Opacity = col.a;
	if ( g_bHasOpacityMap )
	{
		m.Opacity = g_tOpacity.Sample( TextureFiltering, uv ).r;
	}
#if S_ALPHA_TEST
	clip( m.Opacity - g_flAlphaTestReference );
#endif

	float roughness = g_flRoughness;
	if ( g_bHasSpecularMap )
	{
		float s = g_tSpecular.Sample( TextureFiltering, uv ).r * g_flSpecularScale;
		roughness = saturate( 1.0 - s );
	}
	m.Roughness = saturate( roughness );
	m.Metalness = 0.0;
	m.AmbientOcclusion = 1.0;
	m.Transmission = 0.0;

	if ( g_bHasNormalMap )
	{
		float4 t = g_tNormal.Sample( TextureFiltering, uv );
		float3 vNormalTs;
		if ( g_bNormalInAlpha )
		{
			// UE3 "TC_Normalmap" DXT5: X in alpha, Y in green, Z reconstructed.
			vNormalTs.xy = t.ag * 2.0 - 1.0;
			vNormalTs.z = sqrt( saturate( 1.0 - dot( vNormalTs.xy, vNormalTs.xy ) ) );
		}
		else vNormalTs = normalize( t.rgb * 2.0 - 1.0 );
		m.Normal = TransformNormal( vNormalTs, i.vNormalWs, i.vTangentUWs, i.vTangentVWs );
	}
	else
	{
		m.Normal = normalize( i.vNormalWs );
	}
	m.TextureCoords = uv;
	return ShadingModelStandard::Shade( i, m );
}
#endif
