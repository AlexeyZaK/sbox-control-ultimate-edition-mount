namespace Gta4.Formats;

/// <summary>A shader instance of a drawable: its preset name and the textures it binds.</summary>
public sealed class WdrShader
{
	public string Name = "";                 // e.g. "gta_default"
	public string Preset = "";               // e.g. "gta_normal_spec.sps"
	public List<(uint NameHash, string Texture)> Textures = new();

	public string Diffuse, Bump, Spec;

	public override string ToString() => $"{Preset}: {string.Join( ", ", Textures.Select( t => t.Texture ) )}";
}

/// <summary>Decoded geometry: flat arrays, triangle list, 16-bit indices.</summary>
public sealed class WdrGeometry
{
	public int ShaderIndex;
	public int VertexCount;
	public float[] Positions;    // 3 per vertex
	public float[] Normals;      // 3 per vertex or null
	public float[] Tangents;     // 4 per vertex or null
	public float[] TexCoords0;   // 2 per vertex or null
	public float[] TexCoords1;   // 2 per vertex or null
	public byte[] Colors;        // RGBA per vertex or null
	public ushort[] Indices;
	public string Layout = "";
}

/// <summary>One LOD level of a drawable: its models' geometries, flattened.</summary>
public sealed class WdrLod
{
	public int Level;
	public float Distance;
	public List<WdrGeometry> Geometries = new();
}

/// <summary>
/// A drawable (<c>.wdr</c>, also the entries of <c>.wdd</c> dictionaries): <c>gtaDrawable</c>. Shader group (with an
/// optional embedded texture dictionary), up to four LOD levels of models, each model a list of geometries with a
/// vertex buffer (declaration-described interleaved vertices in the graphics segment) and a 16-bit index buffer.
/// </summary>
public sealed class WdrFile
{
	public RscFile Resource { get; private set; }
	public List<WdrShader> Shaders { get; } = new();
	public WtdFile EmbeddedTextures { get; private set; }
	public List<WdrLod> Lods { get; } = new();
	public Vector3 BoundsMin, BoundsMax, Center;
	public bool HasSkeleton;

	// Shader parameter name hashes (Jenkins over the lower-cased name) for the samplers we care about.
	static readonly uint DiffuseHash = JenkinsHash.OfLower( "DiffuseSampler" );
	static readonly uint Diffuse2Hash = JenkinsHash.OfLower( "DiffuseSampler2" );
	static readonly uint BumpHash = JenkinsHash.OfLower( "BumpSampler" );
	static readonly uint SpecHash = JenkinsHash.OfLower( "SpecSampler" );
	static readonly uint DiffuseExact = JenkinsHash.Exact( "DiffuseSampler" );
	static readonly uint BumpExact = JenkinsHash.Exact( "BumpSampler" );
	static readonly uint SpecExact = JenkinsHash.Exact( "SpecSampler" );

	public static WdrFile Parse( RscFile rsc ) => Parse( rsc, 0 );

	/// <summary>Append another drawable's geometry (and shaders, if it has its own) to this one - used for fragment children.</summary>
	public void Absorb( WdrFile other )
	{
		int shaderOffset = 0;
		if ( other.Shaders.Count > 0 && other.Shaders.Any( s => s.Textures.Count > 0 || !string.IsNullOrEmpty( s.Preset ) ) )
		{
			if ( Shaders.Count == 0 ) { Shaders.AddRange( other.Shaders ); }
			else { shaderOffset = Shaders.Count; Shaders.AddRange( other.Shaders ); }
		}
		EmbeddedTextures ??= other.EmbeddedTextures;
		foreach ( var lod in other.Lods )
		{
			var mine = Lods.FirstOrDefault( l => l.Level == lod.Level );
			if ( mine is null ) { mine = new WdrLod { Level = lod.Level, Distance = lod.Distance }; Lods.Add( mine ); }
			foreach ( var g in lod.Geometries )
			{
				g.ShaderIndex += shaderOffset;
				mine.Geometries.Add( g );
			}
		}
		Lods.Sort( ( a, b ) => a.Level.CompareTo( b.Level ) );
		BoundsMin = new Vector3( MathF.Min( BoundsMin.x, other.BoundsMin.x ), MathF.Min( BoundsMin.y, other.BoundsMin.y ), MathF.Min( BoundsMin.z, other.BoundsMin.z ) );
		BoundsMax = new Vector3( MathF.Max( BoundsMax.x, other.BoundsMax.x ), MathF.Max( BoundsMax.y, other.BoundsMax.y ), MathF.Max( BoundsMax.z, other.BoundsMax.z ) );
	}

