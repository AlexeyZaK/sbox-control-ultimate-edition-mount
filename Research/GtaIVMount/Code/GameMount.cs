using System.Diagnostics;
using Gta4.Formats;
using Gta4.Resource;

namespace Gta4;

/// <summary>A file the mount knows about: inside an IMG archive, or loose on disk.</summary>
public sealed class GameFile
{
	public string Root = "";        // game root this file belongs to (relative to the install, "" for the main game)
	public string Path = "";        // unique mount-relative path, e.g. "gtaiv/pc/data/maps/manhat/manhat01/bm_foo.wdr"
	public string Name = "";        // file name, e.g. "bm_foo.wdr"
	public ImgEntry Img;            // when inside an archive
	public string LoosePath;        // when loose (install-relative)
	public int Size => Img?.Size ?? 0;
	public string Stem => System.IO.Path.GetFileNameWithoutExtension( Name );
	public string Extension => System.IO.Path.GetExtension( Name ).ToLowerInvariant();
	public override string ToString() => Path;
}

/// <summary>
/// Mounts Grand Theft Auto IV (RAGE, 2008) from its Steam install: reads the IMG archives in place - decrypting their
/// directories with the key found in the player's own executable - and exposes drawables as models and placement
/// files as scenes. Nothing is extracted to disk and no game data is bundled.
/// </summary>
public sealed class Gta4Mount : BaseGameMount
{
	public const long AppId = 12210;      // Grand Theft Auto IV: The Complete Edition (also the classic GTA IV id)
	public const long EflcAppId = 12220;  // Episodes from Liberty City, when installed as its own app

	public override string Ident => "gta4";
	public override string Title => "Grand Theft Auto IV";
	public override long? SteamAppId => AppId;

	internal static readonly Sandbox.Diagnostics.Logger Log = new( "GTAIV" );

	internal IInstallFolder FileSystem { get; private set; }
	internal ArchiveKey Key { get; private set; }

	readonly List<ImgArchive> _archives = new();
	readonly Dictionary<string, Stream> _streams = new( StringComparer.OrdinalIgnoreCase );
	readonly object _streamLock = new();

	readonly Dictionary<string, GameFile> _files = new( StringComparer.OrdinalIgnoreCase );           // by mount path
	readonly Dictionary<string, GameFile> _drawables = new( StringComparer.OrdinalIgnoreCase );       // model name → .wdr
	readonly Dictionary<string, GameFile> _textureDicts = new( StringComparer.OrdinalIgnoreCase );    // txd name → .wtd
	readonly List<GameFile> _drawableDicts = new();                                                   // .wdd
	readonly List<GameFile> _fragments = new();                                                       // .wft shadowed by a .wdr of the same name
	readonly List<GameFile> _placements = new();                                                      // .wpl
	readonly Dictionary<string, IdeObject> _definitions = new( StringComparer.OrdinalIgnoreCase );   // model name → ide
	readonly Dictionary<string, string> _txdParent = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<uint, string> _names = new();                                                 // Jenkins hash → model name
	Dictionary<uint, (GameFile File, int Offset)> _wddIndex;                                          // model hash → dictionary entry
	Dictionary<string, GameFile> _textureIndex;                                                       // texture name → wtd holding it
	readonly object _indexLock = new();

	internal readonly Dictionary<string, Material> MaterialCache = new( StringComparer.OrdinalIgnoreCase );
	internal readonly Dictionary<string, Texture> TextureCache = new( StringComparer.OrdinalIgnoreCase );

	public int FileCount => _files.Count;

