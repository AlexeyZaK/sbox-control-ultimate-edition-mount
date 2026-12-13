using Dishonored.Formats;

namespace Dishonored.Resource;

/// <summary>
/// UTexture2D → engine texture. Mips live inline in the package or in a texture file cache (<c>*.tfc</c>) next to the
/// packages; either way each mip is a bulk-data blob, possibly chunk-compressed. Textures are not mount resources of
/// their own - materials ask for them by object reference and the result is cached per (package, export).
/// </summary>
internal static class DishonoredTextures
{
	/// <summary>Create the engine texture; throws with a reason when the data cannot be used.</summary>
	public static Texture Create( DishonoredMount host, UnrealPackage pkg, UExport export, out Texture2D info )
	{
		var o = UnrealObject.Load( pkg, export );
		var tex = info = Texture2D.Parse( o );
		var debug = $"{pkg.Name}:{tex.Name}";

		var format = info.Format switch
		{
			"PF_DXT1" => ImageFormat.DXT1,
			"PF_DXT3" => ImageFormat.DXT3,
			"PF_DXT5" => ImageFormat.DXT5,
			"PF_BC5" => ImageFormat.ATI2N,
			"PF_BC4" => ImageFormat.ATI1N,
			"PF_A8R8G8B8" => ImageFormat.BGRA8888,
			"PF_G8" => ImageFormat.I8,
			"PF_A8" => ImageFormat.A8,
			_ => ImageFormat.None,
		};
		if ( format == ImageFormat.None ) throw new InvalidDataException( $"{debug}: unsupported pixel format {info.Format}" );

		// Usable mips: those with data we can reach (skip unused / cooked-out levels at the top).
		var usable = new List<(TextureMip Mip, byte[] Pixels)>();
		Exception firstError = null;
		foreach ( var mip in info.Mips )
		{
			if ( mip.Data.IsUnused ) continue;
			try
			{
				var pixels = ReadMip( host, pkg, o, info, mip, debug );
				int need = Texture2D.LevelSize( info.Format, mip.Width, mip.Height );
				if ( pixels.Length < need ) throw new InvalidDataException( $"mip {mip.Width}x{mip.Height}: {pixels.Length} bytes, need {need}" );
				usable.Add( (mip, pixels) );
			}
			catch ( Exception e )
			{
				firstError ??= e;
				if ( usable.Count > 0 ) break;  // the chain must stay contiguous from the top
			}
		}
		if ( usable.Count == 0 ) throw new InvalidDataException( $"{debug}: no readable mips ({info.Mips.Count} in the chain, cache {info.TextureFileCache ?? "inline"}): {firstError?.Message}" );

		// Smallest first, as the engine expects.
		int total = usable.Sum( u => Texture2D.LevelSize( tex.Format, u.Mip.Width, u.Mip.Height ) );
		var data = new byte[total];
		int write = 0;
		for ( int i = usable.Count - 1; i >= 0; i-- )
		{
			int size = Texture2D.LevelSize( info.Format, usable[i].Mip.Width, usable[i].Mip.Height );
			Buffer.BlockCopy( usable[i].Pixels, 0, data, write, size );
			write += size;
		}
		var top = usable[0].Mip;
		var builder = Texture.Create( top.Width, top.Height, format ).WithStaticUsage().WithData( data );
		if ( usable.Count > 1 ) builder = builder.WithMips( usable.Count );
		return builder.Finish();
	}

	static byte[] ReadMip( DishonoredMount host, UnrealPackage pkg, UnrealObject o, Texture2D info, TextureMip mip, string debug )
	{
		var bulk = mip.Data;
		if ( bulk.IsExternal )
		{
			if ( string.IsNullOrEmpty( info.TextureFileCache ) ) throw new InvalidDataException( "mip is external but the texture names no file cache" );
			var payload = host.ReadTextureCache( info.TextureFileCache, bulk.OffsetInFile, bulk.SizeOnDisk );
			if ( payload is null ) throw new FileNotFoundException( $"texture cache {info.TextureFileCache}.tfc not found" );
			return bulk.Unpack( payload, $"{debug} ({info.TextureFileCache}.tfc)" );
		}
		if ( bulk.InlineOffset >= 0 && bulk.InlineLength > 0 ) return bulk.Unpack( o.Data.AsSpan( bulk.InlineOffset, Math.Min( bulk.InlineLength, o.Data.Length - bulk.InlineOffset ) ), debug );
		// Not inline and not external: data stored elsewhere in the package at the absolute offset.
		if ( bulk.OffsetInFile > 0 && bulk.SizeOnDisk > 0 ) return bulk.Unpack( pkg.Read( bulk.OffsetInFile, bulk.SizeOnDisk ), debug );
		throw new InvalidDataException( "mip has no payload" );
	}
}

public static class DishonoredMountTextures
{
	/// <summary>Resolve and convert a texture by object reference; null when it cannot be loaded (logged once per texture).</summary>
	internal static Texture LoadTexture( this DishonoredMount host, UnrealPackage pkg, int objectIndex, out Texture2D info )
	{
		info = null;
		var (owner, export) = MaterialInfo.Locate( pkg, objectIndex, host.ResolvePackage );
		if ( export is null )
		{
			host.NoteMissing( $"texture {pkg.FullName( objectIndex )} (package {pkg.ImportPackage( objectIndex ) ?? pkg.Name} not found)" );
			return null;
		}
		var key = $"{owner.Name}|{export.Index}";
		lock ( host.TextureCache )
		{
			if ( host.TextureCache.TryGetValue( key, out var hit ) ) { info = hit.Info; return hit.Texture; }
		}
		Texture tex = null;
		try { tex = DishonoredTextures.Create( host, owner, export, out info ); }
		catch ( Exception e ) { host.NoteMissing( e.Message ); }
		lock ( host.TextureCache ) host.TextureCache[key] = (tex, info);
		return tex;
	}

	/// <summary>Is this texture a normal map, by its compression setting (null when the texture cannot be read).</summary>
	internal static bool? IsNormalMap( this DishonoredMount host, UnrealPackage pkg, int objectIndex )
	{
		var (owner, export) = MaterialInfo.Locate( pkg, objectIndex, host.ResolvePackage );
		if ( export is null ) return null;
		var key = $"{owner.Name}|{export.Index}";
		lock ( host.TextureCache ) if ( host.TextureCache.TryGetValue( key, out var hit ) && hit.Info is not null ) return hit.Info.IsNormalMap;
		try
		{
			var o = UnrealObject.Load( owner, export );
			var cs = o.EnumValue( "CompressionSettings" );
			if ( cs is null ) return null;
			return cs.Contains( "Normal", StringComparison.OrdinalIgnoreCase );
		}
		catch ( Exception ) { return null; }
	}
}
