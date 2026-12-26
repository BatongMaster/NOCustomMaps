using System;
using System.Collections.Generic;
using System.Diagnostics;
using Cysharp.Threading.Tasks;
using Mirage;
using NuclearOption.Effects;
using NuclearOption.SceneLoading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CustomMaps
{
    /// <summary>
    /// The shipped maps a custom map borrows from (terrain materials, grass, music, airbases, city
    /// buildings), kept as inactive copies for the session.
    ///
    /// Until December 2026 every shipped map was a prefab that <c>MapSettingsManager</c> held, so a custom
    /// map could read Heartland's and Ignus's parts whichever map was in the scene. The game now loads its
    /// maps as scenes (<c>MapLoader.Load</c>: <c>MapDetails.RootScene</c>, then <c>AdditiveScene</c>), and a
    /// shipped map exists only while its scene is loaded. So each donor's scene is loaded once, the first
    /// time a custom map needs it, additively beside the GameWorld scene, as the game itself loads a map;
    /// its roots are copied under an inactive holder that survives scene loads; and the scene is then
    /// destroyed and unloaded the way <c>MapLoader</c> unloads a map it is leaving.
    ///
    /// The copies are inactive and stay so, so nothing on them runs. Their network identities lose their
    /// scene ids: Mirage spawns every <c>NetworkIdentity</c> with a scene id that
    /// <c>Resources.FindObjectsOfTypeAll</c> returns, inactive ones included.
    /// </summary>
    internal static class ShippedScenes
    {
        static readonly Dictionary<string, MapSettings> _copies = new Dictionary<string, MapSettings>(StringComparer.Ordinal);
        static readonly HashSet<string> _failed = new HashSet<string>(StringComparer.Ordinal);
        static GameObject _holder;

        /// <summary>The shipped maps copied so far, in the order they were copied.</summary>
        public static IEnumerable<MapSettings> Maps
        {
            get
            {
                foreach (MapSettings settings in _copies.Values)
                    if (settings != null) yield return settings;
            }
        }

        /// <summary>The copy of the shipped map whose key (<c>MapDetails.JsonKey.Path</c>, which is the
        /// prefab name it had: "Terrain1", "Terrain_naval") is <paramref name="key"/>; null if it was not
        /// copied.</summary>
        public static MapSettings Named(string key)
            => key != null && _copies.TryGetValue(key, out MapSettings settings) && settings != null ? settings : null;

        /// <summary>Copies each of <paramref name="keys"/> not copied yet. A key the game does not have,
        /// or whose scene fails to load, is logged once and skipped.</summary>
        public static async UniTask EnsureAsync(IEnumerable<string> keys)
        {
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key) || _copies.ContainsKey(key) || _failed.Contains(key)) continue;

                try
                {
                    MapSettings copy = await CopyAsync(key);
                    if (copy != null) _copies[key] = copy;
                    else _failed.Add(key);
                }
                catch (Exception e)
                {
                    _failed.Add(key);
                    Plugin.LogError($"could not copy the shipped map '{key}' to borrow from: {e}");
                }
            }
        }

        /// <summary>The scene of the shipped map <paramref name="key"/>, from the game's own map list.</summary>
        static string AdditiveSceneOf(string key)
        {
            MapLoader loader = MapLoader.i;
            if (loader?.Maps == null) return null;

            foreach (MapDetails details in loader.Maps)
            {
                if (details == null || MapIdentity.IdOf(details.JsonKey.Path) != null) continue;   // ours
                if (!details.Matches(new MapKey { Path = key })) continue;
                return string.IsNullOrEmpty(details.AdditiveScene) ? null : details.AdditiveScene;
            }

            return null;
        }

        static async UniTask<MapSettings> CopyAsync(string key)
        {
            string path = AdditiveSceneOf(key);
            if (path == null)
            {
                Plugin.LogWarning($"the game has no map '{key}' with a scene to borrow from");
                return null;
            }

            long start = Stopwatch.GetTimestamp();
            int before = SceneManager.sceneCount;
            AsyncOperation loading = SceneManager.LoadSceneAsync(path, LoadSceneMode.Additive);
            while (loading != null && !loading.isDone) await UniTask.Yield();

            Scene scene = default;
            for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
            {
                Scene candidate = SceneManager.GetSceneAt(i);
                if (string.Equals(candidate.path, path, StringComparison.OrdinalIgnoreCase)) { scene = candidate; break; }
            }

            if (!scene.IsValid() || !scene.isLoaded)
            {
                Plugin.LogWarning($"the shipped map '{key}' ({path}) did not load (scenes {before} -> {SceneManager.sceneCount})");
                return null;
            }

            if (_holder == null)
            {
                _holder = new GameObject("CustomMaps.ShippedMaps");
                _holder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_holder);
            }

            var roots = new List<GameObject>();
            scene.GetRootGameObjects(roots);

            MapSettings settings = null;
            var copy = new GameObject(key);
            copy.transform.SetParent(_holder.transform, worldPositionStays: false);

            foreach (GameObject root in roots)
            {
                GameObject clone = UnityEngine.Object.Instantiate(root, copy.transform, worldPositionStays: false);
                clone.name = root.name;
                if (settings == null) clone.TryGetComponent(out settings);
            }

            int identities = Strip(copy);

            // As MapLoader leaves a map: the roots deactivated and destroyed, the scene unloaded, and what the
            // map registered while it was loaded forgotten.
            foreach (GameObject root in roots)
            {
                if (root == null) continue;
                root.SetActive(false);
                UnityEngine.Object.Destroy(root);
            }

            AsyncOperation unloading = SceneManager.UnloadSceneAsync(scene);
            while (unloading != null && !unloading.isDone) await UniTask.Yield();
            UnitRegistry.Clear();
            TerrainHeightMap.ClearBeforeMapUnload();

            if (settings == null)
            {
                Plugin.LogWarning($"the shipped map '{key}' ({path}) has no MapSettings on a root; nothing to borrow");
                UnityEngine.Object.Destroy(copy);
                return null;
            }

            settings.name = key;
            Plugin.LogInfo($"copied the shipped map '{key}' to borrow from ({roots.Count} root(s), {identities} network " +
                           $"identit{(identities == 1 ? "y" : "ies")} unregistered) in " +
                           $"{(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:0} ms");
            return settings;
        }

        /// <summary>Takes from the copy what must not be found by the game: the network identities' scene
        /// ids, and any FactionHQ (<c>Airbase</c> looks those up through <c>FindObjectsOfTypeAll</c>).
        /// Returns how many identities it cleared.</summary>
        static int Strip(GameObject copy)
        {
            int cleared = 0;
            foreach (NetworkIdentity identity in copy.GetComponentsInChildren<NetworkIdentity>(true))
            {
                if (identity.SceneId != 0) cleared++;
                SceneMaps.SetSceneId(identity, 0);
            }

            foreach (FactionHQ hq in copy.GetComponentsInChildren<FactionHQ>(true))
                UnityEngine.Object.DestroyImmediate(hq);

            return cleared;
        }
    }
}
