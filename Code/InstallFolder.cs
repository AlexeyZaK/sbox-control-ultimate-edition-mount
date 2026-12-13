namespace Control;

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

/// <summary>Install folder provided by s&amp;box (Steam install of AppId 870780).</summary>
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
	/// Where the precompiled mount looks for a manual install path, in order:
	/// environment variable <c>SBOX_CONTROL_PATH</c>, then the first non-empty, non-comment line of
	/// <c>mounts/Control/install_path.txt</c> (relative to the s&amp;box working directory, i.e. next to the dll).
	/// </summary>
	public static LocalInstallFolder FromOverride( Action<string> log )
	{
		try
		{
			var env = Environment.GetEnvironmentVariable( "SBOX_CONTROL_PATH" );
			if ( !string.IsNullOrWhiteSpace( env ) )
			{
				if ( System.IO.Directory.Exists( env ) ) { log( $"Using SBOX_CONTROL_PATH = {env}" ); return new LocalInstallFolder( env ); }
				log( $"SBOX_CONTROL_PATH is set but the folder does not exist: {env}" );
			}

			foreach ( var candidate in new[] { "mounts/Control/install_path.txt", System.IO.Path.Combine( AppContext.BaseDirectory, "mounts/Control/install_path.txt" ) } )
			{
				if ( !File.Exists( candidate ) ) continue;
				var line = File.ReadAllLines( candidate ).Select( l => l.Trim().Trim( '"' ) ).FirstOrDefault( l => l.Length > 0 && !l.StartsWith( '#' ) );
				if ( string.IsNullOrWhiteSpace( line ) ) { log( $"{candidate} exists but is empty" ); continue; }
				if ( System.IO.Directory.Exists( line ) ) { log( $"Using install path from {candidate}: {line}" ); return new LocalInstallFolder( line ); }
				log( $"{candidate} points at a folder that does not exist: {line}" );
			}
		}
		catch ( Exception e )
		{
			log( $"Reading the install path override failed: {e.Message}" );
		}

		return null;
	}
}
#endif
