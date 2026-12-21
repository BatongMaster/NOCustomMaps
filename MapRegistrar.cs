using System.Collections.Generic;
using NuclearOption.SceneLoading;

namespace CustomMaps
{
    /// <summary>
    /// Appends our maps to the game's catalogue, <c>MapLoader.Maps</c>.
    ///
    /// Game 0.35 has one catalogue left: <c>MapSettingsManager</c> and its prefab list are gone, and
    /// <c>MapLoader</c> (a resource loaded once for the whole process, reached as <c>MapLoader.i</c>)
    /// resolves a mission's key to a <c>MapDetails</c> and loads its two scenes. Rather than guess a
    /// lifecycle hook that runs after every bundle has registered, every consumer of the array is
    /// prefixed with <see cref="Ensure(MapLoader)"/>. That converges from any entry point, survives
    /// scene reloads, and works identically on a headless dedicated server, which never loads the
    /// main menu.
    /// </summary>
    internal static class MapRegistrar
    {
        public static void Ensure(MapLoader loader)
        {
            if (loader == null || Plugin.Disabled) return;

            IReadOnlyList<LoadedMap> maps = BundleLoader.Maps;
            if (maps.Count == 0) return;

            string rootScene = RootSceneOf(loader);

            var candidates = new List<MapDetails>(maps.Count);
            foreach (LoadedMap m in maps)
            {
                if (m.Details == null) continue;

                // The shared GameWorld scene every shipped map loads first. Only known once a shipped
                // MapDetails is, hence here rather than where the MapDetails is made.
                if (string.IsNullOrEmpty(m.Details.RootScene) && !string.IsNullOrEmpty(rootScene))
                    m.Details.RootScene = rootScene;

                // A map whose prefab failed preparation this session stays out of the catalogue, so
                // the game says "not installed" instead of loading a map that will not load.
                if (MapFixups.IsRejected(m)) continue;

                candidates.Add(m.Details);
            }

            MapDetails[] merged = CatalogMerge.Append(loader.Maps, candidates, KeyOf);
            if (ReferenceEquals(merged, loader.Maps)) return;

            loader.Maps = merged;
            Plugin.LogInfo($"MapLoader now offers {merged.Length} map(s): " +
                           string.Join(", ", CatalogMerge.KeysOf(merged, KeyOf)));
        }

        static string KeyOf(MapDetails d) => d != null ? d.JsonKey.Path : null;

        /// <summary>The root scene of the shipped maps: the default map's, else the first one's.</summary>
        static string RootSceneOf(MapLoader loader)
        {
            if (loader.DefaultMap != null && !string.IsNullOrEmpty(loader.DefaultMap.RootScene))
                return loader.DefaultMap.RootScene;

            if (loader.Maps == null) return null;
            foreach (MapDetails d in loader.Maps)
            {
                if (d == null || string.IsNullOrEmpty(d.RootScene)) continue;
                if (MapScenes.IsMarker(d.AdditiveScene)) continue;
                return d.RootScene;
            }
            return null;
        }

        /// <summary>The shipped map whose key is <paramref name="jsonKeyPath"/> ("Terrain1" is Heartland,
        /// "Terrain_naval" Ignus Archipelago), or null.</summary>
        public static MapDetails Shipped(MapLoader loader, string jsonKeyPath)
        {
            if (loader?.Maps == null || string.IsNullOrEmpty(jsonKeyPath)) return null;
            foreach (MapDetails d in loader.Maps)
            {
                if (d == null || MapScenes.IsMarker(d.AdditiveScene)) continue;
                if (d.Matches(new MapKey { Path = jsonKeyPath })) return d;
            }
            return null;
        }

        /// <summary>Every shipped map with a scene of its own, in catalogue order.</summary>
        public static IEnumerable<MapDetails> ShippedAll(MapLoader loader)
        {
            if (loader?.Maps == null) yield break;
            foreach (MapDetails d in loader.Maps)
            {
                if (d == null || string.IsNullOrEmpty(d.AdditiveScene) || MapScenes.IsMarker(d.AdditiveScene)) continue;
                yield return d;
            }
        }
    }
}
