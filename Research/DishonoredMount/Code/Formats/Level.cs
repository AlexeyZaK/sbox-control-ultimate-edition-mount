namespace Dishonored.Formats;

/// <summary>One placed static mesh in a level: which mesh, where (UE3 local-to-world, row-vector convention), with what material overrides.</summary>
public sealed class MeshPlacement
{
	public string Actor = "";
	public string ActorClass = "";
	public string Component = "";
	public int Mesh;                 // package index of the UStaticMesh
	public int[] Materials = Array.Empty<int>();
	public float[] Matrix = Mat4.Identity();
	public bool Hidden;
	public float CullDistance;       // UE3 units, 0 = infinite
	public string Source = "";       // how the transform was obtained (diagnostics)
}

/// <summary>Row-vector 4×4 helpers matching UE3's FMatrix (translation in row 3; v' = v · M; A then B = A · B).</summary>
public static class Mat4
{
	public static float[] Identity() => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

	public static float[] Multiply( float[] a, float[] b )
	{
		var r = new float[16];
		for ( int i = 0; i < 4; i++ )
			for ( int j = 0; j < 4; j++ )
				r[i * 4 + j] = a[i * 4] * b[j] + a[i * 4 + 1] * b[4 + j] + a[i * 4 + 2] * b[8 + j] + a[i * 4 + 3] * b[12 + j];
		return r;
	}

	/// <summary>FScaleRotationTranslationMatrix: scale, then rotate (UE3 FRotator in 65536ths of a turn), then translate.</summary>
	public static float[] ScaleRotationTranslation( (float X, float Y, float Z) scale, (int Pitch, int Yaw, int Roll) rot, (float X, float Y, float Z) origin )
	{
		const double k = Math.PI * 2.0 / 65536.0;
		double sp = Math.Sin( rot.Pitch * k ), cp = Math.Cos( rot.Pitch * k );
		double sy = Math.Sin( rot.Yaw * k ), cy = Math.Cos( rot.Yaw * k );
		double sr = Math.Sin( rot.Roll * k ), cr = Math.Cos( rot.Roll * k );
		var m = new float[16];
		m[0] = (float)(cp * cy * scale.X); m[1] = (float)(cp * sy * scale.X); m[2] = (float)(sp * scale.X); m[3] = 0;
		m[4] = (float)((sr * sp * cy - cr * sy) * scale.Y); m[5] = (float)((sr * sp * sy + cr * cy) * scale.Y); m[6] = (float)(-sr * cp * scale.Y); m[7] = 0;
		m[8] = (float)(-(cr * sp * cy + sr * sy) * scale.Z); m[9] = (float)((cy * sr - cr * sp * sy) * scale.Z); m[10] = (float)(cr * cp * scale.Z); m[11] = 0;
		m[12] = origin.X; m[13] = origin.Y; m[14] = origin.Z; m[15] = 1;
		return m;
	}

	public static float[] Read( byte[] d, int p )
	{
		var m = new float[16];
		for ( int i = 0; i < 16; i++ ) m[i] = Bin.F32( d, p + i * 4 );
		return m;
	}

	public static bool Plausible( float[] m )
	{
		for ( int i = 0; i < 16; i++ ) if ( float.IsNaN( m[i] ) || float.IsInfinity( m[i] ) || MathF.Abs( m[i] ) > 1e7f ) return false;
		if ( MathF.Abs( m[15] - 1f ) > 1e-3f || MathF.Abs( m[3] ) > 1e-3f || MathF.Abs( m[7] ) > 1e-3f || MathF.Abs( m[11] ) > 1e-3f ) return false;
		float lx = MathF.Sqrt( m[0] * m[0] + m[1] * m[1] + m[2] * m[2] );
		float ly = MathF.Sqrt( m[4] * m[4] + m[5] * m[5] + m[6] * m[6] );
		float lz = MathF.Sqrt( m[8] * m[8] + m[9] * m[9] + m[10] * m[10] );
		return lx > 1e-4f && ly > 1e-4f && lz > 1e-4f && lx < 1e4f && ly < 1e4f && lz < 1e4f;
	}
}

