using System.Diagnostics;
using Sandbox;

namespace Dishonored.Streaming;

/// <summary>
/// Streams a Dishonored level while you play. The map scene holds one GameObject per grid cell (tag <c>dis_cell</c>, at
/// the cell's centre) whose children are placeholders (tag <c>dis_prop</c>): the placement transform, the model's
/// mount path as the name, a <c>ddNNN</c> tag with the draw distance in units, and no renderer. Each frame the cells
/// nearest the camera are materialised - models loaded asynchronously, a few at a time, renderers and colliders added
/// within a millisecond budget - and objects beyond their draw distance are switched off again. LOD stand-ins (tag
/// <c>dis_lod</c>) are shown only beyond a near distance so they do not z-fight with the detail they replace.
/// <para>
/// The same source is shipped as <c>GameCode/DishonoredStreamer.cs</c> for game projects, because components inside a mount
/// dll may not survive the scene round trip; whichever instance starts first takes the job.
/// </para>
/// </summary>
public sealed class DishonoredStreamer : Component
{
	/// <summary>Furthest anything is considered (units). Individual objects use their own draw distance below this.</summary>
	[Property] public float Distance { get; set; } = 60000f;

	/// <summary>Milliseconds a frame may spend attaching renderers and colliders.</summary>
	[Property] public float FrameBudgetMs { get; set; } = 4f;

	/// <summary>Model conversions in flight at once.</summary>
	[Property] public int MaxConcurrentLoads { get; set; } = 6;

	/// <summary>Fraction of an object's draw distance inside which its LOD stand-in is hidden.</summary>
	[Property] public float LodNear { get; set; } = 0.35f;

	const float Hysteresis = 1.25f;
	const string ActiveTag = "dis_streamer_active";

	sealed class Prop
	{
		public GameObject Object;
		public Vector3 Position;
		public float Vis2;        // squared draw distance
		public float Near2;       // squared near cut-off (LOD stand-ins), 0 for detail
		public bool Lod;
		public bool Live;         // renderer/collider attached
		public bool Failed;
	}

	sealed class Cell
	{
		public GameObject Object;
		public Vector3 Position;
		public float Radius2;     // squared (cell half-diagonal + largest draw distance in the cell)
		public List<Prop> Props = new();
		public int Pending;
	}

	readonly List<Cell> _cells = new();
	readonly Dictionary<string, Model> _models = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _loading = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _failed = new( StringComparer.OrdinalIgnoreCase );
	readonly Stopwatch _watch = new();
	static readonly Sandbox.Diagnostics.Logger Log = new( "Dishonored" );
	bool _active;
	int _materialised, _hidden, _updates, _loopTicks, _lastTickFrame = -1;
	float _nextReport;
	string _focusSource = "none";

	protected override void OnStart()
	{
		if ( Scene.GetAllObjects( false ).Any( go => go.Tags.Has( ActiveTag, false ) && go != GameObject ) )
		{
			Log.Info( "streamer: another streamer is already active in this scene, standing by" );
			return;
		}
		GameObject.Tags.Add( ActiveTag );
		_active = true;

		float cellHalf = 0f;
		foreach ( var go in Scene.GetAllObjects( false ) )
		{
			if ( !go.Tags.Has( "dis_cell", false ) ) continue;
			var cell = new Cell { Object = go, Position = go.WorldPosition };
			float maxDraw = 0f;
			foreach ( var child in go.Children )
			{
				if ( !child.Tags.Has( "dis_prop", false ) ) continue;
				float draw = DrawDistance( child );
				var prop = new Prop { Object = child, Position = child.WorldPosition, Vis2 = draw * draw, Lod = child.Tags.Has( "dis_lod", false ) };
				if ( prop.Lod ) { float near = NearDistance( child ) ?? draw * LodNear; prop.Near2 = near * near; }
				if ( child.Components.Get<ModelRenderer>() is not null ) prop.Live = true; else cell.Pending++;
				cell.Props.Add( prop );
				maxDraw = MathF.Max( maxDraw, draw );
				cellHalf = MathF.Max( cellHalf, (child.WorldPosition - go.WorldPosition).WithZ( 0 ).Length );
			}
			float radius = maxDraw + cellHalf * 1.5f;
			cell.Radius2 = radius * radius;
			_cells.Add( cell );
		}

		Log.Info( $"streamer: {_cells.Count} cells, {_cells.Sum( c => c.Pending )} props to stream (max distance {Distance:0} units)" );
		_ = Loop();
	}

	static float? NearDistance( GameObject go )
	{
		foreach ( var tag in go.Tags.TryGetAll() )
		{
			if ( tag.Length > 2 && tag[0] == 'l' && tag[1] == 'n' && int.TryParse( tag.AsSpan( 2 ), out int v ) ) return v;
		}
		return null;
	}

	static float DrawDistance( GameObject go )
	{
		foreach ( var tag in go.Tags.TryGetAll() )
		{
			if ( tag.Length > 2 && tag[0] == 'd' && tag[1] == 'd' && int.TryParse( tag.AsSpan( 2 ), out int v ) ) return v;
		}
		return 6000f;
	}

