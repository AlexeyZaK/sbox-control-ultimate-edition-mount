namespace Dishonored.Formats;

/// <summary>One tagged property from a UObject's serialised property list.</summary>
public sealed class UProperty
{
	public string Name = "";
	public string Type = "";
	public int ArrayIndex;
	public int Size;
	public string StructName;       // StructProperty
	public string EnumName;         // ByteProperty with an enum
	public bool BoolValue;          // BoolProperty
	public int ValueOffset;         // into the object's bytes
	public override string ToString() => $"{Type} {Name}[{ArrayIndex}] ({Size} bytes)";
}

/// <summary>
/// The parsed front half of a serialised UObject: the optional script state frame, the net index, the tagged
/// property list, and where the class-specific native data starts.
/// </summary>
public sealed class UnrealObject
{
	public UnrealPackage Package;
	public UExport Export;
	public byte[] Data = Array.Empty<byte>();
	public List<UProperty> Properties = new();
	public int NativeOffset;         // first byte after the property list
	public string Layout = "";       // which preamble variant parsed (diagnostics)

	static readonly HashSet<string> PropertyTypes = new( StringComparer.Ordinal )
	{
		"ByteProperty", "IntProperty", "BoolProperty", "FloatProperty", "ObjectProperty", "NameProperty", "DelegateProperty",
		"ClassProperty", "ArrayProperty", "StructProperty", "VectorProperty", "RotatorProperty", "StrProperty", "MapProperty",
		"InterfaceProperty", "ComponentProperty",
	};

	public static UnrealObject Load( UnrealPackage package, UExport export )
	{
		var data = package.ExportData( export );
		var o = new UnrealObject { Package = package, Export = export, Data = data };
		o.ParsePreambleAndProperties();
		return o;
	}

	public const ulong FlagClassDefaultObject = 0x0000020000000000UL;

	public bool IsComponentClass => Export.ClassName.EndsWith( "Component", StringComparison.OrdinalIgnoreCase ) || Export.ClassName.EndsWith( "Part", StringComparison.OrdinalIgnoreCase );

	void ParsePreambleAndProperties()
	{
		// UObject::Serialize (UE3): [FStateFrame if RF_HasStack] [UComponent: TemplateOwnerClass (+ TemplateName for
		// class defaults)] [NetIndex since v322] then the tagged property list. The expected shape is tried first,
		// then the nearby alternatives (a component class we did not recognise by name, a stack we did not expect),
		// then - as a last resort - every small offset, validated by a clean property-list parse.
		var candidates = new List<(string Name, int Offset)>();
		int net = Package.Version >= 322 ? 4 : 0;
		bool cdo = (Export.ObjectFlags & FlagClassDefaultObject) != 0 || Export.ObjectName.StartsWith( "Default__", StringComparison.Ordinal );
		int template = 4 + (cdo ? 8 : 0);
		int stack = Export.HasStack ? StateFrameSize() : -1;

		if ( Export.HasStack && stack >= 0 )
		{
			candidates.Add( ("stack", stack + net) );
			candidates.Add( ("stack+template", stack + template + net) );
		}
		if ( IsComponentClass ) { candidates.Add( ("template", template + net) ); candidates.Add( ("plain", net) ); }
		else { candidates.Add( ("plain", net) ); candidates.Add( ("template", template + net) ); }
		candidates.Add( ("template+name", 12 + net) );
		if ( !Export.HasStack ) { int s2 = StateFrameSize(); if ( s2 >= 0 ) { candidates.Add( ("unflagged stack", s2 + net) ); candidates.Add( ("unflagged stack+template", s2 + template + net) ); } }

		Exception last = null;
		var tried = new HashSet<int>();
		foreach ( var (name, offset) in candidates )
		{
			if ( !tried.Add( offset ) ) continue;
			if ( TryParseAt( offset, name, ref last ) ) return;
		}
		for ( int offset = 0; offset <= Math.Min( 96, Data.Length - 8 ); offset++ )
		{
			if ( !tried.Add( offset ) ) continue;
			if ( TryParseAt( offset, $"scan+{offset}", ref last ) ) return;
		}
		throw new InvalidDataException( $"{Package.Name}:{Export}: property list does not parse ({Data.Length} bytes; {last?.Message})" );
	}

