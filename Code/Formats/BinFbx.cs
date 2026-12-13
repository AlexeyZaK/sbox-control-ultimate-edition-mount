using System;
using System.Collections.Generic;

namespace Control.Formats;

/// <summary>
/// Remedy Northlight <c>.binfbx</c> mesh container (Control). Despite the name it has nothing to do with FBX
/// beyond the length-prefixed string encoding. Layout ported from Kwizatz/control-modding (Readme + io_binfbx
/// Blender importer), which in turn builds on volfin's xentax research.
///
/// Everything here is in Control's native space: metres, Y up, left handed. Conversion to s&amp;box happens in the loader.
/// </summary>
public sealed class BinFbxFile
{
	public const uint Magic = 0x2E;

	// Vertex attribute usages
	public const byte UsagePosition = 0;
	public const byte UsageNormal = 1;
	public const byte UsageTexCoord = 2;
	public const byte UsageTangent = 3;
	public const byte UsageVertexColor = 4;
	public const byte UsageBoneIndex = 5;
	public const byte UsageBoneWeight = 6;

	// Vertex attribute types
	public const byte TypeFloat3 = 0x02;
	public const byte TypeByte4Snorm = 0x04;
	public const byte TypeByte4Unorm = 0x05;
	public const byte TypeShort2Snorm = 0x07;
	public const byte TypeShort4Snorm = 0x08;
	public const byte TypeShort4Uint = 0x0D;
	public const byte TypeByte4Uint = 0x0F;

	/// <summary>Buffer 0 in the file: shading attributes (normal, tangent, uv, colour). Called "AttributeBuffer" in the spec.</summary>
	public byte[] AttributeBuffer { get; private set; }
	/// <summary>Buffer 1 in the file: positions and skinning data.</summary>
	public byte[] VertexBuffer { get; private set; }
	public byte[] IndexBuffer { get; private set; }
	public int IndexCount { get; private set; }
	public int IndexSize { get; private set; }

	public List<BinFbxJoint> Joints { get; } = new();

	public float GlobalScale { get; private set; } = 1f;
	public float[] LodThresholds { get; private set; } = Array.Empty<float>();
	public float MirrorSign { get; private set; } = 1f;
	public float[] AabbCenter { get; private set; } = new float[3];
	public float BoundingSphereRadius { get; private set; }
	public float[] AabbMin { get; private set; } = new float[3];
	public float[] AabbMax { get; private set; } = new float[3];
	public int GlobalLodCount { get; private set; }

	public List<BinFbxMaterial> Materials { get; } = new();
	public uint[] PrimaryMaterialMap { get; private set; } = Array.Empty<uint>();
	public List<(string Name, uint[] Indices)> AlternateMaterialMaps { get; } = new();
	public uint[] SecondaryMaterialMap { get; private set; } = Array.Empty<uint>();

	/// <summary>Group 0: what the colour pass draws. Uses <see cref="PrimaryMaterialMap"/>.</summary>
	public List<BinFbxMesh> VisualMeshes { get; } = new();
	/// <summary>Group 1: merged shadow/depth-only draws. Uses <see cref="SecondaryMaterialMap"/>.</summary>
	public List<BinFbxMesh> ShadowMeshes { get; } = new();

	public float TotalSurfaceArea { get; private set; }

	public static bool LooksLike( ReadOnlySpan<byte> data )
		=> data.Length >= 20 && BitConverter.ToUInt32( data[..4] ) == Magic;

