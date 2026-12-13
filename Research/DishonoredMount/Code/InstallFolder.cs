namespace Dishonored;

/// <summary>
/// The handful of read-only file operations the mount needs from the game install. Normally backed by the
/// <see cref="BaseFileSystem"/> s&amp;box hands us for the Steam app; the precompiled build can also point it at an
/// arbitrary folder (Epic / GOG / Game Pass installs, or Steam installs the Steam client doesn't report).
/// </summary>
internal interface IInstallFolder
{
	string Description { get; }
	bool DirectoryExists( string path );
	bool FileExists( string path );
	IEnumerable<string> FindFile( string folder, string pattern, bool recursive );
	IEnumerable<string> FindDirectory( string folder );
	byte[] ReadAllBytes( string path );
	Stream OpenRead( string path );
}

/// <summary>Install folder provided by s&amp;box (Steam install of AppId 205100).</summary>
internal sealed class SboxInstallFolder( BaseFileSystem fileSystem ) : IInstallFolder
{
	public string Description => "Steam install (via s&box)";
	public bool DirectoryExists( string path ) => fileSystem.DirectoryExists( path );
	public bool FileExists( string path ) => fileSystem.FileExists( path );
	public IEnumerable<string> FindFile( string folder, string pattern, bool recursive ) => fileSystem.FindFile( folder, pattern, recursive );
	public IEnumerable<string> FindDirectory( string folder ) => fileSystem.FindDirectory( folder );
	public byte[] ReadAllBytes( string path ) => fileSystem.ReadAllBytes( path ).ToArray();
	public Stream OpenRead( string path ) => fileSystem.OpenRead( path );
}

#if PRECOMPILED
/// <summary>
/// A plain folder on disk. Only compiled into the precompiled (trusted) mount dll - the in-editor compiler's
/// access whitelist has no System.IO.File / Directory. Paths are relative to <see cref="Root"/>, forward or back slashes.
/// </summary>
internal sealed class LocalInstallFolder( string root ) : IInstallFolder
{
	public string Root { get; } = System.IO.Path.GetFullPath( root );
	public string Description => $"folder {Root}";

	string Full( string path ) => string.IsNullOrEmpty( path ) ? Root : System.IO.Path.Combine( Root, path.Replace( '/', System.IO.Path.DirectorySeparatorChar ) );
	string Rel( string full, string folder ) => System.IO.Path.GetRelativePath( Full( folder ), full ).Replace( '\\', '/' );

	public bool DirectoryExists( string path ) => System.IO.Directory.Exists( Full( path ) );
	public bool FileExists( string path ) => File.Exists( Full( path ) );

	public IEnumerable<string> FindFile( string folder, string pattern, bool recursive )
	{
		var dir = Full( folder );
		if ( !System.IO.Directory.Exists( dir ) ) return Array.Empty<string>();
		return System.IO.Directory.EnumerateFiles( dir, pattern, recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly )
			.Select( f => Rel( f, folder ) ).ToList();
	}

	public IEnumerable<string> FindDirectory( string folder )
	{
		var dir = Full( folder );
		if ( !System.IO.Directory.Exists( dir ) ) return Array.Empty<string>();
		return System.IO.Directory.EnumerateDirectories( dir ).Select( d => Rel( d, folder ) ).ToList();
	}

	public byte[] ReadAllBytes( string path ) => File.ReadAllBytes( Full( path ) );
	public Stream OpenRead( string path ) => new FileStream( Full( path ), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16 );

	/// <summary>
	/// Where the precompiled mount looks for the game, in order: environment variable <c>SBOX_DISHONORED_PATH</c>;
	/// the first non-empty, non-comment line of <c>mounts/Dishonored/install_path.txt</c> (next to the dll); every
	/// Steam library listed in <c>libraryfolders.vdf</c>; and finally the usual folders on every fixed drive.
	/// A folder counts when it contains <c>DishonoredGame\</c> (pointing at that subfolder or its parent both work).
	/// </summary>
	public static LocalInstallFolder FromOverride( Action<string> log )
	{
		try
		{
			var env = Environment.GetEnvironmentVariable( "SBOX_DISHONORED_PATH" );
			if ( !string.IsNullOrWhiteSpace( env ) )
			{
				var root = Normalise( env );
				if ( root is not null ) { log( $"Using SBOX_DISHONORED_PATH = {root}" ); return new LocalInstallFolder( root ); }
				log( $"SBOX_DISHONORED_PATH is set but {env} is not a Dishonored folder (no DishonoredGame\\ inside)" );
			}

			foreach ( var candidate in new[] { "mounts/Dishonored/install_path.txt", System.IO.Path.Combine( AppContext.BaseDirectory, "mounts/Dishonored/install_path.txt" ) } )
			{
				if ( !File.Exists( candidate ) ) continue;
				var line = File.ReadAllLines( candidate ).Select( l => l.Trim().Trim( '"' ) ).FirstOrDefault( l => l.Length > 0 && !l.StartsWith( '#' ) );
				if ( string.IsNullOrWhiteSpace( line ) ) { log( $"{candidate} has no path in it (only comments) - looking for the game automatically" ); continue; }
				var root = Normalise( line );
				if ( root is not null ) { log( $"Using install path from {candidate}: {root}" ); return new LocalInstallFolder( root ); }
				log( $"{candidate} points at {line}, which {(System.IO.Directory.Exists( line ) ? "has no DishonoredGame\\ folder inside" : "does not exist")} - looking for the game automatically" );
			}

			foreach ( var found in Discover() )
			{
				log( $"Found Dishonored at {found}" );
				return new LocalInstallFolder( found );
			}
			log( "Dishonored not found in any Steam library or common folder" );
		}
		catch ( Exception e )
		{
			log( $"Reading the install path override failed: {e.Message}" );
		}

		return null;
	}

