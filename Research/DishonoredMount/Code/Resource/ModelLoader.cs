using Dishonored.Formats;

namespace Dishonored.Resource;

/// <summary>
/// UStaticMesh → s&amp;box model. Unreal is Z-up, left-handed, X forward, Y right; s&amp;box is Z-up, right-handed, X
/// forward, Y left: positions and normals get their Y negated and are scaled by <see cref="Settings.UnitScale"/>.
/// Mirroring reverses triangle winding, so each section's winding is checked against its own vertex normals and
/// flipped when they disagree (overridable with <c>FlipWinding</c>). LOD 0 doubles as the collision mesh.
/// </summary>
public sealed class StaticMeshModelLoader( DishonoredMount.PackageFile file, int exportIndex, string meshName ) : ResourceLoader<DishonoredMount>
{
	static int _logBudget = 16;

	protected override object Load()
	{
		var pkg = Host.OpenPackage( file ) ?? throw new FileNotFoundException( $"{file.Path}: package cannot be opened" );
		var export = pkg.Export( exportIndex + 1 ) ?? throw new InvalidDataException( $"{file.Path}: export {exportIndex} missing" );
		var o = UnrealObject.Load( pkg, export );
		var mesh = StaticMesh.Parse( o, Math.Clamp( Settings.Lods, 1, 4 ) );
		return Build( Host, Path, pkg, mesh, $"{pkg.Name}:{meshName}", null );
	}

