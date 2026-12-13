using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Control.Formats;

public enum DdsPixelFormat
{
	Unknown,
	BC1,     // DXT1
	BC2,     // DXT3
	BC3,     // DXT5
	BC4,     // ATI1
	BC5,     // ATI2 (normal maps)
	BC6H,
	BC7,
	RGBA8,
	BGRA8,
	BGRX8,
	RGB8,    // 24 bit, converted to RGBA8 on load
	R8,
}

/// <summary>
/// DirectDraw Surface header parser (legacy FourCC and DX10 extended headers). Control's <c>.tex</c> files are plain DDS;
/// control-unpack's texco.py only handled BC1/BC4 by decoding on the CPU, we instead hand the compressed blocks to the GPU.
/// </summary>
public sealed class DdsImage
{
	public const uint Magic = 0x20534444; // "DDS "
	const uint FourCcDx10 = 0x30315844;   // "DX10"
	const uint FourCcDxt1 = 0x31545844;
	const uint FourCcDxt2 = 0x32545844;
	const uint FourCcDxt3 = 0x33545844;
	const uint FourCcDxt4 = 0x34545844;
	const uint FourCcDxt5 = 0x35545844;
	const uint FourCcAti1 = 0x31495441;
	const uint FourCcAti2 = 0x32495441;
	const uint FourCcBc4U = 0x55344342;
	const uint FourCcBc5U = 0x55354342;

	const uint DdpfAlphaPixels = 0x1;
	const uint DdpfFourCc = 0x4;
	const uint DdpfRgb = 0x40;
	const uint DdpfLuminance = 0x20000;
	const uint Ddscaps2Cubemap = 0x200;
	const uint Ddscaps2Volume = 0x200000;

	public int Width { get; private set; }
	public int Height { get; private set; }
	public int Depth { get; private set; } = 1;
	public int MipCount { get; private set; } = 1;
	public int ArraySize { get; private set; } = 1;
	public bool IsCubemap { get; private set; }
	public bool IsVolume { get; private set; }
	public bool IsSrgb { get; private set; }
	public DdsPixelFormat Format { get; private set; }
	public uint DxgiFormat { get; private set; }
	public int DataOffset { get; private set; }
	public byte[] Data { get; private set; }

	public bool IsBlockCompressed => Format is DdsPixelFormat.BC1 or DdsPixelFormat.BC2 or DdsPixelFormat.BC3 or DdsPixelFormat.BC4 or DdsPixelFormat.BC5 or DdsPixelFormat.BC6H or DdsPixelFormat.BC7;

	public static bool LooksLike( ReadOnlySpan<byte> data ) => data.Length >= 128 && BinaryPrimitives.ReadUInt32LittleEndian( data ) == Magic;