	protected override void Initialize( InitializeContext context )
	{
		FileSystem = null;

#if PRECOMPILED
		// A manual path always wins: it covers installs Steam does not report (other library drives, Family Sharing,
		// non-Steam copies) and lets you point at a specific game root.
		FileSystem = LocalInstallFolder.FromOverride( m => Log.Info( m ) );
#endif
		if ( FileSystem is null )
		{
			foreach ( var app in new[] { AppId, EflcAppId } )
			{
				if ( !context.IsAppInstalled( app ) ) continue;
				var fs = context.GetFileSystem( app );
				if ( fs is null ) { Log.Warning( $"Steam reports AppId {app} installed but the engine returned no filesystem for it" ); continue; }
				FileSystem = new SboxInstallFolder( fs );
				break;
			}
		}
		if ( FileSystem is null )
		{
			Log.Info( "GTA IV not found via Steam. Put the game folder path (e.g. S:\\Grand Theft Auto IV) in <sbox>/mounts/GTAIV/install_path.txt or set SBOX_GTA4_PATH" );
			return;
		}

		List<string> imgs;
		try { imgs = FileSystem.FindFile( "", "*.img", true ).ToList(); }
		catch ( Exception e ) { Log.Warning( $"Scanning the install failed: {e.Message}" ); return; }
		IsInstalled = imgs.Count > 0;
		var exes = FindFiles( "*.exe" ).Where( p => p.EndsWith( "GTAIV.exe", StringComparison.OrdinalIgnoreCase ) || p.EndsWith( "EFLC.exe", StringComparison.OrdinalIgnoreCase ) ).ToList();
		Log.Info( IsInstalled
			? $"GTA IV found ({FileSystem.Description}): {imgs.Count} IMG archives, executables: {(exes.Count > 0 ? string.Join( ", ", exes ) : "none (the archive key cannot be read without GTAIV.exe)")}"
			: $"GTA IV folder found ({FileSystem.Description}) but it has no .img archives - is this the folder that contains GTAIV.exe, pc\\ and common\\ (or their parent)?" );
	}

