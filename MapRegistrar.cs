using System.Collections.Generic;
using NuclearOption.SceneLoading;

namespace CustomMaps
{
    /// <summary>
    /// Appends our maps to the game's catalogue, <c>MapLoader.Maps</c>.
    ///
    /// <c>MapLoader</c> is a ScriptableObject that lives for the whole process. Rather than guess a
    /// lifecycle hook that fills it at the right moment, every consumer of the array is prefixed with a
    /// call to <see cref="Ensure(MapLoader)"/>. That converges from any entry point, survives scene
    /// reloads, and works identically on a headless dedicated server, which never loads the main menu.
    ///
    /// Since December 2026 the game counts the maps past its own (<c>builtInMapCount</c>, taken in
    /// <c>OnEnable</c>) as modded, and gives each an id of 256 or more from a hash of its key
    /// (<c>GetModdedMapId</c>), so appending is all registration needs. Each map loads as the GameWorld
    /// scene plus a scene of ours (<see cref="SceneMaps"/>).
    /// </summary>
    internal static class MapRegistrar
    {
        public static void Ensure(MapLoader loader)
        {
            if (loader == null || Plugin.Disabled) return;

            IReadOnlyList<LoadedMap> maps = BundleLoader.Maps;
            if (maps.Count == 0) return;

            string root = SceneMaps.RootScene(loader);
            var candidates = new List<MapDetails>(maps.Count);
            foreach (LoadedMap m in maps)
            {
                if (m.Details == null) continue;
                if (string.IsNullOrEmpty(m.Details.RootScene)) m.Details.RootScene = root;
                if (string.IsNullOrEmpty(m.Details.AdditiveScene)) m.Details.AdditiveScene = SceneMaps.AdditiveSceneFor(m.PrefabName);
                candidates.Add(m.Details);
            }

            if (string.IsNullOrEmpty(root))
            {
                Plugin.LogError("the game's map list has no GameWorld scene to load custom maps into");
                return;
            }

            MapDetails[] merged = CatalogMerge.Append(loader.Maps, candidates, d => d != null ? d.JsonKey.Path : null);
            if (ReferenceEquals(merged, loader.Maps)) return;

            loader.Maps = merged;
            Plugin.LogInfo($"MapLoader now offers {merged.Length} map(s): " +
                           string.Join(", ", CatalogMerge.KeysOf(merged, d => d != null ? d.JsonKey.Path : null)));
        }
    }
}