	/// <summary>Parse the drawable whose object starts at <paramref name="root"/> in the system segment (0 for a .wdr, an entry pointer for a .wdd).</summary>
	public static WdrFile Parse( RscFile rsc, int root )
	{
		var wdr = new WdrFile { Resource = rsc };
		var sys = rsc.System;
		if ( sys.Length < root + 0x60 ) throw new InvalidDataException( "drawable system segment too small" );

		wdr.Center = new Vector3( Bin.F32( sys, root + 0x10 ), Bin.F32( sys, root + 0x14 ), Bin.F32( sys, root + 0x18 ) );
		wdr.BoundsMin = new Vector3( Bin.F32( sys, root + 0x20 ), Bin.F32( sys, root + 0x24 ), Bin.F32( sys, root + 0x28 ) );
		wdr.BoundsMax = new Vector3( Bin.F32( sys, root + 0x30 ), Bin.F32( sys, root + 0x34 ), Bin.F32( sys, root + 0x38 ) );
		wdr.HasSkeleton = rsc.Sys( root + 0x0C ) >= 0;

		int shaderGroup = rsc.Sys( root + 0x08 );
		if ( shaderGroup >= 0 ) wdr.ReadShaderGroup( shaderGroup );

		for ( int level = 0; level < 4; level++ )
		{
			int collection = rsc.Sys( root + 0x40 + level * 4 );
			if ( collection < 0 ) continue;
			var lod = new WdrLod { Level = level, Distance = Bin.F32( sys, root + 0x50 + level * 4 ) };
			foreach ( var model in rsc.PointerCollection( collection ) )
			{
				if ( model < 0 ) continue;
				wdr.ReadModel( model, lod );
			}
			if ( lod.Geometries.Count > 0 ) wdr.Lods.Add( lod );
		}
		return wdr;
	}

	/// <summary>Read a grmShaderGroup at <paramref name="at"/> into this drawable (fragments keep theirs outside the drawable).</summary>
	internal void ReadShaderGroup( int at )
	{
		var rsc = Resource;
		int txd = rsc.Sys( at + 0x04 );
		if ( txd >= 0 )
		{
			try { EmbeddedTextures = WtdFile.ParseAt( rsc, txd ); }
			catch ( Exception ) { EmbeddedTextures = null; }
		}

		foreach ( var fx in rsc.PointerCollection( at + 0x08 ) )
		{
			if ( fx < 0 ) { Shaders.Add( new WdrShader() ); continue; }
			var shader = new WdrShader();
			try
			{
				shader.Name = rsc.String( fx + 0x44 ) ?? "";
				shader.Preset = rsc.String( fx + 0x48 ) ?? "";
				int count = Bin.I32( rsc.System, fx + 0x1C );
				int paramPtrs = rsc.Sys( fx + 0x14 );
				int types = rsc.Sys( fx + 0x24 );
				int names = rsc.Sys( fx + 0x34 );
				if ( count > 0 && count <= 64 && paramPtrs >= 0 && types >= 0 )
				{
					for ( int i = 0; i < count; i++ )
					{
						byte type = rsc.System[types + i];
						if ( type != 0 ) continue; // 0 = texture, 1 = vector4, 2+ = arrays/matrices
						int tex = rsc.Sys( paramPtrs + i * 4 );
						if ( tex < 0 ) continue;
						var name = rsc.String( tex + 0x14 );
						if ( string.IsNullOrEmpty( name ) ) continue;
						uint hash = names >= 0 ? Bin.U32( rsc.System, names + i * 4 ) : 0;
						shader.Textures.Add( (hash, name) );
					}
				}
			}
			catch ( FormatException ) { }

			foreach ( var (hash, name) in shader.Textures )
			{
				if ( (hash == DiffuseHash || hash == DiffuseExact) && shader.Diffuse is null ) shader.Diffuse = name;
				else if ( (hash == BumpHash || hash == BumpExact) && shader.Bump is null ) shader.Bump = name;
				else if ( (hash == SpecHash || hash == SpecExact) && shader.Spec is null ) shader.Spec = name;
				else if ( hash == Diffuse2Hash && shader.Diffuse is null ) shader.Diffuse = name;
			}
			if ( shader.Diffuse is null && shader.Textures.Count > 0 )
			{
				// Unknown parameter names: the first texture that is not obviously a bump/spec map.
				shader.Diffuse = shader.Textures.Select( t => t.Texture ).FirstOrDefault( n => !LooksLikeBump( n ) && !LooksLikeSpec( n ) ) ?? shader.Textures[0].Texture;
				shader.Bump ??= shader.Textures.Select( t => t.Texture ).FirstOrDefault( LooksLikeBump );
				shader.Spec ??= shader.Textures.Select( t => t.Texture ).FirstOrDefault( LooksLikeSpec );
			}
			Shaders.Add( shader );
		}
	}