	internal static Model Build( DishonoredMount host, string mountPath, UnrealPackage pkg, StaticMesh mesh, string debugName, int[] materialOverrides )
	{
		float scale = Settings.UnitScale;
		var builder = Model.Builder.WithName( mountPath );
		var bounds = new BBox();
		bool haveBounds = false;
		var tracePositions = new List<Vector3>();
		var traceIndices = new List<int>();
		var lodsUsed = new HashSet<int>();
		int meshCount = 0, flipped = 0, kept = 0, skipped = 0;
		var materialNames = new List<string>();

		for ( int lodIndex = 0; lodIndex < mesh.Lods.Count; lodIndex++ )
		{
			var lod = mesh.Lods[lodIndex];
			int n = lod.VertexCount;
			var converted = new DishonoredVertex[n];
			var min = new Vector3( float.MaxValue ); var max = new Vector3( float.MinValue );
			bool hasColor = lod.Colors is not null;
			bool hasUv1 = lod.TexCoords.Length > 1;
			for ( int v = 0; v < n; v++ )
			{
				var p = new Vector3( lod.Positions[v * 3], -lod.Positions[v * 3 + 1], lod.Positions[v * 3 + 2] ) * scale;
				var nrm = new Vector3( lod.Normals[v * 3], -lod.Normals[v * 3 + 1], lod.Normals[v * 3 + 2] );
				if ( nrm.LengthSquared < 1e-6f ) nrm = Vector3.Up; else nrm = nrm.Normal;
				var t = new Vector4( lod.Tangents[v * 4], -lod.Tangents[v * 4 + 1], lod.Tangents[v * 4 + 2], -lod.Tangents[v * 4 + 3] );
				if ( t.x * t.x + t.y * t.y + t.z * t.z < 1e-6f ) t = TangentFor( nrm );
				var uv = lod.TexCoords.Length > 0 ? new Vector2( lod.TexCoords[0][v * 2], lod.TexCoords[0][v * 2 + 1] ) : Vector2.Zero;
				var uv1 = hasUv1 ? new Vector2( lod.TexCoords[1][v * 2], lod.TexCoords[1][v * 2 + 1] ) : uv;
				var c = hasColor ? new Color32( lod.Colors[v * 4 + 2], lod.Colors[v * 4 + 1], lod.Colors[v * 4], lod.Colors[v * 4 + 3] ) : Color32.White;
				converted[v] = new DishonoredVertex( p, nrm, t, uv, uv1, c );
				min = Vector3.Min( min, p ); max = Vector3.Max( max, p );
			}

			for ( int s = 0; s < lod.Sections.Count; s++ )
			{
				var section = lod.Sections[s];
				if ( section.NumTriangles <= 0 ) continue;
				int matRef = section.Material;
				if ( materialOverrides is not null && section.MaterialIndex >= 0 && section.MaterialIndex < materialOverrides.Length && materialOverrides[section.MaterialIndex] != 0 ) matRef = materialOverrides[section.MaterialIndex];
				var material = DishonoredMaterials.Get( host, pkg, matRef, debugName );
				if ( material is null ) { skipped++; continue; }
				if ( lodIndex == 0 ) materialNames.Add( pkg.ObjectName( matRef ) ?? "none" );

				// Gather the section's triangles, dropping any out-of-range index.
				var indices = new List<int>( section.NumTriangles * 3 );
				int end = Math.Min( lod.Indices.Length, section.FirstIndex + section.NumTriangles * 3 );
				for ( int i = section.FirstIndex; i + 2 < end; i += 3 )
				{
					int a = lod.Indices[i], b = lod.Indices[i + 1], c = lod.Indices[i + 2];
					if ( a >= n || b >= n || c >= n ) continue;
					indices.Add( a ); indices.Add( b ); indices.Add( c );
				}
				if ( indices.Count < 3 ) continue;

				bool flip = Settings.FlipWinding switch { > 0 => true, < 0 => false, _ => NormalsDisagree( converted, indices ) };
				if ( flip )
				{
					for ( int i = 0; i < indices.Count; i += 3 ) (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
					flipped++;
				}
				else kept++;

				var sm = new Mesh( $"{mountPath}#{lodIndex}.{s}", material );
				var sectionBounds = new BBox( min, max );
				sm.Bounds = sectionBounds;
				sm.CreateVertexBuffer( converted.Length, converted );
				var indexArray = indices.ToArray();
				sm.CreateIndexBuffer( indexArray.Length, indexArray );
				builder.AddMesh( sm, lodIndex );
				lodsUsed.Add( lodIndex );
				meshCount++;

				if ( lodIndex == 0 )
				{
					bounds = haveBounds ? bounds.AddBBox( sectionBounds ) : sectionBounds;
					haveBounds = true;
					if ( Settings.Collision != 0 && section.EnableCollision )
					{
						int baseIndex = tracePositions.Count;
						foreach ( var vertex in converted ) tracePositions.Add( vertex.Position );
						foreach ( var index in indexArray ) traceIndices.Add( baseIndex + index );
					}
				}
			}
		}

		if ( meshCount == 0 ) throw new InvalidDataException( $"{debugName}: no renderable sections ({mesh.Lods.Count} LODs, {skipped} skipped as translucent)" );

		if ( !haveBounds )
		{
			var o = new Vector3( mesh.BoundsOrigin[0], -mesh.BoundsOrigin[1], mesh.BoundsOrigin[2] ) * scale;
			var e = new Vector3( mesh.BoundsExtent[0], mesh.BoundsExtent[1], mesh.BoundsExtent[2] ) * scale;
			bounds = new BBox( o - e, o + e );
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
				builder.WithLodDistance( sorted[i], Math.Clamp( radius * 12f, 500f, 30000f ) * MathF.Pow( 2f, i - 1 ) );
		}

		if ( _logBudget > 0 )
		{
			_logBudget--;
			var lod0 = mesh.Lods[0];
			DishonoredMount.Log.Info( $"{debugName}: {meshCount} sections over {lodsUsed.Count} LODs ({lod0.VertexCount} verts, {lod0.Indices.Length / 3} tris, {lod0.TexCoords.Length} uv sets, layout {lod0.Layout}), winding flipped {flipped}/kept {kept}, {tracePositions.Count} collision verts, bounds {bounds.Size:0}; materials: {string.Join( " | ", materialNames.Take( 6 ) )}" );
		}

		return builder.Create();
	}

	/// <summary>True when most triangles' geometric normals point against the stored vertex normals (i.e. the winding needs reversing).</summary>
	static bool NormalsDisagree( DishonoredVertex[] v, List<int> indices )
	{
		int agree = 0, disagree = 0;
		int step = Math.Max( 1, indices.Count / 3 / 256 );
		for ( int i = 0; i + 2 < indices.Count; i += 3 * step )
		{
			var a = v[indices[i]]; var b = v[indices[i + 1]]; var c = v[indices[i + 2]];
			var face = Vector3.Cross( b.Position - a.Position, c.Position - a.Position );
			if ( face.LengthSquared < 1e-10f ) continue;
			float dot = Vector3.Dot( face, a.Normal + b.Normal + c.Normal );
			if ( dot > 0 ) agree++; else if ( dot < 0 ) disagree++;
		}
		return disagree > agree;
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
public struct DishonoredVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 uv0, Vector2 uv1, Color32 color )
{
	[VertexLayout.Position] public Vector3 Position = position;
	[VertexLayout.Normal] public Vector3 Normal = normal;
	[VertexLayout.Tangent] public Vector4 Tangent = tangent;
	[VertexLayout.TexCoord] public Vector2 TexCoord0 = uv0;
	[VertexLayout.TexCoord( 1 )] public Vector2 TexCoord1 = uv1;
	[VertexLayout.Color] public Color32 Color = color;
}
