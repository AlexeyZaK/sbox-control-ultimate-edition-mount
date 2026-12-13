using System;
using System.Buffers.Binary;
using System.Text;

namespace Control.Formats;

/// <summary>
/// Minimal forward reader over a byte array. Everything in Northlight's PC data is little endian;
/// the RMDP directory can also be big endian (console builds) so that reader has its own flag.
/// Engine independent: nothing in Formats/ references Sandbox so the parsers can be unit tested standalone.
/// </summary>
public sealed class ByteReader
{
	readonly byte[] _data;
	public int Position;
	public bool BigEndian;

	public ByteReader( byte[] data, int position = 0 )
	{
		_data = data ?? throw new ArgumentNullException( nameof( data ) );
		Position = position;
	}

	public int Length => _data.Length;
	public int Remaining => _data.Length - Position;
	public byte[] Buffer => _data;

	void Need( int count )
	{
		if ( count < 0 || Position + count > _data.Length )
			throw new FormatException( $"Read past end of data at {Position} (+{count}, length {_data.Length})" );
	}

	public void Skip( int count ) { Need( count ); Position += count; }
	public void Seek( int position ) { if ( position < 0 || position > _data.Length ) throw new FormatException( $"Seek out of range: {position}" ); Position = position; }

	public byte U8() { Need( 1 ); return _data[Position++]; }
	public sbyte I8() => (sbyte)U8();

	public ushort U16()
	{
		Need( 2 );
		var span = _data.AsSpan( Position, 2 );
		Position += 2;
		return BigEndian ? BinaryPrimitives.ReadUInt16BigEndian( span ) : BinaryPrimitives.ReadUInt16LittleEndian( span );
	}
	public short I16() => (short)U16();

	public uint U32()
	{
		Need( 4 );
		var span = _data.AsSpan( Position, 4 );
		Position += 4;
		return BigEndian ? BinaryPrimitives.ReadUInt32BigEndian( span ) : BinaryPrimitives.ReadUInt32LittleEndian( span );
	}
	public int I32() => (int)U32();

	public ulong U64()
	{
		Need( 8 );
		var span = _data.AsSpan( Position, 8 );
		Position += 8;
		return BigEndian ? BinaryPrimitives.ReadUInt64BigEndian( span ) : BinaryPrimitives.ReadUInt64LittleEndian( span );
	}
	public long I64() => (long)U64();

	public float F32()
	{
		Need( 4 );
		var span = _data.AsSpan( Position, 4 );
		Position += 4;
		return BigEndian ? BinaryPrimitives.ReadSingleBigEndian( span ) : BinaryPrimitives.ReadSingleLittleEndian( span );
	}

	public float[] F32Array( int count )
	{
		if ( count < 0 || count > Remaining / 4 ) throw new FormatException( $"Bad float array count {count} at {Position}" );
		var result = new float[count];
		for ( int i = 0; i < count; i++ ) result[i] = F32();
		return result;
	}

	public uint[] U32Array( int count )
	{
		if ( count < 0 || count > Remaining / 4 ) throw new FormatException( $"Bad uint array count {count} at {Position}" );
		var result = new uint[count];
		for ( int i = 0; i < count; i++ ) result[i] = U32();
		return result;
	}

	public byte[] Bytes( int count )
	{
		Need( count );
		var result = new byte[count];
		System.Buffer.BlockCopy( _data, Position, result, 0, count );
		Position += count;
		return result;
	}

	/// <summary>
	/// FBX style length prefixed string: uint32 byte count, then the characters. A trailing NUL may be
	/// included in the count (Remedy does both), so it is stripped.
	/// </summary>
	public string LpString( int maxLength = 1 << 20 )
	{
		var length = I32();
		if ( length < 0 || length > maxLength || length > Remaining )
			throw new FormatException( $"Bad string length {length} at {Position - 4}" );

		var span = _data.AsSpan( Position, length );
		Position += length;

		while ( span.Length > 0 && span[^1] == 0 ) span = span[..^1];
		return Encoding.UTF8.GetString( span );
	}

	/// <summary>NUL terminated string at an absolute offset (does not move the cursor).</summary>
	public string CStringAt( long offset )
	{
		if ( offset < 0 || offset >= _data.Length ) throw new FormatException( $"String offset out of range: {offset}" );
		int start = (int)offset;
		int end = start;
		while ( end < _data.Length && _data[end] != 0 ) end++;
		return Encoding.UTF8.GetString( _data, start, end - start );
	}
}
