namespace FourOpen.Game;

public readonly record struct Position(float X, float Y, float Z)
{
    public GridCell Cell => GridCell.FromWorld(X, Z);

    public float HorizontalDistanceSquared(Position other)
    {
        float dx = X - other.X, dz = Z - other.Z;
        return dx * dx + dz * dz;
    }
}

/// <summary>Horizontal coordinates within one map. X occupies the low word of the legacy cell key.</summary>
public readonly record struct GridCell(int X, int Z)
{
    public const int Size = 64;

    // Preserve the server's WORD conversion before integer division.
    public static int Coordinate(float world) => (ushort)world / Size;

    public static GridCell FromWorld(float x, float z) => new(Coordinate(x), Coordinate(z));

    public static GridCell FromKey(uint key) => new((int)(key & 0xFFFF), (int)(key >> 16));

    public uint Key => ((uint)(Z & 0xFFFF) << 16) | (uint)(X & 0xFFFF);

    /// <summary>Up to nine cells, in packet order (Z then X), including the center.</summary>
    public Neighborhood NeighborsAndSelf => new(this);

    // A value enumerator lets map iterators traverse the block without a second heap iterator.
    public readonly struct Neighborhood(GridCell center)
    {
        public Enumerator GetEnumerator() => new(center);

        public struct Enumerator(GridCell center)
        {
            private int _index = -1;

            public GridCell Current { get; private set; }

            public bool MoveNext()
            {
                while (++_index < 9)
                {
                    int x = center.X - 1 + _index % 3;
                    int z = center.Z - 1 + _index / 3;
                    if (x < 0 || z < 0) continue;
                    Current = new GridCell(x, z);
                    return true;
                }
                return false;
            }
        }
    }
}