/// <summary>
/// Static-mesh placements in a cooked level package: every StaticMeshComponent owned by an actor in the level,
/// with its transform from the owning actor (Location / Rotation / DrawScale) and the component's relative transform,
/// or - for the cook's StaticMeshCollectionActor bundles - the cached local-to-world matrices stored after the actor's
/// properties.
/// </summary>
public static class Level
{
	public sealed class Stats
	{
		public int Components, Placed, Hidden, NoMesh, Collection, CollectionMatrixMissing, Failed, Actors;
		public Dictionary<string, int> ActorClasses = new();
		public Dictionary<string, int> Layouts = new();   // object preamble variants seen (diagnostics)
		public List<string> Errors = new();
		public override string ToString() => $"{Components} components → {Placed} placed ({Collection} from collections, {CollectionMatrixMissing} without a cached matrix), {Hidden} hidden, {NoMesh} without a mesh, {Failed} failed";
	}

	public static List<MeshPlacement> Placements( UnrealPackage pkg, Stats stats = null )
	{
		stats ??= new Stats();
		var result = new List<MeshPlacement>();
		var actorCache = new Dictionary<int, UnrealObject>();
		var collectionMatrices = new Dictionary<int, (int[] Components, float[][] Matrices)>();

		foreach ( var e in pkg.Exports )
		{
			if ( !e.ClassName.EndsWith( "StaticMeshComponent", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( e.OuterIndex <= 0 ) continue;
			var actor = pkg.Export( e.OuterIndex );
			if ( actor is null ) continue;
			// Only components of actors that live directly in a Level (not archetypes, prefabs or default objects).
			var levelClass = pkg.ClassOf( actor.OuterIndex );
			if ( levelClass is null || !levelClass.Equals( "Level", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( actor.ObjectName.StartsWith( "Default__", StringComparison.Ordinal ) ) continue;
			stats.Components++;

			try
			{
				var comp = UnrealObject.Load( pkg, e );
				stats.Layouts[$"component:{comp.Layout}"] = stats.Layouts.GetValueOrDefault( $"component:{comp.Layout}" ) + 1;
				int mesh = comp.Object( "StaticMesh" );
				if ( mesh == 0 ) { stats.NoMesh++; continue; }
				if ( comp.Bool( "HiddenGame" ) ) { stats.Hidden++; continue; }

				if ( !actorCache.TryGetValue( e.OuterIndex, out var actorObj ) )
				{
					actorObj = UnrealObject.Load( pkg, actor );
					actorCache[e.OuterIndex] = actorObj;
					stats.Layouts[$"actor:{actorObj.Layout}"] = stats.Layouts.GetValueOrDefault( $"actor:{actorObj.Layout}" ) + 1;
					stats.Actors++;
					stats.ActorClasses[actor.ClassName] = stats.ActorClasses.GetValueOrDefault( actor.ClassName ) + 1;
				}
				if ( actorObj.Bool( "bHidden" ) && !actor.ClassName.Contains( "Collection", StringComparison.OrdinalIgnoreCase ) ) { stats.Hidden++; continue; }

				var placement = new MeshPlacement
				{
					Actor = actor.ObjectName, ActorClass = actor.ClassName, Component = e.ObjectName, Mesh = mesh,
					Materials = comp.ObjectArray( "Materials" ),
					CullDistance = comp.Float( "CachedMaxDrawDistance", comp.Float( "MaxDrawDistance", 0f ) ),
				};

				bool isCollection = actor.ClassName.Contains( "StaticMeshCollectionActor", StringComparison.OrdinalIgnoreCase );
				float[] matrix = null;
				if ( isCollection )
				{
					if ( !collectionMatrices.TryGetValue( e.OuterIndex, out var cm ) )
					{
						cm = CollectionMatrices( actorObj );
						collectionMatrices[e.OuterIndex] = cm;
					}
					int slot = Array.IndexOf( cm.Components, e.Index + 1 );
					if ( slot >= 0 && slot < cm.Matrices.Length ) { matrix = cm.Matrices[slot]; placement.Source = "collection"; stats.Collection++; }
					else stats.CollectionMatrixMissing++;
				}
				if ( matrix is null )
				{
					matrix = ComponentToWorld( comp, actorObj, out var source );
					placement.Source = source;
				}
				placement.Matrix = matrix;
				result.Add( placement );
				stats.Placed++;
			}
			catch ( Exception ex )
			{
				stats.Failed++;
				if ( stats.Errors.Count < 6 ) stats.Errors.Add( $"{actor.ObjectName}.{e.ObjectName}: {ex.Message}" );
			}
		}
		return result;
	}

	/// <summary>Locations of PlayerStart actors (UE3 units), for the spawn point.</summary>
	public static List<(float X, float Y, float Z)> PlayerStarts( UnrealPackage pkg )
	{
		var list = new List<(float, float, float)>();
		foreach ( var e in pkg.Exports )
		{
			if ( !e.ClassName.Contains( "PlayerStart", StringComparison.OrdinalIgnoreCase ) || e.ObjectName.StartsWith( "Default__" ) ) continue;
			try
			{
				var o = UnrealObject.Load( pkg, e );
				if ( o.Has( "Location" ) ) list.Add( o.Vector( "Location" ) );
			}
			catch ( Exception ) { }
		}
		return list;
	}

	/// <summary>Component relative transform × actor transform.</summary>
	static float[] ComponentToWorld( UnrealObject comp, UnrealObject actor, out string source )
	{
		float drawScale = actor.Float( "DrawScale", 1f );
		var ds3 = actor.Vector( "DrawScale3D", (1f, 1f, 1f) );
		var actorMatrix = Mat4.ScaleRotationTranslation( (ds3.X * drawScale, ds3.Y * drawScale, ds3.Z * drawScale), actor.Rotator( "Rotation" ), actor.Vector( "Location" ) );

		float scale = comp.Float( "Scale", 1f );
		var s3 = comp.Vector( "Scale3D", (1f, 1f, 1f) );
		bool hasRelative = comp.Has( "Translation" ) || comp.Has( "Rotation" ) || comp.Has( "Scale" ) || comp.Has( "Scale3D" );
		if ( !hasRelative ) { source = "actor"; return actorMatrix; }
		var rel = Mat4.ScaleRotationTranslation( (s3.X * scale, s3.Y * scale, s3.Z * scale), comp.Rotator( "Rotation" ), comp.Vector( "Translation" ) );
		source = "component×actor";
		if ( comp.Bool( "AbsoluteTranslation" ) || comp.Bool( "AbsoluteRotation" ) || comp.Bool( "AbsoluteScale" ) ) source += "(absolute flags ignored)";
		return Mat4.Multiply( rel, actorMatrix );
	}

	/// <summary>
	/// StaticMeshCollectionActor: after the properties the cook writes the components' cached local-to-world matrices
	/// (one 64-byte FMatrix per entry of StaticMeshComponents, with or without a count in front).
	/// </summary>
	static (int[] Components, float[][] Matrices) CollectionMatrices( UnrealObject actor )
	{
		var comps = actor.ObjectArray( "StaticMeshComponents" );
		var d = actor.Data;
		int remaining = d.Length - actor.NativeOffset;
		var matrices = new List<float[]>();
		if ( comps.Length == 0 || remaining < 64 ) return (comps, Array.Empty<float[]>());

		int p = actor.NativeOffset;
		// Count prefix?
		if ( remaining >= 4 + 64 * comps.Length && Bin.I32( d, p ) == comps.Length ) p += 4;
		else if ( remaining < 64 * comps.Length )
		{
			// Try a few alternative prefixes (counts, flags) before the matrix run.
			int best = -1;
			for ( int off = 0; off <= 16 && actor.NativeOffset + off + 64 <= d.Length; off += 4 )
				if ( Mat4.Plausible( Mat4.Read( d, actor.NativeOffset + off ) ) ) { best = off; break; }
			if ( best < 0 ) return (comps, Array.Empty<float[]>());
			p = actor.NativeOffset + best;
		}
		else if ( !Mat4.Plausible( Mat4.Read( d, p ) ) )
		{
			int best = -1;
			for ( int off = 4; off <= 16 && p + off + 64 * comps.Length <= d.Length; off += 4 )
				if ( Mat4.Plausible( Mat4.Read( d, p + off ) ) ) { best = off; break; }
			if ( best < 0 ) return (comps, Array.Empty<float[]>());
			p += best;
		}
		for ( int i = 0; i < comps.Length && p + 64 <= d.Length; i++ )
		{
			var m = Mat4.Read( d, p );
			if ( !Mat4.Plausible( m ) ) break;
			matrices.Add( m );
			p += 64;
		}
		return (comps, matrices.ToArray());
	}
}
