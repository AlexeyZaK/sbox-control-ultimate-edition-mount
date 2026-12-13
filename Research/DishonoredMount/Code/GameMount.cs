using System.Diagnostics;
using Dishonored.Formats;
using Dishonored.Resource;

namespace Dishonored;

/// <summary>
/// Mounts Dishonored (Unreal Engine 3, Arkane 2012) from its install: parses the cooked packages in
/// <c>DishonoredGame/CookedPCConsole</c> in place, exposes every static mesh as a model and each level area's
/// packages as a scene. Nothing is extracted to disk and no game data is bundled.
/// </summary>
public sealed class DishonoredMount : BaseGameMount
{
	public const long AppId = 205100;   // Dishonored (the Definitive Edition is the same app + DLC)

	public override string Ident => "dishonored";
	public override string Title => "Dishonored";
	public override long? SteamAppId => AppId;

	internal static readonly Sandbox.Diagnostics.Logger Log = new( "Dishonored" );

	/// <summary>A package file in the install.</summary>
	public sealed class PackageFile
	{
		public string Path = "";     // install-relative, forward slashes
		public string Stem = "";     // file name without extension
		public long Size;
		public UnrealPackage Package; // parsed tables, once opened
		public string Error;          // why it could not be opened
		public override string ToString() => Path;
	}

	internal IInstallFolder FileSystem { get; private set; }

	readonly Dictionary<string, PackageFile> _packagesByStem = new( StringComparer.OrdinalIgnoreCase );
	readonly List<PackageFile> _packages = new();
	readonly Dictionary<string, string> _textureCaches = new( StringComparer.OrdinalIgnoreCase );   // tfc stem → path
	readonly Dictionary<string, Stream> _tfcStreams = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, (string Package, int Export)> _meshPaths = new( StringComparer.OrdinalIgnoreCase ); // model mount path → mesh
	readonly Dictionary<string, string> _meshPathByObject = new( StringComparer.OrdinalIgnoreCase );               // "pkg|fullname" → model path
	// Cooked packages keep imports that name source packages which do not exist as files (SpringRazor, wood_plank_01...);
	// the object itself was force-exported into some level/startup package. These indices find it anywhere.
	readonly Dictionary<string, List<(string Stem, int Export)>> _objectsByFullName = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, List<(string Stem, int Export)>> _objectsByName = new( StringComparer.OrdinalIgnoreCase );
	static readonly HashSet<string> IndexedClasses = new( StringComparer.OrdinalIgnoreCase ) { "StaticMesh", "Texture2D", "TextureCube", "Material", "MaterialInstanceConstant", "MaterialInstanceTimeVarying", "DisMaterialInstanceConstant" };
	readonly object _lock = new();

	internal readonly Dictionary<string, Material> MaterialCache = new( StringComparer.OrdinalIgnoreCase );
	internal readonly Dictionary<string, (Texture Texture, Texture2D Info)> TextureCache = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _missingNoted = new( StringComparer.OrdinalIgnoreCase );
	int _materialsBuilt, _materialsWithDiffuse, _materialsWithNormal, _materialsSkipped;

	public int PackageCount => _packages.Count;

	protected override void Initialize( InitializeContext context )
	{
		FileSystem = null;
#if PRECOMPILED
		// A manual path always wins: it covers installs Steam does not report and lets you point at a specific root.
		FileSystem = LocalInstallFolder.FromOverride( m => Log.Info( m ) );
#endif
		if ( FileSystem is null && context.IsAppInstalled( AppId ) )
		{
			var fs = context.GetFileSystem( AppId );
			if ( fs is null ) Log.Warning( $"Steam reports AppId {AppId} installed but the engine returned no filesystem for it" );
			else FileSystem = new SboxInstallFolder( fs );
		}
		if ( FileSystem is null )
		{
			Log.Info( "Dishonored not found via Steam. Put the game folder path (the one containing DishonoredGame\\ and Binaries\\) in <sbox>/mounts/Dishonored/install_path.txt or set SBOX_DISHONORED_PATH" );
			return;
		}

		List<string> upks;
		try { upks = FindFiles( "*.upk" ).ToList(); }
		catch ( Exception e ) { Log.Warning( $"Scanning the install failed: {e.Message}" ); return; }
		IsInstalled = upks.Count > 0;
		Log.Info( IsInstalled
			? $"Dishonored found ({FileSystem.Description}): {upks.Count} packages"
			: $"Dishonored folder found ({FileSystem.Description}) but it has no .upk packages - is this the folder that contains DishonoredGame\\ and Binaries\\?" );
	}

