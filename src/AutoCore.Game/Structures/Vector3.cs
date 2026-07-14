namespace AutoCore.Game.Structures;

public struct Vector3
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }

    public Vector3(float x, float y, float z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public static Vector3 ReadNew(BinaryReader reader)
    {
        return new Vector3
        {
            X = reader.ReadSingle(),
            Y = reader.ReadSingle(),
            Z = reader.ReadSingle()
        };
    }

    public override string ToString()
    {
        return $"Vector3(X: {X} | Y: {Y} | Z: {Z})";
    }

    public float Dist(Vector3 other) => (float)Math.Sqrt(DistSq(other));

    public float DistSq(Vector3 other)
    {
        return (X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y) + (Z - other.Z) * (Z - other.Z);
    }

    /// <summary>Horizontal (ground-plane) distance, ignoring Y. Used by NPC combat-range checks so a
    /// frozen-Y height gap on sloped terrain can't inflate the distance and defeat the standoff.</summary>
    public float DistXZ(Vector3 other) => (float)Math.Sqrt(DistSqXZ(other));

    /// <summary>Squared horizontal distance, ignoring Y (see <see cref="DistXZ"/>).</summary>
    public float DistSqXZ(Vector3 other)
    {
        return (X - other.X) * (X - other.X) + (Z - other.Z) * (Z - other.Z);
    }
}