	bool TryParseAt( int offset, string name, ref Exception last )
	{
		if ( offset < 0 || offset + 8 > Data.Length ) return false;
		try
		{
			var props = new List<UProperty>();
			int end = ParseProperties( Data, offset, props, Package );
			Properties = props;
			NativeOffset = end;
			Layout = name;
			return true;
		}
		catch ( Exception e ) when ( e is InvalidDataException or FormatException ) { last = e; return false; }
	}

	/// <summary>Size of the FStateFrame at offset 0 for this package version, or -1 when the bytes do not look like one.</summary>
	int StateFrameSize()
	{
		// Node (obj), StateNode (obj), ProbeMask (u64 before v691, u32 after), LatentAction (u32 before v566, u16 after),
		// StateStack array (since v189: count + 12 bytes each), Offset (int, only when Node != 0)
		int p = 0;
		if ( Data.Length < 16 ) return -1;
		int node = Bin.I32( Data, p ); p += 4;
		p += 4;
		p += Package.Version >= 691 ? 4 : 8;
		p += Package.Version >= 566 ? 2 : 4;
		if ( Package.Version >= 189 )
		{
			if ( p + 4 > Data.Length ) return -1;
			int count = Bin.I32( Data, p ); p += 4;
			if ( count < 0 || count > 64 ) return -1;
			p += count * 12;
		}
		if ( node != 0 ) p += 4;
		return p <= Data.Length ? p : -1;
	}

	/// <summary>Parse a tagged property list starting at <paramref name="start"/>; returns the offset after the terminating None.</summary>
	public static int ParseProperties( byte[] d, int start, List<UProperty> props, UnrealPackage pkg )
	{
		int p = start;
		int guard = 0;
		while ( guard++ < 100000 )
		{
			if ( p + 8 > d.Length ) throw new InvalidDataException( $"property list runs past the end at {p}" );
			var name = NameAt( d, p, pkg ); p += 8;
			if ( name == "None" ) return p;
			if ( p + 16 > d.Length ) throw new InvalidDataException( $"truncated property {name}" );
			var type = NameAt( d, p, pkg ); p += 8;
			if ( !PropertyTypes.Contains( type ) ) throw new InvalidDataException( $"'{type}' is not a property type (property {name} at {p - 16})" );
			var prop = new UProperty { Name = name, Type = type, Size = Bin.I32( d, p ), ArrayIndex = Bin.I32( d, p + 4 ) };
			p += 8;
			if ( prop.Size < 0 || prop.Size > d.Length ) throw new InvalidDataException( $"property {name}: size {prop.Size}" );
			switch ( type )
			{
				case "StructProperty":
					prop.StructName = NameAt( d, p, pkg ); p += 8;
					break;
				case "BoolProperty":
					if ( pkg.Version >= 673 ) { prop.BoolValue = d[p] != 0; p += 1; }
					else { prop.BoolValue = Bin.I32( d, p ) != 0; p += 4; }
					prop.ValueOffset = p;
					props.Add( prop );
					continue;  // no value payload
				case "ByteProperty":
					if ( pkg.Version >= 633 ) { prop.EnumName = NameAt( d, p, pkg ); p += 8; }
					break;
			}
			prop.ValueOffset = p;
			p += prop.Size;
			if ( p > d.Length ) throw new InvalidDataException( $"property {name} value runs past the end" );
			props.Add( prop );
		}
		throw new InvalidDataException( "property list too long" );
	}

	static string NameAt( byte[] d, int p, UnrealPackage pkg )
	{
		int index = Bin.I32( d, p ); int number = Bin.I32( d, p + 4 );
		if ( index < 0 || index >= pkg.Names.Length || number < 0 ) throw new InvalidDataException( $"bad name index {index} at {p}" );
		return number > 0 ? $"{pkg.Names[index]}_{number - 1}" : pkg.Names[index];
	}

	// ---- typed accessors -------------------------------------------------------------------------------------