	protected override Task Mount( MountContext context )
	{
		if ( FileSystem is null ) return Task.CompletedTask;
		Settings.Load();
		var watch = Stopwatch.StartNew();

		// 1. The archive key, from the player's own executable.
		foreach ( var exe in FindFiles( "*.exe" ).Where( p => p.EndsWith( "GTAIV.exe", StringComparison.OrdinalIgnoreCase ) || p.EndsWith( "EFLC.exe", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var bytes = FileSystem.ReadAllBytes( exe );
				Key = ArchiveKey.FromExecutable( bytes, exe );
				if ( Key is not null ) { Log.Info( $"Archive key verified from {Key.Source} ({watch.Elapsed.TotalSeconds:0.0}s)" ); break; }
				Log.Warning( $"{exe}: no archive key found in this build" );
			}
			catch ( Exception e ) { Log.Warning( $"{exe}: {e.Message}" ); }
		}
		if ( Key is null ) Log.Warning( "No archive key: encrypted archives will be skipped (is this a plain GTAIV.exe / EFLC.exe install?)" );

		// 2. Archives.
		int failedArchives = 0;
		foreach ( var imgPath in FindFiles( "*.img" ).OrderBy( p => p, StringComparer.OrdinalIgnoreCase ) )
		{
			try
			{
				using var stream = FileSystem.OpenRead( imgPath );
				var img = ImgArchive.Parse( imgPath, stream, Key );
				_archives.Add( img );
				string root = RootOf( imgPath );
				string folder = imgPath[..^4].Replace( '\\', '/' );
				foreach ( var e in img.Entries )
				{
					if ( string.IsNullOrEmpty( e.Name ) ) continue;
					Register( new GameFile { Root = root, Path = $"{folder}/{e.Name}", Name = e.Name, Img = e } );
				}
			}
			catch ( Exception e )
			{
				failedArchives++;
				if ( failedArchives <= 8 ) Log.Warning( $"{imgPath}: {e.Message}" );
			}
		}

		// 3. Loose files of interest (definitions are always loose; placements and resources occasionally).
		foreach ( var pattern in new[] { "*.ide", "*.wpl", "*.wdr", "*.wft", "*.wtd", "*.wdd" } )
		{
			foreach ( var p in FindFiles( pattern ) )
			{
				var path = p.Replace( '\\', '/' ).TrimStart( '/' );
				Register( new GameFile { Root = RootOf( path ), Path = path, Name = System.IO.Path.GetFileName( path ), LoosePath = path } );
			}
		}

		// 4. Definitions.
		int ideCount = 0;
		foreach ( var f in _files.Values.Where( f => f.Extension == ".ide" ).ToList() )
		{
			try
			{
				var ide = IdeFile.Parse( System.Text.Encoding.ASCII.GetString( ReadFile( f ) ) );
				foreach ( var o in ide.Objects ) { _definitions.TryAdd( o.Name, o ); _names.TryAdd( JenkinsHash.OfLower( o.Name ), o.Name ); }
				foreach ( var (child, parent) in ide.TxdParents ) _txdParent.TryAdd( child, parent );
				ideCount++;
			}
			catch ( Exception e ) { Log.Warning( $"{f.Path}: {e.Message}" ); }
		}

		// 5. Register resources. Drawable dictionaries are indexed now (system segments only) so every entry has a
		//    model path the scene loader can hand to Model.Load.
		int models = 0, scenes = 0;
		foreach ( var f in _drawables.Values )
		{
			context.Add( ResourceType.Model, f.Path, new WdrModelLoader( f, f.Stem ) );
			models++;
		}
		foreach ( var (hash, entry) in WddIndex() )
		{
			var name = NameOf( hash );
			if ( name is not null && _drawables.ContainsKey( name ) ) continue; // a loose .wdr wins
			var path = $"{entry.File.Path}/{(name ?? $"0x{hash:X8}")}.wdr";
			if ( _files.ContainsKey( path ) ) continue;
			var f = new GameFile { Root = entry.File.Root, Path = path, Name = System.IO.Path.GetFileName( path ), Img = entry.File.Img, LoosePath = entry.File.LoosePath };
			_files[path] = f;
			_dictModels[path] = (entry.File, hash, name);
			_wddPaths[hash] = path;
			context.Add( ResourceType.Model, path, new WdrModelLoader( f, name ?? f.Stem ) );
			models++;
		}

		var byRoot = _placements.GroupBy( p => p.Root, StringComparer.OrdinalIgnoreCase ).ToList();
		foreach ( var group in byRoot )
		{
			var list = group.OrderBy( p => p.Path, StringComparer.OrdinalIgnoreCase ).ToList();
			string rootName = string.IsNullOrEmpty( group.Key ) ? "gtaiv" : group.Key.Replace( '/', '_' ).ToLowerInvariant();
			context.Add( ResourceType.Scene, $"maps/{rootName}/liberty_city", new MapSceneLoader( list, $"Liberty City ({rootName})" ) );
			scenes++;
			// One scene per map area (the folder under data/maps: manhat, jersey, bronx, brook, nj_liberty, ...) rather
			// than per placement file - the game splits each area into dozens of streaming segments.
			foreach ( var area in list.GroupBy( p => AreaOf( p.Path ), StringComparer.OrdinalIgnoreCase ) )
			{
				var areaFiles = area.ToList();
				if ( areaFiles.Count == list.Count ) continue; // only one area: liberty_city already covers it
				context.Add( ResourceType.Scene, $"maps/{rootName}/{area.Key}", new MapSceneLoader( areaFiles, $"{area.Key} ({areaFiles.Count} files)" ) );
				scenes++;
			}
			if ( Settings.PerFileScenes != 0 )
			{
				foreach ( var p in list )
				{
					context.Add( ResourceType.Scene, $"maps/{rootName}/files/{AreaOf( p.Path )}/{p.Stem}", new MapSceneLoader( new List<GameFile> { p }, p.Stem ) );
					scenes++;
				}
			}
		}

		int wft = _drawables.Values.Count( f => f.Extension == ".wft" );
		Log.Info( $"GTA IV mounted in {watch.Elapsed.TotalSeconds:0.0}s: {_archives.Count} archives ({failedArchives} failed), {_files.Count} files, {models} models ({wft} fragments, {_dictModels.Count} dictionary entries), {_textureDicts.Count} texture dictionaries, {_placements.Count} placement files, {ideCount} definition files ({_definitions.Count} objects), {scenes} scenes" );
		LogInventory();
		IsMounted = true;

		// The texture-name index takes ~20 s of IO; build it off the main thread now so the first material that
		// misses a texture does not stall a frame on it.
		if ( Settings.TextureSearch != 0 ) _ = Task.Run( () => { try { TextureIndex(); } catch ( Exception e ) { Log.Warning( $"texture index: {e.Message}" ); } } );
		return Task.CompletedTask;
	}

	void Register( GameFile f )
	{
		if ( !_files.TryAdd( f.Path, f ) ) return;
		switch ( f.Extension )
		{
			case ".wdr":
				if ( _drawables.TryAdd( f.Stem, f ) ) _names.TryAdd( JenkinsHash.OfLower( f.Stem ), f.Stem );
				break;
			case ".wft":
				// A fragment with the same name as a drawable is the physics variant of it; the .wdr wins.
				if ( _drawables.TryAdd( f.Stem, f ) ) _names.TryAdd( JenkinsHash.OfLower( f.Stem ), f.Stem );
				else _fragments.Add( f );
				break;
			case ".wdd": _drawableDicts.Add( f ); break;
			case ".wtd": _textureDicts.TryAdd( f.Stem, f ); break;
			case ".wpl": _placements.Add( f ); break;
		}
	}

	/// <summary>The map area a placement file belongs to: the folder under <c>data/maps/</c>, else its parent folder.</summary>
	static string AreaOf( string path )
	{
		var p = path.Replace( '\\', '/' );
		int i = p.IndexOf( "/maps/", StringComparison.OrdinalIgnoreCase );
		if ( i >= 0 )
		{
			var rest = p[(i + 6)..];
			int slash = rest.IndexOf( '/' );
			if ( slash > 0 ) return rest[..slash].ToLowerInvariant();
		}
		var dir = System.IO.Path.GetFileName( System.IO.Path.GetDirectoryName( p ) ?? "" );
		return string.IsNullOrEmpty( dir ) ? "misc" : dir.ToLowerInvariant();
	}

	/// <summary>"" for the main game; the first folder for an episode living in its own tree (e.g. "TLAD", "TBoGT", "EFLC/TLAD").</summary>
	static string RootOf( string path )
	{
		var p = path.Replace( '\\', '/' ).TrimStart( '/' );
		int i = p.IndexOf( "/pc/", StringComparison.OrdinalIgnoreCase );
		if ( i < 0 ) i = p.IndexOf( "/common/", StringComparison.OrdinalIgnoreCase );
		if ( i < 0 ) return "";
		return p[..i];
	}

	IEnumerable<string> FindFiles( string pattern )
	{
		IEnumerable<string> found;
		try { found = FileSystem.FindFile( "", pattern, true ).ToList(); }
		catch ( Exception e ) { Log.Warning( $"Listing {pattern} failed: {e.Message}" ); yield break; }
		foreach ( var f in found ) yield return f.Replace( '\\', '/' ).TrimStart( '/' );
	}

	void LogInventory()
	{
		try
		{
			var byExt = _files.Values.GroupBy( f => f.Extension ).OrderByDescending( g => g.Count() ).Take( 20 ).Select( g => $"{g.Key}×{g.Count()}" );
			Log.Info( $"Extensions: {string.Join( " ", byExt )}" );
			Log.Info( $"Placement files: {string.Join( ", ", _placements.Take( 40 ).Select( p => p.Stem ) )}{(_placements.Count > 40 ? ", …" : "")}" );
			var roots = _files.Values.Select( f => f.Root ).Distinct( StringComparer.OrdinalIgnoreCase ).Select( r => r == "" ? "(main)" : r );
			Log.Info( $"Game roots: {string.Join( ", ", roots )}" );
#if PRECOMPILED
			if ( Settings.DumpFiles != 0 )
			{
				var dump = "mounts/GTAIV/gta4_files.txt";
				File.WriteAllLines( dump, _files.Values.OrderBy( f => f.Path, StringComparer.OrdinalIgnoreCase ).Select( f => $"{f.Path}\t{f.Size}\t{(f.Img is not null ? $"type=0x{f.Img.ResourceType:X}" : "loose")}" ) );
				Log.Info( $"Wrote the full file list to {dump}" );
			}
#endif
		}
		catch ( Exception e ) { Log.Warning( $"Inventory logging failed: {e.Message}" ); }
	}

	protected override void Shutdown()
	{
		lock ( _streamLock )
		{
			foreach ( var s in _streams.Values ) s.Dispose();
			_streams.Clear();
		}
		_archives.Clear(); _files.Clear(); _drawables.Clear(); _textureDicts.Clear(); _drawableDicts.Clear(); _placements.Clear(); _fragments.Clear();
		_definitions.Clear(); _txdParent.Clear(); _names.Clear(); _wddIndex = null; _textureIndex = null; _dictModels.Clear(); _wddPaths.Clear();
		MaterialCache.Clear(); TextureCache.Clear(); Gta4MountTextures.ClearTextureState();
		Key = null;
		base.Shutdown();
	}

	// ---- file access -------------------------------------------------------------------------------------------

	internal byte[] ReadFile( GameFile f )
	{
		if ( f.LoosePath is not null ) return FileSystem.ReadAllBytes( f.LoosePath );
		return ReadEntry( f.Img, f.Img.Size );
	}

	/// <summary>The first <paramref name="count"/> bytes of an archive entry.</summary>
	internal byte[] ReadHead( GameFile f, int count )
	{
		if ( f.LoosePath is not null )
		{
			using var s = FileSystem.OpenRead( f.LoosePath );
			var buffer = new byte[count];
			int total = 0;
			while ( total < count ) { int n = s.Read( buffer, total, count - total ); if ( n <= 0 ) break; total += n; }
			return total == count ? buffer : buffer[..total];
		}
		return ReadEntry( f.Img, Math.Min( count, f.Img.Size ) );
	}

	byte[] ReadEntry( ImgEntry entry, int count )
	{
		lock ( _streamLock )
		{
			if ( !_streams.TryGetValue( entry.Archive.Path, out var stream ) )
			{
				stream = FileSystem.OpenRead( entry.Archive.Path );
				_streams[entry.Archive.Path] = stream;
			}
			try
			{
				var e = count == entry.Size ? entry : new ImgEntry { Archive = entry.Archive, Name = entry.Name, Offset = entry.Offset, Size = count, ResourceType = entry.ResourceType };
				return ImgArchive.Read( stream, e );
			}
			catch
			{
				stream.Dispose();
				_streams.Remove( entry.Archive.Path );
				throw;
			}
		}
	}

	/// <summary>Resource header + enough compressed data to inflate the system segment only (names, headers), not the pixels/vertices.</summary>
	internal RscFile ReadSystemSegment( GameFile f )
	{
		var head = ReadHead( f, 12 );
		if ( !RscFile.LooksLike( head ) ) throw new InvalidDataException( $"{f.Path}: not a resource" );
		int sys = RscFile.SystemSize( Bin.U32( head, 8 ) );
		var bytes = ReadHead( f, Math.Min( f.LoosePath is null ? f.Img.Size : int.MaxValue, 12 + sys + 8192 ) );
		return RscFile.Parse( bytes, systemOnly: true );
	}

	// ---- lookups ------------------------------------------------------------------------------------------------

	internal string MountedPath( string path ) => $"mount://{Ident}/{path}";
	internal IdeObject Definition( string model ) => _definitions.TryGetValue( model, out var d ) ? d : null;
	internal string NameOf( uint hash ) => _names.TryGetValue( hash, out var n ) ? n : null;
	internal GameFile Drawable( string model ) => _drawables.TryGetValue( model, out var f ) ? f : null;
	internal IReadOnlyCollection<GameFile> Placements => _placements;

	/// <summary>Resolve a placement's model hash to the mount path of a registered model (a .wdr, or a .wdd entry).</summary>
	internal string ModelPathFor( uint hash )
	{
		var name = NameOf( hash );
		if ( name is not null && _drawables.TryGetValue( name, out var wdr ) ) return wdr.Path;
		return _wddPaths.TryGetValue( hash, out var path ) ? path : null;
	}

	internal readonly Dictionary<string, (GameFile Dict, uint Hash, string Name)> _dictModels = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<uint, string> _wddPaths = new();

	Dictionary<uint, (GameFile File, int Offset)> WddIndex()
	{
		lock ( _indexLock )
		{
			if ( _wddIndex is not null ) return _wddIndex;
			var watch = Stopwatch.StartNew();
			var index = new Dictionary<uint, (GameFile, int)>();
			int failed = 0;
			foreach ( var f in _drawableDicts )
			{
				try
				{
					var rsc = ReadSystemSegment( f );
					foreach ( var (hash, offset) in WddFile.Entries( rsc ) ) index.TryAdd( hash, (f, offset) );
				}
				catch ( Exception e ) { if ( failed++ < 3 ) Log.Warning( $"{f.Path}: {e.Message}" ); }
			}
			Log.Info( $"Indexed {_drawableDicts.Count} drawable dictionaries: {index.Count} drawables ({failed} failed) in {watch.Elapsed.TotalSeconds:0.0}s" );
			return _wddIndex = index;
		}
	}

	/// <summary>Texture dictionary chain for a model: its IDE txd, then that dictionary's parents.</summary>
	internal IEnumerable<GameFile> TextureDictionariesFor( string model )
	{
		var def = Definition( model );
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var txd = def?.Txd;
		// Many models share their texture dictionary's name with their own stem prefix; try that too when there is no IDE entry.
		if ( txd is null && _textureDicts.ContainsKey( model ) ) txd = model;
		for ( int guard = 0; txd is not null && guard < 8 && seen.Add( txd ); guard++ )
		{
			if ( _textureDicts.TryGetValue( txd, out var f ) ) yield return f;
			_txdParent.TryGetValue( txd, out txd );
		}
	}

	/// <summary>Any texture dictionary that contains the texture name, by a one-off index of every dictionary's name list.</summary>
	internal GameFile TextureDictionaryContaining( string textureName )
	{
		var key = WtdFile.Key( textureName );
		var index = TextureIndex();
		return index.TryGetValue( key, out var f ) ? f : null;
	}

	Dictionary<string, GameFile> TextureIndex()
	{
		lock ( _indexLock )
		{
			if ( _textureIndex is not null ) return _textureIndex;
			var watch = Stopwatch.StartNew();
			var index = new Dictionary<string, GameFile>( StringComparer.OrdinalIgnoreCase );
			int failed = 0;
			foreach ( var f in _textureDicts.Values )
			{
				try
				{
					var wtd = WtdFile.Parse( ReadSystemSegment( f ) );
					foreach ( var t in wtd.Textures ) index.TryAdd( WtdFile.Key( t.Name ), f );
				}
				catch ( Exception e ) { if ( failed++ < 3 ) Log.Warning( $"{f.Path}: {e.Message}" ); }
			}
			Log.Info( $"Indexed {_textureDicts.Count} texture dictionaries: {index.Count} texture names ({failed} failed) in {watch.Elapsed.TotalSeconds:0.0}s" );
			return _textureIndex = index;
		}
	}
}
