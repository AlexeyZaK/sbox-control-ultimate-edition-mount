using System.Diagnostics;
using Sandbox;

namespace Control;

/// <summary>
/// Streams a Control level while you play. The level scene holds one GameObject per streaming cell (tag
/// <c>control_cell</c>, placed at the cell's centre) whose children are placeholders (tag <c>control_prop</c>): the
/// placement transform plus the mesh's mount path as the name, and no renderer. Each frame the cells nearest the
/// camera are materialised — models loaded asynchronously, a few per frame, renderers and colliders added within a
/// millisecond budget — and cells far behind are switched off again.
/// <para>
/// The same source is shipped as <c>GameCode/ControlStreamer.cs</c> for game projects, because components inside a
/// mount dll may not survive the scene round trip; whichever instance starts first takes the job.
/// </para>
/// </summary>
public sealed class ControlCellStreamer : Component
{
	/// <summary>Distance from the camera (inches) within which a cell is fully materialised (control.json StreamDistance; 10000 ≈ 250 m — Control's halls are long).</summary>
	[Property] public float Distance { get; set; } = 10000f;

	/// <summary>Milliseconds a frame may spend attaching renderers and colliders.</summary>
	[Property] public float FrameBudgetMs { get; set; } = 4f;

	/// <summary>Model conversions in flight at once (each is a binfbx + texture decode).</summary>
	[Property] public int MaxConcurrentLoads { get; set; } = 4;

	/// <summary>
	/// A prop whose bounding radius (× its scale) is at least this many units is shown out to the full Distance; smaller
	/// ones are shown out to Distance × sqrt(radius / DetailRadius), never less than Distance × MinFraction. 600 ≈ 15 m:
	/// walls and floors reach ~100 m, furniture ~60 m, clutter ~30 m.
	/// </summary>
	[Property] public float DetailRadius { get; set; } = 600f;
	[Property] public float MinFraction { get; set; } = 0.12f;

	/// <summary>Cells and props switch off this much further out than they switch on.</summary>
	const float Hysteresis = 1.3f;
	const string ActiveTag = "control_streamer_active";

	sealed class Prop
	{
		public GameObject Object;
		public Vector3 Position;
		public float Scale = 1f;
		public float Vis2;        // squared distance within which it is shown; 0 = model not loaded yet
		public bool Live;         // renderer/collider attached
	}

	sealed class Cell
	{
		public GameObject Object;
		public Vector3 Position;
		public List<Prop> Props = new();
		public int Pending;       // props without a renderer yet
	}

	readonly List<Cell> _cells = new();
	readonly Dictionary<string, Model> _models = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _loading = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _failed = new( StringComparer.OrdinalIgnoreCase );
	readonly Stopwatch _watch = new();
	static readonly Sandbox.Diagnostics.Logger Log = new( "Control" );
	bool _active;
	int _materialised, _hidden;
	float _nextReport;
	int _updates, _loopTicks;
	string _focusSource = "none";

	protected override void OnStart()
	{
		if ( Scene.GetAllObjects( false ).Any( go => go.Tags.Has( ActiveTag, false ) && go != GameObject ) )
		{
			Log.Info( "[Control] streamer: another streamer is already active in this scene, standing by" );
			return;
		}
		GameObject.Tags.Add( ActiveTag );
		_active = true;

		foreach ( var go in Scene.GetAllObjects( false ) )
		{
			if ( !go.Tags.Has( "control_cell", false ) ) continue;
			var cell = new Cell { Object = go, Position = go.WorldPosition };
			foreach ( var child in go.Children )
			{
				if ( !child.Tags.Has( "control_prop", false ) ) continue;
				var scale = child.WorldScale;
				var prop = new Prop { Object = child, Position = child.WorldPosition, Scale = MathF.Max( MathF.Abs( scale.x ), MathF.Max( MathF.Abs( scale.y ), MathF.Abs( scale.z ) ) ) };
				if ( child.Components.Get<ModelRenderer>() is { } existing ) { prop.Live = true; prop.Vis2 = Visible2( existing.Model, prop.Scale ); }
				else cell.Pending++;
				cell.Props.Add( prop );
			}
			_cells.Add( cell );
		}

		Log.Info( $"[Control] streamer: {_cells.Count} cells, {_cells.Sum( c => c.Pending )} props to stream (distance {Distance:0} units, detail radius {DetailRadius:0})" );

		// Components living in a mount assembly are not guaranteed a per-frame OnUpdate in every host scene, so the
		// work is also driven from a frame loop started here; whichever ticks first does the work for that frame.
		_ = Loop();
	}

	async Task Loop()
	{
		while ( _active && GameObject.IsValid() && Scene.IsValid() )
		{
			try { _loopTicks++; Tick(); }
			catch ( Exception e ) { Log.Warning( $"[Control] streamer loop: {e.Message}" ); }
			await Task.Frame();
		}
	}

	protected override void OnUpdate()
	{
		_updates++;
		Tick();
	}

	int _lastTickFrame = -1;

	Vector3? Focus()
	{
		if ( Scene.Camera is { } cam ) { _focusSource = "Scene.Camera"; WhiteSky( cam ); return cam.WorldPosition; }
		var anyCam = Scene.GetAllComponents<CameraComponent>().FirstOrDefault();
		if ( anyCam is not null ) { _focusSource = "CameraComponent"; return anyCam.WorldPosition; }
		var sp = Scene.GetAllComponents<SpawnPoint>().FirstOrDefault();
		if ( sp is not null ) { _focusSource = "SpawnPoint"; return sp.WorldPosition; }
		_focusSource = "none";
		return null;
	}

