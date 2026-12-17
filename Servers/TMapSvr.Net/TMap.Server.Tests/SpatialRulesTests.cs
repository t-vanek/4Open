using FourOpen.Game;
using Xunit;

namespace TMap.Server.Tests;

public class SpatialRulesTests
{
    [Fact]
    public void WorldCoordinatesKeepWordConversionAndIgnoreHeight()
    {
        foreach (float x in new[] { -1f, 0, MathF.BitDecrement(64), 64, 65535, 65536, 65537 })
        {
            var position = new Position(x, 1000, 128);
            Assert.Equal(new GridCell((ushort)x / 64, 2), position.Cell);
            Assert.Equal(0f, position.HorizontalDistanceSquared(position with { Y = -1000 }));
        }
        Assert.Equal(0xABCD1234u, GridCell.FromKey(0xABCD1234u).Key);
        Assert.Equal(new GridCell(0x1234, 0xABCD), GridCell.FromKey(0xABCD1234u));
    }

    [Fact]
    public void NeighborhoodMatchesLegacyScanAtEdgesAndInterior()
    {
        int[] coordinates = [0, 1, 2, 57, 1023, 65535];
        foreach (int z in coordinates)
        foreach (int x in coordinates)
        {
            var expected = new List<uint>();
            for (int row = Math.Max(0, z - 1); row <= z + 1; row++)
                for (int column = Math.Max(0, x - 1); column <= x + 1; column++)
                    expected.Add(((uint)row << 16) | (uint)(column & 0xFFFF));

            var actual = new List<uint>();
            foreach (var cell in new GridCell(x, z).NeighborsAndSelf) actual.Add(cell.Key);
            Assert.Equal(expected, actual);
        }
    }

    private sealed record Occurrence(int Id);

    [Fact]
    public void EqualValuesWithDifferentReferencesLeaveAndEnterInInputOrder()
    {
        var old = new Occurrence(1);
        var replacement = new Occurrence(1);
        var staying = new Occurrence(2);
        var leaving = new Occurrence(3);
        var joining = new Occurrence(4);
        var entered = new List<Occurrence>();
        var left = new List<Occurrence>();

        Visibility.AppendChanges([leaving, staying, old], [replacement, staying, joining], entered, left);

        Assert.Collection(entered, p => Assert.Same(replacement, p), p => Assert.Same(joining, p));
        Assert.Collection(left, p => Assert.Same(leaving, p), p => Assert.Same(old, p));
    }
}
