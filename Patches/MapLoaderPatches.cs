using HarmonyLib;
using NuclearOption.SceneLoading;

namespace CustomMaps.Patches
{
    /// <summary>
    /// Keeps <c>MapLoader.Maps</c> populated, from whichever entry point comes first.
    ///
    /// A prefix on every consumer rather than a hook on some lifecycle method,
    /// because there is no lifecycle method that is guaranteed to run in all three
    /// contexts that matter: a client at the main menu, a listen server, and a
    /// headless dedicated server, which never loads the main menu at all.
    ///
    /// The game's lookups since December 2026: <c>TryResolveKey</c> (missions, lobbies, a client
    /// handling <c>LoadMapMessage</c> through <c>Load(MapKey)</c>), <c>GetMapId</c> and
    /// <c>TryGetMapNameFromId</c> (a dedicated server's advertised map, and the lobby list reading it
    /// back), and <c>Load(MapDetails)</c>.
    ///
    /// <c>MapRegistrar.Ensure</c> is idempotent and returns immediately when there is
    /// nothing to add, so the cost on the steady-state path is a list scan.
    /// </summary>
    [HarmonyPatch(typeof(MapLoader))]
    internal static class MapLoaderPatches
    {
        [HarmonyPrefix]
        [HarmonyPatch(nameof(MapLoader.TryResolveKey))]
        static void TryResolveKey_Prefix(MapLoader __instance) => MapRegistrar.Ensure(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MapLoader.GetMapId))]
        static void GetMapId_Prefix(MapLoader __instance) => MapRegistrar.Ensure(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MapLoader.TryGetMapNameFromId))]
        static void TryGetMapNameFromId_Prefix(MapLoader __instance) => MapRegistrar.Ensure(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MapLoader.Load), new[] { typeof(MapDetails), typeof(System.IProgress<float>), typeof(LoadingFade?) })]
        static void Load_Prefix(MapLoader __instance) => MapRegistrar.Ensure(__instance);
    }

    /// <summary>
    /// Explains a failed map lookup instead of letting it become a silent kick.
    ///
    /// When a client cannot resolve the server's map, <c>MapLoader.Load</c> logs
    /// <c>Failed to find map for key</c> to the console and calls
    /// <c>Client.Disconnect()</c> — the player is dropped to the menu with nothing on
    /// screen. Since a custom map's name embeds its bundle hash, we can tell "you do
    /// not have this map" from "you have a different build of it", which are very
    /// different problems for whoever is trying to join.
    ///
    /// Separate from <see cref="MapLoaderPatches"/> on purpose: this is a nicety, and
    /// it must not be able to take the join path down with it if it fails to apply.
    /// It can only help a modded client; a vanilla one does not run this code.
    /// </summary>
    [HarmonyPatch(typeof(MapLoader), nameof(MapLoader.Load), new[] { typeof(MapKey), typeof(System.IProgress<float>), typeof(LoadingFade?) })]
    internal static class JoinFailurePatch
    {
        // __0 is the first argument by position, not by name.
        //
        // Harmony injects named parameters by matching the *original method's*
        // parameter names, and this game is not consistent about them:
        // Load(MapKey mapKey) but CanLoad(MapKey key) and TryGetMapName(MapKey key, ...).
        // Guessing wrong throws at patch time, so positional injection is used here —
        // it also survives a rename in a future game update, which a name cannot.
        // A prefix on Load(MapKey), which a joining client runs for the server's map: the lookup it is
        // about to make, made first, so that a miss is explained before the game drops the player.
        static void Prefix(MapLoader __instance, MapKey __0)
        {
            if (MapIdentity.IdOf(__0.Path) == null) return;
            if (__instance.TryResolveKey(__0, out _)) return;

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
