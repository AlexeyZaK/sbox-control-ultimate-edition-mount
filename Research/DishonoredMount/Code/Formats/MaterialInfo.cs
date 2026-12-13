namespace Dishonored.Formats;

/// <summary>A texture reference found on a material: the object index (in <see cref="Package"/>) and what we think it is for.</summary>
public sealed class MaterialTextureRef
{
	public UnrealPackage Package;
	public int ObjectIndex;
	public string Parameter = "";   // parameter / expression name when known
	public string TextureName = "";
	public int Depth;                // 0 = set on the material/instance itself, 1 = inherited from its parent, ...
	public override string ToString() => $"{Parameter}={TextureName}";
}

/// <summary>
/// What a renderer needs from a UMaterial / UMaterialInstanceConstant: blend mode, two-sidedness and the textures,
/// classified into diffuse / normal / specular slots by parameter names, texture names and (for normals) the
/// texture's own compression setting.
/// </summary>
public sealed class MaterialInfo
{
	public string Name = "";
	public string Class = "";
	public string BlendMode = "BLEND_Opaque";
	public bool TwoSided;
	public float OpacityMaskClip = 0.333f;
	public List<MaterialTextureRef> Textures = new();
	public MaterialTextureRef Diffuse, Normal, Specular, Opacity;
	public string Chain = "";       // "MIC → MIC → Material" (diagnostics)