	protected override Task Mount( MountContext context )
	{
		if ( FileSystem is null ) return Task.CompletedTask;
		Settings.Load();
		var watch = Stopwatch.StartNew();

		// 1. Inventory.
		foreach ( var p in FindFiles( "*.upk" ).Concat( FindFiles( "*.umap" ) ).OrderBy( p => p, StringComparer.OrdinalIgnoreCase ) )
		{
			var stem = System.IO.Path.GetFileNameWithoutExtension( p );
			var file = new PackageFile { Path = p, Stem = stem };
			try { using var s = FileSystem.OpenRead( p ); file.Size = s.Length; } catch ( Exception ) { }
			if ( _packagesByStem.TryAdd( stem, file ) ) _packages.Add( file );
		}
		foreach ( var p in FindFiles( "*.tfc" ) ) _textureCaches.TryAdd( System.IO.Path.GetFileNameWithoutExtension( p ), p );

		// 2. Parse every package's tables (in parallel - mostly IO and LZO on the first chunk) and register the static meshes.
		int failed = 0;
		Parallel.ForEach( _packages, new ParallelOptions { MaxDegreeOfParallelism = Math.Max( 2, Environment.ProcessorCount / 2 ) }, file =>
		{
			try { OpenPackage( file ); }
			catch ( Exception e ) { file.Error = e.Message; }
		} );
		int models = 0;
		var versions = new Dictionary<string, int>();
		foreach ( var file in _packages )
		{
			if ( file.Package is null ) { failed++; if ( failed <= 10 ) Log.Warning( $"{file.Path}: {file.Error}" ); continue; }
			var pkg = file.Package;
			var v = $"{pkg.Version}/{pkg.LicenseeVersion}{(pkg.Chunks.Length > 0 ? $" c{pkg.CompressionFlags}" : "")}{(pkg.ExportExtraBytes > 0 ? $" +{pkg.ExportExtraBytes}" : "")}";
			versions[v] = versions.GetValueOrDefault( v ) + 1;
			foreach ( var e in pkg.Exports )
			{
				if ( IndexedClasses.Contains( e.ClassName ) )
				{
					var fn = pkg.FullName( e.Index + 1 );
					if ( !_objectsByFullName.TryGetValue( fn, out var l1 ) ) _objectsByFullName[fn] = l1 = new List<(string, int)>( 1 );
					l1.Add( (file.Stem, e.Index) );
					if ( !_objectsByName.TryGetValue( e.ObjectName, out var l2 ) ) _objectsByName[e.ObjectName] = l2 = new List<(string, int)>( 1 );
					l2.Add( (file.Stem, e.Index) );
				}
				if ( !e.ClassName.Equals( "StaticMesh", StringComparison.OrdinalIgnoreCase ) ) continue;
				var full = pkg.FullName( e.Index + 1 );
				var path = $"meshes/{Sanitize( file.Stem )}/{Sanitize( full )}.staticmesh";
				if ( _meshPaths.ContainsKey( path ) ) path = $"meshes/{Sanitize( file.Stem )}/{Sanitize( full )}_{e.Index}.staticmesh";
				_meshPaths[path] = (file.Stem, e.Index);
				_meshPathByObject[$"{file.Stem}|{full}"] = path;
				context.Add( ResourceType.Model, path, new StaticMeshModelLoader( file, e.Index, e.ObjectName ) );
				models++;
			}
		}

		// 3. Scenes: one per level area (L_<Area>_*.upk grouped by area), optionally one per package.
		var levelFiles = _packages.Where( f => f.Package is not null && IsLevelCandidate( f ) ).ToList();
		var byArea = levelFiles.GroupBy( f => AreaOf( f.Stem ), StringComparer.OrdinalIgnoreCase ).OrderBy( g => g.Key, StringComparer.OrdinalIgnoreCase ).ToList();
		int scenes = 0;
		foreach ( var group in byArea )
		{
			var list = group.OrderBy( f => f.Stem, StringComparer.OrdinalIgnoreCase ).ToList();
			context.Add( ResourceType.Scene, $"maps/{Sanitize( group.Key )}", new LevelSceneLoader( list, $"Dishonored - {group.Key}" ) );
			scenes++;
			if ( Settings.PerFileScenes != 0 )
				foreach ( var f in list ) { context.Add( ResourceType.Scene, $"maps/{Sanitize( group.Key )}/{Sanitize( f.Stem )}", new LevelSceneLoader( new List<PackageFile> { f }, f.Stem ) ); scenes++; }
		}

		MaterialInfo.GlobalLookup = FindObjectAnywhere;
		Log.Info( $"Dishonored mounted in {watch.Elapsed.TotalSeconds:0.0}s: {_packages.Count} packages ({failed} unreadable), {models} static meshes, {_objectsByFullName.Count} indexed objects, {_textureCaches.Count} texture caches ({string.Join( ", ", _textureCaches.Keys.Take( 6 ) )}), {levelFiles.Count} level packages in {byArea.Count} areas → {scenes} scenes" );
		Log.Info( $"Package versions: {string.Join( ", ", versions.OrderByDescending( kv => kv.Value ).Select( kv => $"{kv.Key}×{kv.Value}" ) )}" );
		Log.Info( $"Areas: {string.Join( ", ", byArea.Select( g => $"{g.Key}({g.Count()})" ) )}" );
		LogInventory();
		IsMounted = true;
		return Task.CompletedTask;
	}

