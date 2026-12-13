// The format readers use the engine's Vector3 for a few fields; outside s&box this stand-in is enough.
public struct Vector3( float x, float y, float z )
{
	public float x = x, y = y, z = z;
	public static Vector3 operator *( Vector3 a, float s ) => new( a.x * s, a.y * s, a.z * s );
	public override string ToString() => $"({x}, {y}, {z})";
}