	public static BinFbxFile Parse( byte[] data )
	{
		var r = new ByteReader( data );
		var file = new BinFbxFile();

		var magic = r.U32();
		if ( magic != Magic ) throw new FormatException( $"Not a binfbx (magic 0x{magic:X}, expected 0x2E)" );

		int attributeBufferSize = r.I32();
		int vertexBufferSize = r.I32();
		file.IndexCount = r.I32();
		file.IndexSize = r.I32();

		if ( attributeBufferSize < 0 || vertexBufferSize < 0 || file.IndexCount < 0 )
			throw new FormatException( "binfbx: negative buffer size" );
		if ( file.IndexSize is not (1 or 2 or 4) )
			throw new FormatException( $"binfbx: unsupported index size {file.IndexSize}" );

		file.AttributeBuffer = r.Bytes( attributeBufferSize );
		file.VertexBuffer = r.Bytes( vertexBufferSize );
		file.IndexBuffer = r.Bytes( checked(file.IndexCount * file.IndexSize) );

		// Binding skeleton. Each joint: name, 4x3 inverse bind matrix, bounding sphere, parent index.
		int jointCount = r.I32();
		if ( jointCount < 0 || jointCount > 65536 ) throw new FormatException( $"binfbx: implausible joint count {jointCount}" );
		for ( int i = 0; i < jointCount; i++ )
		{
			var joint = new BinFbxJoint
			{
				Name = r.LpString( 4096 ),
				InverseBind = r.F32Array( 12 ),
				SphereCenter = r.F32Array( 3 ),
				SphereRadius = r.F32(),
				Parent = r.I32(),
			};
			file.Joints.Add( joint );
		}

		// Global parameters
		r.I32(); r.I32(); // reserved, always zero
		file.GlobalScale = r.F32();
		int lodThresholdCount = r.I32();
		if ( lodThresholdCount < 0 || lodThresholdCount > 64 ) throw new FormatException( $"binfbx: implausible LOD threshold count {lodThresholdCount}" );
		file.LodThresholds = r.F32Array( lodThresholdCount );
		file.MirrorSign = r.F32();
		file.AabbCenter = r.F32Array( 3 );
		file.BoundingSphereRadius = r.F32();
		file.AabbMin = r.F32Array( 3 );
		file.AabbMax = r.F32Array( 3 );
		file.GlobalLodCount = r.I32();

		// Materials
		int materialCount = r.I32();
		if ( materialCount < 0 || materialCount > 4096 ) throw new FormatException( $"binfbx: implausible material count {materialCount}" );
		for ( int i = 0; i < materialCount; i++ )
			file.Materials.Add( BinFbxMaterial.Read( r ) );

		// Material maps
		int primaryCount = r.I32();
		if ( primaryCount < 0 || primaryCount > 1 << 20 ) throw new FormatException( $"binfbx: implausible primary material map count {primaryCount}" );
		file.PrimaryMaterialMap = r.U32Array( primaryCount );

		int alternateCount = r.I32();
		if ( alternateCount < 0 || alternateCount > 4096 ) throw new FormatException( $"binfbx: implausible alternate material map count {alternateCount}" );
		for ( int i = 0; i < alternateCount; i++ )
		{
			var name = r.LpString( 4096 );
			var indices = r.U32Array( primaryCount );
			file.AlternateMaterialMaps.Add( (name, indices) );
		}

		int secondaryCount = r.I32();
		if ( secondaryCount < 0 || secondaryCount > 1 << 20 ) throw new FormatException( $"binfbx: implausible secondary material map count {secondaryCount}" );
		file.SecondaryMaterialMap = r.U32Array( secondaryCount );

		// Mesh groups
		ReadMeshGroup( r, file.VisualMeshes );
		ReadMeshGroup( r, file.ShadowMeshes );

		// Trailing block (optional in practice; don't fail if a file is truncated here)
		if ( r.Remaining >= 8 )
		{
			r.I32(); // reserved
			file.TotalSurfaceArea = r.F32();
		}

		return file;
	}

	static void ReadMeshGroup( ByteReader r, List<BinFbxMesh> target )
	{
		int count = r.I32();
		if ( count < 0 || count > 1 << 16 ) throw new FormatException( $"binfbx: implausible mesh count {count}" );
		for ( int i = 0; i < count; i++ )
			target.Add( BinFbxMesh.Read( r ) );
	}

	public BinFbxMaterial MaterialFor( int visualMeshIndex )
	{
		if ( visualMeshIndex < 0 || visualMeshIndex >= PrimaryMaterialMap.Length ) return null;
		var index = PrimaryMaterialMap[visualMeshIndex];
		return index < Materials.Count ? Materials[(int)index] : null;
	}

