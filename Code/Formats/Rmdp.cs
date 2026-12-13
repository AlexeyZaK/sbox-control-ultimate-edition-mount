using System;
using System.Collections.Generic;
using System.IO;

namespace Control.Formats;

/// <summary>
/// One file inside an RMDP package: where its bytes live in the big .rmdp blob.
/// </summary>
public sealed class RmdpEntry
{
	/// <summary>Forward-slash path inside the package, e.g. "data/objects/characters/intermediate/jesse.binfbx".</summary>
	public string Path { get; init; }
	public long Offset { get; init; }
	public long Length { get; init; }
	public RmdpPackage Package { get; init; }
	/// <summary>The 64-bit id stored first in the directory entry — the engine's r::ResourceID of this file.</summary>
	public ulong Id { get; init; }
	/// <summary>The 16 trailing bytes of the directory entry (unknown: timestamp / checksum?).</summary>
	public byte[] Extra { get; init; }

	public string Extension => System.IO.Path.GetExtension( Path ).ToLowerInvariant();
	public string FileName => System.IO.Path.GetFileName( Path );

	public override string ToString() => $"{Package?.Name}:{Path} @{Offset} ({Length} bytes)";
}

/// <summary>
/// Northlight "Pack 1" archive as used by Control: a <c>.bin</c> directory, a <c>.rmdp</c> blob of concatenated file
/// contents and a <c>.packmeta</c> we don't need. Layout ported from profMagija/control-unpack (rmdp.py + file_formats.md).
///
/// <code>
/// u8     endian flag (0 = little endian / PC, anything else = big endian console build)
/// i32    version
/// i32    directory count
/// i32    file count
/// u8[0x90] unknown
/// dir_info[dirs]   { i64 id; i64 parent; i32 zero; i64 nameOffset; i32 zero; i64 unk; i64 unk }            48 bytes
/// file_info[files] { i64 id; i64 dir; i32 zero; i64 nameOffset; i64 dataOffset; i64 dataLength; u8[16] }   60 bytes
/// u8[44]  mostly 0xFF
/// names   NUL terminated, addressed by nameOffset relative to the start of this block
/// </code>
/// </summary>
public sealed class RmdpPackage
{
	public const int HeaderSize = 0x9D;
	public const int DirEntrySize = 48;
	public const int FileEntrySize = 60;
	public const int NameBlockGap = 44;

	/// <summary>Package name without extension, e.g. "ep100-000-generic".</summary>
	public string Name { get; private set; }
	/// <summary>Path of the .bin directory file, in whatever filesystem the caller uses.</summary>
	public string BinPath { get; private set; }
	/// <summary>Path of the .rmdp data blob.</summary>
	public string DataPath { get; private set; }
	public int Version { get; private set; }
	public bool BigEndian { get; private set; }
	public IReadOnlyList<RmdpEntry> Entries => _entries;

	readonly List<RmdpEntry> _entries = new();

	/// <summary>Platform packages ("-pc") override the generic ones, so sort them last when merging.</summary>
	public bool IsPlatformSpecific => Name.EndsWith( "-pc", StringComparison.OrdinalIgnoreCase )
		|| ("/" + DataPath.Replace( '\\', '/' )).Contains( "/data_pc/", StringComparison.OrdinalIgnoreCase );

