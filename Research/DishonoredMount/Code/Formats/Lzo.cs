namespace Dishonored.Formats;

/// <summary>
/// LZO1X decompressor (the only LZO variant Unreal Engine 3 uses). Written from the public description of the
/// lzo1x bitstream: literal runs, short/long back-references, and the two "state" bits trailing every match that
/// carry up to three literals before the next match.
/// </summary>
public static class Lzo
{
	public static byte[] Decompress( byte[] src, int expectedSize )
	{
		var dst = new byte[expectedSize];
		int ip = 0, op = 0, t;

		void Fail( string why ) => throw new InvalidDataException( $"lzo1x: {why} (in {ip}/{src.Length}, out {op}/{expectedSize})" );
		void Match( int mPos, int len )
		{
			if ( mPos < 0 || mPos >= op || op + len > dst.Length ) Fail( "bad back-reference" );
			for ( int i = 0; i < len; i++ ) dst[op + i] = dst[mPos + i];
			op += len;
		}
		void Literals( int len )
		{
			if ( ip + len > src.Length || op + len > dst.Length ) Fail( "literal run past the end" );
			Buffer.BlockCopy( src, ip, dst, op, len );
			ip += len; op += len;
		}
		int Extended( int t, int add )
		{
			if ( t != 0 ) return t;
			while ( src[ip] == 0 ) { t += 255; ip++; }
			return t + add + src[ip++];
		}

		if ( src.Length == 0 ) return dst;

		// States: 0 = read a literal-run instruction, 1 = instruction already in t after a literal run,
		// 2 = instruction already in t, expecting a match.
		int state = 0;
		t = src[ip];
		if ( t > 17 )
		{
			ip++;
			t -= 17;
			if ( t < 4 ) { Literals( t ); t = src[ip++]; state = 2; }
			else { Literals( t ); t = src[ip++]; state = 1; }
		}

		while ( true )
		{
			if ( state == 0 )
			{
				t = src[ip++];
				if ( t >= 16 ) { state = 2; }
				else
				{
					Literals( Extended( t, 15 ) + 3 );
					t = src[ip++];
					state = 1;
				}
			}
			if ( state == 1 )
			{
				if ( t >= 16 ) state = 2;
				else
				{
					// A short match directly after a literal run: 0000DDSS + one distance byte, length 3.
					int m = op - (1 + 0x0800) - (t >> 2) - (src[ip++] << 2);
					Match( m, 3 );
					int s = t & 3;
					if ( s == 0 ) { state = 0; continue; }
					Literals( s );
					t = src[ip++];
					state = 2;
				}
			}
			// state 2: t is a match instruction
			int mPos, len;
			if ( t >= 64 )
			{
				mPos = op - 1 - ((t >> 2) & 7) - (src[ip++] << 3);
				len = (t >> 5) + 1;
			}
			else if ( t >= 32 )
			{
				len = Extended( t & 31, 31 ) + 2;
				int d = src[ip] | (src[ip + 1] << 8); ip += 2;
				mPos = op - 1 - (d >> 2);
				t = d;
			}
			else if ( t >= 16 )
			{
				int high = (t & 8) << 11;
				len = Extended( t & 7, 7 ) + 2;
				int d2 = src[ip] | (src[ip + 1] << 8); ip += 2;
				int d = high + (d2 >> 2);
				if ( d == 0 )
				{
					if ( op != expectedSize ) Fail( "end marker before the expected size" );
					return dst;
				}
				mPos = op - 0x4000 - d;
				t = d2;
			}
			else
			{
				mPos = op - 1 - (t >> 2) - (src[ip++] << 2);
				len = 2;
			}
			Match( mPos, len );

			int trailing = t & 3;
			if ( trailing == 0 ) { state = 0; continue; }
			Literals( trailing );
			t = src[ip++];
			state = 2;
		}
	}
}
