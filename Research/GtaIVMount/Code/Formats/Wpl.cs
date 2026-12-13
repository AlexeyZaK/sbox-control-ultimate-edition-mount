namespace Gta4.Formats;

/// <summary>One placed object: where, which model (by name hash), and its place in the LOD chain.</summary>
public sealed class WplInstance
{
	public Vector3 Position;          // game metres, Z up
	public float Qx, Qy, Qz, Qw;      // stored quaternion
	public uint ModelHash;
	public uint Flags;
	public int LodParent = -1;        // index of the instance that replaces this one at distance, within the same file
	public int LodDepth;              // 0 = detail geometry, 1 = replaces detail, 2 = replaces that, ...
	public uint Unknown;
	public float Unknown2;
}

/// <summary>Interior placement ("MLO"), only in the big streamed placement files: a named model with a transform.</summary>
public sealed class WplInterior
{
	public string Model = "";
	public uint Flags;
	public Vector3 Position;
	public float Qx, Qy, Qz, Qw;
}

/// <summary>
/// A binary placement file (<c>.wpl</c>): 68-byte header of section counts, then the sections back to back. We read
/// the instances (section 0) and the interior instances (section 8); garages, parked cars, time cycles, LOD cull boxes
/// and the rest are counted and skipped.
/// </summary>
public sealed class WplFile
{
	public List<WplInstance> Instances { get; } = new();
	public List<WplInterior> Interiors { get; } = new();
	public int[] SectionCounts { get; private set; } = new int[17];
	/// <summary>Set when a later section could not be walked (its records are not the documented size); instances are still complete.</summary>
	public string Truncated { get; private set; }

	static readonly int[] SectionSizes = { 48, 0, 48, 56, 56, 0, 0, 0, 64, 388, 24, 0, 0, 0, 0, 132, 0 };

	public static bool LooksLike( ReadOnlySpan<byte> d ) => d.Length >= 68 && Bin.U32( d, 0 ) == 3;

	public static WplFile Parse( ReadOnlySpan<byte> d )
	{
		if ( !LooksLike( d ) ) throw new InvalidDataException( $"not a GTA IV placement file (version {(d.Length >= 4 ? Bin.U32( d, 0 ) : 0)})" );
		var wpl = new WplFile();
		for ( int i = 0; i < 16; i++ ) wpl.SectionCounts[i] = Bin.I32( d, 4 + i * 4 );

		int o = 68;
		for ( int section = 0; section < 16; section++ )
		{
			int count = wpl.SectionCounts[section];
			if ( count <= 0 ) continue;
			int size = SectionSizes[section];
			// Sections after the instances are skipped by their documented record sizes; if those turn out to be wrong
			// for a file (the big area files have a different block layout) we keep what was read so far rather than
			// losing the instances.
			if ( size == 0 ) { wpl.Truncated = $"section {section} has {count} entries but no known size"; break; }
			if ( o + (long)count * size > d.Length ) { wpl.Truncated = $"section {section} ({count} × {size}) runs past the file"; break; }

			if ( section == 0 )
			{
				for ( int i = 0; i < count; i++, o += size )
				{
					wpl.Instances.Add( new WplInstance
					{
						Position = new Vector3( Bin.F32( d, o ), Bin.F32( d, o + 4 ), Bin.F32( d, o + 8 ) ),
						Qx = Bin.F32( d, o + 12 ), Qy = Bin.F32( d, o + 16 ), Qz = Bin.F32( d, o + 20 ), Qw = Bin.F32( d, o + 24 ),
						ModelHash = Bin.U32( d, o + 28 ),
						Flags = Bin.U32( d, o + 32 ),
						LodParent = Bin.I32( d, o + 36 ),
						Unknown = Bin.U32( d, o + 40 ),
						Unknown2 = Bin.F32( d, o + 44 ),
					} );
				}
			}
			else if ( section == 8 )
			{
				for ( int i = 0; i < count; i++, o += size )
				{
					wpl.Interiors.Add( new WplInterior
					{
						Model = Bin.Fixed( d, o, 24 ),
						Flags = Bin.U32( d, o + 24 ),
						Position = new Vector3( Bin.F32( d, o + 36 ), Bin.F32( d, o + 40 ), Bin.F32( d, o + 44 ) ),
						Qx = Bin.F32( d, o + 48 ), Qy = Bin.F32( d, o + 52 ), Qz = Bin.F32( d, o + 56 ), Qw = Bin.F32( d, o + 60 ),
					} );
				}
			}
			else o += count * size;
		}

		// LOD depth: how many levels of detail an instance stands in for.
		var inst = wpl.Instances;
		var children = new int[inst.Count];
		for ( int i = 0; i < inst.Count; i++ )
		{
			int p = inst[i].LodParent;
			if ( p >= 0 && p < inst.Count && p != i ) children[p]++;
			else inst[i].LodParent = -1;
		}
		for ( int i = 0; i < inst.Count; i++ ) inst[i].LodDepth = children[i] > 0 ? 1 : 0;
		// Propagate: a parent whose child is itself a parent is deeper.
		for ( int pass = 0; pass < 4; pass++ )
		{
			bool changed = false;
			for ( int i = 0; i < inst.Count; i++ )
			{
				int p = inst[i].LodParent;
				if ( p < 0 ) continue;
				int want = inst[i].LodDepth + 1;
				if ( inst[p].LodDepth < want ) { inst[p].LodDepth = want; changed = true; }
			}
			if ( !changed ) break;
		}
		return wpl;
	}
}
