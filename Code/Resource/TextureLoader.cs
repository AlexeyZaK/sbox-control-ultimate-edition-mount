using Control.Formats;

namespace Control.Resource;

/// <summary>
/// Control's <c>.tex</c> files are DDS (mostly BC7/BC5/BC1 with DX10 headers). Hand the compressed mips straight to
/// the GPU; fall back to the engine's own DDS importer for anything our header parser doesn't cover.
/// </summary>
public sealed class DdsTextureLoader( RmdpEntry entry ) : ResourceLoader<ControlMount>
{
	protected override object Load()
	{
		var bytes = Host.ReadEntry( entry );

		if ( !DdsImage.LooksLike( bytes ) )
			throw new InvalidDataException( $"{entry.Path}: not a DDS texture (magic {BitConverter.ToString( bytes, 0, Math.Min( 4, bytes.Length ) )})" );

		DdsImage dds;
		try
		{
			dds = DdsImage.Parse( bytes );
		}
		catch ( FormatException e )
		{
			ControlMount.Log.Trace( $"{entry.Path}: {e.Message}; trying engine DDS loader" );
			return TextureLoader.FromDds( bytes ) ?? throw new InvalidDataException( $"{entry.Path}: {e.Message}" );
		}

		var format = ToImageFormat( dds );
		if ( format == ImageFormat.None )
			return TextureLoader.FromDds( bytes ) ?? throw new InvalidDataException( $"{entry.Path}: unsupported DDS format {dds.Format} (dxgi {dds.DxgiFormat})" );

		var data = dds.PackMipsSmallestFirst( out var mipCount );

		var builder = Texture.Create( dds.Width, dds.Height, format )
			.WithStaticUsage()
			.WithData( data );

		if ( mipCount > 1 ) builder = builder.WithMips( mipCount );

		return builder.Finish();
	}

	static ImageFormat ToImageFormat( DdsImage dds ) => dds.Format switch
	{
		DdsPixelFormat.BC1 => ImageFormat.DXT1,
		DdsPixelFormat.BC2 => ImageFormat.DXT3,
		DdsPixelFormat.BC3 => ImageFormat.DXT5,
		DdsPixelFormat.BC4 => ImageFormat.ATI1N,
		DdsPixelFormat.BC5 => ImageFormat.ATI2N,
		DdsPixelFormat.BC6H => ImageFormat.BC6H,
		DdsPixelFormat.BC7 => ImageFormat.BC7,
		DdsPixelFormat.RGBA8 or DdsPixelFormat.RGB8 => ImageFormat.RGBA8888,
		DdsPixelFormat.BGRA8 or DdsPixelFormat.BGRX8 => ImageFormat.BGRA8888,
		DdsPixelFormat.R8 => ImageFormat.I8,
		_ => ImageFormat.None,
	};
}

/// <summary>Plain PCM wavs only. Control's real audio is Wwise (.bnk/.wem), see README for the plan there.</summary>
public sealed class WavSoundLoader( RmdpEntry entry ) : ResourceLoader<ControlMount>
{
	protected override object Load() => SoundFile.FromWav( Path, Host.ReadEntry( entry ) );
}
