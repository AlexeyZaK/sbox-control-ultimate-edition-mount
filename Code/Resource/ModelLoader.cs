using System.Runtime.InteropServices;
using Control.Formats;

namespace Control.Resource;

/// <summary>
/// Builds an s&amp;box <see cref="Model"/> from a Northlight <c>.binfbx</c>: visual LODs, a skeleton when the file has
/// one, materials resolved through the mount's texture index, and a trace/collision mesh from LOD 0.
/// </summary>
public sealed class BinFbxModelLoader( RmdpEntry entry ) : ResourceLoader<ControlMount>
{
	/// <summary>Control is metric; s&amp;box is Source inches.</summary>
	public const float Scale = 39.3701f;

	/// <summary>Only the first N LODs are exported. Control files can carry 5+ LODs, most are not worth the memory.</summary>
	const int MaxLods = 4;
	static int LodLogBudget = 3;

	static bool IsIncreasing( float[] values, int count ) { for ( int i = 1; i < count; i++ ) if ( values[i] <= values[i - 1] ) return false; return true; }

	protected override object Load()
	{
		var bytes = Host.ReadEntry( entry );
		if ( !BinFbxFile.LooksLike( bytes ) )
			throw new InvalidDataException( $"{entry.Path}: not a binfbx" );

		var file = BinFbxFile.Parse( bytes );
		var builder = Model.Builder.WithName( Path );

		var bounds = BBox.FromPositionAndSize( Vector3.Zero, 1f );
		bool haveBounds = false;

		var tracePositions = new List<Vector3>();
		var traceIndices = new List<int>();

		int meshCount = 0;
		bool skinned = file.Joints.Count > 0;

		// Bones first. The runtime wants model-space bind transforms.
		string[] boneNames = null;
		if ( skinned )
		{
			boneNames = UniqueNames( file.Joints );
			for ( int i = 0; i < file.Joints.Count; i++ )
			{
				var joint = file.Joints[i];
				var transform = BindTransform( joint );
				var parent = joint.Parent >= 0 && joint.Parent < boneNames.Length && joint.Parent != i ? boneNames[joint.Parent] : null;
				builder.AddBone( boneNames[i], transform.Position, transform.Rotation, parent );
			}
		}

		var lodsUsed = new HashSet<int>();
		for ( int meshIndex = 0; meshIndex < file.VisualMeshes.Count; meshIndex++ )
		{
			var source = file.VisualMeshes[meshIndex];
			if ( source.Lod >= MaxLods || source.VertexCount == 0 || source.TriangleCount == 0 ) continue;

			DecodedMesh decoded;
			try
			{
				decoded = file.Decode( source );
			}
			catch ( FormatException e )
			{
				ControlMount.Log.Warning( $"{entry.Path}: skipping submesh {meshIndex}: {e.Message}" );
				continue;
			}

			var material = ControlMaterials.Get( Host, file.MaterialFor( meshIndex ) );
			var mesh = new Mesh( $"{Path}#{meshIndex}", material );

			var vertices = new ControlVertex[decoded.VertexCount];
			var min = new Vector3( float.MaxValue );
			var max = new Vector3( float.MinValue );

			for ( int v = 0; v < decoded.VertexCount; v++ )
			{
				var p = ToSbox( decoded.Positions, v ) * Scale;
				min = Vector3.Min( min, p );
				max = Vector3.Max( max, p );

				var n = decoded.Normals is not null ? ToSbox( decoded.Normals, v ).Normal : Vector3.Up;
				var t = Vector4.Zero;
				if ( decoded.Tangents is not null )
				{
					var t3 = ToSbox( decoded.Tangents, v, 4 ).Normal;
					// Mirrored UVs flip the bitangent; the axis change flips handedness once more.
					t = new Vector4( t3.x, t3.y, t3.z, -decoded.Tangents[v * 4 + 3] );
				}
				else
				{
					var t3 = Vector3.Cross( n, Vector3.Forward );
					if ( t3.LengthSquared < 1e-6f ) t3 = Vector3.Cross( n, Vector3.Left );
					t3 = t3.Normal;
					t = new Vector4( t3.x, t3.y, t3.z, 1f );
				}

				var uv0 = decoded.TexCoords0 is not null ? new Vector2( decoded.TexCoords0[v * 2], decoded.TexCoords0[v * 2 + 1] ) : Vector2.Zero;
				var uv1 = decoded.TexCoords1 is not null ? new Vector2( decoded.TexCoords1[v * 2], decoded.TexCoords1[v * 2 + 1] ) : uv0;

				var color = Color32.White;
				if ( decoded.Colors is not null )
				{
					color = new Color32(
						(byte)Math.Clamp( decoded.Colors[v * 4 + 0] * 255f, 0f, 255f ),
						(byte)Math.Clamp( decoded.Colors[v * 4 + 1] * 255f, 0f, 255f ),
						(byte)Math.Clamp( decoded.Colors[v * 4 + 2] * 255f, 0f, 255f ),
						(byte)Math.Clamp( decoded.Colors[v * 4 + 3] * 255f, 0f, 255f ) );
				}

				Color32 blendIndices, blendWeights;
				if ( skinned && decoded.IsSkinned )
				{
					PackSkin( decoded, v, file.Joints.Count, out blendIndices, out blendWeights );
				}
				else if ( skinned && source.Joint >= 0 && source.Joint < file.Joints.Count )
				{
					// Rigid submesh glued to one joint.
					blendIndices = new Color32( (byte)Math.Min( source.Joint, 255 ), 255, 255, 255 );
					blendWeights = new Color32( 255, 0, 0, 0 );
				}
				else
				{
					blendIndices = new Color32( 0, 255, 255, 255 );
					blendWeights = new Color32( 255, 0, 0, 0 );
				}

				vertices[v] = new ControlVertex( p, n, t, uv0, uv1, color, blendIndices, blendWeights );
			}

			// The Control → s&box axis change has a negative determinant, so flip the winding.
			var indices = new int[decoded.Indices.Length];
			for ( int i = 0; i + 2 < decoded.Indices.Length; i += 3 )
			{
				indices[i] = decoded.Indices[i];
				indices[i + 1] = decoded.Indices[i + 2];
				indices[i + 2] = decoded.Indices[i + 1];
			}

			var meshBounds = new BBox( min, max );
			mesh.Bounds = meshBounds;
			mesh.CreateVertexBuffer( vertices.Length, vertices );
			mesh.CreateIndexBuffer( indices.Length, indices );

			builder.AddMesh( mesh, source.Lod );
			lodsUsed.Add( source.Lod );
			meshCount++;

			if ( source.Lod == 0 )
			{
				bounds = haveBounds ? bounds.AddBBox( meshBounds ) : meshBounds;
				haveBounds = true;

				if ( !skinned )
				{
					int baseIndex = tracePositions.Count;
					foreach ( var vertex in vertices ) tracePositions.Add( vertex.Position );
					foreach ( var index in indices ) traceIndices.Add( baseIndex + index );
				}
			}
		}

		if ( meshCount == 0 )
			throw new InvalidDataException( $"{entry.Path}: no renderable submeshes" );

		if ( !haveBounds && file.AabbMin is { Length: 3 } && file.AabbMax is { Length: 3 } )
		{
			var a = ToSbox( file.AabbMin, 0 ) * Scale;
			var b = ToSbox( file.AabbMax, 0 ) * Scale;
			bounds = new BBox( Vector3.Min( a, b ), Vector3.Max( a, b ) );
			haveBounds = true;
		}

		if ( !skinned && tracePositions.Count > 0 && traceIndices.Count >= 3 )
		{
			var positions = tracePositions.ToArray();
			var indexArray = traceIndices.ToArray();
			builder.AddTraceMesh( positions, indexArray );
			builder.AddCollisionMesh( positions, indexArray );
			builder.WithMass( EstimateMass( bounds ) );
		}
		else if ( skinned && haveBounds )
		{
			// Characters get a cheap hull so they can be dropped into a scene without falling through the floor.
			builder.AddCollisionBox( bounds.Size * 0.5f, bounds.Center, Rotation.Identity );
			builder.WithMass( 80f );
		}

		// LOD switch distances. Without them the engine has no idea when to show which LOD and tends to settle on the
		// coarsest one. The file's thresholds are used when they look like increasing distances; otherwise distances
		// are derived from the model's size.
		if ( lodsUsed.Count > 1 )
		{
			float radius = haveBounds ? bounds.Size.Length * 0.5f : 50f;
			float baseDistance = Math.Clamp( radius * 20f, 800f, 30000f );
			var thresholds = file.LodThresholds ?? Array.Empty<float>();
			bool fileDistances = thresholds.Length >= lodsUsed.Count - 1 && thresholds.Take( lodsUsed.Count - 1 ).All( t => t > 0.5f && t < 5000f ) && IsIncreasing( thresholds, lodsUsed.Count - 1 );
			var sorted = lodsUsed.OrderBy( l => l ).ToList();
			for ( int i = 1; i < sorted.Count; i++ )
			{
				float distance = fileDistances ? thresholds[i - 1] * Scale : baseDistance * MathF.Pow( 2.2f, i - 1 );
				builder.WithLodDistance( sorted[i], distance );
			}
			if ( LodLogBudget > 0 ) { LodLogBudget--; ControlMount.Log.Info( $"{entry.Path}: LODs {string.Join( ",", sorted )} radius {radius:0} units; thresholds in file [{string.Join( ", ", thresholds.Take( 6 ).Select( t => t.ToString( "0.##" ) ) )}] → {(fileDistances ? "file" : "derived")} distances {string.Join( ", ", sorted.Skip( 1 ).Select( ( l, i ) => (fileDistances ? thresholds[i] * Scale : baseDistance * MathF.Pow( 2.2f, i )).ToString( "0" ) ) )}" ); }
		}

		return builder.Create();
	}

	/// <summary>Control (Y-up, metres, as in the Blender importer's axis matrix) → s&amp;box (Z-up): (x, y, z) → (-x, -z, y).</summary>
	internal static Vector3 ToSbox( float[] data, int index, int stride = 3 )
	{
		int i = index * stride;
		return new Vector3( -data[i], -data[i + 2], data[i + 1] );
	}

	static Transform BindTransform( BinFbxJoint joint )
	{
		var m = joint.InverseBind;

		// Inverse bind is a 4x3 row-vector matrix; the inverse of its rotation part is the transpose.
		// Rotation rows (Control space):
		var r0 = new Vector3( m[0], m[1], m[2] );
		var r1 = new Vector3( m[3], m[4], m[5] );
		var r2 = new Vector3( m[6], m[7], m[8] );

		// Bind rotation (world from bone) = R^T expressed as columns -> rows of R are columns of bind.
		// Bone axes in Control space are the rows of the inverse bind rotation.
		var axisX = ToSbox( new[] { r0.x, r0.y, r0.z }, 0 );
		var axisY = ToSbox( new[] { r1.x, r1.y, r1.z }, 0 );
		var axisZ = ToSbox( new[] { r2.x, r2.y, r2.z }, 0 );

		var (px, py, pz) = joint.BindPosition;
		var position = ToSbox( new[] { px, py, pz }, 0 ) * Scale;

		var rotation = RotationFromAxes( axisX, axisY, axisZ );
		return new Transform( position, rotation );
	}

	/// <summary>Quaternion from an orthonormal basis (columns forward/left/up).</summary>
	static Rotation RotationFromAxes( Vector3 x, Vector3 y, Vector3 z )
	{
		// Re-orthonormalise, the axis flip may have made the basis left handed.
		x = x.Normal;
		z = Vector3.Cross( x, y ).Normal;
		y = Vector3.Cross( z, x ).Normal;

		float m00 = x.x, m01 = y.x, m02 = z.x;
		float m10 = x.y, m11 = y.y, m12 = z.y;
		float m20 = x.z, m21 = y.z, m22 = z.z;

		float trace = m00 + m11 + m22;
		float qx, qy, qz, qw;

		if ( trace > 0f )
		{
			float s = MathF.Sqrt( trace + 1f ) * 2f;
			qw = 0.25f * s;
			qx = (m21 - m12) / s;
			qy = (m02 - m20) / s;
			qz = (m10 - m01) / s;
		}
		else if ( m00 > m11 && m00 > m22 )
		{
			float s = MathF.Sqrt( 1f + m00 - m11 - m22 ) * 2f;
			qw = (m21 - m12) / s;
			qx = 0.25f * s;
			qy = (m01 + m10) / s;
			qz = (m02 + m20) / s;
		}
		else if ( m11 > m22 )
		{
			float s = MathF.Sqrt( 1f + m11 - m00 - m22 ) * 2f;
			qw = (m02 - m20) / s;
			qx = (m01 + m10) / s;
			qy = 0.25f * s;
			qz = (m12 + m21) / s;
		}
		else
		{
			float s = MathF.Sqrt( 1f + m22 - m00 - m11 ) * 2f;
			qw = (m10 - m01) / s;
			qx = (m02 + m20) / s;
			qy = (m12 + m21) / s;
			qz = 0.25f * s;
		}

		return new Rotation( qx, qy, qz, qw ).Normal;
	}

	static void PackSkin( DecodedMesh decoded, int v, int jointCount, out Color32 indices, out Color32 weights )
	{
		Span<int> idx = stackalloc int[4];
		Span<float> w = stackalloc float[4];
		float total = 0f;

		// Some rigid-but-skinned meshes carry bone indices without a weight stream: all weight on the first bone.
		var hasWeights = decoded.BoneWeights is not null && decoded.BoneWeights.Length >= (v + 1) * 4;

		for ( int k = 0; k < 4; k++ )
		{
			idx[k] = decoded.BoneIndices[v * 4 + k];
			w[k] = hasWeights ? decoded.BoneWeights[v * 4 + k] : (k == 0 ? 1f : 0f);
			if ( idx[k] < 0 || idx[k] >= jointCount ) { idx[k] = 0; w[k] = 0f; }
			if ( w[k] < 0f ) w[k] = 0f;
			total += w[k];
		}

		if ( total <= 0f )
		{
			indices = new Color32( 0, 255, 255, 255 );
			weights = new Color32( 255, 0, 0, 0 );
			return;
		}

		Span<byte> bw = stackalloc byte[4];
		int sum = 0;
		for ( int k = 0; k < 4; k++ )
		{
			bw[k] = (byte)Math.Clamp( MathF.Round( w[k] / total * 255f ), 0f, 255f );
			sum += bw[k];
		}
		// Fix rounding so the weights add up to exactly 255.
		bw[0] = (byte)Math.Clamp( bw[0] + (255 - sum), 0, 255 );

		Span<byte> bi = stackalloc byte[4];
		for ( int k = 0; k < 4; k++ ) bi[k] = bw[k] == 0 ? (byte)255 : (byte)Math.Min( idx[k], 255 );
		if ( bw[0] == 0 ) bi[0] = 0;

		indices = new Color32( bi[0], bi[1], bi[2], bi[3] );
		weights = new Color32( bw[0], bw[1], bw[2], bw[3] );
	}

	static string[] UniqueNames( List<BinFbxJoint> joints )
	{
		var names = new string[joints.Count];
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		for ( int i = 0; i < joints.Count; i++ )
		{
			var name = string.IsNullOrWhiteSpace( joints[i].Name ) ? $"joint_{i}" : joints[i].Name.Trim();
			var candidate = name;
			int n = 1;
			while ( !seen.Add( candidate ) ) candidate = $"{name}_{n++}";
			names[i] = candidate;
		}
		return names;
	}

	static float EstimateMass( BBox bounds )
	{
		// Rough: assume hollow-ish furniture density. Volume in cubic inches → m³ → kg at ~150 kg/m³.
		var size = bounds.Size;
		float cubicMetres = Math.Abs( size.x * size.y * size.z ) / (Scale * Scale * Scale);
		return Math.Clamp( cubicMetres * 150f, 1f, 5000f );
	}
}

[StructLayout( LayoutKind.Sequential )]
public struct ControlVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 uv0, Vector2 uv1, Color32 color, Color32 blendIndices, Color32 blendWeights )
{
	[VertexLayout.Position] public Vector3 Position = position;
	[VertexLayout.Normal] public Vector3 Normal = normal;
	[VertexLayout.Tangent] public Vector4 Tangent = tangent;
	[VertexLayout.TexCoord] public Vector2 TexCoord0 = uv0;
	[VertexLayout.TexCoord( 1 )] public Vector2 TexCoord1 = uv1;
	[VertexLayout.Color] public Color32 Color = color;
	[VertexLayout.BlendIndices] public Color32 BlendIndices = blendIndices;
	[VertexLayout.BlendWeight] public Color32 BlendWeights = blendWeights;

}