	public static DdsImage Parse( byte[] data )
	{
		if ( data is null || data.Length < 128 ) throw new FormatException( "DDS: file too small" );
		var span = data.AsSpan();
		if ( BinaryPrimitives.ReadUInt32LittleEndian( span ) != Magic ) throw new FormatException( "DDS: bad magic" );

		var image = new DdsImage { Data = data };

		uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian( span[4..] );
		if ( headerSize != 124 ) throw new FormatException( $"DDS: header size {headerSize} != 124" );

		uint flags = BinaryPrimitives.ReadUInt32LittleEndian( span[8..] );
		image.Height = BinaryPrimitives.ReadInt32LittleEndian( span[12..] );
		image.Width = BinaryPrimitives.ReadInt32LittleEndian( span[16..] );
		int depth = BinaryPrimitives.ReadInt32LittleEndian( span[24..] );
		int mipCount = BinaryPrimitives.ReadInt32LittleEndian( span[28..] );

		// Pixel format block at 76: size, flags, fourcc, rgbBitCount, r, g, b, a masks
		uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian( span[80..] );
		uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian( span[84..] );
		uint bitCount = BinaryPrimitives.ReadUInt32LittleEndian( span[88..] );
		uint rMask = BinaryPrimitives.ReadUInt32LittleEndian( span[92..] );
		uint gMask = BinaryPrimitives.ReadUInt32LittleEndian( span[96..] );
		uint bMask = BinaryPrimitives.ReadUInt32LittleEndian( span[100..] );
		uint aMask = BinaryPrimitives.ReadUInt32LittleEndian( span[104..] );
		uint caps2 = BinaryPrimitives.ReadUInt32LittleEndian( span[112..] );

		if ( image.Width <= 0 || image.Height <= 0 || image.Width > 32768 || image.Height > 32768 )
			throw new FormatException( $"DDS: bad dimensions {image.Width}x{image.Height}" );

		image.MipCount = Math.Max( 1, mipCount );
		image.IsCubemap = (caps2 & Ddscaps2Cubemap) != 0;
		image.IsVolume = (caps2 & Ddscaps2Volume) != 0;
		image.Depth = image.IsVolume ? Math.Max( 1, depth ) : 1;
		image.DataOffset = 128;

		if ( (pfFlags & DdpfFourCc) != 0 && fourCc == FourCcDx10 )
		{
			if ( data.Length < 148 ) throw new FormatException( "DDS: truncated DX10 header" );
			image.DxgiFormat = BinaryPrimitives.ReadUInt32LittleEndian( span[128..] );
			uint dimension = BinaryPrimitives.ReadUInt32LittleEndian( span[132..] );
			uint misc = BinaryPrimitives.ReadUInt32LittleEndian( span[136..] );
			image.ArraySize = Math.Max( 1, BinaryPrimitives.ReadInt32LittleEndian( span[140..] ) );
			image.DataOffset = 148;
			if ( (misc & 0x4) != 0 ) image.IsCubemap = true;
			if ( dimension == 4 ) image.IsVolume = true;
			(image.Format, image.IsSrgb) = FromDxgi( image.DxgiFormat );
		}
		else if ( (pfFlags & DdpfFourCc) != 0 )
		{
			image.Format = fourCc switch
			{
				FourCcDxt1 => DdsPixelFormat.BC1,
				FourCcDxt2 or FourCcDxt3 => DdsPixelFormat.BC2,
				FourCcDxt4 or FourCcDxt5 => DdsPixelFormat.BC3,
				FourCcAti1 or FourCcBc4U => DdsPixelFormat.BC4,
				FourCcAti2 or FourCcBc5U => DdsPixelFormat.BC5,
				_ => DdsPixelFormat.Unknown,
			};
		}
		else if ( (pfFlags & DdpfRgb) != 0 )
		{
			image.Format = bitCount switch
			{
				32 when rMask == 0x000000FF && gMask == 0x0000FF00 && bMask == 0x00FF0000 => DdsPixelFormat.RGBA8,
				32 when rMask == 0x00FF0000 && gMask == 0x0000FF00 && bMask == 0x000000FF => (pfFlags & DdpfAlphaPixels) != 0 && aMask != 0 ? DdsPixelFormat.BGRA8 : DdsPixelFormat.BGRX8,
				24 when rMask == 0x00FF0000 && gMask == 0x0000FF00 && bMask == 0x000000FF => DdsPixelFormat.RGB8,
				_ => DdsPixelFormat.Unknown,
			};
		}
		else if ( (pfFlags & DdpfLuminance) != 0 && bitCount == 8 )
		{
			image.Format = DdsPixelFormat.R8;
		}

		if ( image.Format == DdsPixelFormat.Unknown )
			throw new FormatException( $"DDS: unsupported pixel format (flags 0x{pfFlags:X}, fourcc 0x{fourCc:X}, dxgi {image.DxgiFormat}, {bitCount} bpp)" );

		return image;
	}

	static (DdsPixelFormat, bool srgb) FromDxgi( uint dxgi ) => dxgi switch
	{
		28 => (DdsPixelFormat.RGBA8, false),  // R8G8B8A8_UNORM
		29 => (DdsPixelFormat.RGBA8, true),   // R8G8B8A8_UNORM_SRGB
		61 => (DdsPixelFormat.R8, false),     // R8_UNORM
		70 or 71 => (DdsPixelFormat.BC1, false),
		72 => (DdsPixelFormat.BC1, true),
		73 or 74 => (DdsPixelFormat.BC2, false),
		75 => (DdsPixelFormat.BC2, true),
		76 or 77 => (DdsPixelFormat.BC3, false),
		78 => (DdsPixelFormat.BC3, true),
		79 or 80 or 81 => (DdsPixelFormat.BC4, false),
		82 or 83 or 84 => (DdsPixelFormat.BC5, false),
		87 => (DdsPixelFormat.BGRA8, false),  // B8G8R8A8_UNORM
		88 => (DdsPixelFormat.BGRX8, false),
		91 => (DdsPixelFormat.BGRA8, true),
		93 => (DdsPixelFormat.BGRX8, true),
		94 or 95 or 96 => (DdsPixelFormat.BC6H, false),
		97 or 98 => (DdsPixelFormat.BC7, false),
		99 => (DdsPixelFormat.BC7, true),
		_ => (DdsPixelFormat.Unknown, false),
	};