	/// <summary>
	/// Decode one submesh into plain arrays. Output stays in Control's coordinate system.
	/// </summary>
	public DecodedMesh Decode( BinFbxMesh mesh )
	{
		var decoded = new DecodedMesh { VertexCount = mesh.VertexCount, TriangleCount = mesh.TriangleCount };

		// Compute per physical buffer strides and attribute offsets.
		Span<int> stride = stackalloc int[2];
		var offsets = new int[mesh.Attributes.Count];
		for ( int a = 0; a < mesh.Attributes.Count; a++ )
		{
			var attr = mesh.Attributes[a];
			if ( attr.BufferIndex > 1 ) throw new FormatException( $"binfbx: attribute buffer index {attr.BufferIndex}" );
			offsets[a] = stride[attr.BufferIndex];
			stride[attr.BufferIndex] += AttributeSize( attr.Type );
		}

		byte[][] buffers = { AttributeBuffer, VertexBuffer };
		int[] bases = { mesh.AttributeBufferOffset, mesh.VertexBufferOffset };

		for ( int b = 0; b < 2; b++ )
		{
			long end = bases[b] + (long)stride[b] * mesh.VertexCount;
			if ( bases[b] < 0 || end > buffers[b].Length )
				throw new FormatException( $"binfbx: submesh vertex range [{bases[b]}, {end}) outside buffer {b} ({buffers[b].Length} bytes)" );
		}

		int n = mesh.VertexCount;
		var semanticIndex = new Dictionary<byte, int>();

		for ( int a = 0; a < mesh.Attributes.Count; a++ )
		{
			var attr = mesh.Attributes[a];
			semanticIndex.TryGetValue( attr.Usage, out int set );
			semanticIndex[attr.Usage] = set + 1;

			var buffer = buffers[attr.BufferIndex];
			int baseOffset = bases[attr.BufferIndex] + offsets[a];
			int step = stride[attr.BufferIndex];

			switch ( attr.Usage )
			{
				case UsagePosition when set == 0:
					Expect( attr, TypeFloat3 );
					decoded.Positions = new float[n * 3];
					for ( int v = 0; v < n; v++ )
					{
						int o = baseOffset + v * step;
						decoded.Positions[v * 3 + 0] = BitConverter.ToSingle( buffer, o );
						decoded.Positions[v * 3 + 1] = BitConverter.ToSingle( buffer, o + 4 );
						decoded.Positions[v * 3 + 2] = BitConverter.ToSingle( buffer, o + 8 );
					}
					break;

				case UsageNormal when set == 0:
					// Control uses SHORT4_SNORM; accept the other normalised formats too.
					decoded.Normals = new float[n * 3];
					for ( int v = 0; v < n; v++ )
					{
						int o = baseOffset + v * step;
						for ( int c = 0; c < 3; c++ ) decoded.Normals[v * 3 + c] = ReadNormalized( buffer, o, attr.Type, c );
					}
					break;

				case UsageTexCoord when set < 2:
					Expect( attr, TypeShort2Snorm );
					var uv = new float[n * 2];
					for ( int v = 0; v < n; v++ )
					{
						int o = baseOffset + v * step;
						// 16 bit with 12 fractional bits (range +-8). Not flipped: Control and Source 2 both have V down.
						uv[v * 2 + 0] = BitConverter.ToInt16( buffer, o ) / 4095f;
						uv[v * 2 + 1] = BitConverter.ToInt16( buffer, o + 2 ) / 4095f;
					}
					if ( set == 0 ) decoded.TexCoords0 = uv; else decoded.TexCoords1 = uv;
					break;

				case UsageTangent when set == 0:
					// BYTE4_SNORM in practice; w carries the bitangent sign.
					decoded.Tangents = new float[n * 4];
					for ( int v = 0; v < n; v++ )
					{
						int o = baseOffset + v * step;
						for ( int c = 0; c < 4; c++ ) decoded.Tangents[v * 4 + c] = ReadNormalized( buffer, o, attr.Type, c );
					}
					break;

				case UsageVertexColor when set == 0:
					decoded.Colors = new float[n * 4];
					for ( int v = 0; v < n; v++ )
					{
						int o = baseOffset + v * step;
						for ( int c = 0; c < 4; c++ ) decoded.Colors[v * 4 + c] = ReadNormalized( buffer, o, attr.Type, c );
					}
					break;

				case UsageBoneIndex when set == 0:
					decoded.BoneIndices = new int[n * 4];
					for ( int v = 0; v < n; v++ )
					{
						int o = baseOffset + v * step;
						for ( int c = 0; c < 4; c++ )
						{
							decoded.BoneIndices[v * 4 + c] = attr.Type switch
							{
								TypeShort4Uint => BitConverter.ToUInt16( buffer, o + c * 2 ),
								TypeByte4Uint or TypeByte4Unorm => buffer[o + c],
								_ => throw new FormatException( $"binfbx: bone index type 0x{attr.Type:X} not supported" ),
							};
						}
					}
					break;

				case UsageBoneWeight when set == 0:
					Expect( attr, TypeByte4Unorm );
					decoded.BoneWeights = new float[n * 4];
					for ( int v = 0; v < n; v++ )
					{
						int o = baseOffset + v * step;
						for ( int c = 0; c < 4; c++ ) decoded.BoneWeights[v * 4 + c] = buffer[o + c] / 255f;
					}
					break;

				default:
					// Extra UV sets, second colour sets, etc. We only need the first of each.
					break;
			}
		}

		if ( decoded.Positions is null ) throw new FormatException( "binfbx: submesh has no position attribute" );

		// Indices are local to the submesh's vertex range.
		int indexCount = mesh.TriangleCount * 3;
		long firstByte = (long)mesh.IndexOffset * IndexSize;
		if ( firstByte < 0 || firstByte + (long)indexCount * IndexSize > IndexBuffer.Length )
			throw new FormatException( $"binfbx: submesh index range outside index buffer" );

		decoded.Indices = new int[indexCount];
		for ( int i = 0; i < indexCount; i++ )
		{
			int o = (int)firstByte + i * IndexSize;
			int index = IndexSize switch
			{
				1 => IndexBuffer[o],
				2 => BitConverter.ToUInt16( IndexBuffer, o ),
				_ => (int)BitConverter.ToUInt32( IndexBuffer, o ),
			};
			if ( index >= n ) throw new FormatException( $"binfbx: index {index} >= vertex count {n}" );
			decoded.Indices[i] = index;
		}

		return decoded;
	}

