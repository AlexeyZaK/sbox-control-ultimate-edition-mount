namespace Gta4.Formats;

/// <summary>One file inside an IMG archive.</summary>
public sealed class ImgEntry
{
	public ImgArchive Archive;
	public string Name = "";          // as stored, e.g. "manhat01_tjunc.wdr"
	public int ResourceType;          // 0x01 generic, 0x08 texture dictionary, 0x20 bounds, 0x6E drawable, ...
	public long Offset;               // bytes
	public int Size;                  // bytes to read (padded to the sector for resources)
	public int DeclaredSize;          // the table's size field (for resources this holds flags rather than a byte count)

	public string Extension => System.IO.Path.GetExtension( Name ).ToLowerInvariant();
	public string Stem => System.IO.Path.GetFileNameWithoutExtension( Name );
	public override string ToString() => $"{Archive.Path}:{Name}";
}

/// <summary>
/// GTA IV's version 3 CD image: a 20-byte header, a table of 16-byte entries followed by the NUL-separated names,
/// then the files on 2048-byte sectors. The header and table are usually AES-encrypted (see <see cref="ArchiveKey"/>).
/// </summary>
public sealed class ImgArchive
{
	public const uint Magic = 0xA94E2A52;
	const int Sector = 2048;

	public string Path { get; private set; } = "";
	public bool Encrypted { get; private set; }
	public List<ImgEntry> Entries { get; } = new();

	public static ImgArchive Parse( string path, Stream stream, ArchiveKey key )
	{
		var img = new ImgArchive { Path = path };
		var header = new byte[20];
		ReadExactly( stream, header, 0, 20 );

		uint magic = Bin.U32( header, 0 );
		if ( magic != Magic )
		{
			if ( key is null ) throw new InvalidDataException( $"{path}: encrypted archive and no key" );
			key.Decrypt( header );
			magic = Bin.U32( header, 0 );
			img.Encrypted = true;
			if ( magic != Magic ) throw new InvalidDataException( $"{path}: not a GTA IV IMG (magic 0x{magic:X8} after decryption)" );
		}

		uint version = Bin.U32( header, 4 );
		int count = Bin.I32( header, 8 );
		int tableSize = Bin.I32( header, 12 );
		int itemSize = Bin.U16( header, 16 );
		if ( version != 3 ) throw new InvalidDataException( $"{path}: IMG version {version}, expected 3" );
		if ( itemSize != 16 ) throw new InvalidDataException( $"{path}: table item size {itemSize}, expected 16" );
		if ( count < 0 || count > 1_000_000 || tableSize < count * 16 ) throw new InvalidDataException( $"{path}: implausible table ({count} items, {tableSize} bytes)" );

		var table = new byte[tableSize];
		ReadExactly( stream, table, 0, tableSize );
		if ( img.Encrypted ) key.Decrypt( table );

		int namesAt = count * 16;
		int nameCursor = namesAt;
		for ( int i = 0; i < count; i++ )
		{
			int o = i * 16;
			var e = new ImgEntry
			{
				Archive = img,
				DeclaredSize = Bin.I32( table, o ),
				ResourceType = Bin.I32( table, o + 4 ),
				Offset = (long)Bin.U32( table, o + 8 ) * Sector,
			};
			int usedBlocks = Bin.U16( table, o + 12 );
			int padded = usedBlocks * Sector;
			// Generic files store their byte size; resources store their memory flags there, so the sector count is the truth.
			e.Size = e.DeclaredSize > 0 && e.DeclaredSize <= padded ? e.DeclaredSize : padded;

			if ( nameCursor < table.Length )
			{
				e.Name = Bin.CString( table, nameCursor, table.Length - nameCursor );
				nameCursor += e.Name.Length + 1;
			}
			img.Entries.Add( e );
		}

		return img;
	}

	public static byte[] Read( Stream stream, ImgEntry entry )
	{
		if ( !stream.CanSeek ) throw new NotSupportedException( "IMG stream must be seekable" );
		stream.Seek( entry.Offset, SeekOrigin.Begin );
		var bytes = new byte[entry.Size];
		int total = 0;
		while ( total < bytes.Length )
		{
			int n = stream.Read( bytes, total, bytes.Length - total );
			if ( n <= 0 ) break;
			total += n;
		}
		return total == bytes.Length ? bytes : bytes[..total];
	}

	static void ReadExactly( Stream s, byte[] buffer, int offset, int count )
	{
		int total = 0;
		while ( total < count )
		{
			int n = s.Read( buffer, offset + total, count - total );
			if ( n <= 0 ) throw new EndOfStreamException();
			total += n;
		}
	}
}
