namespace Gta4.Formats;

/// <summary>
/// A drawable dictionary (<c>.wdd</c>): <c>pgDictionary&lt;gtaDrawable&gt;</c> - the same dictionary header as a texture
/// dictionary, with each entry a complete drawable. Entries are identified only by the hash of their model name.
/// </summary>
public static class WddFile
{
	/// <summary>Name hashes and system offsets of the entries, without decoding the drawables.</summary>
	public static List<(uint Hash, int Offset)> Entries( RscFile rsc )
	{
		var result = new List<(uint, int)>();
		var (hashAt, hashCount) = rsc.SimpleCollection( 0x10 );
		var entries = rsc.PointerCollection( 0x18 );
		for ( int i = 0; i < entries.Length; i++ )
		{
			uint hash = i < hashCount ? Bin.U32( rsc.System, hashAt + i * 4 ) : 0;
			result.Add( (hash, entries[i]) );
		}
		return result;
	}

	public static WdrFile Drawable( RscFile rsc, uint hash )
	{
		foreach ( var (h, offset) in Entries( rsc ) )
			if ( h == hash && offset >= 0 ) return WdrFile.Parse( rsc, offset );
		throw new InvalidDataException( $"drawable 0x{hash:X8} not in the dictionary" );
	}
}