	static void Expect( BinFbxAttribute attr, byte type )
	{
		if ( attr.Type != type )
			throw new FormatException( $"binfbx: attribute usage {attr.Usage} has type 0x{attr.Type:X}, expected 0x{type:X}" );
	}

	/// <summary>Read component <paramref name="c"/> of a packed vector as a float in [-1,1] (or [0,1] for unorm).</summary>
	static float ReadNormalized( byte[] buffer, int o, byte type, int c )
	{
		switch ( type )
		{
			case TypeFloat3: return c < 3 ? BitConverter.ToSingle( buffer, o + c * 4 ) : 1f;
			case TypeByte4Snorm: return Math.Max( (sbyte)buffer[o + c] / 127f, -1f );
			case TypeByte4Unorm: return buffer[o + c] / 255f;
			case TypeShort4Snorm: return Math.Max( BitConverter.ToInt16( buffer, o + c * 2 ) / 32767f, -1f );
			case TypeShort2Snorm: return c < 2 ? Math.Max( BitConverter.ToInt16( buffer, o + c * 2 ) / 32767f, -1f ) : (c == 3 ? 1f : 0f);
			case TypeByte4Uint: return buffer[o + c];
			case TypeShort4Uint: return BitConverter.ToUInt16( buffer, o + c * 2 );
			default: throw new FormatException( $"binfbx: cannot decode vertex type 0x{type:X}" );
		}
	}

	public static int AttributeSize( byte type ) => type switch
	{
		TypeFloat3 => 12,
		TypeByte4Snorm => 4,
		TypeByte4Unorm => 4,
		TypeShort2Snorm => 4,
		TypeShort4Snorm => 8,
		TypeShort4Uint => 8,
		TypeByte4Uint => 4,
		_ => throw new FormatException( $"binfbx: unknown vertex attribute type 0x{type:X}" ),
	};
}

public sealed class BinFbxJoint
{
	public string Name;
	/// <summary>
	/// 4x3 row-major inverse bind matrix: rows 0-2 are the rotation (row-vector convention), row 3 is the translation.
	/// Bone world position = -(R * t), world rotation (column convention) = R.
	/// </summary>
	public float[] InverseBind;
	public float[] SphereCenter;
	public float SphereRadius;
	public int Parent;