	/// <summary>The game root for a path that is the root itself, its DishonoredGame/Binaries subfolder, or a folder containing a Dishonored folder; null otherwise.</summary>
	public static string Normalise( string path )
	{
		try
		{
			path = path.Trim().TrimEnd( '\\', '/' );
			if ( !System.IO.Directory.Exists( path ) ) return null;
			bool IsRoot( string p ) => System.IO.Directory.Exists( System.IO.Path.Combine( p, "DishonoredGame" ) );
			if ( IsRoot( path ) ) return System.IO.Path.GetFullPath( path );
			var parent = System.IO.Path.GetDirectoryName( path );
			if ( parent is not null && IsRoot( parent ) ) return System.IO.Path.GetFullPath( parent );
			foreach ( var sub in new[] { "Dishonored", "Dishonored Definitive Edition", "steamapps/common/Dishonored" } )
			{
				var p = System.IO.Path.Combine( path, sub );
				if ( IsRoot( p ) ) return System.IO.Path.GetFullPath( p );
			}
		}
		catch ( Exception ) { }
		return null;
	}

	/// <summary>Steam libraries (from libraryfolders.vdf) and common folders on every fixed drive.</summary>
	public static IEnumerable<string> Discover()
	{
		var results = new List<string>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		void Consider( string p ) { var r = Normalise( p ); if ( r is not null && seen.Add( r ) ) results.Add( r ); }

		var steamRoots = new List<string>();
		foreach ( var env in new[] { "ProgramFiles(x86)", "ProgramFiles", "ProgramW6432" } )
		{
			var pf = Environment.GetEnvironmentVariable( env );
			if ( !string.IsNullOrEmpty( pf ) ) steamRoots.Add( System.IO.Path.Combine( pf, "Steam" ) );
		}
		System.IO.DriveInfo[] drives;
		try { drives = System.IO.DriveInfo.GetDrives().Where( d => d.DriveType == DriveType.Fixed && d.IsReady ).ToArray(); } catch ( Exception ) { drives = Array.Empty<System.IO.DriveInfo>(); }
		foreach ( var d in drives )
		{
			foreach ( var sub in new[] { "Steam", "SteamLibrary", "Games/Steam", "Program Files (x86)/Steam", "Program Files/Steam" } )
				steamRoots.Add( System.IO.Path.Combine( d.RootDirectory.FullName, sub ) );
		}

		// Every library Steam knows about.
		foreach ( var steam in steamRoots.Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			var vdf = System.IO.Path.Combine( steam, "steamapps", "libraryfolders.vdf" );
			if ( !File.Exists( vdf ) ) continue;
			try
			{
				foreach ( var line in File.ReadAllLines( vdf ) )
				{
					var t = line.Trim();
					if ( !t.StartsWith( "\"path\"", StringComparison.OrdinalIgnoreCase ) ) continue;
					int q = t.IndexOf( '"', 6 );
					int q2 = t.LastIndexOf( '"' );
					if ( q < 0 || q2 <= q ) continue;
					var lib = t[(q + 1)..q2].Replace( "\\\\", "\\" );
					Consider( System.IO.Path.Combine( lib, "steamapps", "common", "Dishonored" ) );
				}
			}
			catch ( Exception ) { }
			Consider( System.IO.Path.Combine( steam, "steamapps", "common", "Dishonored" ) );
		}

		// Common non-Steam / moved locations.
		foreach ( var d in drives )
		{
			foreach ( var sub in new[] { "Dishonored", "Games/Dishonored", "Steam/steamapps/common/Dishonored", "SteamLibrary/steamapps/common/Dishonored", "Games/Steam/steamapps/common/Dishonored", "GOG Games/Dishonored", "Epic Games/Dishonored", "Program Files (x86)/Steam/steamapps/common/Dishonored", "Program Files/Steam/steamapps/common/Dishonored" } )
				Consider( System.IO.Path.Combine( d.RootDirectory.FullName, sub ) );
		}
		return results;
	}
}
#endif