	static bool IsLevelCandidate( PackageFile f )
	{
		if ( Settings.AllPackagesAsMaps != 0 ) return f.Package.Exports.Any( e => e.ClassName.Equals( "Level", StringComparison.OrdinalIgnoreCase ) );
		if ( f.Stem.StartsWith( "L_", StringComparison.OrdinalIgnoreCase ) ) return true;
		return f.Path.EndsWith( ".umap", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>"L_Pub_FromBridge_Script" → "Pub"; anything else → its own stem.</summary>
	static string AreaOf( string stem )
	{
		var parts = stem.Split( '_' );
		if ( parts.Length >= 2 && parts[0].Equals( "L", StringComparison.OrdinalIgnoreCase ) ) return parts[1];
		return stem;
	}

	internal static string Sanitize( string s )
	{
		var chars = s.ToLowerInvariant().Select( c => char.IsLetterOrDigit( c ) || c == '.' || c == '-' ? c : '_' ).ToArray();
		return new string( chars );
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
			var folders = _packages.GroupBy( p => System.IO.Path.GetDirectoryName( p.Path )?.Replace( '\\', '/' ) ?? "" ).OrderByDescending( g => g.Count() ).Take( 8 ).Select( g => $"{g.Key}×{g.Count()}" );
			Log.Info( $"Package folders: {string.Join( " ", folders )}" );
			var biggest = _packages.OrderByDescending( p => p.Size ).Take( 8 ).Select( p => $"{p.Stem} ({p.Size >> 20} MB)" );
			Log.Info( $"Largest packages: {string.Join( ", ", biggest )}" );
#if PRECOMPILED
			if ( Settings.DumpFiles != 0 )
			{
				var dump = "mounts/Dishonored/dishonored_files.txt";
				File.WriteAllLines( dump, _packages.Select( p => $"{p.Path}\t{p.Size}\t{(p.Package is null ? p.Error : p.Package.ToString())}" ) );
				Log.Info( $"Wrote the package list to {dump}" );
			}
#endif
		}
		catch ( Exception e ) { Log.Warning( $"Inventory logging failed: {e.Message}" ); }
	}

	protected override void Shutdown()
	{
		lock ( _lock )
		{
			foreach ( var p in _packages ) p.Package?.Dispose();
			foreach ( var s in _tfcStreams.Values ) s.Dispose();
			_tfcStreams.Clear();
		}
		_packages.Clear(); _packagesByStem.Clear(); _textureCaches.Clear(); _meshPaths.Clear(); _meshPathByObject.Clear(); _objectsByFullName.Clear(); _objectsByName.Clear();
		MaterialCache.Clear(); TextureCache.Clear(); _missingNoted.Clear();
		base.Shutdown();
	}

	// ---- packages ---------------------------------------------------------------------------------------------

	/// <summary>Open (parse tables of) a package, once; null with <see cref="PackageFile.Error"/> set when it cannot be read.</summary>
	internal UnrealPackage OpenPackage( PackageFile file )
	{
		if ( file.Package is not null ) return file.Package;
		lock ( file )
		{
			if ( file.Package is not null ) return file.Package;
			if ( file.Error is not null ) return null;
			try
			{
				var stream = FileSystem.OpenRead( file.Path );
				file.Package = new UnrealPackage( file.Stem, stream );
			}
			catch ( Exception e ) { file.Error = e.Message; throw; }
			return file.Package;
		}
	}

	internal PackageFile FindPackage( string stem ) => _packagesByStem.TryGetValue( stem, out var f ) ? f : null;

	/// <summary>Package by name for cross-package references (imports), or null when there is no such file.</summary>
	internal UnrealPackage ResolvePackage( string stem )
	{
		var f = FindPackage( stem );
		if ( f is null ) return null;
		try { return OpenPackage( f ); } catch ( Exception ) { return null; }
	}

	/// <summary>Model mount path for a static mesh referenced from <paramref name="pkg"/>, or null when it is not registered.</summary>
	internal string MeshPathFor( UnrealPackage pkg, int objectIndex, out string reason )
	{
		reason = null;
		if ( objectIndex > 0 )
		{
			var key = $"{pkg.Name}|{pkg.FullName( objectIndex )}";
			if ( _meshPathByObject.TryGetValue( key, out var path ) ) return path;
			reason = $"export {pkg.FullName( objectIndex )} of {pkg.Name} is not a StaticMesh ({pkg.ClassOf( objectIndex )})";
			return null;
		}
		if ( objectIndex == 0 ) { reason = "no mesh"; return null; }
		var packageName = pkg.ImportPackage( objectIndex );
		var full = pkg.FullName( objectIndex );
		int dot = full.IndexOf( '.' );
		var inner = dot >= 0 ? full[(dot + 1)..] : full;
		if ( packageName is not null && _meshPathByObject.TryGetValue( $"{packageName}|{inner}", out var p2 ) ) return p2;
		// Fall back on a name-only match inside that package (outer chains occasionally differ between cook and import).
		var file = packageName is not null ? FindPackage( packageName ) : null;
		if ( file?.Package is not null )
		{
			var name = pkg.ObjectName( objectIndex );
			var e = file.Package.Exports.FirstOrDefault( x => x.ClassName == "StaticMesh" && x.ObjectName.Equals( name, StringComparison.OrdinalIgnoreCase ) );
			if ( e is not null && _meshPathByObject.TryGetValue( $"{file.Stem}|{file.Package.FullName( e.Index + 1 )}", out var p3 ) ) return p3;
			reason = $"{full}: not in {packageName}";
			return null;
		}
		// The source package is not a file: the mesh was cooked into some other package - find it by name.
		var (anyPkg, anyExport) = FindObjectAnywhere( pkg, objectIndex, "StaticMesh" );
		if ( anyExport is not null && _meshPathByObject.TryGetValue( $"{anyPkg.Name}|{anyPkg.FullName( anyExport.Index + 1 )}", out var p4 ) ) return p4;
		reason = file?.Package is not null ? $"{full}: not in {packageName}" : $"{full}: package {packageName ?? "?"} not found";
		return null;
	}

	/// <summary>
	/// Find the export an import refers to when its package is not a file: by full path (outer chain) anywhere, then by
	/// object name, preferring packages of the same area as the asking package, then non-DLC packages.
	/// </summary>
	internal (UnrealPackage Package, UExport Export) FindObjectAnywhere( UnrealPackage from, int objectIndex, string className )
	{
		if ( objectIndex >= 0 ) return (from, null);
		var full = from.FullName( objectIndex );
		int dot = full.IndexOf( '.' );
		var inner = dot >= 0 ? full[(dot + 1)..] : full;
		var name = from.ObjectName( objectIndex );
		className ??= from.ClassOf( objectIndex );

		List<(string Stem, int Export)> candidates = null;
		if ( _objectsByFullName.TryGetValue( full, out var a ) ) candidates = a;
		else if ( inner != full && _objectsByFullName.TryGetValue( inner, out var b ) ) candidates = b;
		else if ( _objectsByName.TryGetValue( name, out var c ) ) candidates = c;
		if ( candidates is null ) return (from, null);

		var area = AreaOf( from.Name );
		(UnrealPackage, UExport) best = (from, null);
		int bestScore = int.MinValue;
		foreach ( var (stem, index) in candidates )
		{
			var file = FindPackage( stem );
			if ( file?.Package is null ) continue;
			var e = file.Package.Exports[index];
			if ( className is not null && !e.ClassName.Equals( className, StringComparison.OrdinalIgnoreCase ) && !(className.EndsWith( "Material", StringComparison.OrdinalIgnoreCase ) && e.ClassName.Contains( "Material", StringComparison.OrdinalIgnoreCase )) ) continue;
			int score = 0;
			if ( stem.Equals( from.Name, StringComparison.OrdinalIgnoreCase ) ) score += 100;
			if ( AreaOf( stem ).Equals( area, StringComparison.OrdinalIgnoreCase ) ) score += 50;
			if ( !file.Path.Contains( "/DLC/", StringComparison.OrdinalIgnoreCase ) ) score += 10;
			if ( file.Package.FullName( index + 1 ).Equals( full, StringComparison.OrdinalIgnoreCase ) ) score += 5;
			if ( score > bestScore ) { bestScore = score; best = (file.Package, e); }
		}
		return best;
	}

	internal string MountedPath( string path ) => $"mount://{Ident}/{path}";

	// ---- texture caches -----------------------------------------------------------------------------------------

	internal byte[] ReadTextureCache( string stem, long offset, int size )
	{
		if ( !_textureCaches.TryGetValue( stem, out var path ) ) return null;
		lock ( _lock )
		{
			if ( !_tfcStreams.TryGetValue( stem, out var stream ) )
			{
				stream = FileSystem.OpenRead( path );
				_tfcStreams[stem] = stream;
			}
			if ( offset < 0 || offset + size > stream.Length ) throw new InvalidDataException( $"{stem}.tfc: {size} bytes at {offset} is outside the file ({stream.Length})" );
			stream.Position = offset;
			var buffer = new byte[size];
			int total = 0;
			while ( total < size ) { int n = stream.Read( buffer, total, size - total ); if ( n <= 0 ) break; total += n; }
			return buffer;
		}
	}

	// ---- diagnostics --------------------------------------------------------------------------------------------

	internal void NoteMissing( string what )
	{
		lock ( _missingNoted )
		{
			if ( _missingNoted.Count > 400 || !_missingNoted.Add( what ) ) return;
			if ( _missingNoted.Count <= 40 ) Log.Info( what );
		}
	}

	static int _materialLogBudget = 24;
	internal void NoteMaterial( MaterialInfo info, bool built )
	{
		lock ( _missingNoted )
		{
			_materialsBuilt++;
			if ( !built ) _materialsSkipped++;
			if ( info.Diffuse is not null ) _materialsWithDiffuse++;
			if ( info.Normal is not null ) _materialsWithNormal++;
			if ( _materialLogBudget > 0 )
			{
				_materialLogBudget--;
				Log.Info( $"material {info.Chain}: {info.BlendMode}{(info.TwoSided ? " two-sided" : "")}, textures [{string.Join( ", ", info.Textures.Take( 6 ) )}] → diffuse {info.Diffuse?.TextureName ?? "-"}, normal {info.Normal?.TextureName ?? "-"}, spec {info.Specular?.TextureName ?? "-"}, opacity {info.Opacity?.TextureName ?? "-"}" );
			}
			if ( _materialsBuilt % 200 == 0 ) Log.Info( $"materials: {_materialsBuilt} resolved, {_materialsWithDiffuse} with a diffuse, {_materialsWithNormal} with a normal map, {_materialsSkipped} skipped" );
		}
	}
}
