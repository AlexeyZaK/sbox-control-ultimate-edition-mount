namespace Gta4.Formats;

/// <summary>A model definition from an item definition file: which texture dictionary it uses and how far it draws.</summary>
public sealed class IdeObject
{
	public string Name = "";
	public string Txd = "";
	public float DrawDistance = 100f;
	public uint Flags;
	public bool Timed;      // tobj: only shown between two hours
	public int TimeOn, TimeOff;
	public string Wdd;      // GTA IV: the drawable dictionary that holds the model, when not a loose .wdr/.wft
	public override string ToString() => $"{Name} txd={Txd} dd={DrawDistance} flags=0x{Flags:X}";
}

/// <summary>
/// Item definition (<c>.ide</c>) text files: <c>objs</c> / <c>tobj</c> sections map model names to texture dictionaries,
/// draw distances and flags; <c>txdp</c> gives texture dictionary parents (where a texture may fall back to).
/// Only those sections are read; vehicles, peds, 2dfx and the rest are ignored.
/// </summary>
public sealed class IdeFile
{
	public List<IdeObject> Objects { get; } = new();
	public List<(string Child, string Parent)> TxdParents { get; } = new();

	public static IdeFile Parse( string text )
	{
		var ide = new IdeFile();
		string section = null;
		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw.Trim();
			if ( line.Length == 0 || line.StartsWith( '#' ) || line.StartsWith( ';' ) ) continue;
			if ( section is null )
			{
				section = line.ToLowerInvariant();
				continue;
			}
			if ( line.Equals( "end", StringComparison.OrdinalIgnoreCase ) ) { section = null; continue; }

			var parts = line.Split( new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries ).Select( p => p.Trim() ).ToArray();
			switch ( section )
			{
				case "anim":
				{
					// name, txd, animation dictionary, drawDistance, flags, ...
					if ( parts.Length < 5 ) break;
					var o = new IdeObject { Name = parts[0], Txd = parts[1] };
					if ( float.TryParse( parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var add ) ) o.DrawDistance = add;
					if ( uint.TryParse( parts[4], out var aflags ) ) o.Flags = aflags;
					ide.Objects.Add( o );
					break;
				}
				case "tree":
				{
					// name, txd, drawDistance, flags (as objs)
					if ( parts.Length < 4 ) break;
					var o = new IdeObject { Name = parts[0], Txd = parts[1] };
					if ( float.TryParse( parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tdd ) ) o.DrawDistance = tdd;
					if ( uint.TryParse( parts[3], out var tflags ) ) o.Flags = tflags;
					ide.Objects.Add( o );
					break;
				}
				case "objs":
				case "tobj":
				{
					// name, txd, drawDistance, flags             (one level)
					// name, txd, count, dd1 [, dd2 ...], flags   (several levels, older style)
					// tobj adds: timeOn, timeOff
					if ( parts.Length < 4 ) break;
					var o = new IdeObject { Name = parts[0], Txd = parts[1], Timed = section == "tobj" };
					int flagsIndex = 3;
					if ( int.TryParse( parts[2], out int n ) && n >= 1 && n <= 3 && LooksLikeCount( parts, n, section == "tobj" ) )
					{
						float best = 0;
						for ( int i = 0; i < n; i++ ) if ( float.TryParse( parts[3 + i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dd ) ) best = Math.Max( best, dd );
						o.DrawDistance = best > 0 ? best : 100f;
						flagsIndex = 3 + n;
					}
					else
					{
						if ( float.TryParse( parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dd ) ) o.DrawDistance = dd;
					}
					if ( flagsIndex < parts.Length && uint.TryParse( parts[flagsIndex], out var flags ) ) o.Flags = flags;
					if ( o.Timed && flagsIndex + 2 < parts.Length )
					{
						int.TryParse( parts[flagsIndex + 1], out o.TimeOn );
						int.TryParse( parts[flagsIndex + 2], out o.TimeOff );
					}
					// GTA IV's long form ends with the name of the .wdd holding the model (or "null").
					var last = parts[^1];
					if ( parts.Length > 5 && !last.Equals( "null", StringComparison.OrdinalIgnoreCase ) && !double.TryParse( last, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _ ) ) o.Wdd = last;
					ide.Objects.Add( o );
					break;
				}
				case "txdp":
					if ( parts.Length >= 2 ) ide.TxdParents.Add( (parts[0], parts[1]) );
					break;
			}
		}
		return ide;
	}

	/// <summary>Disambiguate "name, txd, 2, 100, 300, 0" (count form) from "name, txd, 2, 0" (a 2 m draw distance).</summary>
	static bool LooksLikeCount( string[] parts, int n, bool timed )
	{
		int expected = 3 + n + 1 + (timed ? 2 : 0);
		return parts.Length == expected;
	}
}
