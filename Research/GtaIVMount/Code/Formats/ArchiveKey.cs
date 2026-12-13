using System.Security.Cryptography;

namespace Gta4.Formats;

/// <summary>
/// GTA IV encrypts archive directories (and nothing else we need) with AES-256 in ECB mode, applied sixteen times per
/// 16-byte block; a trailing partial block is left in the clear. The 32-byte key is not shipped with this mount - it
/// is read at run time from the player's own <c>GTAIV.exe</c> / <c>EFLC.exe</c>, found either at one of the offsets the
/// community documented per game build or by scanning the executable for the block whose SHA-1 matches the published
/// fingerprint. It only ever lives in memory.
/// </summary>
public sealed class ArchiveKey
{
	/// <summary>SHA-1 of the correct key (documented on the GTAMods wiki, used only to verify a candidate).</summary>
	static readonly byte[] KeySha1 = Convert.FromHexString( "DEA375EF1E6EF2223A1221C2C575C47BF17EFA5E" );

	/// <summary>Known key offsets per build of GTAIV.exe / EFLC.exe (file offsets).</summary>
	static readonly int[] KnownOffsets =
	{
		0xC5B73C, // 1.2.0.59 (Complete Edition, current Steam build)
		0xC5B33C, // 1.2.0.43
		0xC95FD8, // 1.0.8.0
		0xBE7540, // 1.0.7.0
		0xBE6540, // 1.0.6.0
		0xB7AEF4, // 1.0.4.0
		0xB75C9C, // 1.0.3.0
		0xB56BC4, // 1.0.2.0
		0xB607C4, // 1.0.1.0
		0xA94204, // 1.0.0.0
		0xB5B65C, // 1.0.0.1 RU
		0xB569F4, // 1.0.1.1 RU
		0xC705E0, // EFLC 1.1.1.0
		0xBEF028, // EFLC 1.1.2.0
	};

	readonly Aes _aes;
	readonly object _lock = new();

	public string Source { get; }

	ArchiveKey( byte[] key, string source )
	{
		_aes = Aes.Create();
		_aes.Key = key;
		_aes.Mode = CipherMode.ECB;
		_aes.Padding = PaddingMode.None;
		Source = source;
	}

	/// <summary>A key that is not checked against the fingerprint - for the synthetic archives in Tests/ only.</summary>
	internal static ArchiveKey Unverified( byte[] key, string source = "test" ) => new( key, source );

	/// <summary>Try the executable bytes: known offsets first, then a 4-byte-aligned scan. Null if nothing verifies.</summary>
	public static ArchiveKey FromExecutable( byte[] exe, string name )
	{
		if ( exe is null || exe.Length < 64 ) return null;
		Span<byte> hash = stackalloc byte[20];

		foreach ( var offset in KnownOffsets )
		{
			if ( offset + 32 > exe.Length ) continue;
			if ( Matches( exe.AsSpan( offset, 32 ), hash ) ) return new ArchiveKey( exe.AsSpan( offset, 32 ).ToArray(), $"{name} @ 0x{offset:X}" );
		}

		// Unknown build: scan. ~7M hashes for a 28 MB exe; a few seconds, once per session.
		for ( int offset = 0; offset + 32 <= exe.Length; offset += 4 )
		{
			if ( Matches( exe.AsSpan( offset, 32 ), hash ) ) return new ArchiveKey( exe.AsSpan( offset, 32 ).ToArray(), $"{name} @ 0x{offset:X} (scanned)" );
		}
		return null;
	}

	static bool Matches( ReadOnlySpan<byte> candidate, Span<byte> hash )
	{
		// Cheap rejection first: the key is not a run of zeros or text.
		int zeros = 0;
		foreach ( var b in candidate ) if ( b == 0 ) zeros++;
		if ( zeros > 8 ) return false;
		SHA1.HashData( candidate, hash );
		return hash.SequenceEqual( KeySha1 );
	}

	/// <summary>Decrypt in place: every full 16-byte block, sixteen rounds; the tail stays as is.</summary>
	public void Decrypt( Span<byte> data )
	{
		int blocks = data.Length / 16;
		if ( blocks == 0 ) return;
		var buffer = data[..(blocks * 16)].ToArray();
		lock ( _lock )
		{
			for ( int round = 0; round < 16; round++ )
			{
				int n = _aes.DecryptEcb( buffer, buffer, PaddingMode.None );
				if ( n != buffer.Length ) throw new InvalidDataException( "AES produced a short block" );
			}
		}
		buffer.AsSpan().CopyTo( data );
	}
}
