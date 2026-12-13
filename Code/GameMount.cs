using Control.Formats;
using Control.Resource;

namespace Control;

/// <summary>
/// Mounts Remedy's Control (Northlight engine) from its Steam install. Reads the RMDP packages in place and exposes
/// textures and binfbx models as mount:// resources. Nothing is extracted to disk.
/// </summary>
public sealed class ControlMount : BaseGameMount
{
	public const long AppId = 870780; // CONTROL Ultimate Edition

	public override string Ident => "control";
	public override string Title => "Control Ultimate Edition";
	public override long? SteamAppId => AppId;

	internal static readonly Sandbox.Diagnostics.Logger Log = new( "Control" );

	/// <summary>Read-only view of the install folder: the engine's Steam filesystem, or a manual path for the precompiled build.</summary>
	internal IInstallFolder FileSystem { get; private set; }

	readonly List<RmdpPackage> _packages = new();

	/// <summary>Merged view over all packages, platform packages winning. Keyed by lower-case forward-slash path.</summary>
	readonly Dictionary<string, RmdpEntry> _files = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>File name (lower case) → all paths with that name. Used to resolve texture references that don't match exactly.</summary>
	readonly Dictionary<string, List<string>> _byFileName = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<ulong, RmdpEntry> _byId = new();

	/// <summary>Materials are shared between models that reference the same texture set.</summary>
	internal readonly Dictionary<string, Material> MaterialCache = new( StringComparer.OrdinalIgnoreCase );

	readonly object _streamLock = new();
	readonly Dictionary<string, Stream> _streams = new( StringComparer.OrdinalIgnoreCase );

	public int FileCount => _files.Count;

	protected override void Initialize( InitializeContext context )
	{
		FileSystem = null;

		// 1. The normal route: Steam says CONTROL Ultimate Edition (870780) is installed.
		if ( context.IsAppInstalled( AppId ) )
		{
			var fs = context.GetFileSystem( AppId );
			if ( fs is not null ) FileSystem = new SboxInstallFolder( fs );
			else Log.Warning( $"Steam reports AppId {AppId} installed but the engine returned no filesystem for it" );
		}
		else
		{
			Log.Info( $"Steam does not report AppId {AppId} (CONTROL Ultimate Edition) as installed" );
		}

#if PRECOMPILED
		// 2. Manual override for non-Steam copies (Epic / GOG / Game Pass) or when Steam detection fails:
		//    SBOX_CONTROL_PATH env var, or mounts/Control/install_path.txt. Only in the precompiled dll.
		FileSystem ??= LocalInstallFolder.FromOverride( m => Log.Info( m ) );
#endif

		if ( FileSystem is null )
		{
			Log.Info( "Control not found. If it is installed outside Steam, put its folder path in <sbox>/mounts/Control/install_path.txt" );
			return;
		}

		var bins = FindPackageBinFiles().ToList();
		IsInstalled = bins.Count > 0;

		if ( IsInstalled )
		{
			Log.Info( $"Control found ({FileSystem.Description}): {bins.Count} package(s): {string.Join( ", ", bins.Take( 6 ) )}{(bins.Count > 6 ? ", …" : "")}" );
		}
		else
		{
			string top;
			try { top = string.Join( ", ", FileSystem.FindDirectory( "" ).Take( 12 ).Concat( FileSystem.FindFile( "", "*", false ).Take( 8 ) ) ); }
			catch ( Exception e ) { top = $"<listing failed: {e.Message}>"; }
			Log.Warning( $"Control install found ({FileSystem.Description}) but it contains no .bin/.rmdp package pairs. Top-level entries: {top}" );
		}
	}

	/// <summary>
	/// Every <c>*.bin</c> that has an <c>*.rmdp</c> twin, anywhere under the install (Control keeps them in
	/// <c>data/</c> and <c>data_pc/</c>, but we don't rely on that). Returned as forward-slash paths relative to the root.
	/// </summary>
	IEnumerable<string> FindPackageBinFiles()
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		IEnumerable<string> rmdps;

