using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using Mirage;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CustomMaps
{
    /// <summary>
    /// Loads a custom map the way game 0.35 loads its own: as an additive scene.
    ///
    /// From 0.35 a map is two scenes, the shared GameWorld scene (<c>MapDetails.RootScene</c>) and the
    /// map's own (<c>MapDetails.AdditiveScene</c>), whose root GameObject carries the map's
    /// <c>MapSettings</c>. <c>MapLoader.Load</c> loads the first, then the second through its private
    /// <c>TryLoadScene</c>, parents the second scene's roots to <c>Datum.origin</c>, spawns or prepares
    /// the scene's network objects and applies the <c>MapSettings</c> it finds. A custom map has no
    /// scene in the build: its <c>AdditiveScene</c> is a marker (<see cref="MarkerFor"/>), and
    /// <c>Patches.TryLoadScenePatch</c> answers the marker with <see cref="Load"/>, which makes the
    /// scene at runtime from the map's prepared prefab. Everything after that is the game's own code.
    ///
    /// Network objects. A shipped map's airbases are Mirage scene objects: each NetworkIdentity has a
    /// scene id baked into the scene file, and server and client pair them up by it. The prefab has
    /// none, so <see cref="AssignSceneIds"/> numbers the instance's identities from the map's name and
    /// their order in the hierarchy, which is the same on every machine that has the same build of
    /// the map (the name embeds the bundle hash) and the same build of this plugin.
    /// </summary>
    internal static class MapScenes
    {
        public const string Prefix = "NOCustomMaps://";

        public static string MarkerFor(string prefabName) => Prefix + prefabName;

        public static bool IsMarker(string scenePath) =>
            scenePath != null && scenePath.StartsWith(Prefix, StringComparison.Ordinal);

        public static string PrefabNameOf(string scenePath) =>
            IsMarker(scenePath) ? scenePath.Substring(Prefix.Length) : null;

        static readonly AccessTools.FieldRef<NetworkIdentity, ulong> SceneIdRef =
            AccessTools.FieldRefAccess<NetworkIdentity, ulong>("_sceneId");

        /// <summary>Mirage's "this identity has woken up" flag. It is serialized, so a copy of an object
        /// that has been active carries it, and Mirage destroys any identity that wakes up with it set
        /// (its guard against instantiating scene objects). Cleared before the map wakes up.</summary>
        static readonly AccessTools.FieldRef<NetworkIdentity, bool> HasSpawnedRef =
            AccessTools.FieldRefAccess<NetworkIdentity, bool>("_hasSpawned");

        /// <summary>The scene for the custom map <paramref name="scenePath"/> names, made from its
        /// prepared prefab; (false, default) when it cannot be made, which <c>MapLoader.Load</c> reports
        /// as a failed load.</summary>
        public static async UniTask<(bool, Scene)> Load(string scenePath, IProgress<float> progress)
        {
            string prefabName = PrefabNameOf(scenePath);
            LoadedMap map = BundleLoader.Find(prefabName);
            if (map == null)
            {
                Plugin.LogError($"{prefabName}: no installed map has this name, so it cannot be loaded");
                return (false, default);
            }

            try
            {
                // The shipped maps this one borrows from (terrain materials, grass, trees, an airbase to
                // copy, town buildings) are scenes now, not prefabs; each is read once per session.
                await DonorScenes.EnsureCaptured();
                progress?.Report(0.3f);

                // Read the prefab on Unity's loading thread rather than all at once on this one.
                BundleLoader.WarmUpFor(prefabName, "its scene is being made");
                while (map.WarmingUp) await UniTask.Yield();

                MapFixups.PrepareFor(prefabName);
                MapSettings prefab = MapFixups.PreparedPrefabFor(map);
                if (prefab == null)
                {
                    Plugin.LogError($"{prefabName}: the map failed preparation (see the errors above), so it is not loaded");
                    return (false, default);
                }
                progress?.Report(0.7f);

                Scene scene = SceneManager.CreateScene(UniqueSceneName(prefabName));

                // The prepared prefab is stored inactive, as the shipped prefabs were, so the instance
                // is too: nothing on it wakes up before it is in its scene and numbered.
                GameObject instance = UnityEngine.Object.Instantiate(prefab.gameObject);
                instance.name = prefab.name;
                SceneManager.MoveGameObjectToScene(instance, scene);

                int numbered = AssignSceneIds(instance, prefabName);
                instance.SetActive(true);
                progress?.Report(1f);

                Plugin.LogInfo($"{prefabName}: loaded as scene '{scene.name}' ({numbered} network object(s))");
                return (true, scene);
            }
            catch (Exception e)
            {
                Plugin.LogError($"{prefabName}: loading the map threw: {e}");
                return (false, default);
            }
        }

        /// <summary>Gives every NetworkIdentity under <paramref name="root"/> a scene id made from the
        /// map's name and the identity's place in the hierarchy. Returns how many were numbered.</summary>
        internal static int AssignSceneIds(GameObject root, string prefabName)
        {
            NetworkIdentity[] identities = root.GetComponentsInChildren<NetworkIdentity>(true);
            ulong high = (ulong)(Fnv1a(prefabName) | 0x80000000u) << 32;
            for (int i = 0; i < identities.Length; i++)
            {
                SceneIdRef(identities[i]) = high | (uint)(i + 1);
                // Without this the airbases were destroyed the frame they woke (found 2026-12-21 on
                // 0.35.3: registered, then unregistered, and the mission found none of them).
                HasSpawnedRef(identities[i]) = false;
            }
            return identities.Length;
        }

        /// <summary>Clears the scene ids under <paramref name="root"/>: a copy of a shipped map's objects
        /// keeps the ids it was baked with, and the server spawns every identity that has one.</summary>
        internal static void ClearSceneIds(GameObject root)
        {
            foreach (NetworkIdentity identity in root.GetComponentsInChildren<NetworkIdentity>(true))
                identity.ClearSceneId();
        }

        static string UniqueSceneName(string prefabName)
        {
            string name = "NOCustomMaps " + prefabName;
            string candidate = name;
            for (int n = 2; SceneManager.GetSceneByName(candidate).IsValid(); n++)
                candidate = name + " " + n;
            return candidate;
        }

        static uint Fnv1a(string text)
        {
            uint hash = 2166136261u;
            foreach (char c in text ?? "")
            {
                hash ^= c;
                hash *= 16777619u;
            }
            return hash;
        }
    }

    /// <summary>
    /// Inert copies of the shipped maps custom maps borrow from.
    ///
    /// Up to 0.34 every shipped map was a prefab the game kept in memory, and the plugin read the
    /// terrain PhysicsMaterial, the grass and tree renderers, the airbase it copies for every custom
    /// field and the town buildings straight off them. From 0.35 each is a scene, in memory only while
    /// it is being played. So the first time a custom map loads, each donor's scene is loaded
    /// additively, its root switched off and copied under an inactive holder that outlives scene loads
    /// (scene ids cleared, so nothing on the copy is ever spawned), and the scene unloaded again, the
    /// way the game unloads a map. The copies stay for the session; their assets are what the custom
    /// map's borrowed objects point at.
    /// </summary>
    internal static class DonorScenes
    {
        static readonly Dictionary<string, MapSettings> _copies = new Dictionary<string, MapSettings>(StringComparer.Ordinal);
        static GameObject _holder;
        static bool _done;
        static bool _running;

        /// <summary>The copy of the shipped map whose key is <paramref name="jsonKeyPath"/>, or null.</summary>
        public static MapSettings Get(string jsonKeyPath) =>
            jsonKeyPath != null && _copies.TryGetValue(jsonKeyPath, out MapSettings copy) && copy != null ? copy : null;

        /// <summary>Every copy taken, in the order they were taken.</summary>
        public static IEnumerable<MapSettings> All
        {
            get
            {
                foreach (MapSettings copy in _copies.Values)
                    if (copy != null) yield return copy;
            }
        }

        public static async UniTask EnsureCaptured()
        {
            while (_running) await UniTask.Yield();
            if (_done) return;
            _running = true;
            try
            {
                NuclearOption.SceneLoading.MapLoader loader = NuclearOption.SceneLoading.MapLoader.i;
                var wanted = new List<string> { Plugin.DonorMap.Value };
                if (!wanted.Contains(CityCatalogue.DonorMap)) wanted.Add(CityCatalogue.DonorMap);

                foreach (string key in wanted)
                {
                    NuclearOption.SceneLoading.MapDetails details = MapRegistrar.Shipped(loader, key);
                    if (details == null)
                    {
                        Plugin.LogWarning($"donor map '{key}' is not in the game's map list");
                        continue;
                    }
                    await Capture(key, details);
                }

                // Fall back to any shipped map, as the prefab version did.
                if (_copies.Count == 0)
                {
                    foreach (NuclearOption.SceneLoading.MapDetails details in MapRegistrar.ShippedAll(loader))
                    {
                        await Capture(details.JsonKey.Path, details);
                        if (_copies.Count > 0) break;
                    }
                }

                if (_copies.Count == 0)
                    Plugin.LogError("no shipped map could be read to borrow from: custom maps will load without " +
                                    "grass, trees, borrowed materials, airbase furniture or town buildings");
            }
            finally
            {
                _done = true;
                _running = false;
            }
        }

        static async UniTask Capture(string key, NuclearOption.SceneLoading.MapDetails details)
        {
            if (_copies.ContainsKey(key)) return;
            float started = Time.realtimeSinceStartup;

            if (_holder == null)
            {
                _holder = new GameObject("NOCustomMaps.Donors");
                _holder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_holder);
            }

            Scene scene = default;
            try
            {
                AsyncOperation loading = SceneManager.LoadSceneAsync(details.AdditiveScene, LoadSceneMode.Additive);
                while (loading != null && !loading.isDone) await UniTask.Yield();
                scene = SceneManager.GetSceneByPath(details.AdditiveScene);
                if (!scene.IsValid()) scene = SceneManager.GetSceneAt(SceneManager.sceneCount - 1);

                foreach (GameObject root in scene.GetRootGameObjects())
                {
                    MapSettings settings = root.GetComponent<MapSettings>();
                    if (settings == null) continue;

                    root.SetActive(false);
                    GameObject copy = UnityEngine.Object.Instantiate(root, _holder.transform);
                    copy.name = root.name;
                    MapScenes.ClearSceneIds(copy);
                    _copies[key] = copy.GetComponent<MapSettings>();
                    break;
                }
            }
            catch (Exception e)
            {
                Plugin.LogError($"donor map '{key}' ({details.AdditiveScene}) could not be read: {e}");
            }
            finally
            {
                if (scene.IsValid() && scene.isLoaded)
                {
                    // What MapLoader does before it unloads a map scene.
                    try { NuclearOption.Effects.TerrainHeightMap.ClearBeforeMapUnload(); }
                    catch (Exception e) { Plugin.LogDebug($"TerrainHeightMap.ClearBeforeMapUnload threw: {e.Message}"); }
                    AsyncOperation unloading = SceneManager.UnloadSceneAsync(scene);
                    while (unloading != null && !unloading.isDone) await UniTask.Yield();
                    UnitRegistry.Clear();
                }
            }

            Plugin.LogInfo(_copies.ContainsKey(key)
                ? $"donor map '{key}' read from {details.AdditiveScene} in {Time.realtimeSinceStartup - started:0.0} s"
                : $"donor map '{key}': no MapSettings root in {details.AdditiveScene}");
        }
    }
}