	/// <summary>With no skybox (LevelSettings.Sky 0) the camera's clear colour is the sky: Control's exterior is a white void.</summary>
	static void WhiteSky( CameraComponent cam )
	{
		if ( Control.Resource.LevelSettings.Sky != 0 ) return;
		if ( cam.BackgroundColor != Color.White ) { cam.BackgroundColor = Color.White; }
		if ( (cam.ClearFlags & ClearFlags.Color) == 0 ) cam.ClearFlags |= ClearFlags.Color;
	}

	void Tick()
	{
		if ( !_active || _cells.Count == 0 ) return;
		int frame = (int)(RealTime.Now * 1000);
		if ( frame == _lastTickFrame ) return; // already ran this frame (OnUpdate + loop)
		_lastTickFrame = frame;

		var focus = Focus();
		if ( focus is null )
		{
			if ( RealTime.Now > _nextReport ) { _nextReport = RealTime.Now + 10f; Log.Info( "[Control] streamer: no camera or spawn point to stream around yet" ); }
			return;
		}

		_watch.Restart();
		float on2 = Distance * Distance, off2 = Distance * Hysteresis * Distance * Hysteresis;
		var f = focus.Value;

		// Nearest cells first (horizontal distance: floors stack).
		var near = new List<(float D2, Cell Cell)>();
		foreach ( var cell in _cells )
		{
			float d2 = (cell.Position - f).WithZ( 0 ).LengthSquared;
			if ( d2 <= on2 ) { near.Add( (d2, cell) ); if ( !cell.Object.Enabled ) cell.Object.Enabled = true; }
			else if ( d2 > off2 && cell.Object.Enabled ) cell.Object.Enabled = false;
		}
		near.Sort( ( a, b ) => a.D2.CompareTo( b.D2 ) );

		int examined = 0;
		foreach ( var (_, cell) in near )
		{
			foreach ( var prop in cell.Props )
			{
				if ( (++examined & 255) == 0 && _watch.Elapsed.TotalMilliseconds > FrameBudgetMs ) return;
				var go = prop.Object;
				if ( !go.IsValid() ) continue;

				if ( prop.Vis2 < 0f ) continue; // its model failed to load
				if ( prop.Vis2 == 0f )
				{
					var path = go.Name;
					if ( _failed.Contains( path ) ) { prop.Vis2 = -1f; cell.Pending--; continue; }
					if ( !_models.TryGetValue( path, out var model ) )
					{
						if ( !_loading.Contains( path ) && _loading.Count < MaxConcurrentLoads ) _ = LoadModel( path );
						continue;
					}
					prop.Vis2 = Visible2( model, prop.Scale );
				}

				float d2 = (prop.Position - f).LengthSquared;
				if ( !prop.Live )
				{
					if ( d2 > prop.Vis2 ) continue;
					if ( _watch.Elapsed.TotalMilliseconds > FrameBudgetMs ) return;
					if ( _models.TryGetValue( go.Name, out var model ) ) Materialise( go, model );
					prop.Live = true; cell.Pending--; _materialised++;
					if ( !go.Enabled ) go.Enabled = true;
				}
				else if ( go.Enabled ) { if ( d2 > prop.Vis2 * Hysteresis * Hysteresis ) { go.Enabled = false; _hidden++; } }
				else if ( d2 <= prop.Vis2 ) { go.Enabled = true; _hidden--; }
			}
		}

		if ( RealTime.Now > _nextReport )
		{
			_nextReport = RealTime.Now + 10f;
			int pending = near.Sum( n => n.Cell.Pending );
			var nearest = _cells.Count > 0 ? Math.Sqrt( _cells.Min( c => (c.Position - f).WithZ( 0 ).LengthSquared ) ) : -1;
			Log.Info( $"[Control] streamer: {near.Count} cells in range (nearest cell {nearest:0} units from {_focusSource} at {f:0}), {pending} props pending nearby, {_materialised} materialised ({_hidden} of them hidden for distance), {_models.Count} models loaded, {_loading.Count} loading, {_failed.Count} failed; ticks: {_updates} OnUpdate / {_loopTicks} loop" );
		}
	}

	/// <summary>Squared distance within which a prop with this model is shown: size-aware, so clutter drops out long before walls do.</summary>
	float Visible2( Model model, float scale )
	{
		float radius = model is { IsValid: true } ? model.Bounds.Size.Length * 0.5f * MathF.Max( scale, 0.01f ) : DetailRadius;
		float fraction = Math.Clamp( MathF.Sqrt( radius / MathF.Max( DetailRadius, 1f ) ), MinFraction, 1f );
		float d = Distance * fraction;
		return d * d;
	}

	async Task LoadModel( string path )
	{
		_loading.Add( path );
		try
		{
			var model = await Model.LoadAsync( path );
			if ( model is null || model.IsError ) { _failed.Add( path ); if ( _failed.Count <= 10 ) Log.Warning( $"[Control] streamer: could not load {path}" ); }
			else _models[path] = model;
		}
		catch ( Exception e )
		{
			_failed.Add( path );
			if ( _failed.Count <= 10 ) Log.Warning( $"[Control] streamer: {path}: {e.Message}" );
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