	public UProperty Find( string name, int arrayIndex = 0 ) => Properties.FirstOrDefault( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) && x.ArrayIndex == arrayIndex );
	public bool Has( string name ) => Find( name ) is not null;

	public float Float( string name, float fallback = 0f ) { var x = Find( name ); return x is not null && x.Size >= 4 ? Bin.F32( Data, x.ValueOffset ) : fallback; }
	public int Int( string name, int fallback = 0 ) { var x = Find( name ); return x is not null && x.Size >= 4 ? Bin.I32( Data, x.ValueOffset ) : fallback; }
	public bool Bool( string name, bool fallback = false ) { var x = Find( name ); return x is null ? fallback : x.BoolValue; }
	public int Object( string name ) { var x = Find( name ); return x is not null && x.Type is "ObjectProperty" or "ComponentProperty" or "ClassProperty" && x.Size >= 4 ? Bin.I32( Data, x.ValueOffset ) : 0; }

	public string NameValue( string name )
	{
		var x = Find( name );
		if ( x is null ) return null;
		if ( x.Type == "NameProperty" && x.Size >= 8 ) return NameAt( Data, x.ValueOffset, Package );
		if ( x.Type == "ByteProperty" ) return x.Size >= 8 ? NameAt( Data, x.ValueOffset, Package ) : x.Size == 1 ? Data[x.ValueOffset].ToString() : null;
		return null;
	}

	public string EnumValue( string name ) => NameValue( name );

	public (float X, float Y, float Z) Vector( string name, (float, float, float) fallback = default )
	{
		var x = Find( name );
		if ( x is null || x.Size < 12 ) return fallback;
		return (Bin.F32( Data, x.ValueOffset ), Bin.F32( Data, x.ValueOffset + 4 ), Bin.F32( Data, x.ValueOffset + 8 ));
	}

	public (int Pitch, int Yaw, int Roll) Rotator( string name )
	{
		var x = Find( name );
		if ( x is null || x.Size < 12 ) return (0, 0, 0);
		return (Bin.I32( Data, x.ValueOffset ), Bin.I32( Data, x.ValueOffset + 4 ), Bin.I32( Data, x.ValueOffset + 8 ));
	}

	/// <summary>An array of object references (ArrayProperty whose elements are 4-byte indices).</summary>
	public int[] ObjectArray( string name )
	{
		var x = Find( name );
		if ( x is null || x.Type != "ArrayProperty" || x.Size < 4 ) return Array.Empty<int>();
		int count = Bin.I32( Data, x.ValueOffset );
		if ( count < 0 || 4 + count * 4 != x.Size ) return Array.Empty<int>();
		var result = new int[count];
		for ( int i = 0; i < count; i++ ) result[i] = Bin.I32( Data, x.ValueOffset + 4 + i * 4 );
		return result;
	}

	/// <summary>An array of non-native structs: each element is its own tagged property list.</summary>
	public List<List<UProperty>> StructArray( string name )
	{
		var result = new List<List<UProperty>>();
		var x = Find( name );
		if ( x is null || x.Type != "ArrayProperty" || x.Size < 4 ) return result;
		int count = Bin.I32( Data, x.ValueOffset );
		if ( count < 0 || count > 100000 ) return result;
		int p = x.ValueOffset + 4;
		int end = x.ValueOffset + x.Size;
		try
		{
			for ( int i = 0; i < count && p < end; i++ )
			{
				var props = new List<UProperty>();
				p = ParseProperties( Data, p, props, Package );
				result.Add( props );
			}
		}
		catch ( Exception e ) when ( e is InvalidDataException or FormatException ) { }
		return result;
	}

	public string PropertyName( UProperty prop ) => prop.Type == "NameProperty" && prop.Size >= 8 ? NameAt( Data, prop.ValueOffset, Package ) : null;
	public int PropertyObject( UProperty prop ) => prop.Size >= 4 ? Bin.I32( Data, prop.ValueOffset ) : 0;

	public override string ToString() => $"{Export} [{Layout}] {Properties.Count} props, native @{NativeOffset}/{Data.Length}";
}
