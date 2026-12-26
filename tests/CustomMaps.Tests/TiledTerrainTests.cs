using CustomMaps;
using Xunit;

public class TiledTerrainTests
{
    [Fact]
    public void ASwissAlpsSizedMapRepeatsDetailAsOftenPerMetreAsHeartland()
    {
        // Heartland: 81,920 m in 2 x 2 tiles. 51 macro repeats a tile are one every 803 m.
        float r = TiledTerrain.Repeats(199680f, 40960f);
        Assert.Equal(4.875f, r, 4);
        Assert.Equal(40960f / 51f, 199680f / (51f * r), 2);
    }

    [Theory]
    [InlineData(0f, 40960f)]
    [InlineData(199680f, 0f)]
    public void AMissingSizeChangesNothing(float map, float tile) => Assert.Equal(1f, TiledTerrain.Repeats(map, tile));
}
