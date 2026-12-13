using System.Buffers.Binary;

namespace Control.Formats;

/// <summary>
/// RMDL level container (<c>data/worlds/**/*.rmdl</c>): magic, directory length, then the parts back to back, with a
/// directory of (length, name) at the very end. Ported from control-unpack's rmdl.py. The parts themselves are
/// Northlight serialised objects (see <see cref="TaggedBlob"/>) whose schema is not publicly documented.
/// </summary>
public sealed class RmdlFile
{
	public const uint Magic = 0x4C444D52; // "RMDL"

	public readonly record struct Part( string Name, int Offset, int Length )
	{
		public string Extension => System.IO.Path.GetExtension( Name ).ToLowerInvariant();
	}

	public byte[] Data { get; private set; }
	public List<Part> Parts { get; } = new();

	public static bool LooksLike( ReadOnlySpan<byte> data ) => data.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian( data ) == Magic;

	public static RmdlFile Parse( byte[] data )
	{
		if ( !LooksLike( data ) ) throw new FormatException( "rmdl: bad magic" );

		var file = new RmdlFile { Data = data };
		int directoryLength = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( 4 ) );
		if ( directoryLength < 4 || directoryLength > data.Length - 8 ) throw new FormatException( $"rmdl: bad directory length {directoryLength}" );

		var r = new ByteReader( data, data.Length - directoryLength );
		int count = r.I32();
		if ( count < 0 || count > 1 << 20 ) throw new FormatException( $"rmdl: implausible part count {count}" );

		int offset = 8;
		for ( int i = 0; i < count; i++ )
		{
			int length = r.I32();
			var name = r.LpString( 4096 );
			if ( length < 0 || offset + (long)length > data.Length - directoryLength )
				throw new FormatException( $"rmdl: part {i} '{name}' out of range" );
			file.Parts.Add( new Part( name, offset, length ) );
			offset += length;
		}

		return file;
	}

	public ReadOnlySpan<byte> GetPart( Part part ) => Data.AsSpan( part.Offset, part.Length );
	public byte[] GetPartBytes( Part part ) => GetPart( part ).ToArray();
	public Part? Find( string name ) => Parts.Cast<Part?>().FirstOrDefault( p => string.Equals( p.Value.Name, name, StringComparison.OrdinalIgnoreCase ) );
}