	public static RmdpPackage Parse( string binPath, string dataPath, byte[] bin )
	{
		if ( bin is null || bin.Length < HeaderSize + NameBlockGap )
			throw new FormatException( $"{binPath}: too small to be an RMDP directory" );

		var package = new RmdpPackage
		{
			Name = Path.GetFileNameWithoutExtension( binPath ),
			BinPath = binPath,
			DataPath = dataPath,
		};

		var reader = new ByteReader( bin );
		package.BigEndian = reader.U8() != 0;
		reader.BigEndian = package.BigEndian;

		package.Version = reader.I32();
		int dirCount = reader.I32();
		int fileCount = reader.I32();

		if ( dirCount < 0 || fileCount < 0 || dirCount > 1_000_000 || fileCount > 10_000_000 )
			throw new FormatException( $"{binPath}: implausible counts (dirs {dirCount}, files {fileCount}); wrong endianness or not an RMDP .bin" );

		long tableBytes = (long)dirCount * DirEntrySize + (long)fileCount * FileEntrySize;
		if ( HeaderSize + tableBytes + NameBlockGap > bin.Length )
			throw new FormatException( $"{binPath}: directory tables run past the end of the file" );

		reader.Seek( HeaderSize );

		var dirParent = new long[dirCount];
		var dirNameOffset = new long[dirCount];
		for ( int i = 0; i < dirCount; i++ )
		{
			reader.I64();                   // id-ish, sometimes -1
			dirParent[i] = reader.I64();
			reader.I32();                   // zero
			dirNameOffset[i] = reader.I64();
			reader.I32();                   // zero
			reader.I64();
			reader.I64();
		}

		var fileDir = new long[fileCount];
		var fileNameOffset = new long[fileCount];
		var fileOffset = new long[fileCount];
		var fileLength = new long[fileCount];
		var fileId = new ulong[fileCount];
		var fileExtra = new byte[fileCount][];
		for ( int i = 0; i < fileCount; i++ )
		{
			fileId[i] = (ulong)reader.I64();  // resource id
			fileDir[i] = reader.I64();
			reader.I32();                   // zero
			fileNameOffset[i] = reader.I64();
			fileOffset[i] = reader.I64();
			fileLength[i] = reader.I64();
			fileExtra[i] = reader.Bytes( 16 );
		}

		reader.Skip( NameBlockGap );
		int namesStart = reader.Position;

		// Resolve directory full names. Parents are usually earlier in the table, but don't rely on it.
		var dirFull = new string[dirCount];
		var resolving = new bool[dirCount];

		string ResolveDir( int index, int depth )
		{
			if ( index < 0 || index >= dirCount ) return "";
			if ( dirFull[index] is not null ) return dirFull[index];
			if ( resolving[index] || depth > 256 ) throw new FormatException( $"{binPath}: cyclic directory parent chain at {index}" );

			resolving[index] = true;
			string full;
			if ( dirNameOffset[index] == -1 )
			{
				full = ""; // root
			}
			else
			{
				var name = reader.CStringAt( namesStart + dirNameOffset[index] ).Replace( '\\', '/' ).Trim( '/' );
				var parentIndex = dirParent[index];
				var parentFull = parentIndex >= 0 && parentIndex < dirCount ? ResolveDir( (int)parentIndex, depth + 1 ) : "";
				full = string.IsNullOrEmpty( parentFull ) ? name : $"{parentFull}/{name}";
			}
			resolving[index] = false;
			dirFull[index] = full;
			return full;
		}

		for ( int i = 0; i < dirCount; i++ ) ResolveDir( i, 0 );

		package._entries.Capacity = fileCount;
		for ( int i = 0; i < fileCount; i++ )
		{
			if ( fileNameOffset[i] < 0 ) continue;
			var name = reader.CStringAt( namesStart + fileNameOffset[i] ).Replace( '\\', '/' ).Trim( '/' );
			if ( name.Length == 0 ) continue;
			if ( fileOffset[i] < 0 || fileLength[i] < 0 ) continue;

			var dir = fileDir[i] >= 0 && fileDir[i] < dirCount ? dirFull[fileDir[i]] : "";
			var path = string.IsNullOrEmpty( dir ) ? name : $"{dir}/{name}";

			package._entries.Add( new RmdpEntry
			{
				Path = path,
				Offset = fileOffset[i],
				Length = fileLength[i],
				Package = package,
				Id = fileId[i],
				Extra = fileExtra[i],
			} );
		}

		return package;
	}

	/// <summary>
	/// Read one entry out of an already opened .rmdp stream. The stream is positioned by the caller's lock discipline;
	/// we seek when we can and skip forward when we can't.
	/// </summary>
	public static byte[] ReadEntry( Stream rmdp, RmdpEntry entry )
	{
		if ( entry.Length > int.MaxValue ) throw new InvalidDataException( $"{entry}: entry too large to load into memory" );

		if ( rmdp.CanSeek )
		{
			rmdp.Seek( entry.Offset, SeekOrigin.Begin );
		}
		else
		{
			long toSkip = entry.Offset - rmdp.Position;
			if ( toSkip < 0 ) throw new InvalidDataException( $"{entry}: stream is not seekable and already past the entry" );
			Span<byte> scratch = stackalloc byte[8192];
			while ( toSkip > 0 )
			{
				int read = rmdp.Read( scratch[..(int)Math.Min( scratch.Length, toSkip )] );
				if ( read <= 0 ) throw new EndOfStreamException();
				toSkip -= read;
			}
		}

		var bytes = new byte[(int)entry.Length];
		int total = 0;
		while ( total < bytes.Length )
		{
			int read = rmdp.Read( bytes, total, bytes.Length - total );
			if ( read <= 0 ) throw new EndOfStreamException( $"{entry}: unexpected end of .rmdp" );
			total += read;
		}
		return bytes;
	}
}