		try { rmdps = FileSystem.FindFile( "", "*.rmdp", true ).ToList(); }
		catch ( Exception e ) { Log.Warning( $"Scanning the install failed: {e.Message}" ); yield break; }

		foreach ( var relative in rmdps )
		{
			var rmdp = relative.Replace( '\\', '/' ).TrimStart( '/' );
			var bin = System.IO.Path.ChangeExtension( rmdp, ".bin" );
			if ( FileSystem.FileExists( bin ) && seen.Add( bin ) ) yield return bin;
		}
	}

	protected override Task Mount( MountContext context )
	{
		if ( FileSystem is null ) return Task.CompletedTask;

		_packages.Clear();
		_files.Clear();
		_byFileName.Clear();

		foreach ( var bin in FindPackageBinFiles() )
		{
			try
			{
				var bytes = FileSystem.ReadAllBytes( bin );
				var package = RmdpPackage.Parse( bin, System.IO.Path.ChangeExtension( bin, ".rmdp" ), bytes );
				_packages.Add( package );
				Log.Info( $"Indexed {package.Name}: {package.Entries.Count} files" );
			}
			catch ( Exception e )
			{
				Log.Warning( $"Failed to read package {bin}: {e.Message}" );
			}
		}

		// Generic first, platform packages last so they override.
		foreach ( var package in _packages.OrderBy( p => p.IsPlatformSpecific ? 1 : 0 ).ThenBy( p => p.Name, StringComparer.OrdinalIgnoreCase ) )
		{
			foreach ( var entry in package.Entries )
			{
				_files[entry.Path] = entry;
			}
		}

		int models = 0, textures = 0, sounds = 0, levels = 0;

		foreach ( var (path, entry) in _files )
		{
			var fileName = entry.FileName;
			if ( !_byFileName.TryGetValue( fileName, out var list ) ) _byFileName[fileName] = list = new List<string>( 1 );
			list.Add( entry.Path );
			if ( entry.Id != 0 ) _byId[entry.Id] = entry;

			switch ( entry.Extension )
			{
				case ".binfbx":
					context.Add( ResourceType.Model, entry.Path, new BinFbxModelLoader( entry ) );
					models++;
					break;

				case ".tex":
				case ".dds":
					context.Add( ResourceType.Texture, entry.Path, new DdsTextureLoader( entry ) );
					textures++;
					break;

				case ".wav":
					context.Add( ResourceType.Sound, entry.Path, new WavSoundLoader( entry ) );
					sounds++;
					break;

				case ".rmdl":
					context.Add( ResourceType.Scene, entry.Path, new RmdlSceneLoader( entry ) );
					levels++;
					break;
			}
		}

		// Levels: Alan Wake style cell containers ({HD|LD|EP}XXX_ZZZ.bin) grouped by directory, one scene per level.
		var levelIndex = LevelIndex.Build( _files.Values );
		foreach ( var level in levelIndex )
		{
			context.Add( ResourceType.Scene, $"{level.Directory}/{level.Name}", new CellSceneLoader( level ) );
			levels++;
		}

		Log.Info( $"Control mounted: {_packages.Count} packages, {_files.Count} files, {models} models, {textures} textures, {sounds} sounds, {levels} levels" );
		LogInventory( levelIndex );
		IsMounted = true;
		return Task.CompletedTask;
	}

	/// <summary>
	/// Diagnostics for the first runs on real data: extension histogram and where the level data lives.
	/// The precompiled build also dumps the full file list to mounts/Control/control_files.txt.
	/// </summary>
	void LogInventory( List<LevelInfo> levelIndex )
	{
		var idSamples = _files.Values.Where( e => e.Extension == ".binfbx" ).Take( 4 ).Concat( _files.Values.Where( e => e.Extension == ".tex" ).Take( 2 ) )
			.Select( e => $"{e.Path} id=0x{e.Id:X16} extra={Convert.ToHexString( e.Extra ?? Array.Empty<byte>() )}" );
		Log.Info( $"{_byId.Count} distinct package ids; e.g. {string.Join( " | ", idSamples )}" );
		foreach ( var level in levelIndex.Take( 60 ) ) Log.Info( $"  level {level.Directory}: {level} [{string.Join( ", ", level.OtherBins.Select( b => b.FileName ) )}]" );
		ProbeFirstCell( levelIndex );

		try
		{
			var byExt = _files.Values.GroupBy( e => e.Extension, StringComparer.OrdinalIgnoreCase )
				.OrderByDescending( g => g.Count() ).Take( 30 )
				.Select( g => $"{g.Key}×{g.Count()}" );
			Log.Info( $"Extensions: {string.Join( " ", byExt )}" );

			var topDirs = _files.Keys.Select( k => { var i = k.IndexOf( '/' ); var j = i < 0 ? -1 : k.IndexOf( '/', i + 1 ); return j < 0 ? k[..Math.Max( i, 0 )] : k[..j]; } )
				.GroupBy( d => d, StringComparer.OrdinalIgnoreCase ).OrderByDescending( g => g.Count() ).Take( 30 ).Select( g => $"{g.Key}×{g.Count()}" );
			Log.Info( $"Top folders: {string.Join( " ", topDirs )}" );

			var levelish = _files.Keys.Where( k => k.Contains( "level", StringComparison.OrdinalIgnoreCase ) || k.Contains( "/maps/", StringComparison.OrdinalIgnoreCase ) || k.Contains( "/world", StringComparison.OrdinalIgnoreCase ) )
				.OrderBy( k => k, StringComparer.OrdinalIgnoreCase ).ToList();
			Log.Info( $"{levelish.Count} level-ish paths; first 40: {string.Join( " | ", levelish.Take( 40 ) )}" );

#if PRECOMPILED
			var dump = "mounts/Control/control_files.txt";
			File.WriteAllLines( dump, _files.Values.OrderBy( e => e.Path, StringComparer.OrdinalIgnoreCase ).Select( e => $"{e.Path}\t{e.Length}\t{e.Package.Name}" ) );
			Log.Info( $"Wrote the full file list to {dump}" );
#endif
		}
		catch ( Exception e )
		{
			Log.Warning( $"Inventory logging failed: {e.Message}" );
		}
	}

	protected override void Shutdown()
	{
		lock ( _streamLock )
		{
			foreach ( var stream in _streams.Values ) stream.Dispose();
			_streams.Clear();
		}
		_packages.Clear();
		_files.Clear();
		_byFileName.Clear();
		_byId.Clear();
		_packMeta = null;
		MaterialCache.Clear();
		base.Shutdown();
	}

	/// <summary>Pull one file's bytes out of its .rmdp blob.</summary>
	internal byte[] ReadEntry( RmdpEntry entry )
	{
		lock ( _streamLock )
		{
			if ( !_streams.TryGetValue( entry.Package.DataPath, out var stream ) )
			{
				stream = FileSystem.OpenRead( entry.Package.DataPath );
				_streams[entry.Package.DataPath] = stream;
			}

			try
			{
				return RmdpPackage.ReadEntry( stream, entry );
			}
			catch
			{
				// Non-seekable or broken stream: drop it so the next read reopens.
				stream.Dispose();
				_streams.Remove( entry.Package.DataPath );
				throw;
			}
		}
	}

	internal IEnumerable<string> AllPaths => _files.Keys;

	/// <summary>Package entry by the 64-bit id from the package directory (what level files reference as r::ResourceID).</summary>
	internal RmdpEntry EntryById( ulong id ) => _byId.TryGetValue( id, out var e ) ? e : null;
	internal int IdCount => _byId.Count;

	/// <summary>Package paths with this file name (any folder), e.g. to map a source "x.fbx" to "…/x.binfbx".</summary>
	internal IReadOnlyList<string> PathsWithFileName( string fileName )
		=> _byFileName.TryGetValue( fileName, out var list ) ? list : Array.Empty<string>();

	/// <summary>The first <paramref name="count"/> bytes of an entry (the .rmdp is a plain concatenation, so this is one seek + read).</summary>
	internal byte[] ReadEntryHead( RmdpEntry entry, int count )
	{
		if ( entry.Length <= count ) return ReadEntry( entry );
		lock ( _streamLock )
		{
			if ( !_streams.TryGetValue( entry.Package.DataPath, out var stream ) )
			{
				stream = FileSystem.OpenRead( entry.Package.DataPath );
				_streams[entry.Package.DataPath] = stream;
			}
			if ( !stream.CanSeek ) return ReadEntry( entry );
			stream.Seek( entry.Offset, System.IO.SeekOrigin.Begin );
			var bytes = new byte[count];
			int total = 0;
			while ( total < count ) { int n = stream.Read( bytes, total, count - total ); if ( n <= 0 ) break; total += n; }
			return total == count ? bytes : bytes[..total];
		}
	}

	List<PackMetaFile> _packMeta;
	readonly object _packMetaLock = new();

	/// <summary>Parsed .packmeta resource databases (read once, on first use).</summary>
	internal IReadOnlyList<PackMetaFile> PackMeta()
	{
		lock ( _packMetaLock )
		{
			if ( _packMeta is not null ) return _packMeta;
			var list = new List<PackMetaFile>();
			foreach ( var path in PackMetaFiles() )
			{
				try { list.Add( PackMetaFile.Parse( path, FileSystem.ReadAllBytes( path ) ) ); }
				catch ( Exception e ) { Log.Warning( $"{path}: {e.Message}" ); }
			}
			return _packMeta = list;
		}
	}

	/// <summary>The .packmeta files next to the package directories, when the install folder has them.</summary>
	internal IEnumerable<string> PackMetaFiles()
	{
		foreach ( var p in _packages )
		{
			var candidate = System.IO.Path.ChangeExtension( p.BinPath, ".packmeta" );
			bool exists = false;
			try { exists = FileSystem.FileExists( candidate ); } catch ( Exception ) { }
			if ( exists ) yield return candidate;
		}
	}

	internal bool TryGetEntry( string path, out RmdpEntry entry )
	{
		entry = null;
		if ( string.IsNullOrEmpty( path ) ) return false;
		return _files.TryGetValue( Normalize( path ), out entry );
	}

	/// <summary>All indexed paths with the given extension (lower case, with dot).</summary>
	internal IEnumerable<string> PathsWithExtension( string extension )
		=> _files.Values.Where( e => e.Extension == extension ).Select( e => e.Path );

	internal static string Normalize( string path ) => path.Replace( '\\', '/' ).TrimStart( '/' );

	internal string MountedPath( string path ) => $"mount://{Ident}/{Normalize( path )}";

	/// <summary>
	/// Resolve a texture reference from a binfbx material (e.g. <c>runtimedata\textures\foo\bar_d.tex</c>) to a path
	/// registered with this mount. Tries exact matches with the usual folder prefixes, then falls back to matching on
	/// file name, preferring the candidate that shares the most trailing path segments.
	/// </summary>
	internal bool TryResolveTexture( string reference, out string resolved )
	{
		resolved = null;
		if ( string.IsNullOrWhiteSpace( reference ) ) return false;

		var path = Normalize( reference.Trim() );
		if ( path.StartsWith( "runtimedata/", StringComparison.OrdinalIgnoreCase ) ) path = path["runtimedata/".Length..];

		foreach ( var candidate in Candidates( path ) )
		{
			if ( _files.ContainsKey( candidate ) )
			{
				resolved = _files[candidate].Path;
				return true;
			}
		}

		// Fall back to the file name index.
		var fileName = System.IO.Path.GetFileName( path );
		foreach ( var name in new[] { fileName, System.IO.Path.ChangeExtension( fileName, ".tex" ), System.IO.Path.ChangeExtension( fileName, ".dds" ) } )
		{
			if ( !_byFileName.TryGetValue( name, out var list ) || list.Count == 0 ) continue;

			var wanted = path.Split( '/' );
			string best = null;
			int bestScore = -1;
			foreach ( var candidate in list )
			{
				var parts = candidate.Split( '/' );
				int score = 0;
				for ( int i = 1; i <= Math.Min( wanted.Length, parts.Length ); i++ )
				{
					if ( !string.Equals( wanted[^i], parts[^i], StringComparison.OrdinalIgnoreCase ) ) break;
					score++;
				}
				if ( score > bestScore ) { bestScore = score; best = candidate; }
			}

			resolved = best;
			return resolved is not null;
		}

		return false;
	}

	static IEnumerable<string> Candidates( string path )
	{
		var withoutExt = System.IO.Path.ChangeExtension( path, null );
		var variants = new[] { path, withoutExt + ".tex", withoutExt + ".dds" };
		var prefixes = new[] { "", "data_pc/", "data/", "textures/", "data_pc/textures/", "data/textures/" };
		foreach ( var prefix in prefixes )
			foreach ( var variant in variants )
				yield return prefix + variant;
	}

	/// <summary>Load a texture through the mount so it is cached and shared like any other resource.</summary>
	internal Texture LoadTexture( string reference )
	{
		if ( !TryResolveTexture( reference, out var path ) )
		{
			Log.Trace( $"Texture not found: {reference}" );
			return null;
		}

		var texture = Texture.Load( MountedPath( path ) + ".vtex" );
		if ( texture is null || texture.IsError )
		{
			Log.Warning( $"Failed to decode texture {path} (from {reference})" );
			return null;
		}
		return texture;
	}

	/// <summary>Reads the biggest cell and the level-wide files of one level at mount time so the first log already shows the parts.</summary>
	void ProbeFirstCell( List<LevelInfo> levelIndex )
	{
		var allCells = levelIndex.SelectMany( l => l.Cells ).ToList();
		if ( allCells.Count == 0 )
		{
			var bins = _files.Values.Where( e => string.Equals( e.Extension, ".bin", StringComparison.OrdinalIgnoreCase ) ).Take( 2000 ).ToList();
			Log.Info( $"no {{HD,LD,EP}}XXX_ZZZ.bin cell files found; {bins.Count}+ .bin files, e.g. {string.Join( " | ", bins.Take( 25 ).Select( b => b.Path ) )}" );
			return;
		}

		var biggest = allCells.OrderByDescending( c => c.Entry.Length ).First();
		var probes = new List<RmdpEntry> { biggest.Entry };
		probes.AddRange( levelIndex.First( l => l.Cells.Contains( biggest ) ).OtherBins.Take( 3 ) );

		foreach ( var entry in probes )
		{
			try
			{
				var bytes = ReadEntry( entry );
				var blobs = CellSceneLoader.ReadBlobs( bytes, out var how );
				if ( blobs is null ) { Log.Info( $"probe {entry.Path}: {bytes.Length} bytes, unknown container; head {Convert.ToHexString( bytes.AsSpan( 0, Math.Min( 32, bytes.Length ) ) )}" ); continue; }
				Log.Info( $"probe {entry.Path}: {bytes.Length} bytes, {how}, {blobs.Count} parts: {string.Join( ", ", blobs.Select( b => $"{b.Name} ({b.Data.Length})" ) )}" );
				foreach ( var b in blobs.Take( 24 ) )
				{
					if ( b.Data.Length < 8 ) continue;
					var data = b.Data.Span[..Math.Min( b.Data.Length, 4 << 20 )];
					int records = 0, statics = 0;
					var types = new Dictionary<string, int>();
					try
					{
						foreach ( var blk in ObjectStream.ScanAll( data ) )
						{
							records++;
							if ( StaticObject.IsStaticObjectBlock( blk ) ) statics++;
							types[blk.TypeName] = types.GetValueOrDefault( blk.TypeName ) + 1;
						}
					}
					catch ( Exception ) { }
					var top = string.Join( " ", types.OrderByDescending( kv => kv.Value ).Take( 8 ).Select( kv => $"{kv.Key}×{kv.Value}" ) );
					Log.Info( $"  {b.Name}: {records} records ({statics} StaticObjects) {top}; head {Convert.ToHexString( data[..Math.Min( 32, data.Length )] )}" );
				}
			}
			catch ( Exception e ) { Log.Warning( $"probe {entry.Path}: {e.Message}" ); }
		}
	}
}
