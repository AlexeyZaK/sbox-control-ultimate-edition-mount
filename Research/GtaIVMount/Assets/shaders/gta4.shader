// HEADER: Description = "GTA IV (RAGE) map material";
//
// Approximates RAGE's gta_default / gta_normal / gta_spec / gta_decal family: sRGB diffuse, optional three channel
// tangent normal map, optional specular map (its red channel drives smoothness), optional vertex colour multiply
// (Liberty City bakes a lot of its shading into vertex colours), alpha test for foliage/fences/decals.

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
TextureAttribute( RepresentativeTexture, g_tColor );
TextureAttribute( LightSim_DiffuseAlbedoTexture, g_tColor );
BoolAttribute( SupportsMappingDimensions, true );
BoolAttribute( renderbackfaces, F_RENDER_BACKFACES != 0 );
BoolAttribute( DoNotCastShadows, F_DO_NOT_CAST_SHADOWS != 0 );

// Set from C#.
bool g_bHasNormalMap < Default( 0 ); >;
bool g_bHasSpecularMap < Default( 0 ); >;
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
		// RAGE map vertex colours are centred on 0.5 (×2 = neutral); clamp the brightening a bit.
		albedo *= saturate( i.vVertexColor.rgb * 2.0 );
	}
	m.Albedo = albedo;
	m.Opacity = col.a;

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
		float3 vNormalTs = normalize( t.rgb * 2.0 - 1.0 );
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
