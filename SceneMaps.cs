using System;
using System.Collections.Generic;
using System.Diagnostics;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using Mirage;
using NuclearOption.SceneLoading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CustomMaps
{
    /// <summary>
    /// A custom map as the game loads maps since December 2026: as a scene.
    ///
    /// <c>MapLoader.Load(MapDetails)</c> loads <c>RootScene</c> (the GameWorld scene, shared by every map)
    /// and then <c>AdditiveScene</c>, a scene holding the map, whose roots it parents to
    /// <c>Datum.origin</c> and whose <c>MapSettings</c> it hands to <c>LevelInfo.ApplyMapSettings</c>. A
    /// custom map ships a prefab, not a scene, so its <c>AdditiveScene</c> is a name of ours
    /// (<see cref="AdditivePrefix"/>), and the patch on <c>MapLoader.TryLoadScene</c> answers it: it copies the
    /// shipped maps there is to borrow from (<see cref="ShippedScenes"/>), prepares the prefab
    /// (<see cref="MapFixups.PrepareFor"/>), and makes the scene at run time with the prefab's instance in it.
    ///
    /// The map's network objects (its airbases) are Mirage scene objects, as a shipped map's are: each is
    /// given a scene id, the same on every machine because it comes from the map's key and the object's
    /// place in the prefab, which a bundle with the same hash makes the same. <c>MapLoader</c> then has the
    /// server spawn them (<c>SpawnSceneObjects</c>) and a client match them (<c>PrepareToSpawnSceneObjects</c>).
    /// </summary>
    internal static class SceneMaps
    {
        /// <summary>The start of every custom map's <c>AdditiveScene</c>: never a scene path, which starts "Assets/".</summary>
        public const string AdditivePrefix = "CustomMaps/";

        static readonly AccessTools.FieldRef<NetworkIdentity, ulong> SceneIdRef =
            AccessTools.FieldRefAccess<NetworkIdentity, ulong>("_sceneId");

        static readonly AccessTools.FieldRef<NetworkIdentity, bool> HasSpawnedRef =
            AccessTools.FieldRefAccess<NetworkIdentity, bool>("_hasSpawned");

        public static string AdditiveSceneFor(string key) => AdditivePrefix + key;

        public static bool IsOurs(string scenePath)
            => scenePath != null && scenePath.StartsWith(AdditivePrefix, StringComparison.Ordinal);

        /// <summary>The GameWorld scene every shipped map has as its root, from the game's own list.</summary>
        public static string RootScene(MapLoader loader)
        {
            if (loader == null) return null;
            if (loader.DefaultMap != null && !string.IsNullOrEmpty(loader.DefaultMap.RootScene))
                return loader.DefaultMap.RootScene;

            if (loader.Maps != null)
                foreach (MapDetails details in loader.Maps)
                    if (details != null && !IsOurs(details.AdditiveScene) && !string.IsNullOrEmpty(details.RootScene))
                        return details.RootScene;

            return null;
        }

        /// <summary>
        /// Gives a copied network object its scene id, and has it wake as a new one. Mirage marks an
        /// identity in its Awake, in a serialized field, which a copy therefore brings along: the shipped
        /// maps' airbases have woken in their scene before they are copied, and a marked identity destroys
        /// its object when it wakes. All six of Swiss Alps' airbases went that way in the first game with
        /// the December 2026 update.
        /// </summary>
        public static void SetSceneId(NetworkIdentity identity, ulong id)
        {
            SceneIdRef(identity) = id;
            HasSpawnedRef(identity) = false;
        }

        /// <summary>
        /// The scene ids of a custom map's network objects: the map's prefix and a hash of its key above,
        /// the object's place among the map's identities below, never zero (zero is "not a scene object").
        /// </summary>
        static int AssignSceneIds(GameObject instance, string key, byte prefix)
        {
            uint high = Fnv1a(key) ^ ((uint)prefix << 24);
            if (high == 0) high = 1;

            NetworkIdentity[] identities = instance.GetComponentsInChildren<NetworkIdentity>(true);
            for (int i = 0; i < identities.Length; i++)
                SetSceneId(identities[i], ((ulong)high << 32) | (uint)(i + 1));

            return identities.Length;
        }

        static uint Fnv1a(string text)
        {
            uint hash = 2166136261;
            foreach (char c in text)
            {
                hash ^= c;
                hash *= 16777619;
            }
            return hash;
        }

        static LoadedMap MapFor(string scenePath)
        {
            string key = scenePath.Substring(AdditivePrefix.Length);
            foreach (LoadedMap map in BundleLoader.Maps)
                if (string.Equals(map.PrefabName, key, StringComparison.Ordinal)) return map;
            return null;
        }

        /// <summary>Stands in for <c>MapLoader.TryLoadScene(AdditiveScene, Additive, progress)</c> for a custom map.</summary>
        public static async UniTask<(bool, Scene)> LoadAsync(string scenePath, IProgress<float> progress)
        {
            long start = Stopwatch.GetTimestamp();
            LoadedMap map = MapFor(scenePath);
            if (map == null)
            {
                Plugin.LogError($"no installed custom map for the scene '{scenePath}'");
                return (false, default);
            }

            try
            {
                progress?.Report(0.05f);

                // The prefab is read off the main thread (LoadedMap.BeginWarmUp), usually begun when the
                // mission was picked; waiting for it here keeps the game drawing its loading screen.
                BundleLoader.WarmUpFor(map.PrefabName, "its scene is being made");
                while (map.WarmingUp) await UniTask.Yield();

                await ShippedScenes.EnsureAsync(new[] { Plugin.DonorMap.Value, CityCatalogue.DonorMap });
                progress?.Report(0.4f);

                MapFixups.PrepareFor(map.PrefabName);
                MapSettings prefab = MapFixups.PreparedPrefabFor(map);
                if (prefab == null)
                {
                    Plugin.LogError($"{map.Name()}: not prepared (see above), so it cannot be loaded");
                    return (false, default);
                }
                progress?.Report(0.7f);

                Scene scene = SceneManager.CreateScene("CustomMaps " + map.PrefabName);
                GameObject instance = UnityEngine.Object.Instantiate(prefab.gameObject);
                SceneManager.MoveGameObjectToScene(instance, scene);

                int networked = AssignSceneIds(instance, map.PrefabName, (byte)(map.Manifest?.MapPrefix ?? 0));

                // The prefab is kept inactive (MapFixups.Prepare), so nothing on the instance has woken yet.
                instance.SetActive(true);

                foreach (NetworkIdentity identity in instance.GetComponentsInChildren<NetworkIdentity>(true))
                    if (identity.SpawnedFromInstantiate)
                        Plugin.LogWarning($"{map.Name()}: the game takes '{identity.name}' for a copy of an object already " +
                                          "in play and removes it, so this airbase will be missing");
                progress?.Report(1f);

                Plugin.LogInfo($"{map.Name()}: scene made in {(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:0} ms, " +
                               $"{networked} network object(s) given scene ids");
                return (true, scene);
            }
            catch (Exception e)
            {
                Plugin.LogError($"{map.Name()}: loading its scene threw: {e}");
                return (false, default);
            }
        }
    }
}

namespace CustomMaps.Patches
{
    /// <summary>The custom maps' <c>AdditiveScene</c>, which is not a scene in the build: see <see cref="SceneMaps"/>.</summary>
    [HarmonyPatch(typeof(MapLoader), "TryLoadScene")]
    internal static class TryLoadScenePatch
    {
        // By position (string scenePath, LoadSceneMode loadSceneMode, IProgress<float> progress), as the other
        // MapLoader patches take theirs.
        static bool Prefix(string __0, IProgress<float> __2, ref UniTask<(bool, Scene)> __result)
        {
            if (!SceneMaps.IsOurs(__0)) return true;

            __result = SceneMaps.LoadAsync(__0, __2);
            return false;
        }
    }
}
