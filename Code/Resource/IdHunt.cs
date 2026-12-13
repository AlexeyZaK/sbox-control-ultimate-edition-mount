using System.Buffers.Binary;
using System.Diagnostics;
using Control.Formats;

namespace Control.Resource;

/// <summary>
/// Finds where a level's <c>r::ResourceID</c>s are defined when they are not a hash of the package path. Searches the
/// ids as raw little-endian u64 in: the heads of every <c>.binfbx</c> / <c>.binpx</c> / <c>.binapx</c> (a resource may
/// carry its own id), the <c>.packmeta</c> files next to the packages, and the small global tables
/// (<c>data/global</c>, <c>data/metadata</c>, <c>data/globaldb</c>). Also checks the 32-bit halves of the ids against
/// the two unknown u32s of each package directory entry and against CRC-32 of the path. Every hit inside a file
/// becomes a candidate mapping id → file.
/// </summary>
public sealed class IdHunt( ControlMount host, HashSet<ulong> ids )
{
	public readonly Dictionary<ulong, string> Table = new();
	public readonly List<string> Report = new();

	public const int HeadBytes = 24 * 1024;

	public void Run( TimeSpan budget )
	{
		var watch = Stopwatch.StartNew();
		var halves = new HashSet<uint>();
		foreach ( var id in ids ) { halves.Add( (uint)id ); halves.Add( (uint)(id >> 32) ); }

		// 1. Directory entry extras and CRC-32 of the paths vs the 32-bit halves.
		int extraHits = 0, crcHits = 0, dirIdHits = 0, entries = 0;
		foreach ( var path in host.AllPaths )
		{
			if ( !host.TryGetEntry( path, out var e ) ) continue;
			entries++;
			if ( e.Extra is { Length: 16 } )
			{
				uint x = BinaryPrimitives.ReadUInt32LittleEndian( e.Extra ), y = BinaryPrimitives.ReadUInt32LittleEndian( e.Extra.AsSpan( 12 ) );
				if ( halves.Contains( x ) || halves.Contains( y ) ) extraHits++;
			}
			if ( halves.Contains( Crc32.Compute( path.ToLowerInvariant() ) ) ) crcHits++;
			if ( ids.Contains( e.Id ) ) dirIdHits++;
		}
		Report.Add( $"halves vs directory extras: {extraHits} entries, crc32(path) vs halves: {crcHits}, directory ids: {dirIdHits} (of {entries})" );

		// 2. Heads of mesh/physics files.
		var hitsByExt = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var offsets = new Dictionary<int, int>();
		int scanned = 0;
		foreach ( var ext in new[] { ".binfbx", ".binpx", ".binapx", ".binskeleton" } )
		{
			foreach ( var path in host.PathsWithExtension( ext ) )
			{
				if ( watch.Elapsed > budget ) break;
				if ( !host.TryGetEntry( path, out var e ) ) continue;
				byte[] head;
				try { head = host.ReadEntryHead( e, HeadBytes ); } catch ( Exception ) { continue; }
				scanned++;
				int firstHit = ScanU64( head, ids, h => { Table.TryAdd( h, path ); } );
				if ( firstHit >= 0 )
				{
					hitsByExt[ext] = hitsByExt.GetValueOrDefault( ext ) + 1;
					int bucket = firstHit < 64 ? firstHit : (firstHit / 256) * 256;
					offsets[bucket] = offsets.GetValueOrDefault( bucket ) + 1;
				}
			}
		}
		// 2b. Path-like strings inside binfbx heads (source paths): hash them every way against the ids.
		var stringHits = new Dictionary<string, int>();
		var stringSamples = new List<string>();
		int stringsTried = 0;
		foreach ( var path in host.PathsWithExtension( ".binfbx" ).Take( 400 ) )
		{
			if ( watch.Elapsed > budget || !host.TryGetEntry( path, out var e ) ) break;
			byte[] head;
			try { head = host.ReadEntryHead( e, HeadBytes ); } catch ( Exception ) { continue; }
			foreach ( var fs in StringScanner.Scan( head, 8 ) )
			{
				var str = fs.Value;
				if ( !(str.Contains( '\\' ) || str.Contains( '/' ) || str.Contains( '.' )) ) continue;
				if ( stringSamples.Count < 6 && !stringSamples.Contains( str ) ) stringSamples.Add( str );
				stringsTried++;
				foreach ( var variant in new[] { str, str.ToLowerInvariant(), str.Replace( '\\', '/' ).ToLowerInvariant(), str.Replace( '/', '\\' ).ToLowerInvariant() } )
				{
					foreach ( var bytes in new[] { System.Text.Encoding.ASCII.GetBytes( variant ), System.Text.Encoding.Unicode.GetBytes( variant ), RidResolver.Fold( variant, 0x20 ) } )
					{
						foreach ( var (name, fn) in RidResolver.Algorithms )
						{
							ulong h; try { h = fn( bytes ); } catch ( Exception ) { continue; }
							if ( h == 0 || !ids.Contains( h ) ) continue;
							var key = $"{name} ({(bytes.Length == variant.Length ? "ascii" : "utf16")} '{variant[..Math.Min( 24, variant.Length )]}…')";
							stringHits[key] = stringHits.GetValueOrDefault( key ) + 1;
							Table.TryAdd( h, path );
						}
					}
				}
			}
		}
		Report.Add( $"binfbx head strings: {stringsTried} tried, e.g. {string.Join( " | ", stringSamples )}; hits: {(stringHits.Count == 0 ? "none" : string.Join( ", ", stringHits.OrderByDescending( kv => kv.Value ).Take( 5 ).Select( kv => $"{kv.Key}×{kv.Value}" ) ))}" );

		Report.Add( $"file heads: {scanned} scanned in {watch.Elapsed.TotalSeconds:0.0}s, files containing an id: {string.Join( " ", hitsByExt.Select( kv => $"{kv.Key}×{kv.Value}" ) )}; first-hit offsets: {string.Join( " ", offsets.OrderByDescending( kv => kv.Value ).Take( 6 ).Select( kv => $"@{kv.Key}×{kv.Value}" ) )}" );

		// 3. packmeta files and global tables.
		foreach ( var pm in host.PackMetaFiles() )
		{
			if ( watch.Elapsed > budget ) break;
			try
			{
				var bytes = host.FileSystem.ReadAllBytes( pm );
				int hits = 0;
				ScanU64( bytes, ids, _ => hits++ );
				var strings = StringScanner.Scan( bytes.AsSpan( 0, Math.Min( bytes.Length, 1 << 20 ) ), 8 ).Where( s => s.Value.Contains( '/' ) || s.Value.Contains( '\\' ) || s.Value.Contains( '.' ) ).Take( 5 ).Select( s => s.Value );
				Report.Add( $"{System.IO.Path.GetFileName( pm )}: {bytes.Length} bytes, {hits} id hits, head {Convert.ToHexString( bytes.AsSpan( 0, Math.Min( 48, bytes.Length ) ) )}, strings {string.Join( " | ", strings )}" );
			}
			catch ( Exception e ) { Report.Add( $"{pm}: {e.Message}" ); }
		}

		foreach ( var path in host.AllPaths.Where( p => p.StartsWith( "data/global/", StringComparison.OrdinalIgnoreCase ) || p.StartsWith( "data/metadata/", StringComparison.OrdinalIgnoreCase ) || p.StartsWith( "data/globaldb/", StringComparison.OrdinalIgnoreCase ) ).ToList() )
		{
			if ( watch.Elapsed > budget ) break;
			if ( !host.TryGetEntry( path, out var e ) || e.Length > 64 << 20 ) continue;
			try
			{
				var bytes = host.ReadEntry( e );
				int hits = 0;
				ScanU64( bytes, ids, _ => hits++ );
				if ( hits > 0 ) Report.Add( $"{path}: {bytes.Length} bytes, {hits} id hits, head {Convert.ToHexString( bytes.AsSpan( 0, Math.Min( 32, bytes.Length ) ) )}" );
			}
			catch ( Exception ) { }
		}

		Report.Add( $"id hunt done in {watch.Elapsed.TotalSeconds:0.0}s: {Table.Count} ids mapped to files" );
	}

	/// <summary>Byte-aligned scan for any id; returns the offset of the first hit or -1.</summary>
	static int ScanU64( ReadOnlySpan<byte> data, HashSet<ulong> ids, Action<ulong> onHit )
	{
		int first = -1;
		for ( int i = 0; i + 8 <= data.Length; i++ )
		{
			ulong v = BinaryPrimitives.ReadUInt64LittleEndian( data[i..] );
			if ( v == 0 || v == ulong.MaxValue || !ids.Contains( v ) ) continue;
			if ( first < 0 ) first = i;
			onHit( v );
		}
		return first;
	}
}