	/// <summary>Bind pose position in Control space, derived from the inverse bind matrix.</summary>
	public (float x, float y, float z) BindPosition
	{
		get
		{
			var m = InverseBind;
			float tx = m[9], ty = m[10], tz = m[11];
			return (
				-(m[0] * tx + m[1] * ty + m[2] * tz),
				-(m[3] * tx + m[4] * ty + m[5] * tz),
				-(m[6] * tx + m[7] * ty + m[8] * tz)
			);
		}
	}
}

public enum BinFbxUniformType : uint
{
	Float = 0x00,
	Range = 0x01,
	Vector = 0x02,
	Color = 0x03,
	TextureSampler = 0x08,
	TextureMap = 0x09,
	Boolean = 0x0C,
	Integer = 0x10,
}

public sealed class BinFbxUniform
{
	public string Name;
	public BinFbxUniformType Type;
	public float[] Floats = Array.Empty<float>();
	public string Text;
	public int Int;

	public override string ToString() => Type switch
	{
		BinFbxUniformType.TextureMap => $"{Name} = {Text}",
		BinFbxUniformType.Boolean or BinFbxUniformType.Integer => $"{Name} = {Int}",
		BinFbxUniformType.TextureSampler => Name,
		_ => $"{Name} = ({string.Join( ", ", Floats )})",
	};
}

public sealed class BinFbxMaterial
{
	public const uint Magic = 7;

	public byte[] Id;
	public string Name;
	/// <summary>Material definition, e.g. "standardmaterial" (data/metadata/materials/*.matdef).</summary>
	public string Definition;
	public string Source;
	/// <summary>[0] flags, [1] decal mode, [2] layout variant, [3] lighting variant, [4] family (0 std, 1 hair, 2 eye, 3 cloth), [5] render mode (4 opaque, 1 alpha/masked, 8 additive).</summary>
	public uint[] Params;
	public List<BinFbxUniform> Uniforms = new();

	public uint RenderMode => Params is { Length: > 5 } ? Params[5] : 4;
	public bool IsOpaque => (RenderMode & 0x4) != 0 || RenderMode == 0;
	public bool IsAlphaTested => (RenderMode & 0x1) != 0;
	public bool IsAdditive => (RenderMode & 0x8) != 0;
	public uint Family => Params is { Length: > 4 } ? Params[4] : 0;

	public BinFbxUniform Find( string name )
	{
		foreach ( var u in Uniforms )
			if ( string.Equals( u.Name, name, StringComparison.OrdinalIgnoreCase ) ) return u;
		return null;
	}

	/// <summary>Texture path for a g_s*Map uniform, or null.</summary>
	public string Texture( string name ) => Find( name ) is { Type: BinFbxUniformType.TextureMap, Text: { Length: > 0 } text } ? text : null;

	public float? Float( string name ) => Find( name ) is { Type: BinFbxUniformType.Float, Floats.Length: > 0 } u ? u.Floats[0] : null;
	public bool? Bool( string name ) => Find( name ) is { Type: BinFbxUniformType.Boolean } u ? u.Int != 0 : null;
	public float[] Color( string name ) => Find( name ) is { Type: BinFbxUniformType.Color or BinFbxUniformType.Vector } u ? u.Floats : null;

	internal static BinFbxMaterial Read( ByteReader r )
	{
		var magic = r.U32();
		if ( magic != Magic ) throw new FormatException( $"binfbx: material magic {magic} != 7 at {r.Position - 4}" );

		var material = new BinFbxMaterial
		{
			Id = r.Bytes( 8 ),
			Name = r.LpString( 4096 ),
			Definition = r.LpString( 4096 ),
			Source = r.LpString( 4096 ),
			Params = r.U32Array( 6 ),
		};

		int uniformCount = r.I32();
		if ( uniformCount < 0 || uniformCount > 4096 ) throw new FormatException( $"binfbx: implausible uniform count {uniformCount}" );

		for ( int i = 0; i < uniformCount; i++ )
		{
			var uniform = new BinFbxUniform
			{
				Name = r.LpString( 4096 ),
				Type = (BinFbxUniformType)r.U32(),
			};

			switch ( uniform.Type )
			{
				case BinFbxUniformType.Float: uniform.Floats = r.F32Array( 1 ); break;
				case BinFbxUniformType.Range: uniform.Floats = r.F32Array( 2 ); break;
				case BinFbxUniformType.Vector: uniform.Floats = r.F32Array( 3 ); break;
				case BinFbxUniformType.Color: uniform.Floats = r.F32Array( 4 ); break;
				case BinFbxUniformType.TextureMap: uniform.Text = r.LpString( 4096 ); break;
				case BinFbxUniformType.TextureSampler: break;
				case BinFbxUniformType.Boolean: uniform.Int = r.I32(); break;
				case BinFbxUniformType.Integer: uniform.Int = r.I32(); break;
				default:
					throw new FormatException( $"binfbx: unknown uniform type 0x{(uint)uniform.Type:X} for '{uniform.Name}' in material '{material.Name}'" );
			}

			material.Uniforms.Add( uniform );
		}

		return material;
	}

