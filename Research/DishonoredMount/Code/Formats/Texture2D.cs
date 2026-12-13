namespace Dishonored.Formats;

/// <summary>Header of an FUntypedBulkData blob: where the bytes are and how they are stored.</summary>
public sealed class BulkData
{
	public const uint StoreInSeparateFile = 0x01, CompressedZlib = 0x02, CompressedLzo = 0x10, Unused = 0x20, StoreOnlyPayload = 0x40, CompressedLzx = 0x80;

	public uint Flags;
	public int ElementCount;      // uncompressed size in bytes (element size 1 for textures)
	public int SizeOnDisk;
	public long OffsetInFile;     // absolute offset in the (uncompressed) package or the texture cache file
	public int InlineOffset = -1; // offset of the payload inside the object's bytes when stored inline

	public bool IsExternal => (Flags & StoreInSeparateFile) != 0;
	public bool IsUnused => (Flags & Unused) != 0 || ElementCount <= 0;
	public bool IsCompressed => (Flags & (CompressedZlib | CompressedLzo | CompressedLzx)) != 0;
	public uint CompressionFlags => ((Flags & CompressedZlib) != 0 ? UnrealPackage.CompressionZlib : 0u) | ((Flags & CompressedLzo) != 0 ? UnrealPackage.CompressionLzo : 0u) | ((Flags & CompressedLzx) != 0 ? UnrealPackage.CompressionLzx : 0u);

	/// <summary>Length of the inline payload (0 when the bytes live elsewhere).</summary>
	public int InlineLength;

	/// <summary>Data stored elsewhere in the same package (BULKDATA_SeparateData / StoreOnlyPayload, 0x40).</summary>
	public bool IsSeparateInPackage => !IsExternal && (Flags & StoreOnlyPayload) != 0;

	/// <summary>
	/// Parse the 16-byte header at <paramref name="p"/>; advances past any inline payload. Mirrors FByteBulkData::Serialize:
	/// nothing follows when the block is unused/empty, in a separate file (0x01) or elsewhere in this file (0x40);
	/// otherwise the payload is inline and its length is the element count (uncompressed) or the compressed chunk
	/// (header + blocks) - SizeOnDisk is only a hint, some cookers leave it at -1 for inline data.
	/// </summary>
	public static BulkData Read( byte[] d, ref int p )
	{
		var b = new BulkData { Flags = Bin.U32( d, p ), ElementCount = Bin.I32( d, p + 4 ), SizeOnDisk = Bin.I32( d, p + 8 ), OffsetInFile = Bin.U32( d, p + 12 ) };
		p += 16;
		if ( b.IsUnused || b.IsExternal || b.IsSeparateInPackage ) return b;
		int length;
		if ( b.IsCompressed )
		{
			length = -1;
			if ( p + 16 <= d.Length && Bin.U32( d, p ) == UnrealPackage.Tag )
			{
				int blockSize = Bin.I32( d, p + 4 ), compressed = Bin.I32( d, p + 8 ), uncompressed = Bin.I32( d, p + 12 );
				if ( blockSize > 0 && compressed >= 0 && uncompressed >= 0 )
				{
					long blocks = ((long)uncompressed + blockSize - 1) / blockSize;
					long total = 16 + blocks * 8 + compressed;
					if ( total <= int.MaxValue ) length = (int)total;
				}
			}
			if ( length < 0 ) length = Math.Max( 0, b.SizeOnDisk );
		}
		else length = b.ElementCount;
		b.InlineOffset = p;
		b.InlineLength = length;
		if ( b.SizeOnDisk <= 0 ) b.SizeOnDisk = length;
		p += length;
		return b;
	}

	/// <summary>Inflate a payload read from wherever the header says it lives.</summary>
	public byte[] Unpack( ReadOnlySpan<byte> payload, string debugName )
	{
		if ( !IsCompressed ) return payload.Length == ElementCount || ElementCount <= 0 ? payload.ToArray() : payload[..Math.Min( payload.Length, ElementCount )].ToArray();
		return UnrealPackage.InflateChunk( payload, CompressionFlags, ElementCount, debugName );
	}
}