	public bool Masked => BlendMode.Contains( "Masked", StringComparison.OrdinalIgnoreCase );
	public bool Translucent => BlendMode.Contains( "Translucent", StringComparison.OrdinalIgnoreCase ) || BlendMode.Contains( "Additive", StringComparison.OrdinalIgnoreCase ) || BlendMode.Contains( "Modulate", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Resolve a material object, following MIC parents through other packages via <paramref name="resolve"/>
	/// (package name → package, or null). <paramref name="classifyTexture"/> answers "is this texture a normal map"
	/// by loading it (may be null).
	/// </summary>
	public static MaterialInfo Resolve( UnrealPackage pkg, int objectIndex, Func<string, UnrealPackage> resolve, Func<UnrealPackage, int, bool?> isNormalMap, int depth = 0 )
	{
		var info = new MaterialInfo();
		var (owner, export) = Locate( pkg, objectIndex, resolve );
		if ( export is null )
		{
			info.Name = pkg.FullName( objectIndex );
			info.Class = pkg.ClassOf( objectIndex ) ?? "";
			info.Chain = $"{info.Name} (unresolved import)";
			return info;
		}
		info.Name = export.ObjectName;
		info.Class = export.ClassName;
		info.Chain = $"{owner.Name}:{export.ObjectName}";

		UnrealObject o;
		try { o = UnrealObject.Load( owner, export ); }
		catch ( Exception e ) { info.Chain += $" (unreadable: {e.Message})"; return info; }

		string blend = o.EnumValue( "BlendMode" );
		if ( blend is not null ) info.BlendMode = blend;
		if ( o.Has( "TwoSided" ) ) info.TwoSided = o.Bool( "TwoSided" );
		if ( o.Has( "OpacityMaskClipValue" ) ) info.OpacityMaskClip = o.Float( "OpacityMaskClipValue", 0.333f );

		bool isInstance = export.ClassName.Contains( "MaterialInstance", StringComparison.OrdinalIgnoreCase );
		if ( isInstance )
		{
			foreach ( var entry in o.StructArray( "TextureParameterValues" ) )
			{
				string param = null; int tex = 0;
				foreach ( var prop in entry )
				{
					if ( prop.Name == "ParameterName" ) param = o.PropertyName( prop );
					else if ( prop.Name == "ParameterValue" ) tex = o.PropertyObject( prop );
				}
				if ( tex != 0 ) info.Textures.Add( new MaterialTextureRef { Package = owner, ObjectIndex = tex, Parameter = param ?? "", TextureName = owner.ObjectName( tex ) ?? "" } );
			}
			int parent = o.Object( "Parent" );
			if ( parent != 0 && depth < 8 )
			{
				var parentInfo = Resolve( owner, parent, resolve, isNormalMap, depth + 1 );
				info.Chain += " → " + parentInfo.Chain;
				if ( blend is null ) info.BlendMode = parentInfo.BlendMode;
				if ( !o.Has( "TwoSided" ) ) info.TwoSided = parentInfo.TwoSided;
				// Parent textures fill the slots the instance did not override (by parameter name).
				foreach ( var t in parentInfo.Textures )
					if ( string.IsNullOrEmpty( t.Parameter ) || !info.Textures.Any( x => x.Parameter.Equals( t.Parameter, StringComparison.OrdinalIgnoreCase ) ) ) { t.Depth++; info.Textures.Add( t ); }
			}
		}
		else
		{
			// Expression objects (when the cook kept them) give us parameter names.
			int exportIndex = export.Index + 1;
			foreach ( var e in owner.Exports )
			{
				if ( e.OuterIndex != exportIndex || !e.ClassName.Contains( "TextureSample", StringComparison.OrdinalIgnoreCase ) ) continue;
				try
				{
					var eo = UnrealObject.Load( owner, e );
					int tex = eo.Object( "Texture" );
					if ( tex == 0 ) continue;
					var param = eo.NameValue( "ParameterName" ) ?? eo.NameValue( "Desc" ) ?? "";
					info.Textures.Add( new MaterialTextureRef { Package = owner, ObjectIndex = tex, Parameter = param, TextureName = owner.ObjectName( tex ) ?? "" } );
				}
				catch ( Exception ) { }
			}
			// Otherwise (or additionally) the compiled resource's texture list: any object reference in the native data that is a texture.
			if ( info.Textures.Count == 0 )
			{
				var seen = new HashSet<int>();
				for ( int p = o.NativeOffset; p + 4 <= o.Data.Length; p += 4 )
				{
					int idx = Bin.I32( o.Data, p );
					if ( idx == 0 || !seen.Add( idx ) ) continue;
					var cls = owner.ClassOf( idx );
					if ( cls is null || !cls.StartsWith( "Texture", StringComparison.OrdinalIgnoreCase ) ) continue;
					info.Textures.Add( new MaterialTextureRef { Package = owner, ObjectIndex = idx, Parameter = "", TextureName = owner.ObjectName( idx ) ?? "" } );
					if ( info.Textures.Count >= 16 ) break;
				}
			}
		}

		Classify( info, isNormalMap );
		return info;
	}

	/// <summary>Last resort for imports whose package is not a file: find the object anywhere (set by the mount).</summary>
	public static Func<UnrealPackage, int, string, (UnrealPackage Package, UExport Export)> GlobalLookup;

	/// <summary>Find the export behind a package index, following imports into their packages.</summary>
	public static (UnrealPackage Package, UExport Export) Locate( UnrealPackage pkg, int objectIndex, Func<string, UnrealPackage> resolve )
	{
		if ( objectIndex > 0 ) return (pkg, pkg.Export( objectIndex ));
		if ( objectIndex == 0 ) return (pkg, null);
		var packageName = pkg.ImportPackage( objectIndex );
		if ( packageName is null ) return (pkg, null);
		var other = resolve?.Invoke( packageName );
		if ( other is null )
		{
			var hit = GlobalLookup?.Invoke( pkg, objectIndex, null ) ?? (pkg, null);
			return hit.Export is not null ? hit : (pkg, null);
		}
		// Match by full path inside the other package (outer chain below the package root).
		var path = pkg.FullName( objectIndex );
		int dot = path.IndexOf( '.' );
		var inner = dot >= 0 ? path[(dot + 1)..] : path;
		var name = pkg.ObjectName( objectIndex );
		UExport best = null;
		foreach ( var e in other.Exports )
		{
			if ( !e.ObjectName.Equals( name, StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( other.FullName( e.Index + 1 ).Equals( inner, StringComparison.OrdinalIgnoreCase ) ) return (other, e);
			best ??= e;
		}
		if ( best is null && GlobalLookup is not null )
		{
			var hit = GlobalLookup( pkg, objectIndex, null );
			if ( hit.Export is not null ) return hit;
		}
		return (other, best);
	}

	static readonly string[] DiffuseHints = { "diffuse", "diff", "basecolor", "albedo", "color", "colour", "base", "_d", "_c", "_dif" };
	static readonly string[] NormalHints = { "normal", "nrm", "_n", "bump", "nm" };
	static readonly string[] SpecularHints = { "spec", "_s", "gloss", "rough", "metal", "_m" };

	static int Score( MaterialTextureRef t, string[] hints )
	{
		int score = 0;
		var p = t.Parameter.ToLowerInvariant();
		var n = t.TextureName.ToLowerInvariant();
		foreach ( var h in hints )
		{
			if ( h.StartsWith( '_' ) )
			{
				if ( n.EndsWith( h ) || n.Contains( h + "_" ) || n.Contains( h + "0" ) ) score += 3;
				if ( p.EndsWith( h ) ) score += 2;
			}
			else
			{
				if ( p.Contains( h ) ) score += 4;
				if ( n.Contains( h ) ) score += 2;
			}
		}
		return score;
	}

	/// <summary>
	/// Dishonored names its parameters by slot: <c>D_diffuse_texture</c>, <c>N_NormalMap_texture</c>, <c>S_Specular_texture</c>,
	/// <c>O_Opacity_mask</c>; variations / details / cubemaps carry other prefixes (<c>D2_</c>, <c>N2_</c>, <c>S2_</c>, <c>DN_</c>,
	/// <c>C_</c>, <c>E_</c>, <c>F_</c>). The prefix decides first, then the instance's own values beat inherited defaults
	/// (<c>diffuse_D</c>, <c>normalmap_N</c>, <c>opacity_O</c> placeholders on the parent), then the name heuristics.
	/// </summary>
	static string SlotOf( MaterialTextureRef t )
	{
		var p = t.Parameter;
		int us = p.IndexOf( '_' );
		if ( us <= 0 ) return null;
		return p[..us].ToUpperInvariant() switch
		{
			"D" => "diffuse",
			"N" => "normal",
			"S" => "specular",
			"O" => "opacity",
			_ => "other",
		};
	}

	static bool IsPlaceholder( MaterialTextureRef t )
	{
		var n = t.TextureName;
		return n.Equals( "diffuse_D", StringComparison.OrdinalIgnoreCase ) || n.Equals( "normalmap_N", StringComparison.OrdinalIgnoreCase ) || n.Equals( "opacity_O", StringComparison.OrdinalIgnoreCase )
			|| n.Equals( "specular_S", StringComparison.OrdinalIgnoreCase ) || n.StartsWith( "default", StringComparison.OrdinalIgnoreCase ) || n.StartsWith( "generic_", StringComparison.OrdinalIgnoreCase ) && n.Length <= 16;
	}

	static MaterialTextureRef Pick( IEnumerable<MaterialTextureRef> list, string[] hints, string exactParameter )
	{
		return list
			.OrderBy( t => IsPlaceholder( t ) ? 1 : 0 )
			.ThenBy( t => t.Depth )
			.ThenByDescending( t => t.Parameter.Equals( exactParameter, StringComparison.OrdinalIgnoreCase ) ? 1 : 0 )
			.ThenByDescending( t => Score( t, hints ) )
			.FirstOrDefault();
	}

	public static void Classify( MaterialInfo info, Func<UnrealPackage, int, bool?> isNormalMap )
	{
		if ( info.Textures.Count == 0 ) return;

		var slotted = info.Textures.Where( t => SlotOf( t ) is not null and not "other" ).ToList();
		if ( slotted.Count > 0 )
		{
			info.Diffuse = Pick( slotted.Where( t => SlotOf( t ) == "diffuse" ), DiffuseHints, "D_diffuse_texture" );
			info.Normal = Pick( slotted.Where( t => SlotOf( t ) == "normal" ), NormalHints, "N_NormalMap_texture" );
			info.Specular = Pick( slotted.Where( t => SlotOf( t ) == "specular" ), SpecularHints, "S_Specular_texture" );
			info.Opacity = Pick( slotted.Where( t => SlotOf( t ) == "opacity" ), Array.Empty<string>(), "O_Opacity_mask" );
			if ( info.Diffuse is not null && !IsPlaceholder( info.Diffuse ) ) return;
			// No real diffuse by prefix: fall through to the heuristics for that slot, keep the prefixed others.
		}

		var normals = new List<MaterialTextureRef>();
		var others = new List<MaterialTextureRef>();
		foreach ( var t in info.Textures )
		{
			if ( SlotOf( t ) == "other" || SlotOf( t ) == "opacity" ) continue;  // variations, cubemaps, emissive: never the base colour
			bool? n = null;
			try { n = isNormalMap?.Invoke( t.Package, t.ObjectIndex ); } catch ( Exception ) { }
			bool byName = Score( t, NormalHints ) > 0 && Score( t, DiffuseHints ) == 0;
			if ( n == true || (n is null && byName) ) normals.Add( t ); else others.Add( t );
		}
		info.Normal ??= normals.OrderBy( t => IsPlaceholder( t ) ? 1 : 0 ).ThenBy( t => t.Depth ).ThenByDescending( t => Score( t, NormalHints ) ).FirstOrDefault();
		var diffuse = others.OrderBy( t => IsPlaceholder( t ) ? 1 : 0 ).ThenBy( t => t.Depth ).ThenByDescending( t => Score( t, DiffuseHints ) - Score( t, SpecularHints ) ).FirstOrDefault();
		if ( info.Diffuse is null || IsPlaceholder( info.Diffuse ) && diffuse is not null && !IsPlaceholder( diffuse ) ) info.Diffuse = diffuse;
		info.Specular ??= others.Where( t => t != info.Diffuse ).OrderBy( t => t.Depth ).ThenByDescending( t => Score( t, SpecularHints ) ).FirstOrDefault( t => Score( t, SpecularHints ) > 0 );
	}
}
