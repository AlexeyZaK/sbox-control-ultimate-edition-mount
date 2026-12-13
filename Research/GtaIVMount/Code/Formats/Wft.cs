namespace Gta4.Formats;

/// <summary>
/// Fragment files (<c>.wft</c>, <c>gtaFragType</c>): breakable / physical props - lamp posts, bins, dumpsters, fences,
/// vehicles. The fragment wraps one main <c>rage::fragDrawable</c> plus one (undamaged) or two (undamaged + damaged)
/// drawables per breakable child. A fragDrawable has the same layout as a drawable, so once found it is read with
/// <see cref="WdrFile"/>. The fragment header itself is not decoded: drawables are located by their serialised
/// vtable value (published on the GTAMods wiki) or, failing that, by shape.
/// </summary>
public static class WftFile
{
	/// <summary>Serialised vtable pointer of rage::fragDrawable in files from the GTA IV resource compiler.</summary>
	public const uint FragDrawableVtable = 0x6A32DC;
	public const uint DrawableVtable = 0x695254;
	public const uint ShaderGroupVtable = 0x6B1644;

	public sealed class Result
	{
		public WdrFile Drawable;
		public int Found;          // drawables located in the file
		public int Merged;         // child drawables merged into the result
		public string How = "";
	}

	public static Result Parse( RscFile rsc )
	{
		var sys = rsc.System;
		var candidates = new List<int>();
		for ( int o = 0; o + 0x60 <= sys.Length; o += 16 )
		{
			uint v = Bin.U32( sys, o );
			if ( v == FragDrawableVtable || v == DrawableVtable ) candidates.Add( o );
		}
		string how = "vtable";
		if ( candidates.Count == 0 )
		{
			how = "shape";
			for ( int o = 0; o + 0x60 <= sys.Length; o += 16 )
			{
				if ( !LooksLikeDrawable( sys, o ) ) continue;
				candidates.Add( o );
			}
		}

		var result = new Result { How = how };
		var parsed = new List<WdrFile>();
		foreach ( var o in candidates )
		{
			try
			{
				var d = WdrFile.Parse( rsc, o );
				if ( d.Lods.Count == 0 && d.Shaders.Count == 0 ) continue;
				parsed.Add( d );
			}
			catch ( Exception ) { }
		}
		result.Found = parsed.Count;
		if ( parsed.Count == 0 ) throw new InvalidDataException( $"no drawable found in the fragment ({candidates.Count} candidates by {how})" );

		// The main drawable is serialised first. When it carries geometry it is the whole intact object; otherwise the
		// object is split over its children, whose drawables come in (undamaged, damaged) pairs - identical shapes are
		// merged only once.
		var main = parsed[0];
		if ( main.Shaders.Count == 0 ) AttachShaderGroup( rsc, main, parsed );
		if ( main.Lods.Any( l => l.Geometries.Count > 0 ) )
		{
			result.Drawable = main;
			return result;
		}

		var seen = new HashSet<string>();
		foreach ( var child in parsed.Skip( 1 ) )
		{
			if ( !child.Lods.Any( l => l.Geometries.Count > 0 ) ) continue;
			var signature = string.Join( ";", child.Lods.Select( l => $"{l.Level}:{string.Join( ",", l.Geometries.Select( g => $"{g.VertexCount}/{g.Indices?.Length ?? 0}/{g.ShaderIndex}" ) )}" ) );
			if ( !seen.Add( signature ) ) continue;
			main.Absorb( child );
			result.Merged++;
		}
		if ( !main.Lods.Any( l => l.Geometries.Count > 0 ) ) throw new InvalidDataException( $"fragment has {parsed.Count} drawables but none with geometry" );
		result.Drawable = main;
		return result;
	}

	/// <summary>
	/// A fragment's drawables often carry no shader group of their own - the fragment type owns one. Take it from any
	/// drawable that has one, else find a grmShaderGroup by its vtable.
	/// </summary>
	static void AttachShaderGroup( RscFile rsc, WdrFile main, List<WdrFile> parsed )
	{
		var donor = parsed.FirstOrDefault( d => d.Shaders.Count > 0 );
		if ( donor is not null )
		{
			main.Shaders.AddRange( donor.Shaders );
			return;
		}
		var sys = rsc.System;
		for ( int o = 0; o + 0x50 <= sys.Length; o += 16 )
		{
			if ( Bin.U32( sys, o ) != ShaderGroupVtable ) continue;
			try
			{
				main.ReadShaderGroup( o );
				if ( main.Shaders.Count > 0 ) return;
			}
			catch ( Exception ) { main.Shaders.Clear(); }
		}
	}

	/// <summary>A drawable-shaped object: shader group and LOD 0 pointers into the system segment, a sane LOD distance.</summary>
	static bool LooksLikeDrawable( byte[] sys, int o )
	{
		uint shaderGroup = Bin.U32( sys, o + 0x08 );
		uint lod0 = Bin.U32( sys, o + 0x40 );
		if ( (shaderGroup >> 28) != 5 || (lod0 >> 28) != 5 ) return false;
		if ( (int)(shaderGroup & 0x0FFFFFFF) >= sys.Length || (int)(lod0 & 0x0FFFFFFF) >= sys.Length ) return false;
		float dist = Bin.F32( sys, o + 0x50 );
		if ( !(dist > 0.01f && dist < 1e6f) ) return false;
		// the shader group's shader collection must have a small count
		int sg = (int)(shaderGroup & 0x0FFFFFFF);
		if ( sg + 0x10 > sys.Length ) return false;
		int shaderCount = Bin.U16( sys, sg + 0x0C );
		return shaderCount > 0 && shaderCount <= 128;
	}
}