public sealed class TextureMip
{
	public int Width, Height;
	public BulkData Data;
}

/// <summary>UTexture2D: size, pixel format and the mip chain's bulk data headers (payloads inline, or in a .tfc).</summary>
public sealed class Texture2D
{
	public string Name = "";
	public int SizeX, SizeY;
	public string Format = "";              // EPixelFormat name, e.g. PF_DXT1
	public string Compression = "";         // TextureCompressionSettings name, e.g. TC_Normalmap
	public string TextureFileCache;         // .tfc stem when mips live outside the package
	public bool SRGB = true;
	public List<TextureMip> Mips = new();
	public int FirstResourceMip;            // count of leading mips that are stripped (cooked out)

	public bool IsNormalMap => Compression.Contains( "Normal", StringComparison.OrdinalIgnoreCase );

	public static Texture2D Parse( UnrealObject o )
	{
		var t = new Texture2D
		{
			Name = o.Export.ObjectName,
			SizeX = o.Int( "SizeX" ), SizeY = o.Int( "SizeY" ),
			Format = o.EnumValue( "Format" ) ?? "",
			Compression = o.EnumValue( "CompressionSettings" ) ?? "",
			TextureFileCache = o.NameValue( "TextureFileCacheName" ),
			SRGB = o.Bool( "SRGB", true ),
			FirstResourceMip = o.Int( "FirstResourceMemMip" ),
		};
		if ( t.TextureFileCache == "None" ) t.TextureFileCache = null;

		// UTexture2D native data (v801): SourceArt bulk header (16) → Mips count → mips (bulk header [+ inline payload],
		// SizeX, SizeY) → TextureFileCacheGuid → cached PVRTC mips count. Rather than trusting the prefix, look for a
		// count followed by a chain that halves down from the texture size; failing that, look for the first mip by its
		// bulk header alone (an element count equal to the top level's byte size is a strong signature).
		var d = o.Data;
		int found = -1;
		for ( int start = o.NativeOffset; start + 4 <= d.Length && start <= o.NativeOffset + 96; start += 1 )
		{
			int count = Bin.I32( d, start );
			if ( count <= 0 || count > 20 ) continue;
			var mips = TryParseMips( d, start + 4, count, t.SizeX, t.SizeY, t.Format );
			if ( mips is null || mips.Count == 0 ) continue;
			t.Mips = mips;
			found = start;
			break;
		}
		if ( found < 0 && t.SizeX > 0 )
		{
			int topBytes = LevelSize( t.Format, t.SizeX, t.SizeY );
			for ( int start = o.NativeOffset; start + 24 <= d.Length && start <= o.NativeOffset + 128 && found < 0; start += 1 )
			{
				int elements = Bin.I32( d, start + 4 );
				if ( elements <= 0 || (Bin.U32( d, start ) & ~0xFFu) != 0 ) continue;
				bool signature = false;
				for ( int k = 0; k <= 6 && !signature; k++ ) signature = elements == LevelSize( t.Format, Math.Max( 1, t.SizeX >> k ), Math.Max( 1, t.SizeY >> k ) );
				if ( !signature ) continue;
				var mips = TryParseMips( d, start, 20, t.SizeX, t.SizeY, t.Format, stopAtEnd: true );
				if ( mips is null || mips.Count == 0 ) continue;
				t.Mips = mips;
				found = start - 4;
			}
		}
		if ( found < 0 )
		{
			int n = Math.Min( 80, d.Length - o.NativeOffset );
			var head = n > 0 ? Convert.ToHexString( d, o.NativeOffset, n ) : "";
			int tailN = Math.Min( 40, d.Length );
			var tail = tailN > 0 ? Convert.ToHexString( d, d.Length - tailN, tailN ) : "";
			throw new InvalidDataException( $"{o.Package.Name}:{t.Name}: mip table not found ({t.SizeX}x{t.SizeY} {t.Format}, native data {d.Length - o.NativeOffset} bytes, layout {o.Layout}, props [{string.Join( ",", o.Properties.Select( pr => pr.Name ) )}]; head {head}; tail {tail})" );
		}
		return t;
	}