	async Task Loop()
	{
		while ( _active && GameObject.IsValid() && Scene.IsValid() )
		{
			try { _loopTicks++; Tick(); }
			catch ( Exception e ) { Log.Warning( $"streamer loop: {e.Message}" ); }
			await Task.Frame();
		}
	}

	protected override void OnUpdate()
	{
		_updates++;
		Tick();
	}

	Vector3? Focus()
	{
		if ( Scene.Camera is { } cam ) { _focusSource = "Scene.Camera"; return cam.WorldPosition; }
		var anyCam = Scene.GetAllComponents<CameraComponent>().FirstOrDefault();
		if ( anyCam is not null ) { _focusSource = "CameraComponent"; return anyCam.WorldPosition; }
		var sp = Scene.GetAllComponents<SpawnPoint>().FirstOrDefault();
		if ( sp is not null ) { _focusSource = "SpawnPoint"; return sp.WorldPosition; }
		_focusSource = "none";
		return null;
	}

	void Tick()
	{
		if ( !_active || _cells.Count == 0 ) return;
		int frame = (int)(RealTime.Now * 1000);
		if ( frame == _lastTickFrame ) return;
		_lastTickFrame = frame;

		var focus = Focus();
		if ( focus is null )
		{
			if ( RealTime.Now > _nextReport ) { _nextReport = RealTime.Now + 10f; Log.Info( "streamer: no camera or spawn point to stream around yet" ); }
			return;
		}

		_watch.Restart();
		var f = focus.Value;
		float max2 = Distance * Distance;

		var near = new List<(float D2, Cell Cell)>();
		foreach ( var cell in _cells )
		{
			float d2 = (cell.Position - f).WithZ( 0 ).LengthSquared;
			bool inRange = d2 <= MathF.Min( cell.Radius2, max2 );
			if ( inRange ) { near.Add( (d2, cell) ); if ( !cell.Object.Enabled ) cell.Object.Enabled = true; }
			else if ( d2 > cell.Radius2 * Hysteresis * Hysteresis && cell.Object.Enabled ) cell.Object.Enabled = false;
		}
		near.Sort( ( a, b ) => a.D2.CompareTo( b.D2 ) );

		int examined = 0;
		foreach ( var (_, cell) in near )
		{
			foreach ( var prop in cell.Props )
			{
				if ( (++examined & 255) == 0 && _watch.Elapsed.TotalMilliseconds > FrameBudgetMs ) return;
				var go = prop.Object;
				if ( !go.IsValid() || prop.Failed ) continue;

				float d2 = (prop.Position - f).LengthSquared;
				bool wanted = d2 <= prop.Vis2 && d2 >= prop.Near2;

				if ( !prop.Live )
				{
					if ( !wanted ) continue;
					var path = go.Name;
					if ( _failed.Contains( path ) ) { prop.Failed = true; cell.Pending--; continue; }
					if ( !_models.TryGetValue( path, out var model ) )
					{
						if ( !_loading.Contains( path ) && _loading.Count < MaxConcurrentLoads ) _ = LoadModel( path );
						continue;
					}
					if ( _watch.Elapsed.TotalMilliseconds > FrameBudgetMs ) return;
					Materialise( go, model );
					prop.Live = true; cell.Pending--; _materialised++;
					if ( !go.Enabled ) go.Enabled = true;
				}
				else if ( go.Enabled )
				{
					bool keep = d2 <= prop.Vis2 * Hysteresis * Hysteresis && d2 >= prop.Near2 / (Hysteresis * Hysteresis);
					if ( !keep ) { go.Enabled = false; _hidden++; }
				}
				else if ( wanted ) { go.Enabled = true; _hidden--; }
			}
		}

		if ( RealTime.Now > _nextReport )
		{
			_nextReport = RealTime.Now + 10f;
			int pending = near.Sum( n => n.Cell.Pending );
			Log.Info( $"streamer: {near.Count} cells in range of {_focusSource} at {f / 39.37f:0} m, {pending} props pending nearby, {_materialised} materialised ({_hidden} hidden for distance), {_models.Count} models loaded, {_loading.Count} loading, {_failed.Count} failed; ticks: {_updates} OnUpdate / {_loopTicks} loop" );
		}
	}

	async Task LoadModel( string path )
	{
		_loading.Add( path );
		try
		{
			var model = await Model.LoadAsync( path );
			if ( model is null || model.IsError ) { _failed.Add( path ); if ( _failed.Count <= 10 ) Log.Warning( $"streamer: could not load {path}" ); }
			else _models[path] = model;
		}
		catch ( Exception e )
		{
			_failed.Add( path );
			if ( _failed.Count <= 10 ) Log.Warning( $"streamer: {path}: {e.Message}" );
		}
		finally { _loading.Remove( path ); }
	}

	static void Materialise( GameObject prop, Model model )
	{
		var renderer = prop.Components.Create<ModelRenderer>();
		renderer.Model = model;
		if ( model.Physics is not null && model.Physics.Parts.Count > 0 )
		{
			var collider = prop.Components.Create<ModelCollider>();
			collider.Model = model;
			collider.Static = true;
		}
	}
}
