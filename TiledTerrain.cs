namespace CustomMaps
{
    /// <summary>The sizes in <c>MapFixups</c>' use of the game's tiled terrain shader.</summary>
    internal static class TiledTerrain
    {
        /// <summary>How many of the donor's tiles would lie along one side of the map: what a repeat count
        /// made for one tile is multiplied by. 1 where either size is missing.</summary>
        public static float Repeats(float mapSide, float tileSide)
            => mapSide > 0f && tileSide > 0f ? mapSide / tileSide : 1f;
    }
}