	/// <summary>
	/// Parse up to <paramref name="count"/> mips at <paramref name="p"/>. The first level may be a few steps below the
	/// texture size (cooked-out tops); every later level must halve. With <paramref name="stopAtEnd"/> the chain ends
	/// quietly at the first entry that does not continue it (used when the count is not known).
	/// </summary>
	static List<TextureMip> TryParseMips( byte[] d, int p, int count, int sizeX, int sizeY, string format, bool stopAtEnd = false )
	{
		var list = new List<TextureMip>();
		int w = 0, h = 0;
		for ( int i = 0; i < count; i++ )
		{
			int entry = p;
			if ( p + 24 > d.Length ) return stopAtEnd && list.Count > 0 ? list : null;
			var bulk = BulkData.Read( d, ref p );
			bool bad = bulk.ElementCount < 0 || bulk.SizeOnDisk < -1 || (bulk.Flags & ~0x1FFu) != 0;
			if ( !bad && bulk.InlineOffset >= 0 && bulk.InlineOffset + bulk.InlineLength > d.Length ) bad = true;
			if ( !bad && p + 8 > d.Length ) bad = true;
			int mw = 0, mh = 0;
			if ( !bad ) { mw = Bin.I32( d, p ); mh = Bin.I32( d, p + 4 ); p += 8; }
			if ( !bad && (mw <= 0 || mh <= 0 || mw > 16384 || mh > 16384) ) bad = true;
			if ( !bad && i == 0 && sizeX > 0 )
			{
				bool ok = false;
				for ( int k = 0; k <= 6 && !ok; k++ ) ok = mw == Math.Max( 1, sizeX >> k ) && mh == Math.Max( 1, sizeY >> k );
				if ( !ok ) bad = true;
			}
			if ( !bad && i > 0 && (mw != Math.Max( 1, w / 2 ) || mh != Math.Max( 1, h / 2 )) ) bad = true;
			if ( !bad && bulk.ElementCount > 0 && !bulk.IsCompressed )
			{
				int expect = LevelSize( format, mw, mh );
				if ( expect > 0 && (bulk.ElementCount > expect * 2 || (long)bulk.ElementCount * 8 < expect) ) bad = true;
			}
			if ( bad ) { p = entry; return stopAtEnd && list.Count > 0 ? list : null; }
			w = mw; h = mh;
			list.Add( new TextureMip { Width = mw, Height = mh, Data = bulk } );
			if ( stopAtEnd && mw == 1 && mh == 1 ) break;
		}
		return list;
	}

	/// <summary>Bytes per block-row unit for the format: (block width, block height, bytes per block).</summary>
	public static (int BW, int BH, int Bytes) BlockInfo( string format ) => format switch
	{
		"PF_DXT1" => (4, 4, 8),
		"PF_DXT3" or "PF_DXT5" or "PF_BC5" or "PF_BC7" => (4, 4, 16),
		"PF_BC4" => (4, 4, 8),
		"PF_A8R8G8B8" => (1, 1, 4),
		"PF_G8" or "PF_A8" => (1, 1, 1),
		"PF_V8U8" or "PF_G16" => (1, 1, 2),
		_ => (0, 0, 0),
	};

	public static int LevelSize( string format, int w, int h )
	{
		var (bw, bh, bytes) = BlockInfo( format );
		if ( bytes == 0 ) return 0;
		return Math.Max( 1, (w + bw - 1) / bw ) * Math.Max( 1, (h + bh - 1) / bh ) * bytes;
	}
}