	public int BytesPerBlock => Format switch
	{
		DdsPixelFormat.BC1 or DdsPixelFormat.BC4 => 8,
		DdsPixelFormat.BC2 or DdsPixelFormat.BC3 or DdsPixelFormat.BC5 or DdsPixelFormat.BC6H or DdsPixelFormat.BC7 => 16,
		_ => 0,
	};

	public int BytesPerPixel => Format switch
	{
		DdsPixelFormat.RGBA8 or DdsPixelFormat.BGRA8 or DdsPixelFormat.BGRX8 => 4,
		DdsPixelFormat.RGB8 => 3,
		DdsPixelFormat.R8 => 1,
		_ => 0,
	};

	public int MipSize( int level )
	{
		int w = Math.Max( 1, Width >> level );
		int h = Math.Max( 1, Height >> level );
		int d = Math.Max( 1, Depth >> level );
		if ( IsBlockCompressed )
			return ((w + 3) / 4) * ((h + 3) / 4) * d * BytesPerBlock;
		return w * h * d * BytesPerPixel;
	}

	/// <summary>Byte offset of a mip of the first face/array slice.</summary>
	public int MipOffset( int level )
	{
		int offset = DataOffset;
		for ( int i = 0; i < level; i++ ) offset += MipSize( i );
		return offset;
	}

	/// <summary>How many mips are actually present in the file (some exporters lie in the header).</summary>
	public int AvailableMipCount
	{
		get
		{
			int count = 0, offset = DataOffset;
			for ( int i = 0; i < MipCount; i++ )
			{
				int size = MipSize( i );
				if ( size <= 0 || offset + size > Data.Length ) break;
				offset += size;
				count++;
			}
			return count;
		}
	}

	/// <summary>Raw bytes of one mip of the first face. RGB8 is expanded to RGBA8 here.</summary>
	public byte[] GetMip( int level )
	{
		int size = MipSize( level );
		int offset = MipOffset( level );
		if ( offset + size > Data.Length ) throw new FormatException( $"DDS: mip {level} truncated" );

		if ( Format == DdsPixelFormat.RGB8 )
		{
			int pixels = size / 3;
			var rgba = new byte[pixels * 4];
			for ( int p = 0; p < pixels; p++ )
			{
				rgba[p * 4 + 0] = Data[offset + p * 3 + 2];
				rgba[p * 4 + 1] = Data[offset + p * 3 + 1];
				rgba[p * 4 + 2] = Data[offset + p * 3 + 0];
				rgba[p * 4 + 3] = 255;
			}
			return rgba;
		}

		var result = new byte[size];
		Buffer.BlockCopy( Data, offset, result, 0, size );
		return result;
	}

	/// <summary>
	/// All available mips concatenated smallest first, which is the order s&amp;box's texture builder expects for data
	/// supplied with WithMips(). Returns the number of mips included.
	/// </summary>
	public byte[] PackMipsSmallestFirst( out int mipCount )
	{
		mipCount = AvailableMipCount;
		if ( mipCount <= 0 ) throw new FormatException( "DDS: no image data" );

		var mips = new List<byte[]>( mipCount );
		int total = 0;
		for ( int i = 0; i < mipCount; i++ )
		{
			var mip = GetMip( i );
			mips.Add( mip );
			total += mip.Length;
		}

		var packed = new byte[total];
		int cursor = 0;
		for ( int i = mipCount - 1; i >= 0; i-- )
		{
			Buffer.BlockCopy( mips[i], 0, packed, cursor, mips[i].Length );
			cursor += mips[i].Length;
		}
		return packed;
	}
}
