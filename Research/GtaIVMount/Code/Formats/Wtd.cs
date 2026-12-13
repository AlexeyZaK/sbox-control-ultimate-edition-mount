namespace Gta4.Formats;

/// <summary>Pixel formats GTA IV ships on PC (D3DFORMAT codes).</summary>
public enum WtdFormat : uint
{
	Unknown = 0,
	DXT1 = 0x31545844,
	DXT3 = 0x33545844,
	DXT5 = 0x35545844,
	A8R8G8B8 = 21,
	X8R8G8B8 = 22,
	R5G6B5 = 23,
	A1R5G5B5 = 25,
	A4R4G4B4 = 26,
	A8 = 28,
	L8 = 50,
	A8L8 = 51,
}

/// <summary>One texture of a dictionary: header fields plus where its mip chain starts in the graphics segment.</summary>
public sealed class WtdTexture
{
	public string Name = "";
	public int Width, Height, Depth = 1;
	public WtdFormat Format;
	public int Stride;
	public int Type;       // 1 cube, 3 volume, otherwise 2D
	public int Levels;
	public int DataOffset; // graphics segment

	public bool IsCube => Type == 1;
	public bool IsVolume => Type == 3;

	public bool IsBlockCompressed => Format is WtdFormat.DXT1 or WtdFormat.DXT3 or WtdFormat.DXT5;

	public int BytesPerPixel => Format switch
	{
		WtdFormat.A8R8G8B8 or WtdFormat.X8R8G8B8 => 4,
		WtdFormat.R5G6B5 or WtdFormat.A1R5G5B5 or WtdFormat.A4R4G4B4 or WtdFormat.A8L8 => 2,
		WtdFormat.A8 or WtdFormat.L8 => 1,
		_ => 0,
	};

	public int LevelSize( int level )
	{
		int w = Math.Max( 1, Width >> level ), h = Math.Max( 1, Height >> level );
		if ( IsBlockCompressed )
		{
			int blocks = ((w + 3) / 4) * ((h + 3) / 4);
			return blocks * (Format == WtdFormat.DXT1 ? 8 : 16);
		}
		return w * h * BytesPerPixel;
	}

	public override string ToString() => $"{Name} {Width}x{Height} {Format} mips={Levels}";
}

/// <summary>
/// A texture dictionary (<c>.wtd</c>): <c>pgDictionary&lt;grcTexturePC&gt;</c>. The dictionary header holds a name-hash
/// list and a pointer list; each texture object carries its name, size, D3D format, mip count and a graphics-segment
/// pointer to the top mip, with the smaller mips following contiguously.
/// </summary>
public sealed class WtdFile
{
	public RscFile Resource { get; private set; }
	public List<WtdTexture> Textures { get; } = new();
	public List<uint> Hashes { get; } = new();

	public static WtdFile Parse( RscFile rsc ) => ParseAt( rsc, 0 );

	/// <summary>Parse the dictionary object at <paramref name="root"/> in the system segment (0 for a .wtd; a drawable's embedded dictionary otherwise).</summary>
	public static WtdFile ParseAt( RscFile rsc, int root )
	{
		var wtd = new WtdFile { Resource = rsc };
		var sys = rsc.System;
		if ( sys.Length < root + 0x20 ) throw new InvalidDataException( "texture dictionary system segment too small" );

		var (hashAt, hashCount) = rsc.SimpleCollection( root + 0x10 );
		for ( int i = 0; i < hashCount; i++ ) wtd.Hashes.Add( Bin.U32( sys, hashAt + i * 4 ) );

		foreach ( var at in rsc.PointerCollection( root + 0x18 ) )
		{
			if ( at < 0 ) continue;
			var t = new WtdTexture
			{
				Depth = sys[at + 0x09],
				Name = rsc.String( at + 0x14 ) ?? "",
				Width = Bin.U16( sys, at + 0x1C ),
				Height = Bin.U16( sys, at + 0x1E ),
				Format = (WtdFormat)Bin.U32( sys, at + 0x20 ),
				Stride = Bin.U16( sys, at + 0x24 ),
				Type = sys[at + 0x26],
				Levels = sys[at + 0x27],
				DataOffset = rsc.Gpu( at + 0x48 ),
			};
			if ( t.Levels <= 0 ) t.Levels = 1;
			wtd.Textures.Add( t );
		}
		return wtd;
	}

	/// <summary>Texture name without folder or extension, lower case - how shaders refer to them.</summary>
	public static string Key( string name )
	{
		var n = name.Replace( '\\', '/' );
		int slash = n.LastIndexOf( '/' );
		if ( slash >= 0 ) n = n[(slash + 1)..];
		int dot = n.LastIndexOf( '.' );
		if ( dot > 0 ) n = n[..dot];
		return n.ToLowerInvariant();
	}

	/// <summary>Mip chain bytes, largest first; null when the graphics segment does not hold them.</summary>
	public byte[] Pixels( WtdTexture t, out int levels )
	{
		levels = 0;
		if ( t.DataOffset < 0 || t.IsCube || t.IsVolume || (t.BytesPerPixel == 0 && !t.IsBlockCompressed) ) return null;
		int total = 0;
		for ( int l = 0; l < t.Levels; l++ )
		{
			int size = t.LevelSize( l );
			if ( t.DataOffset + total + size > Resource.Graphics.Length ) break;
			total += size;
			levels++;
		}
		if ( levels == 0 ) return null;
		return Resource.Graphics.AsSpan( t.DataOffset, total ).ToArray();
	}
}