	public override string ToString() => $"{Name} ({Definition})";
}

public struct BinFbxAttribute
{
	/// <summary>Physical buffer: 0 = AttributeBuffer (shading), 1 = VertexBuffer (position + skinning). Already swapped from the renderer stream index stored in the file.</summary>
	public byte BufferIndex;
	public byte Type;
	public byte Usage;
	public byte Zero;
}

public sealed class BinFbxMesh
{
	public int Lod;
	public int VertexCount;
	public int TriangleCount;
	/// <summary>Byte offset of this submesh's first vertex in the AttributeBuffer (physical buffer 0).</summary>
	public int AttributeBufferOffset;
	/// <summary>Byte offset of this submesh's first vertex in the VertexBuffer (physical buffer 1).</summary>
	public int VertexBufferOffset;
	/// <summary>Offset in indices (not bytes) into the index buffer.</summary>
	public int IndexOffset;
	public int Flags0;
	public float[] BoundingSphere;   // cx cy cz r
	public float[] BoundingBox;      // min xyz, max xyz
	public int Flags1;
	public List<BinFbxAttribute> Attributes = new();
	/// <summary>Root joint for rigidly attached submeshes, -1 if none.</summary>
	public int Joint;
	public float Unknown3;
	public bool IsRigid;
	public float Unknown5;

	public bool HasUsage( byte usage )
	{
		foreach ( var a in Attributes ) if ( a.Usage == usage ) return true;
		return false;
	}

	internal static BinFbxMesh Read( ByteReader r )
	{
		var mesh = new BinFbxMesh
		{
			Lod = r.I32(),
			VertexCount = r.I32(),
			TriangleCount = r.I32(),
			AttributeBufferOffset = r.I32(),
			VertexBufferOffset = r.I32(),
			IndexOffset = r.I32(),
			Flags0 = r.I32(),
			BoundingSphere = r.F32Array( 4 ),
			BoundingBox = r.F32Array( 6 ),
			Flags1 = r.I32(),
		};

		if ( mesh.VertexCount < 0 || mesh.TriangleCount < 0 )
			throw new FormatException( "binfbx: negative submesh counts" );

		int attributeCount = r.U8(); // yes, a byte
		for ( int i = 0; i < attributeCount; i++ )
		{
			var streamIndex = r.U8();
			var attr = new BinFbxAttribute
			{
				// The descriptor stores the renderer stream index (0 = position stream, 1 = shading stream) but the
				// file stores the buffers in the opposite order, so flip it to the physical buffer index.
				BufferIndex = streamIndex switch { 0 => (byte)1, 1 => (byte)0, _ => streamIndex },
				Type = r.U8(),
				Usage = r.U8(),
				Zero = r.U8(),
			};
			mesh.Attributes.Add( attr );
		}

		mesh.Joint = r.I32();
		mesh.Unknown3 = r.F32();
		mesh.IsRigid = r.U8() != 0;
		mesh.Unknown5 = r.F32();
		return mesh;
	}
}

/// <summary>Plain-array view of one submesh, still in Control's coordinate system.</summary>
public sealed class DecodedMesh
{
	public int VertexCount;
	public int TriangleCount;
	public float[] Positions;      // xyz
	public float[] Normals;        // xyz, may be null
	public float[] Tangents;       // xyzw, may be null
	public float[] TexCoords0;     // uv, may be null
	public float[] TexCoords1;     // uv, may be null
	public float[] Colors;         // rgba, may be null
	public int[] BoneIndices;      // 4 per vertex, may be null
	public float[] BoneWeights;    // 4 per vertex, may be null
	public int[] Indices;          // 3 per triangle, local to this submesh

	public bool IsSkinned => BoneIndices is not null;
}
