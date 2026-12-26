using System;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.SceneLoading;
using UnityEngine.SceneManagement;

namespace CustomMaps.Patches
{
    /// <summary>
    /// Keeps <c>MapLoader.Maps</c> populated, from whichever entry point comes first.
    ///
    /// A prefix on every consumer rather than a hook on one lifecycle method, because there is no
    /// lifecycle method that is guaranteed to run after every bundle has registered in all three
    /// contexts that matter: a client at the main menu, a listen server, and a headless dedicated
    /// server, which never loads the main menu at all. <c>MapRegistrar.Ensure</c> is idempotent and
    /// returns immediately when there is nothing to add.
    ///
    /// Game 0.35: <c>MapLoader</c> is a resource loaded once (<c>MapLoader.i</c>, set up in its
    /// private static <c>AfterLoad</c>); every lookup of a mission's map goes through
    /// <c>TryResolveKey</c> (which replaced <c>CanLoad</c> and <c>TryGetMapName</c>), and
    /// <c>Load(MapKey)</c> goes through it too.
    /// </summary>
    [HarmonyPatch(typeof(MapLoader))]
    internal static class MapLoaderPatches
    {
        [HarmonyPostfix]
        [HarmonyPatch("AfterLoad")]
        static void AfterLoad_Postfix(MapLoader instance) => MapRegistrar.Ensure(instance);

        /// <summary>Runs for every key the game resolves: a mission picked, a lobby made or joined, the
        /// server's <c>LoadMapMessage</c> on a client, the dedicated server's map name.</summary>
        [HarmonyPrefix]
        [HarmonyPatch(nameof(MapLoader.TryResolveKey))]
        static void TryResolveKey_Prefix(MapLoader __instance) => MapRegistrar.Ensure(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MapLoader.Load), typeof(MapKey), typeof(IProgress<float>), typeof(LoadingFade?))]
        static void Load_Prefix(MapLoader __instance) => MapRegistrar.Ensure(__instance);
    }

    /// <summary>
    /// Answers <c>MapLoader.TryLoadScene</c> for a custom map's marker scene path with a scene made from
    /// the map's prefab (<see cref="MapScenes.Load"/>). Any other path goes to the game.
    ///
    /// <c>TryLoadScene</c> is a private static async method; a prefix on its stub runs before its state
    /// machine starts, so returning false with <c>__result</c> set replaces the whole load.
    /// </summary>
    [HarmonyPatch(typeof(MapLoader), "TryLoadScene")]
    internal static class TryLoadScenePatch
    {
        // __0 is the scene path, __2 the progress, by position as elsewhere.
        static bool Prefix(string __0, IProgress<float> __2, ref UniTask<(bool, Scene)> __result)
        {
            if (!MapScenes.IsMarker(__0)) return true;
            __result = MapScenes.Load(__0, __2);
            return false;
        }
    }

    /// <summary>
    /// Explains a failed map lookup instead of letting it become a silent kick.
    ///
    /// When a client cannot resolve the server's map, <c>MapLoader.Load</c> logs
    /// <c>Failed to find map for key</c> and the client is dropped to the menu with nothing on screen.
    /// Since a custom map's name embeds its bundle hash, we can tell "you do not have this map" from
    /// "you have a different build of it", which are very different problems for whoever is trying to
    /// join.
    ///
    /// Separate from <see cref="MapLoaderPatches"/> on purpose: this is a nicety, and it must not be
    /// able to take the join path down with it if it fails to apply.
    /// </summary>
    [HarmonyPatch(typeof(MapLoader), nameof(MapLoader.TryResolveKey))]
    internal static class JoinFailurePatch
    {
        // __0 is the first argument by position, not by name: the game is not consistent about
        // parameter names, and a wrong guess throws at patch time.
        static void Postfix(MapKey __0, bool __result)
        {
            if (__result) return;

            string wantedId = MapIdentity.IdOf(__0.Path);
            if (wantedId == null) return;                     // not one of ours

            string wantedHash = MapIdentity.HashOf(__0.Path);
            string mine = null;
            foreach (LoadedMap map in BundleLoader.Maps)
            {
                if (MapIdentity.IdOf(map.PrefabName) != wantedId) continue;
                mine = MapIdentity.HashOf(map.PrefabName);
                break;
            }

            string message = mine == null
                ? $"This server is running the custom map '{wantedId}', which you do not have installed."
                : $"Custom map '{wantedId}' version mismatch — the server has build {wantedHash}, you have {mine}. " +
                  "You need the same build of the map (its .nomap or its .nomapz).";

            Plugin.LogError(message);
            Plugin.ShowJoinFailure(message);
        }
    }
}
