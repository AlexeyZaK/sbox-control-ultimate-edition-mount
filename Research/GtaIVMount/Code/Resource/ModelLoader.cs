using Gta4.Formats;

namespace Gta4.Resource;

/// <summary>
/// A drawable (<c>.wdr</c>, or one entry of a <c>.wdd</c>) → s&amp;box model. GTA IV is Z-up metres, s&amp;box is Z-up
/// inches: positions scale by 39.37 and nothing is swapped. LOD 0 becomes the collision mesh.
/// </summary>
public sealed class WdrModelLoader( GameFile file, string modelName ) : ResourceLoader<Gta4Mount>
{
	public const float Scale = 39.3701f;
	const int MaxLods = 4;
	static int _logBudget = 12;
	static int _fragLogBudget = 8;

	protected override object Load()
	{
		var bytes = Host.ReadFile( file );
		if ( !RscFile.LooksLike( bytes ) ) throw new InvalidDataException( $"{file.Path}: not a RAGE resource" );
		var rsc = RscFile.Parse( bytes );

		WdrFile drawable;
		if ( Host._dictModels.TryGetValue( file.Path, out var dict ) ) drawable = WddFile.Drawable( rsc, dict.Hash );
		else if ( file.Extension == ".wft" )
		{
			var frag = WftFile.Parse( rsc );
			drawable = frag.Drawable;
			if ( _fragLogBudget > 0 ) { _fragLogBudget--; Gta4Mount.Log.Info( $"{file.Path}: fragment with {frag.Found} drawables (by {frag.How}), {frag.Merged} children merged, {drawable.Shaders.Count} shaders, embedded txd: {drawable.EmbeddedTextures?.Textures.Count ?? 0}, shaders: {string.Join( " | ", drawable.Shaders.Take( 4 ).Select( s => $"{s.Preset}:{s.Diffuse}" ) )}" ); }
		}
		else drawable = WdrFile.Parse( rsc );

		return Build( Host, Path, modelName, drawable, file.Path );
	}