	static bool LooksLikeBump( string n ) => n.EndsWith( "_n", StringComparison.OrdinalIgnoreCase ) || n.EndsWith( "_nrm", StringComparison.OrdinalIgnoreCase ) || n.Contains( "_normal", StringComparison.OrdinalIgnoreCase ) || n.EndsWith( "_b", StringComparison.OrdinalIgnoreCase );
	static bool LooksLikeSpec( string n ) => n.EndsWith( "_s", StringComparison.OrdinalIgnoreCase ) || n.EndsWith( "_spec", StringComparison.OrdinalIgnoreCase );

	void ReadModel( int at, WdrLod lod )
	{
		var rsc = Resource;
		var sys = rsc.System;
		var geometries = rsc.PointerCollection( at + 0x04 );
		int shaderMap = rsc.Sys( at + 0x10 );

		for ( int g = 0; g < geometries.Length; g++ )
		{
			int geo = geometries[g];
			if ( geo < 0 ) continue;
			int shaderIndex = shaderMap >= 0 ? Bin.U16( sys, shaderMap + g * 2 ) : 0;
			try
			{
				var decoded = ReadGeometry( geo );
				if ( decoded is null ) continue;
				decoded.ShaderIndex = shaderIndex;
				lod.Geometries.Add( decoded );
			}
			catch ( FormatException ) { }
		}
	}

