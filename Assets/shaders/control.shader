// HEADER: Description = "Control (Northlight) standard material";
//
// Approximates Remedy's "standardmaterial": sRGB colour map, BC5 two-channel tangent normal map,
// single channel smoothness map (roughness = 1 - smoothness). Modelled on the Serious Engine 3 mount shader.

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
CreateInputTexture2D( TextureSmoothness, Linear, 8, "", "_smooth", "Material", Default( 0.3 ) );
Texture2D g_tColor < Channel( RGB, AlphaWeighted( TextureColor, TextureTranslucency ), Srgb ); Channel( A, Box( TextureTranslucency ), Linear ); OutputFormat( BC7 ); SrgbRead( true ); >;
Texture2D g_tNormal < Channel( RGBA, Box( TextureNormal ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
Texture2D g_tSmoothness < Channel( R, Box( TextureSmoothness ), Linear ); OutputFormat( BC4 ); SrgbRead( false ); >;
TextureAttribute( RepresentativeTexture, g_tColor );
TextureAttribute( LightSim_DiffuseAlbedoTexture, g_tColor );
BoolAttribute( SupportsMappingDimensions, true );
BoolAttribute( renderbackfaces, F_RENDER_BACKFACES != 0 );
BoolAttribute( DoNotCastShadows, F_DO_NOT_CAST_SHADOWS != 0 );

// Set from C#: whether the normal map is a two channel (BC5 / ATI2N) map that needs Z reconstructed,
// and the constant roughness to use when there is no smoothness map.
bool g_bTwoChannelNormal < Default( 1 ); >;
bool g_bHasSmoothnessMap < Default( 0 ); >;
float g_flRoughness < Default( 0.7 ); Range( 0, 1 ); >;
float g_flMetalness < Default( 0.0 ); Range( 0, 1 ); >;
float3 g_vColorTint < Default3( 1, 1, 1 ); >;

#define MATERIAL_ALPHA_TEXTURE g_tColor
#include "sbox/pixel.slangh"

SamplerState TextureFiltering < Filter( F_TEXTURE_FILTERING == 0 ? ANISOTROPIC : ( F_TEXTURE_FILTERING == 1 ? BILINEAR : ( F_TEXTURE_FILTERING == 2 ? TRILINEAR : ( F_TEXTURE_FILTERING == 3 ? POINT : NEAREST ) ) ) ); MaxAniso( 8 ); >;

float3 UnpackControlNormal( float2 uv, float3 vNormalWs, float3 vTangentUWs, float3 vTangentVWs )
{
	float4 t = g_tNormal.Sample( TextureFiltering, uv );

	float3 vNormalTs;
	vNormalTs.xy = t.rg * 2.0 - 1.0;

	if ( g_bTwoChannelNormal )
	{
		vNormalTs.z = sqrt( saturate( 1.0 - dot( vNormalTs.xy, vNormalTs.xy ) ) );
	}
	else
	{
		vNormalTs.z = t.b * 2.0 - 1.0;
	}

	return TransformNormal( normalize( vNormalTs ), vNormalWs, vTangentUWs, vTangentVWs );
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	Material m = Material::Init( i );

	float4 col = g_tColor.Sample( TextureFiltering, i.vTextureCoords.xy );
	m.Albedo = col.rgb * g_vColorTint;
	m.Opacity = col.a;

	float roughness = g_flRoughness;
	if ( g_bHasSmoothnessMap )
	{
		roughness = 1.0 - g_tSmoothness.Sample( TextureFiltering, i.vTextureCoords.xy ).r;
	}

	m.Roughness = saturate( roughness );
	m.Metalness = g_flMetalness;
	m.AmbientOcclusion = 1.0;
	m.Transmission = 0.0;

	m.Normal = UnpackControlNormal( i.vTextureCoords.xy, i.vNormalWs, i.vTangentUWs, i.vTangentVWs );
	m.TextureCoords = i.vTextureCoords.xy;
	return ShadingModelStandard::Shade( i, m );
}
#endif