	internal static Model Build( Gta4Mount host, string mountPath, string modelName, WdrFile drawable, string debugName )
	{
		var builder = Model.Builder.WithName( mountPath );
		var bounds = new BBox();
		bool haveBounds = false;
		var tracePositions = new List<Vector3>();
		var traceIndices = new List<int>();
		var lodsUsed = new HashSet<int>();
		int meshCount = 0, skippedHidden = 0, skippedEmpty = 0;
		bool flip = Settings.FlipWinding != 0;

		foreach ( var lod in drawable.Lods )
		{
			if ( lod.Level >= MaxLods ) continue;
			for ( int g = 0; g < lod.Geometries.Count; g++ )
			{
				var geo = lod.Geometries[g];
				if ( geo.Positions is null || geo.VertexCount == 0 || geo.Indices is null || geo.Indices.Length < 3 ) { skippedEmpty++; continue; }
				var shader = geo.ShaderIndex >= 0 && geo.ShaderIndex < drawable.Shaders.Count ? drawable.Shaders[geo.ShaderIndex] : null;
				if ( Gta4Materials.ShouldSkip( shader ) ) { skippedHidden++; continue; }
				var material = Gta4Materials.Get( host, modelName, drawable, shader );

				var vertices = new Gta4Vertex[geo.VertexCount];
				var min = new Vector3( float.MaxValue ); var max = new Vector3( float.MinValue );
				bool hasNormals = geo.Normals is not null, hasTangents = geo.Tangents is not null, hasUv = geo.TexCoords0 is not null, hasUv1 = geo.TexCoords1 is not null, hasColor = geo.Colors is not null;
				for ( int v = 0; v < geo.VertexCount; v++ )
				{
					var p = new Vector3( geo.Positions[v * 3], geo.Positions[v * 3 + 1], geo.Positions[v * 3 + 2] ) * Scale;
					var n = hasNormals ? new Vector3( geo.Normals[v * 3], geo.Normals[v * 3 + 1], geo.Normals[v * 3 + 2] ) : Vector3.Up;
					if ( n.LengthSquared < 1e-8f ) n = Vector3.Up; else n = n.Normal;
					var t = hasTangents ? new Vector4( geo.Tangents[v * 4], geo.Tangents[v * 4 + 1], geo.Tangents[v * 4 + 2], geo.Tangents[v * 4 + 3] == 0 ? 1f : geo.Tangents[v * 4 + 3] ) : TangentFor( n );
					var uv = hasUv ? new Vector2( geo.TexCoords0[v * 2], geo.TexCoords0[v * 2 + 1] ) : Vector2.Zero;
					var uv1 = hasUv1 ? new Vector2( geo.TexCoords1[v * 2], geo.TexCoords1[v * 2 + 1] ) : uv;
					var c = hasColor ? new Color32( geo.Colors[v * 4], geo.Colors[v * 4 + 1], geo.Colors[v * 4 + 2], geo.Colors[v * 4 + 3] ) : Color32.White;
					vertices[v] = new Gta4Vertex( p, n, t, uv, uv1, c );
					min = Vector3.Min( min, p ); max = Vector3.Max( max, p );
				}

				int triCount = geo.Indices.Length / 3;
				var indices = new int[triCount * 3];
				int valid = 0;
				for ( int i = 0; i < triCount; i++ )
				{
					int a = geo.Indices[i * 3], b = geo.Indices[i * 3 + 1], c = geo.Indices[i * 3 + 2];
					if ( a >= geo.VertexCount || b >= geo.VertexCount || c >= geo.VertexCount ) continue;
					if ( flip ) { indices[valid++] = a; indices[valid++] = c; indices[valid++] = b; }
					else { indices[valid++] = a; indices[valid++] = b; indices[valid++] = c; }
				}
				if ( valid < 3 ) { skippedEmpty++; continue; }
				if ( valid != indices.Length ) Array.Resize( ref indices, valid );

				var mesh = new Mesh( $"{mountPath}#{lod.Level}.{g}", material );
				var meshBounds = new BBox( min, max );
				mesh.Bounds = meshBounds;
				mesh.CreateVertexBuffer( vertices.Length, vertices );
				mesh.CreateIndexBuffer( indices.Length, indices );
				builder.AddMesh( mesh, lod.Level );
				lodsUsed.Add( lod.Level );
				meshCount++;

				if ( lod.Level == 0 )
				{
					bounds = haveBounds ? bounds.AddBBox( meshBounds ) : meshBounds;
					haveBounds = true;
					if ( Settings.Collision != 0 && !IsNoCollision( shader ) )
					{
						int baseIndex = tracePositions.Count;
						foreach ( var vertex in vertices ) tracePositions.Add( vertex.Position );
						foreach ( var index in indices ) traceIndices.Add( baseIndex + index );
					}
				}
			}
		}

		if ( meshCount == 0 )
			throw new InvalidDataException( $"{debugName}: no renderable geometry ({drawable.Lods.Count} LODs, {skippedEmpty} empty, {skippedHidden} hidden, shaders: {string.Join( ", ", drawable.Shaders.Select( s => s.Preset ) )})" );

		if ( !haveBounds )
		{
			var a = drawable.BoundsMin * Scale; var b = drawable.BoundsMax * Scale;
			bounds = new BBox( Vector3.Min( a, b ), Vector3.Max( a, b ) );
		}

		if ( tracePositions.Count > 0 && traceIndices.Count >= 3 )
		{
			var positions = tracePositions.ToArray();
			var indexArray = traceIndices.ToArray();
			builder.AddTraceMesh( positions, indexArray );
			builder.AddCollisionMesh( positions, indexArray );
		}

		if ( lodsUsed.Count > 1 )
		{
			var sorted = lodsUsed.OrderBy( l => l ).ToList();
			float radius = bounds.Size.Length * 0.5f;
			for ( int i = 1; i < sorted.Count; i++ )
			{
				// The drawable's own LOD distances (metres) when sane, otherwise size-derived.
				var lodInfo = drawable.Lods.FirstOrDefault( l => l.Level == sorted[i - 1] );
				float fromFile = lodInfo is not null && lodInfo.Distance > 0.5f && lodInfo.Distance < 5000f ? lodInfo.Distance * Scale : 0f;
				float distance = fromFile > 0 ? fromFile : Math.Clamp( radius * 15f, 600f, 40000f ) * MathF.Pow( 2f, i - 1 );
				builder.WithLodDistance( sorted[i], distance );
			}
		}

		if ( _logBudget > 0 )
		{
			_logBudget--;
			Gta4Mount.Log.Info( $"{debugName}: {meshCount} meshes over LODs {string.Join( ",", lodsUsed.OrderBy( l => l ) )}, {tracePositions.Count} collision verts, bounds {bounds.Size:0}; shaders: {string.Join( " | ", drawable.Shaders.Take( 6 ).Select( s => $"{s.Preset}:{s.Diffuse}" ) )}; layout: {drawable.Lods.FirstOrDefault()?.Geometries.FirstOrDefault()?.Layout}" );
		}

		return builder.Create();
	}

	static bool IsNoCollision( WdrShader shader )
	{
		var p = shader?.Preset ?? "";
		return p.Contains( "trees", StringComparison.OrdinalIgnoreCase ) || p.Contains( "foliage", StringComparison.OrdinalIgnoreCase ) || p.Contains( "leaves", StringComparison.OrdinalIgnoreCase ) || p.Contains( "grass", StringComparison.OrdinalIgnoreCase ) || p.Contains( "decal", StringComparison.OrdinalIgnoreCase );
	}

	static Vector4 TangentFor( Vector3 n )
	{
		var axis = MathF.Abs( n.z ) < 0.9f ? Vector3.Up : Vector3.Forward;
		var t = Vector3.Cross( axis, n );
		if ( t.LengthSquared < 1e-8f ) t = Vector3.Forward;
		t = t.Normal;
		return new Vector4( t.x, t.y, t.z, 1f );
	}
}

[System.Runtime.InteropServices.StructLayout( System.Runtime.InteropServices.LayoutKind.Sequential )]
public struct Gta4Vertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 uv0, Vector2 uv1, Color32 color )
{
	[VertexLayout.Position] public Vector3 Position = position;
	[VertexLayout.Normal] public Vector3 Normal = normal;
	[VertexLayout.Tangent] public Vector4 Tangent = tangent;
	[VertexLayout.TexCoord] public Vector2 TexCoord0 = uv0;
	[VertexLayout.TexCoord( 1 )] public Vector2 TexCoord1 = uv1;
	[VertexLayout.Color] public Color32 Color = color;
}