	WdrGeometry ReadGeometry( int at )
	{
		var rsc = Resource;
		var sys = rsc.System;
		int vb = rsc.Sys( at + 0x0C );
		int ib = rsc.Sys( at + 0x1C );
		if ( vb < 0 || ib < 0 ) return null;

		int indexCount = Bin.I32( sys, ib + 0x04 );
		int indexData = rsc.Gpu( ib + 0x08 );
		int vertexCount = Bin.U16( sys, vb + 0x04 );
		int stride = Bin.I32( sys, vb + 0x0C );
		int vertexData = rsc.Gpu( vb + 0x18 );
		if ( vertexData < 0 ) vertexData = rsc.Gpu( vb + 0x08 );
		int decl = rsc.Sys( vb + 0x10 );
		if ( vertexCount == 0 || indexCount < 3 || vertexData < 0 || indexData < 0 ) return null;
		if ( stride <= 0 || stride > 256 ) stride = Bin.U16( sys, at + 0x3C );
		if ( stride <= 0 ) return null;

		var gpu = rsc.Graphics;
		if ( vertexData + (long)vertexCount * stride > gpu.Length ) throw new FormatException( "vertex data beyond the graphics segment" );
		if ( indexData + (long)indexCount * 2 > gpu.Length ) throw new FormatException( "index data beyond the graphics segment" );

		var layout = WdrVertexLayout.From( sys, decl, stride );
		var geo = new WdrGeometry { VertexCount = vertexCount, Layout = layout.ToString() };
		geo.Positions = new float[vertexCount * 3];
		if ( layout.Normal >= 0 ) geo.Normals = new float[vertexCount * 3];
		if ( layout.Tangent >= 0 ) geo.Tangents = new float[vertexCount * 4];
		if ( layout.TexCoord0 >= 0 ) geo.TexCoords0 = new float[vertexCount * 2];
		if ( layout.TexCoord1 >= 0 ) geo.TexCoords1 = new float[vertexCount * 2];
		if ( layout.Color >= 0 ) geo.Colors = new byte[vertexCount * 4];

		for ( int v = 0; v < vertexCount; v++ )
		{
			int b = vertexData + v * stride;
			ReadVec( gpu, b + layout.Position, layout.PositionType, geo.Positions, v * 3, 3 );
			if ( geo.Normals is not null ) ReadVec( gpu, b + layout.Normal, layout.NormalType, geo.Normals, v * 3, 3 );
			if ( geo.Tangents is not null ) ReadVec( gpu, b + layout.Tangent, layout.TangentType, geo.Tangents, v * 4, 4 );
			if ( geo.TexCoords0 is not null ) ReadVec( gpu, b + layout.TexCoord0, layout.TexCoord0Type, geo.TexCoords0, v * 2, 2 );
			if ( geo.TexCoords1 is not null ) ReadVec( gpu, b + layout.TexCoord1, layout.TexCoord1Type, geo.TexCoords1, v * 2, 2 );
			if ( geo.Colors is not null )
			{
				int c = b + layout.Color; // D3DCOLOR: B, G, R, A in memory
				geo.Colors[v * 4 + 0] = gpu[c + 2];
				geo.Colors[v * 4 + 1] = gpu[c + 1];
				geo.Colors[v * 4 + 2] = gpu[c + 0];
				geo.Colors[v * 4 + 3] = gpu[c + 3];
			}
		}

		geo.Indices = new ushort[indexCount];
		for ( int i = 0; i < indexCount; i++ ) geo.Indices[i] = Bin.U16( gpu, indexData + i * 2 );
		return geo;
	}

	/// <summary>Read up to <paramref name="want"/> components of a vertex element in the declaration's type.</summary>
	static void ReadVec( ReadOnlySpan<byte> d, int at, VertexType type, float[] dst, int o, int want )
	{
		switch ( type )
		{
			case VertexType.Float: dst[o] = Bin.F32( d, at ); break;
			case VertexType.Float2: for ( int i = 0; i < Math.Min( 2, want ); i++ ) dst[o + i] = Bin.F32( d, at + i * 4 ); break;
			case VertexType.Float3: for ( int i = 0; i < Math.Min( 3, want ); i++ ) dst[o + i] = Bin.F32( d, at + i * 4 ); break;
			case VertexType.Float4: for ( int i = 0; i < Math.Min( 4, want ); i++ ) dst[o + i] = Bin.F32( d, at + i * 4 ); break;
			case VertexType.Half2: for ( int i = 0; i < Math.Min( 2, want ); i++ ) dst[o + i] = Bin.Half( d, at + i * 2 ); break;
			case VertexType.Half4: for ( int i = 0; i < Math.Min( 4, want ); i++ ) dst[o + i] = Bin.Half( d, at + i * 2 ); break;
			case VertexType.Dec3N:
			{
				uint p = Bin.U32( d, at );
				float x = Snorm10( p ), y = Snorm10( p >> 10 ), z = Snorm10( p >> 20 );
				if ( want > 0 ) dst[o] = x;
				if ( want > 1 ) dst[o + 1] = y;
				if ( want > 2 ) dst[o + 2] = z;
				if ( want > 3 ) dst[o + 3] = ((p >> 30) & 3) == 3 ? -1f : 1f;
				break;
			}
			case VertexType.Color:
			case VertexType.UByte4:
			{
				// Byte-packed vector (e.g. a normal as 0..255): expand to -1..1.
				for ( int i = 0; i < Math.Min( 4, want ); i++ ) dst[o + i] = d[at + i] / 127.5f - 1f;
				break;
			}
			default:
				for ( int i = 0; i < Math.Min( 4, want ); i++ ) dst[o + i] = Bin.F32( d, at + i * 4 ); // best effort
				break;
		}
	}

	static float Snorm10( uint v )
	{
		int s = (int)(v & 0x3FF);
		if ( s >= 512 ) s -= 1024;
		return Math.Max( s / 511f, -1f );
	}
}

