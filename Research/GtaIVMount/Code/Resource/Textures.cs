using Gta4.Formats;

namespace Gta4.Resource;

/// <summary>
/// Texture dictionaries → engine textures. GTA IV textures live in <c>.wtd</c> dictionaries (and embedded in
/// drawables), not in files of their own, so they are not registered as mount resources: materials ask the mount for
/// a texture by name, and whole dictionaries are converted and cached the first time one of their textures is needed.
/// </summary>
internal static class Gta4Textures
{
	public static Texture Create( WtdFile wtd, WtdTexture t, string debugName )
	{
		var format = t.Format switch
		{
			WtdFormat.DXT1 => ImageFormat.DXT1,
			WtdFormat.DXT3 => ImageFormat.DXT3,
			WtdFormat.DXT5 => ImageFormat.DXT5,
			WtdFormat.A8R8G8B8 or WtdFormat.X8R8G8B8 => ImageFormat.BGRA8888,
			WtdFormat.L8 => ImageFormat.I8,
			WtdFormat.A8 => ImageFormat.A8,
			_ => ImageFormat.None,
		};
		if ( format == ImageFormat.None ) throw new InvalidDataException( $"{debugName}: unsupported texture format {t.Format} (0x{(uint)t.Format:X})" );

		var largestFirst = wtd.Pixels( t, out int levels );
		if ( largestFirst is null || levels == 0 ) throw new InvalidDataException( $"{debugName}: no pixel data" );

		// Smallest mip first, as the engine wants it.
		var data = new byte[largestFirst.Length];
		int write = 0;
		int[] sizes = new int[levels];
		for ( int l = 0; l < levels; l++ ) sizes[l] = t.LevelSize( l );
		int[] offsets = new int[levels];
		for ( int l = 1; l < levels; l++ ) offsets[l] = offsets[l - 1] + sizes[l - 1];
		for ( int l = levels - 1; l >= 0; l-- )
		{
			Buffer.BlockCopy( largestFirst, offsets[l], data, write, sizes[l] );
			write += sizes[l];
		}

		var builder = Texture.Create( t.Width, t.Height, format ).WithStaticUsage().WithData( data );
		if ( levels > 1 ) builder = builder.WithMips( levels );
		return builder.Finish();
	}
}

public static class Gta4MountTextures
{
	/// <summary>
	/// A texture for a shader parameter: the drawable's own dictionary first, then the model's IDE dictionary chain,
	/// then any dictionary in the game that has a texture of that name. Null when nothing matches.
	/// </summary>
	internal static Texture LoadTexture( this Gta4Mount host, string modelName, WdrFile drawable, string textureName )
	{
		if ( string.IsNullOrEmpty( textureName ) ) return null;
		var key = WtdFile.Key( textureName );

		if ( drawable?.EmbeddedTextures is { } embedded )
		{
			var t = embedded.Textures.FirstOrDefault( x => WtdFile.Key( x.Name ) == key );
			if ( t is not null )
			{
				var cacheKey = $"{modelName}|embedded|{key}";
				lock ( host.TextureCache ) if ( host.TextureCache.TryGetValue( cacheKey, out var hit ) ) return hit;
				Texture tex = null;
				try { tex = Gta4Textures.Create( embedded, t, $"{modelName}:{t.Name}" ); }
				catch ( Exception e ) { Gta4Mount.Log.Warning( e.Message ); }
				lock ( host.TextureCache ) host.TextureCache[cacheKey] = tex;
				if ( tex is not null ) return tex;
			}
		}

		foreach ( var wtd in host.TextureDictionariesFor( modelName ) )
		{
			var tex = FromDictionary( host, wtd, key );
			if ( tex is not null ) return tex;
		}

		if ( Settings.TextureSearch != 0 )
		{
			var wtd = host.TextureDictionaryContaining( textureName );
			if ( wtd is not null ) return FromDictionary( host, wtd, key );
		}
		return null;
	}

	static readonly HashSet<string> _loadedDictionaries = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Convert the whole dictionary on first touch; every texture in it becomes a cache entry.</summary>
	static Texture FromDictionary( Gta4Mount host, GameFile wtdFile, string key )
	{
		var cacheKey = $"{wtdFile.Path}|{key}";
		lock ( host.TextureCache )
		{
			if ( host.TextureCache.TryGetValue( cacheKey, out var hit ) ) return hit;
			if ( _loadedDictionaries.Contains( wtdFile.Path ) ) return null;
		}

		var created = new Dictionary<string, Texture>( StringComparer.OrdinalIgnoreCase );
		try
		{
			var rsc = RscFile.Parse( host.ReadFile( wtdFile ) );
			var wtd = WtdFile.Parse( rsc );
			foreach ( var t in wtd.Textures )
			{
				var k = WtdFile.Key( t.Name );
				if ( created.ContainsKey( k ) ) continue;
				try { created[k] = Gta4Textures.Create( wtd, t, $"{wtdFile.Path}:{t.Name}" ); }
				catch ( Exception e ) { Gta4Mount.Log.Trace( e.Message ); created[k] = null; }
			}
		}
		catch ( Exception e ) { Gta4Mount.Log.Warning( $"{wtdFile.Path}: {e.Message}" ); }

		lock ( host.TextureCache )
		{
			_loadedDictionaries.Add( wtdFile.Path );
			foreach ( var (k, tex) in created ) host.TextureCache[$"{wtdFile.Path}|{k}"] = tex;
			return host.TextureCache.TryGetValue( cacheKey, out var found ) ? found : null;
		}
	}

	internal static void ClearTextureState()
	{
		lock ( _loadedDictionaries ) _loadedDictionaries.Clear();
	}
}