/// <summary>Element types of a RAGE vertex declaration (four bits per channel).</summary>
public enum VertexType { Nothing = 0, Half2 = 1, Float = 2, Half4 = 3, FloatUnk = 4, Float2 = 5, Float3 = 6, Float4 = 7, UByte4 = 8, Color = 9, Dec3N = 10, Unk11, Unk12, Unk13, Unk14, Unk15 }

/// <summary>
/// Where each attribute sits inside an interleaved vertex. Decoded from the declaration the vertex buffer points at
/// (usage mask, stride, channel count, 4-bit type per channel; channels in the fixed RAGE order position, blend
/// weights, blend indices, normal, colour 0/1, texcoord 0-7, tangent 0/1, binormal 0/1). When the declaration does not
/// add up to the stride, the two layouts the map geometry actually uses (36 and 52 bytes) are assumed.
/// </summary>
public sealed class WdrVertexLayout
{
	public int Position = 0, Normal = -1, Color = -1, TexCoord0 = -1, TexCoord1 = -1, Tangent = -1;
	public VertexType PositionType = VertexType.Float3, NormalType = VertexType.Float3, TexCoord0Type = VertexType.Float2, TexCoord1Type = VertexType.Float2, TangentType = VertexType.Float4;
	public int Stride;
	public bool FromDeclaration;

	static int Size( VertexType t ) => t switch
	{
		VertexType.Nothing => 0,
		VertexType.Half2 => 4,
		VertexType.Float => 4,
		VertexType.Half4 => 8,
		VertexType.FloatUnk => 4,
		VertexType.Float2 => 8,
		VertexType.Float3 => 12,
		VertexType.Float4 => 16,
		_ => 4,
	};

	public static WdrVertexLayout From( ReadOnlySpan<byte> sys, int decl, int stride )
	{
		var layout = new WdrVertexLayout { Stride = stride };
		if ( decl >= 0 && decl + 16 <= sys.Length )
		{
			uint usage = Bin.U32( sys, decl );
			int declStride = Bin.U16( sys, decl + 4 );
			ulong types = Bin.U64( sys, decl + 8 );
			int offset = 0;
			bool ok = declStride == stride || declStride == 0;
			for ( int channel = 0; channel < 16 && ok; channel++ )
			{
				if ( (usage & (1u << channel)) == 0 ) continue;
				var type = (VertexType)((types >> (channel * 4)) & 0xF);
				int size = Size( type );
				if ( size == 0 ) { ok = false; break; }
				switch ( channel )
				{
					case 0: layout.Position = offset; layout.PositionType = type; break;
					case 3: layout.Normal = offset; layout.NormalType = type; break;
					case 4: layout.Color = offset; if ( size != 4 ) ok = false; break;
					case 6: layout.TexCoord0 = offset; layout.TexCoord0Type = type; break;
					case 7: layout.TexCoord1 = offset; layout.TexCoord1Type = type; break;
					case 14: layout.Tangent = offset; layout.TangentType = type; break;
				}
				offset += size;
			}
			if ( ok && offset == stride && (usage & 1) != 0 ) { layout.FromDeclaration = true; return layout; }
		}

		// Fallback: the classic fixed layouts.
		layout.Position = 0; layout.PositionType = VertexType.Float3;
		layout.Normal = -1; layout.Color = -1; layout.TexCoord0 = -1; layout.TexCoord1 = -1; layout.Tangent = -1;
		if ( stride >= 36 ) { layout.Normal = 12; layout.NormalType = VertexType.Float3; layout.Color = 24; layout.TexCoord0 = 28; layout.TexCoord0Type = VertexType.Float2; }
		if ( stride >= 52 ) { layout.Tangent = 36; layout.TangentType = VertexType.Float4; }
		return layout;
	}

	public override string ToString() => $"{(FromDeclaration ? "decl" : "fixed")} stride {Stride}: pos@{Position}:{PositionType} nrm@{Normal}:{NormalType} col@{Color} uv0@{TexCoord0}:{TexCoord0Type} uv1@{TexCoord1} tan@{Tangent}:{TangentType}";
}
